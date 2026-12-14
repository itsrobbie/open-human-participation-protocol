using Bank.Domain.StrictLab;
using Bank.Infrastructure.StrictLab;
using Npgsql;

namespace Bank.Tests.Integration.StrictLab;

/// <summary>Test transaction runner: opens a real fenced PostgreSQL
/// transaction on the disposable database. The fence is a row lock on the
/// held_config row acquired before authority reads; the runner commits
/// only on success of the ceremony command. Rollback simulation is
/// provided for the forced-rollback case. No production fixture switch.</summary>
public sealed class StrictLabTestRunner(NpgsqlDataSource dataSource, long tickMs, long order) : IStrictLabTransactionFactory
{
    public bool RollbackNext { get; set; }
    public bool FailNextCommit { get; set; }
    public StrictLabFence LastFence { get; private set; } = new(0, 0, 0, "");

    public Task<IStrictLabTransaction> BeginAsync(CancellationToken cancellationToken = default) => BeginCoreAsync(cancellationToken);

    private async Task<IStrictLabTransaction> BeginCoreAsync(CancellationToken cancellationToken = default)
    {
        var connection = dataSource.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        var transaction = await connection.BeginTransactionAsync(cancellationToken);
        // Acquire the scoped fence before any authority read.
        await using (var fenceCmd = new NpgsqlCommand(
            "select config from bank_lab.held_config where id = 1 for update", connection, transaction))
        {
            await fenceCmd.ExecuteScalarAsync(cancellationToken);
        }
        var fence = new StrictLabFence(tickMs, order, 1, "lab-clock-bank");
        LastFence = fence;
        return new RunnerTransaction(this, connection, transaction, fence);
    }

    private sealed class RunnerTransaction(
        StrictLabTestRunner runner, NpgsqlConnection connection, NpgsqlTransaction transaction, StrictLabFence fence)
        : IStrictLabTransaction, IAsyncDisposable
    {
        private readonly StrictLabPostgresTransaction _inner = new(connection, transaction, fence);
        private bool _finished;

        public System.Data.Common.DbConnection Connection => connection;
        public System.Data.Common.DbTransaction Transaction => transaction;
        public StrictLabFence Fence => fence;

        public Task<StrictLabHeldSnapshot?> ReadHeldSnapshotAsync(CancellationToken ct = default) => _inner.ReadHeldSnapshotAsync(ct);
        public Task<StrictLabInitiationRecord?> LoadInitiationAsync(string e, string b, string t, string s, string r, string ns, string id, CancellationToken ct = default) => _inner.LoadInitiationAsync(e, b, t, s, r, ns, id, ct);
        public Task<StrictLabInitiationRecord?> LoadInitiationByOperationAsync(string op, string e, string b, string t, string s, string r, string ns, CancellationToken ct = default) => _inner.LoadInitiationByOperationAsync(op, e, b, t, s, r, ns, ct);
        public Task InsertInitiationAsync(StrictLabInitiationRecord r, CancellationToken ct = default) => _inner.InsertInitiationAsync(r, ct);
        public Task<StrictLabSelectionRecord?> LoadSelectionAsync(string op, CancellationToken ct = default) => _inner.LoadSelectionAsync(op, ct);
        public Task InsertSelectionAsync(StrictLabSelectionRecord r, CancellationToken ct = default) => _inner.InsertSelectionAsync(r, ct);
        public Task<StrictLabIntentRecord?> LoadIntentAsync(string op, long rev, CancellationToken ct = default) => _inner.LoadIntentAsync(op, rev, ct);
        public Task InsertIntentAsync(StrictLabIntentRecord r, CancellationToken ct = default) => _inner.InsertIntentAsync(r, ct);
        public Task<bool> VerifyIntentCustodyAsync(string op, long rev, string token, string digest, CancellationToken ct = default) => _inner.VerifyIntentCustodyAsync(op, rev, token, digest, ct);
        public Task<StrictLabExpectedIntent?> LoadExpectedIntentAsync(string op, CancellationToken ct = default) => _inner.LoadExpectedIntentAsync(op, ct);
        public Task InsertExpectedIntentAsync(StrictLabExpectedIntent e, CancellationToken ct = default) => _inner.InsertExpectedIntentAsync(e, ct);
        public Task MarkIntentMintedAsync(string op, CancellationToken ct = default) => _inner.MarkIntentMintedAsync(op, ct);
        public Task MarkIntentMintedAsync(string op, string? d, string? c, string? f, string? g, CancellationToken ct = default) => _inner.MarkIntentMintedAsync(op, d, c, f, g, ct);

        public async Task<StrictLabCommitOutcome> CompleteAsync(bool commit, CancellationToken ct = default)
        {
            if (_finished) return StrictLabCommitOutcome.Uncertain;
            _finished = true;
            try
            {
                if (!commit) { await transaction.RollbackAsync(ct); return StrictLabCommitOutcome.RolledBack; }
                if (runner.RollbackNext) { runner.RollbackNext = false; await transaction.RollbackAsync(ct); return StrictLabCommitOutcome.RolledBack; }
                if (runner.FailNextCommit)
                {
                    // Lost acknowledgement AFTER actual commit: rows are
                    // durable but the caller sees uncertainty.
                    runner.FailNextCommit = false;
                    await transaction.CommitAsync(ct);
                    return StrictLabCommitOutcome.Uncertain;
                }
                await transaction.CommitAsync(ct);
                return StrictLabCommitOutcome.ConfirmedCommitted;
            }
            finally { await connection.DisposeAsync(); }
        }

        public async ValueTask DisposeAsync()
        {
            if (_finished) return;
            _finished = true;
            try { await transaction.RollbackAsync(); }
            finally { await connection.DisposeAsync(); }
        }
    }

}
