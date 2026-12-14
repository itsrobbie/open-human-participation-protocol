namespace Bank.Domain.PhoneReview;

public enum PhonePurpose { Unknown, Enrollment, Review, Reader }
public sealed record PhoneClient(byte[] Pin, PhoneScope Scope, string Principal, string Resource, PhonePurpose Purpose);

public sealed record PhonePostingLinks(string RequestId, string PostingId, string IntentDigest, string DecisionDigest,
    string ReceiptDigest, string EvidenceRecordDigest, long Total);
public sealed record PhoneTransition(PhoneScope Scope, string OperationId, long Revision, string InitiationDigest,
    string TransitionId, string ReceiptId, PhoneEvent Effective, string Outcome, PhonePostingLinks? Posting);
public sealed record PhoneTombstone(PhoneScope Scope, string OperationId, long Revision, string InitiationDigest,
    string TransitionId, string ReceiptId, long Order, string Digest);
public sealed record PhoneTerminal(PhoneTransition Marker, PhoneTombstone Tombstone, PhoneKey? HistoricalKey,
    string? Original, PhoneRef? VerifiedPurge);
public sealed record PhoneOperation(PhoneChannel Channel, string BankClockId, PhoneEvent Read, PhoneScope Scope,
    string OperationId, long Revision, string InitiationDigest, string Status, PhoneTerminal? Terminal);

/// <summary>Read-only Bank authority. At one fenced read, authenticate the
/// current operation-specific reader mandate, resolve independent operation,
/// ledger marker, tombstone, historical signer and retained original, and
/// enforce continuity and purge fences. Return a purge reference only after
/// verifying lawful disposal. Null denotes missing resource/grant. Throw on
/// uncertainty and enforce R-05 write stops at the owning store.</summary>
public interface IPhoneOutcomeSource
{
    ValueTask<PhoneOperation?> ReadAsync(PhoneClient client, PhoneExchange exchange, CancellationToken ct);
}
