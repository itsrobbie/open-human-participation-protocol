using Bank.Domain.StrictLab;
using Bank.Infrastructure.StrictLab;
using Npgsql;
using OHPP.Lab.PostgreSql;

namespace Bank.Presentation.StrictLab;

/// <summary>The independent controller supplies an expected order and checkpoint.
/// Only the primary can confirm that epoch under the shared transaction lock.</summary>
public sealed class LabBankTransactions(LabStorageAdapter storage,
    Func<CancellationToken, Task<(LabCheckpoint Checkpoint, long Order)>> expected) : IStrictLabTransactionFactory
{
    public async Task<IStrictLabTransaction> BeginAsync(CancellationToken cancellationToken = default)
    {
        var (cp, order) = await expected(cancellationToken);
        if (order <= 0) throw new InvalidOperationException("Lab event order unavailable");
        var conn = await storage.OpenBankConnectionAsync(cancellationToken);
        try
        {
            var tx = await conn.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, cancellationToken);
            await using (var sync = new NpgsqlCommand("set local synchronous_commit = on", conn, tx))
                await sync.ExecuteNonQueryAsync(cancellationToken);
            await using var command = new NpgsqlCommand("""
                select tick from clock.checked_reopen($1,$2,$3,$4,$5)
                 where current_user = 'lab_bank' and not pg_is_in_recovery()
                   and current_setting('fsync')='on' and current_setting('synchronous_commit')='on'
                """, conn, tx);
            command.Parameters.AddWithValue(cp.Generation);
            command.Parameters.AddWithValue(cp.Tick);
            command.Parameters.AddWithValue(cp.AuthorityRevision);
            command.Parameters.AddWithValue(cp.ResolverRevision);
            command.Parameters.AddWithValue(cp.JournalHash);
            if (await command.ExecuteScalarAsync(cancellationToken) is not long tick || tick != cp.Tick)
                throw new InvalidOperationException("Lab primary unavailable");
            return new OwnedTransaction(conn, tx, new(checked(tick * 1000), order, cp.Generation, "lab-clock-bank"));
        }
        catch
        {
            await conn.DisposeAsync();
            throw;
        }
    }

    private sealed class OwnedTransaction(NpgsqlConnection connection, NpgsqlTransaction transaction, StrictLabFence fence)
        : StrictLabPostgresTransaction(connection, transaction, fence)
    {
        private bool finished;
        public override async Task<StrictLabCommitOutcome> CompleteAsync(bool commit, CancellationToken cancellationToken = default)
        {
            if (finished) throw new InvalidOperationException("Lab transaction already completed");
            finished = true;
            if (!commit)
            {
                await ((NpgsqlTransaction)Transaction).RollbackAsync(cancellationToken);
                return StrictLabCommitOutcome.RolledBack;
            }
            try
            {
                await ((NpgsqlTransaction)Transaction).CommitAsync(cancellationToken);
                return StrictLabCommitOutcome.ConfirmedCommitted;
            }
            catch (Exception ex) when (ex is NpgsqlException or IOException or OperationCanceledException)
            {
                return StrictLabCommitOutcome.Uncertain;
            }
        }

        public override async ValueTask DisposeAsync()
        {
            try { await Transaction.DisposeAsync(); }
            finally { await Connection.DisposeAsync(); }
        }
    }
}
