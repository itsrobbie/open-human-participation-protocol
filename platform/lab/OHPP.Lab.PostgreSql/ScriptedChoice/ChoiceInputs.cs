using OHPP.Protocol.Strict;

namespace OHPP.Lab.PostgreSql.ScriptedChoice;

// Trusted inputs only. Resolve each slot by issuer, purpose, principal, full scope,
// resource and pinned revision under the fence. Never bind these records from HTTP.
public sealed record ChoiceGrant(long Revision, long FromMs, long UntilMs, long? InvalidFromMs = null);
public sealed record ChoiceKey(string Kid, string Point, ChoiceGrant Grant);
public sealed record ChoicePins(StrictRef Reference, ProducerBinding Producer, ChoiceGrant Assignment,
    ChoiceKey Capabilities, ChoiceKey Intent, ChoiceKey Review, ChoiceKey Clock, ChoiceKey Decision,
    ChoiceKey Receipt, ChoiceKey Proof, string AppraisalPolicyId, string OperationId, string RequestId,
    string Challenge, string DiscoveryNonce, string EnrollmentId, long Epoch, string ScriptDigest);

// Exact ASCII originals from authenticated custody. Order is the durable predecessor
// order, separate from the inclusive UTC millisecond interval and wire seconds.
public sealed record ChoiceEvent(string SourceId, long Lo, long Hi, long Order);
public sealed record OriginalEvent(ChoiceEvent Event, string Original);
public sealed record ActionHistory(ChoiceEvent Admitted, OriginalEvent Capabilities, ChoiceEvent Selected,
    OriginalEvent Intent, OriginalEvent Stored, string Enrollment, string Qualification, string Floor);
public sealed record ChoiceHistory(OriginalEvent Offer, OriginalEvent Open, OriginalEvent BeginSend,
    OriginalEvent Begin, OriginalEvent ReviewEnabled, OriginalEvent Choice, ApprovalHistory? Approval, bool Active);
public sealed record ApprovalHistory(OriginalEvent ConfirmSend, OriginalEvent Confirm, OriginalEvent GrantReceived,
    OriginalEvent Decision, string Projection);
public sealed record StageHistory(OriginalEvent Sent, OriginalEvent Received, OriginalEvent Checked,
    ChoiceEvent Commit, string ReceiptId);
public sealed record SubmissionHistory(OriginalEvent Signed, OriginalEvent Submitted, ChoiceEvent Recorded);

// Only the receipt purpose, with a raw P1363 signature over the supplied compact signing input.
public interface IReceiptSigner
{
    string Kid { get; }
    byte[] SignReceipt(ReadOnlySpan<byte> signingInput);
}

public sealed record CheckedStage(StageHistory History, string StageCommit, string Frame, string Receipt);
public sealed record MethodCheck<T>(T? Value, string? Error) where T : class;
