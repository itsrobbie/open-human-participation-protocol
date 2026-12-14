using System.Text.Json;

namespace OHPP.Presentation.Api.Strict.Phone;

public sealed record PhoneScope(string Environment, string BankId, string ResolverId, string TenantId,
    string SubjectId, string RegistrationId, string BankOrigin, string ResolverOrigin);
public sealed record PhoneTime(string SourceId, long Lo, long Hi);
public sealed record PhoneRef(string Id, string Digest);
public sealed record PhonePoint(string Kid, string Point);
public sealed record PhonePins(PhoneScope Scope, string BankClock, string ResolverClock, string AppraisalPolicyId,
    PhonePoint Intent, PhonePoint Review, PhonePoint Capability, PhonePoint Receipt);

// Held independently of the Bank read and of the submitting principal.
public sealed record PhoneOpen(string RequestId, string OperationId, long Revision, string AttesterId,
    string OpenId, string ProducerRevision, string IntentDigest, string Intent, string Capabilities, PhoneTime Stored);

public sealed record PhoneProjection(string Intent, string Capabilities, string Begin, string Confirm,
    JsonElement Terms, string FloorDigest, PhoneRef EnrollmentRecord, PhoneRef Qualification, string BundleVersion,
    string CredentialId, long Epoch, string PaymentPoint, string AppPoint, PhoneTime Offered, PhoneTime Selected,
    PhoneTime Issued, PhoneTime Began, PhoneTime Confirmed, string State);

// Independently authenticated read-set checkpoints, retained under the same
// fence. Each Id identifies the authority and Digest binds its exact read set.
// VendorStatus is a required source reference, never an Apple proof verdict.
public sealed record PhoneAuthorities(PhoneScope Scope, PhoneOpen Open, PhoneRef BankTrust,
    PhoneRef ResolverRegistration, PhoneRef ResolverAppraisal, PhoneRef VendorStatus);

public sealed record PhoneStage(PhoneOpen Open, string Submission, PhoneProjection Projection,
    PhoneAuthorities Authorities, PhoneTime Received, PhoneTime Checked, string Receipt, string ResolverState);

public interface IPhoneCustody
{
    // Acquire an exclusive fence for the authenticated exchange's assigned Open.
    // Missing or uncertain custody must fail, never present an empty slot.
    ValueTask<IPhoneLease?> AcquireAsync(string exchange, CancellationToken ct);
}

public interface IPhoneLease : IAsyncDisposable
{
    PhoneOpen Open { get; }
    string ReceiptId { get; }
    // Authenticated immutable checkpoint, including original assignment and producer.
    PhoneStage? Saved { get; }
    // Revalidate channel, grants, pins, authority read sets and commit bound under
    // the fence. Atomically write once, retaining all originals and provenance.
    // Null is a currently authorized historical read. Only durable success returns true.
    ValueTask<bool> CommitAsync(PhoneStage? stage, CancellationToken ct);
}

public interface IPhoneVerifier
{
    // Authenticate the exact transport exchange independently of headers. Enforce
    // producer identity/revision, scope, purpose, audience, resource and current
    // read/delivery grant. Neither a relay nor a service signer is a producer.
    bool Authorize(IPhoneLease lease, PhonePins pins, string exchange, string resource);
    // Independently authenticated read-only Bank context for this Open. Verify
    // floor, instruction, enrollment, qualification and their retained references.
    PhoneProjection? Resolve(IPhoneLease lease, PhonePins pins);
    // Require independent Bank registration and principal grants, Resolver
    // registration/status, signer purpose histories at issuance and current
    // eligibility, immutable producer assignment and policy through commit.
    // Missing, ambiguous or stale inputs must fail. No vendor appraisal here.
    PhoneAuthorities? VerifyGrants(IPhoneLease lease, PhonePins pins, PhoneProjection projection, PhoneTime received, PhoneTime check);
}

public interface IPhoneClock
{
    // Retain the original authenticated arrival even if appraisal is interrupted.
    PhoneTime FirstReceipt(IPhoneLease lease, string submission);
    PhoneTime CheckBound(IPhoneLease lease);
}

public interface IPhoneSigner
{
    byte[] SignReceipt(IPhoneLease lease, PhonePoint key, ReadOnlySpan<byte> input);
}
