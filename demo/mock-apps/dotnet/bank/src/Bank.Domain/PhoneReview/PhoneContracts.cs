namespace Bank.Domain.PhoneReview;

// Exact authenticated transport observations are supplied separately from
// the caller's exchange. No authority, time or state is read from headers.
public sealed record PhoneExchange(string Id, string Method, string Target, byte[] Body);
public sealed record PhoneReply(string? Error, byte[] Body, PhoneExchange? Correlation = null,
    string? Original = null, string? Commitment = null);
public sealed record PhoneScope(string Environment, string BankId, string ResolverId, string TenantId,
    string SubjectId, string RegistrationId, string BankOrigin, string ResolverOrigin);
public sealed record PhoneClock(string SourceId, long Lo, long Hi);
public sealed record PhoneEvent(PhoneClock Clock, long Order);
public sealed record PhoneRef(string Id, string Digest);
public sealed record PhoneWindow(long FromMs, long UntilMs);
public sealed record PhoneChannel(PhoneExchange Original, PhoneScope Scope, string Principal,
    string Purpose, string Resource, PhoneWindow Grant, PhoneClock Received);

// All records below originate in the independently provisioned Bank store.
// The mandate reserves identifiers for a single pending epoch. The host
// must fence previous epochs and attempts before making a new one pending.
public sealed record PhoneMandate(string Officer, string Attester, string CommandId, string EnrollId,
    string CredentialId, int Epoch, string RecordId, string AppleRecordId, PhoneWindow Validity);
public sealed record PhoneQualification(string Id, string AppleAppId, string BundleVersion, byte[] ApprovedTuple,
    string TrustSetId, string PolicyId, long PolicyVersion, string LimitsId, PhoneRef Original, string FloorDigest);
public sealed record PhoneKey(string Kid, string Point, string Purpose, string Issuer, PhoneScope Scope,
    PhoneWindow Validity);
public sealed record PhoneProfile(PhoneScope Scope, PhoneMandate Mandate, PhoneQualification Qualification,
    string BankClockId, string ResolverClockId, PhoneKey Enrollment, PhoneKey Capability, PhoneKey Intent, PhoneKey Review);

// Resolved under the gate from complete ordered, independently authenticated
// histories. Reference points to the retained source record, never a wire ID.
public sealed record PhoneStanding(PhoneScope Scope, string Kind, string Resource, string State,
    PhoneWindow Validity, PhoneEvent Observed, PhoneRef Reference);
public sealed record PhoneTerms(string RequesterLabel, string BeneficiaryLabel, string SourceId, string DestinationId,
    string Reference, long DestinationRevision, string Action, string Execution, string Currency, long Amount, long Fee, long Total);
// The store authenticates the original Resolver exchange and its issuer,
// storing the channel evidence under Authentication before admitting Begin.
public sealed record PhoneStorage(PhoneExchange Request, byte[] Response, PhoneRef Authentication);
public sealed record PhoneAttempt(string OperationId, string RequestId, long Revision, string Challenge,
    string DiscoveryNonce, PhoneTerms Instruction, string Capabilities, string Intent, PhoneClock CapabilitiesIssued,
    PhoneEvent Selected, PhoneEvent Issued, PhoneClock Stored, PhoneRef Enrollment, string State, PhoneStorage Storage);

public sealed record PhoneStart(PhoneExchange Exchange, PhoneEvent Issued, string Token, string Challenge, PhoneMandate Mandate);
public sealed record PhoneAdmission(PhoneExchange Exchange, PhoneClock Received, PhoneEvent Admitted, string Grant,
    byte[] Record, byte[] AppleRecord, string PaymentPoint, string AppPoint, string AppKeyId,
    uint Counter, byte[] VendorReceipt, PhoneRef Evidence);
public sealed record PhoneGrant(PhoneExchange Exchange, PhoneEvent Issued, string Token, string SessionNonce,
    string CallNonce, string Intent, string Capabilities);
public sealed record PhoneNotice(PhoneExchange Exchange, PhoneEvent Recorded);
public enum PhoneStage { Unknown, Mandated, Started, Enrolled, Reviewing, Confirmed, AbandonedAfterBegin, AbandonedAfterConfirm }

// Stage is an independently held issuance marker. A missing original under
// a later stage is custody loss, never permission for another signature.
public sealed record PhoneState(PhoneStage Stage, PhoneStart? Start, PhoneAdmission? Admission,
    PhoneGrant? Begin, PhoneGrant? Confirm, PhoneNotice? Notice = null);

public sealed record PhoneNativeRequest(PhoneScope Scope, string EnrollId, PhoneRef Qualification, string TrustSetId,
    string AppId, string BundleVersion, string AppKeyId, byte[] Attestation, byte[] Assertion,
    byte[] AttestationClientHash, byte[] AssertionClientHash, PhoneClock Received);
public sealed record PhoneNativeEvidence(PhoneScope Scope, string EnrollId, PhoneRef Qualification, string TrustSetId,
    string AppId, string Environment, int LaunchCategory, string BundleVersion, string AppPoint,
    string AttestationDigest, string AssertionDigest, byte[] AttestationClientHash, byte[] AssertionClientHash,
    uint AttestedCounter, byte[] VendorReceipt, byte[] AssertionAuthenticatorData, byte[] AssertionSignature,
    PhoneRef ArchivedEvidence);

/// <summary>Requires an independently authorized native verifier for the
/// qualified tuple. Resolve the pinned path, key, receipt, attestation nonce,
/// exact native encodings, extensions and assertion fields from the original
/// bytes, retaining the native evidence. No live implementation is installed.</summary>
public interface IPhoneEvidenceVerifier
{
    ValueTask<PhoneNativeEvidence?> VerifyAsync(PhoneNativeRequest request, CancellationToken ct);
}

public interface IPhoneReviewGate
{
    // Acquire the authoritative operation and global key-uniqueness fence.
    // Resolve authenticated channel, approved profile, ordered status and
    // independently checkpointed originals after acquisition. Return null
    // only for missing resource/grant. Throw on uncertain state.
    ValueTask<IPhoneTransaction?> AcquireAsync(string exchangeId, CancellationToken ct);
}

public interface IPhoneTransaction : IAsyncDisposable
{
    PhoneChannel Channel { get; }
    PhoneProfile Profile { get; }
    PhoneEvent CommitBound { get; }
    IReadOnlyList<PhoneStanding> Status { get; }
    PhoneState State { get; }
    PhoneAttempt? Attempt { get; }

    // P1363 ES256 signature from the configured purpose-specific Bank key.
    byte[] Sign(PhoneKey key, ReadOnlySpan<byte> signingInput);
    ValueTask<bool> KeysUnusedAsync(string appKeyId, string appPoint, string paymentPoint, CancellationToken ct);

    // Null means a scoped read. For mutations atomically compare the prior
    // stage, reserve unique IDs/nonces, persist originals and read sets and,
    // on admission, reserve both keys globally, consume the pending challenge,
    // establish the counter stream and active epoch. Recheck authority and
    // the actual commit bound under the same fence. Only confirmed durability
    // returns true. Dispose rolls back any incomplete operation.
    ValueTask<bool> CompleteAsync(PhoneState? next, CancellationToken ct);
}
