using System.Data.Common;
using Bank.Domain.StrictLab;
using Bank.Infrastructure.StrictLab;

namespace Bank.Tests.Unit.StrictLab;

// One isolated unit-test operation. Only publish staged rows on completion.
internal sealed class MemoryBank
{
    public StrictLabTestKeys Keys { get; } = new();
    public StrictLabHeldSnapshot? Held { get; set; }
    public StrictLabInitiationRecord? Initiation { get; private set; }
    public StrictLabSelectionRecord? Selection { get; private set; }
    public StrictLabExpectedIntent? Expected { get; set; }
    public StrictLabIntentRecord? Intent { get; private set; }

    public Task SeedAsync(StrictLabHeldSnapshotJson snapshot)
    {
        Held = snapshot.ToSnapshot();
        return Task.CompletedTask;
    }

    public IStrictLabTransactionFactory At(long seconds, long? order = null)
        => new Factory(this, new StrictLabFence(StrictLabInventory.Ms(seconds), order ?? seconds + 1, 1, "lab-clock-bank"));

    private sealed class Factory(MemoryBank bank, StrictLabFence fence) : IStrictLabTransactionFactory
    {
        public Task<IStrictLabTransaction> BeginAsync(CancellationToken ct = default)
            => Task.FromResult<IStrictLabTransaction>(new TransactionScope(bank, fence));
    }

    private sealed class TransactionScope(MemoryBank bank, StrictLabFence fence) : IStrictLabTransaction
    {
        private StrictLabInitiationRecord? initiation = bank.Initiation;
        private StrictLabSelectionRecord? selection = bank.Selection;
        private StrictLabExpectedIntent? expected = bank.Expected;
        private StrictLabIntentRecord? intent = bank.Intent;
        public DbConnection Connection => throw new NotSupportedException();
        public DbTransaction Transaction => throw new NotSupportedException();
        public StrictLabFence Fence => fence;
        public Task<StrictLabHeldSnapshot?> ReadHeldSnapshotAsync(CancellationToken ct = default) => Task.FromResult(bank.Held);
        public Task<StrictLabInitiationRecord?> LoadInitiationAsync(string e, string b, string t, string s, string r, string ns, string id, CancellationToken ct = default)
            => Task.FromResult(initiation is { } x && (x.Environment, x.BankId, x.TenantId, x.OriginatorNamespace, x.InitiationId) == (e,b,t,ns,id) ? x : null);
        public Task<StrictLabInitiationRecord?> LoadInitiationByOperationAsync(string op, string e, string b, string t, string s, string r, string ns, CancellationToken ct = default)
            => Task.FromResult(initiation is { } x && (x.OperationId,x.Environment,x.BankId,x.TenantId,x.SubjectId,x.RequestId,x.OriginatorNamespace) == (op,e,b,t,s,r,ns) ? x : null);
        public Task<StrictLabSelectionRecord?> LoadSelectionAsync(string op, CancellationToken ct = default) => Task.FromResult(selection?.OperationId == op ? selection : null);
        public Task<StrictLabExpectedIntent?> LoadExpectedIntentAsync(string op, CancellationToken ct = default) => Task.FromResult(expected?.OperationId == op ? expected : null);
        public Task<StrictLabIntentRecord?> LoadIntentAsync(string op, long rev, CancellationToken ct = default)
            => Task.FromResult(intent?.OperationId == op && intent.Revision == rev ? intent : null);
        public Task InsertInitiationAsync(StrictLabInitiationRecord row, CancellationToken ct = default) { initiation = row; return Task.CompletedTask; }
        public Task InsertSelectionAsync(StrictLabSelectionRecord row, CancellationToken ct = default) { selection = row; return Task.CompletedTask; }
        public Task InsertExpectedIntentAsync(StrictLabExpectedIntent row, CancellationToken ct = default) { expected = row; return Task.CompletedTask; }
        public Task InsertIntentAsync(StrictLabIntentRecord row, CancellationToken ct = default) { intent = row; return Task.CompletedTask; }
        public Task MarkIntentMintedAsync(string op, CancellationToken ct = default) => throw new NotSupportedException();
        public Task MarkIntentMintedAsync(string op, string? digest, string? caps, string? floor, string? grant, CancellationToken ct = default)
        {
            expected = expected! with { Minted = true, IssuedIntentDigest = digest, CapabilitiesDigest = caps, FloorDigest = floor, IntentGrantRef = grant };
            return Task.CompletedTask;
        }
        public Task<bool> VerifyIntentCustodyAsync(string op, long rev, string token, string digest, CancellationToken ct = default)
            => Task.FromResult(intent is { } x && (x.OperationId,x.Revision,x.IntentToken,x.IntentDigest) == (op,rev,token,digest));
        public Task<StrictLabCommitOutcome> CompleteAsync(bool commit, CancellationToken ct = default)
        {
            if (!commit) return Task.FromResult(StrictLabCommitOutcome.RolledBack);
            (bank.Initiation, bank.Selection, bank.Expected, bank.Intent) = (initiation, selection, expected, intent);
            return Task.FromResult(StrictLabCommitOutcome.ConfirmedCommitted);
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
