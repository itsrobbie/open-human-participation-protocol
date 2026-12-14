using Bank.Domain.StrictLab;
using Bank.Infrastructure.StrictLab;
using Bank.Services.StrictLab;
using Bank.Tests.Unit.StrictLab;
using Xunit;
using static Bank.Tests.Unit.StrictLab.StrictLabInventory;

namespace Bank.Tests.Integration.StrictLab;

public sealed partial class StrictLabPersistenceTests
{
    private bool loseReply, rollback;
    private readonly StrictLabPostgresJournal journal = new();
    private async Task<PaymentScenario> StartPayment()
    {
        await using var reset = fixture.DataSource.CreateCommand("""
            truncate bank_lab.payment_events, bank_lab.payment_account, bank_lab.debits;
            insert into bank_lab.payment_account(operation_id,source_id,currency,balance) values ('lab-operation','lab-source','GBP',10000);
            """);
        await reset.ExecuteNonQueryAsync();
        await using var settings = fixture.Observer.CreateCommand("select current_setting('fsync') || '/' || current_setting('synchronous_commit')");
        Assert.Equal("on/on", await settings.ExecuteScalarAsync());
        return new(fixture.Keys, (sec, order) => new StrictLabTestRunner(fixture.DataSource, Ms(sec), order!.Value)
            { FailNextCommit = loseReply, RollbackNext = rollback }, async config =>
            {
                await ClearCeremonyAsync();
                await fixture.SeedAsync(config);
            }, journal);
    }

    private async Task Observe(int balance, int counter, bool live, int debits, string? terminal)
    {
        await using var cmd = fixture.Observer.CreateCommand("""
            select balance,counter,challenge_live,terminal,
              (select count(*) from bank_lab.debits),
              (select coalesce(sum(amount),0) from bank_lab.debits),
              (select count(*) from bank_lab.payment_events where kind='acceptance')
            from bank_lab.payment_account where operation_id='lab-operation'
            """);
        await using var reader = await cmd.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(balance, reader.GetInt64(0));
        Assert.Equal(counter, reader.GetInt64(1));
        Assert.Equal(live, reader.GetBoolean(2));
        Assert.Equal(terminal, reader.IsDBNull(3) ? null : reader.GetString(3));
        Assert.Equal(debits, reader.GetInt64(4));
        Assert.Equal(1234 * debits, reader.GetDecimal(5));
        Assert.Equal(counter, reader.GetInt64(6));
    }

    [Fact]
    public async Task Lost_replies_and_rollback_release_only_durable_originals()
    {
        using var run = await StartPayment();
        await run.Record();
        var body = await run.Appraise();
        Assert.Equal(StrictLabOutcome.Committed, (await run.Service(36).ArriveAsync(run.Relay, body)).Outcome);
        loseReply = true;
        var uncertain = await run.Service(37).AcceptAsync(run.Relay, body);
        Assert.Equal(StrictLabOutcome.Hold, uncertain.Outcome);
        Assert.Null(uncertain.AcceptanceId);
        loseReply = false;
        var saved = await run.Service(37).AcceptAsync(run.Relay, body);
        Assert.Equal(StrictLabOutcome.RecoveredOriginal, saved.Outcome);
        Assert.NotNull(saved.AcceptanceId);
        rollback = true;
        Assert.Null((await run.Service(38, true).PostAsync(run.Writer)).Token);
        rollback = false;
        Assert.Equal(1, run.Outcome.Calls);
        await Observe(10000, 1, true, 0, null);
        loseReply = true;
        Assert.Null((await run.Service(38, true).PostAsync(run.Writer)).Token);
        loseReply = false;
        var concurrent = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => run.Service(39, true).PostAsync(run.Writer)));
        // Restart with no live provider history and neither signing service.
        run.History = null!;
        var restarted = new StrictLabPayments(new StrictLabTestRunner(fixture.DataSource, Ms(88), 880),
            new StrictLabPostgresJournal(), run, null, null);
        var recovered = await restarted.ReadOutcomeAsync(run.Owner);
        Assert.Equal("posted", recovered.Status);
        Assert.NotNull(recovered.Token);
        Assert.Equal(2, run.Outcome.Calls);
        Assert.All(concurrent, x => Assert.Equal(recovered.Token, x.Token));
        Assert.Equal(saved.AcceptanceId, (await run.Service(88).AcceptAsync(run.Relay, body)).AcceptanceId);
        await Observe(8766, 1, false, 1, "posted");
        await using var original = fixture.Observer.CreateCommand("""
            select convert_from(original,'UTF8')::jsonb->>'token'
            from bank_lab.payment_events where kind='terminal'
            """);
        Assert.Equal(recovered.Token, await original.ExecuteScalarAsync());
        await using var loss = fixture.DataSource.CreateCommand("delete from bank_lab.payment_events where kind='acceptance'");
        await loss.ExecuteNonQueryAsync();
        Assert.Equal(StrictLabOutcome.Hold, (await run.Service(89).ReadOutcomeAsync(run.Owner)).Outcome);
    }

    [Fact]
    public async Task Reconciled_close_is_terminal_even_without_a_read()
    {
        using var run = await StartPayment();
        await run.Prepare();
        var closed = await run.Service(79).CloseAsync(run.Owner, run.Command);
        Assert.Equal("closed-no-effect", closed.Status);
        Assert.NotNull(closed.Token);
        Assert.Equal(closed.Token, (await run.Service(80).ReadOutcomeAsync(run.Owner)).Token);
        await Observe(10000, 0, false, 0, "closed-no-effect");
    }

    [Fact]
    public async Task Racing_cancellation_and_debit_share_one_terminal_transition()
    {
        using var run = await StartPayment();
        await run.Accept();
        var service = run.Service(38, true);
        var results = await Task.WhenAll(service.PostAsync(run.Writer), service.CancelAsync(run.Officer, run.Command));
        var winner = Assert.Single(results, x => x.Outcome == StrictLabOutcome.Committed);
        var other = Assert.Single(results, x => x.Outcome == StrictLabOutcome.RecoveredOriginal);
        Assert.Equal(winner.Token, other.Token);
        Assert.Equal(1, run.Outcome.Calls);
        Assert.True(winner.Status is "posted" or "cancelled");
        var posted = winner.Status == "posted";
        await Observe(posted ? 8766 : 10000, 1, false, posted ? 1 : 0, winner.Status);
    }
}
