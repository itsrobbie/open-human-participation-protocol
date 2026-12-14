using System.Text.Json;
using Bank.Domain.StrictLab;
using Bank.Services.StrictLab;
using Xunit;
using static Bank.Tests.Unit.StrictLab.StrictLabInventory;

namespace Bank.Tests.Unit.StrictLab;

public sealed class StrictLabPaymentTests : IDisposable
{
    private readonly MemoryBank bank = new();
    private readonly MemoryJournal journal = new();
    private readonly PaymentScenario run;
    public StrictLabPaymentTests() => run = new(bank.Keys, bank.At, bank.SeedAsync, journal);
    public void Dispose() { run.Dispose(); bank.Keys.Dispose(); }

    [Theory]
    [InlineData("lost")]
    [InlineData("changed")]
    [InlineData("late")]
    [InlineData("retired")]
    public async Task Begin_requires_live_exact_first_send_and_pending_open(string fault)
    {
        await run.Prepare();
        var anchor = run.History.Begin!;
        run.History = fault switch
        {
            "lost" => run.History with { Begin = null },
            "changed" => run.History with { Begin = anchor with { Bytes = "{}"u8.ToArray() } },
            "late" => run.History with { Begin = anchor with { At = ProvClock(16) } },
            _ => run.History with { State = "retired" }
        };
        Assert.Equal(StrictLabOutcome.Hold, (await run.Begin()).Outcome);
        Assert.Equal(0, run.Review.Calls);
    }

    [Fact]
    public async Task Reviews_recover_only_the_original_nonce_bound_pair()
    {
        await run.Prepare();
        var begin = await run.Begin();
        Assert.Equal(StrictLabOutcome.Committed, begin.Outcome);
        var retry = await run.Begin();
        Assert.Equal(begin.Token, retry.Token);
        Assert.Equal(StrictLabOutcome.RecoveredOriginal, retry.Outcome);
        await run.Choose(begin.Token!);
        var confirm = await run.Confirm();
        Assert.Equal(StrictLabOutcome.Committed, confirm.Outcome);
        using var claims = JsonDocument.Parse(StrictLabEncoding.DecodeB64(confirm.Token!.Split('.')[1])!);
        Assert.Equal(Ms(50), claims.RootElement.GetProperty("expiresAt").GetInt64());
        Assert.Equal(confirm.Token, (await run.Confirm()).Token);
        Assert.Equal(2, run.Review.Calls);
        Assert.Null((await run.Service(50).ConfirmAsync(run.Producer, run.ConfirmBytes)).Token);
    }

    [Theory]
    [InlineData("other-exchange")]
    [InlineData("wrong-proof")]
    [InlineData("wrong-receipt")]
    [InlineData("wrong-choice")]
    [InlineData("wrong-stage")]
    [InlineData("late")]
    [InlineData("wrong-source")]
    [InlineData("lost-review-enable")]
    [InlineData("lost-grant")]
    [InlineData("stage-send")]
    [InlineData("submitted")]
    [InlineData("replaced-open")]
    public async Task Authenticated_read_alone_cannot_replace_a_link(string fault)
    {
        await run.Record(fault);
        var result = await run.Service(35).AppraiseReadAsync(run.Reader);
        Assert.Equal(StrictLabOutcome.Hold, result.Outcome);
        Assert.Null(result.AppraisalDigest);
    }

    [Fact]
    public async Task Only_the_exact_relay_and_frame_can_use_a_saved_read()
    {
        await run.Record();
        var service = run.Service(36);
        Assert.Equal(StrictLabOutcome.Hold, (await service.ArriveAsync(run.Relay, "{}"u8.ToArray())).Outcome);
        var body = await run.Appraise();
        Assert.Equal(StrictLabOutcome.Unauthorized, (await service.ArriveAsync(run.Reader, body)).Outcome);
        Assert.Equal(StrictLabOutcome.Hold, (await service.ArriveAsync(run.Relay, run.AlterFrame(body))).Outcome);
    }

    [Theory]
    [InlineData("revoked")]
    [InlineData("destination")]
    [InlineData("funds")]
    [InlineData("disabled")]
    [InlineData("deadline")]
    [InlineData("changed-grant")]
    [InlineData("missing-custody")]
    [InlineData("swapped-observation")]
    [InlineData("adverse-status")]
    [InlineData("lost-prefix")]
    [InlineData("changed-seal")]
    public async Task Effect_rechecks_authority_after_acceptance(string fault)
    {
        await run.Accept();
        var held = bank.Held!;
        var observed = held.BankStatuses.Single(x => x.Kind == "policy");
        bank.Held = fault switch
        {
            "revoked" => held with { Grants = held.Grants.Where(x => x.Purpose != "submit").ToArray() },
            "swapped-observation" => held with { ProviderObservations = [] },
            "adverse-status" => held with { BankStatuses = [.. held.BankStatuses,
                observed with { Sequence = 2, State = "revoked", SourceOrder = 375, Observed = ProvClock(37) }] },
            "lost-prefix" => held with { BankStatuses = [.. held.BankStatuses.Where(x => x.Kind != "policy"),
                observed with { Sequence = 2, SourceOrder = 375, Observed = ProvClock(37) }] },
            "changed-seal" => held with { IntentPointB64Url = held.ProviderPointB64Url, ProviderPointB64Url = held.IntentPointB64Url },
            "destination" => held with { CurrentDestinationRevision = 2 },
            "changed-grant" => held with { Grants = held.Grants.Select(x => x.Purpose != "intake" ? x : x with { OriginalHiMs = Ms(36) }).ToList() },
            "missing-custody" => held with { Grants = held.Grants.Where(x => x.Purpose != "custody-transfer").ToList() },
            "funds" => held with { AvailableMinor = 1233 },
            _ => held
        };
        var result = await run.Service(fault == "deadline" ? 78 : 38, fault != "disabled").PostAsync(run.Writer);
        Assert.Equal(StrictLabOutcome.Hold, result.Outcome);
        Assert.Equal(0, run.Outcome.Calls);
    }

    [Fact]
    public async Task Denial_is_not_a_terminal_zero_or_an_intake()
    {
        await run.Record("deny");
        var result = await run.Service(35).AppraiseReadAsync(run.Reader);
        Assert.Equal("deny", result.Decision);
        Assert.Null(result.AppraisalDigest);
        Assert.Null((await run.Service(36).ReadOutcomeAsync(run.Owner)).Token);
        var cancel = await run.Service(37).CancelAsync(run.Officer, run.Command);
        Assert.Equal("cancelled", cancel.Status);
        Assert.Equal(cancel.Token, (await run.Service(38, true).PostAsync(run.Writer)).Token);
    }

    [Fact]
    public async Task Resolver_context_requires_its_own_scoped_grant_and_preserves_both_originals()
    {
        await run.Prepare();
        var begin = await run.Begin();
        await run.Choose(begin.Token!);
        var confirm = await run.Confirm();
        var service = run.Service(22);
        Assert.Equal(StrictLabOutcome.Unauthorized, (await service.ResolverContextAsync(run.Reader)).Outcome);
        var result = await service.ResolverContextAsync(new(Scope, bank.Held!.ResolverPrincipalKid, RequestId));
        Assert.NotNull(result.Body);
        var projection = JsonSerializer.Deserialize<JsonElement>(result.Body);
        Assert.Equal(begin.Token, projection.GetProperty("begin").GetString());
        Assert.Equal(confirm.Token, projection.GetProperty("confirm").GetString());
        Assert.Equal(bank.Intent!.IntentToken, projection.GetProperty("intent").GetString());
    }

    [Fact]
    public async Task Known_zero_requires_separate_operation_grants_and_no_live_resolver()
    {
        await run.Prepare();
        run.History = null!;
        var service = run.Service(79);
        Assert.Equal(StrictLabOutcome.Unauthorized, (await service.CancelAsync(run.Owner, run.Command)).Outcome);
        Assert.Null((await service.CloseAsync(run.Owner, "{}"u8.ToArray())).Token);
        var terminal = await service.CloseAsync(run.Owner, run.Command);
        var payload = JsonSerializer.Deserialize<JsonElement>(StrictLabEncoding.DecodeB64(terminal.Token!.Split('.')[1])!);
        Assert.Equal("reconciled-no-effect", payload.GetProperty("reason").GetString());
        Assert.False(payload.TryGetProperty("requestId", out _));
        Assert.False(payload.TryGetProperty("postingId", out _));
        Assert.Equal(bank.Initiation!.InitiationDigest, payload.GetProperty("initiationDigest").GetString());
    }
}
