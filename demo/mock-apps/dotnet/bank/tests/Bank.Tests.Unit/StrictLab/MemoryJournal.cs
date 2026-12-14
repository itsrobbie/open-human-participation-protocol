using System.Text.Json;
using Bank.Domain.StrictLab;

namespace Bank.Tests.Unit.StrictLab;

internal sealed class MemoryJournal : IStrictLabJournal
{
    private StrictLabLedger ledger = new(StrictLabInventory.OperationId, "lab-source", "GBP", 10000, true, 0, null, null, null, []);
    public Task<StrictLabLedger?> LoadAsync(IStrictLabTransaction tx, string operationId, CancellationToken ct)
        => Task.FromResult<StrictLabLedger?>(ledger);
    public Task AppendAsync(IStrictLabTransaction tx, StrictLabLedger prior, StrictLabEntry next, CancellationToken ct)
    {
        ledger = prior with { Entries = [..prior.Entries, next] };
        if (next.Kind == "acceptance") ledger = ledger with { Counter = 1 };
        if (next.Kind == "terminal")
        {
            var row = JsonSerializer.Deserialize<JsonElement>(next.Record);
            ledger = ledger with { Terminal = row.GetProperty("status").GetString(), ChallengeLive = false,
                DedupeId = row.GetProperty("dedupeId").GetString() };
        }
        return Task.CompletedTask;
    }
}
