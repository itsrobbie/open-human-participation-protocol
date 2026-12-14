using OHPP.Protocol.StrictCrypto;

namespace OHPP.Presentation.Api.Strict;

/// <summary>
/// The backend authorizes the exact route, rechecks the credential and grants at
/// the snapshot or write, and owns exchange reservations and original custody.
/// The principal is assigned by local admission, never taken from the body.
/// </summary>
public interface IStrictLabBackend
{
    Task<StrictLabResult> ExecuteAsync(
        StrictInboundVerifiedRequest request,
        string principal,
        CancellationToken cancellationToken);
}

/// <summary>
/// "ok" carries the exact canonical success body. Only a pending snapshot also
/// supplies its exclusive Unix deadline. Otherwise return an ST-15 code alone.
/// </summary>
public sealed record StrictLabResult(string Outcome, byte[]? Body = null, long? PendingUntil = null);

/// <summary>One locally provisioned HTTPS origin and two role-specific public credentials.</summary>
public sealed record StrictLabHttpAdmission(
    string Origin,
    string Principal,
    StrictCredentialExpectation Request,
    StrictCredentialExpectation Response);

/// <summary>Signs only the supplied response base with the lab response key, returning raw Ed25519 bytes.</summary>
public interface IStrictLabResponseSigner
{
    byte[] Sign(ReadOnlySpan<byte> signatureBase);
}
