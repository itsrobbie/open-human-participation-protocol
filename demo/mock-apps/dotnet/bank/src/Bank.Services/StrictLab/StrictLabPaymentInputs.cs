using Bank.Domain.StrictLab;
using OHPP.Protocol.Strict;

namespace Bank.Services.StrictLab;

// Derived from authenticated channel context, never from the JSON command.
public sealed record StrictLabCaller(StrictLabScope Scope, string Principal, string ResourceId);
public sealed record StrictLabKey(string Kid, string Point);
public sealed record StrictLabExchange(CapturedSignedRequest Request, CapturedSignedResponse Response, StrictLabClock Received);
public sealed record StrictLabStamp(StrictLabClock At, long Order, byte[] Bytes);

// Immutable inventory independently pinned by the host before traffic.
public sealed record StrictLabRun(string Namespace, string Producer, string Relay, string Writer,
    string Requester, string AppraisalPolicyId, string Operation, string Attempt,
    string RequestKid, byte[] RequestPublic, string ResponseKid, byte[] ResponsePublic,
    StrictLabKey Review, StrictLabKey Choice, StrictLabKey Receipt, StrictLabKey Proof, StrictLabKey Outcome);

// Reading these originals must include the clock, Resolver and Bank authority
// prefixes under the same fence. An absent event cannot be inferred from a JWS.
public sealed record StrictLabHistory(string State, StrictLabStamp Stored, StrictLabExchange Offer,
    StrictLabExchange Open, StrictLabStamp? Begin, StrictLabStamp? Choice = null,
    StrictLabStamp? Confirm = null, StrictLabStamp? Decision = null, StrictLabStamp? Stage = null,
    StrictLabStamp? Checked = null, StrictLabStamp? Frame = null, StrictLabStamp? Signed = null,
    StrictLabStamp? Recorded = null, StrictLabExchange? Read = null, bool SessionActive = false,
    StrictLabStamp? ReviewEnabled = null, StrictLabStamp? GrantReceived = null,
    StrictLabStamp? StageSent = null, StrictLabStamp? Submitted = null);

public interface IStrictLabAuthority
{
    StrictLabRun Run { get; }
    Task<StrictLabHistory?> ReadAsync(IStrictLabTransaction tx, CancellationToken ct);
}

public sealed record StrictLabResult(StrictLabOutcome Outcome, string? Token = null, string? Status = null,
    string? Decision = null, string? AppraisalDigest = null, string? AcceptanceId = null, byte[]? Body = null);
