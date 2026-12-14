namespace Bank.Domain.StrictLab;

// The host supplies the same transaction for the journal, authority and custody.
// Install and seed the dedicated synthetic account separately, never on first use.
public interface IStrictLabJournal
{
    Task<StrictLabLedger?> LoadAsync(IStrictLabTransaction tx, string operationId, CancellationToken ct);
    Task AppendAsync(IStrictLabTransaction tx, StrictLabLedger prior, StrictLabEntry next, CancellationToken ct);
}

public sealed record StrictLabEntry(string Kind, long Tick, long Order, byte[] Record, byte[] Archive);
public sealed record StrictLabLedger(string OperationId, string SourceId, string Currency, long Balance,
    bool ChallengeLive, long Counter, string? Terminal, string? PostingId, string? DedupeId,
    IReadOnlyList<StrictLabEntry> Entries);
