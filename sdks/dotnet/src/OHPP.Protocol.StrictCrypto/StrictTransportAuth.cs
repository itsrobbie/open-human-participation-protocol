using OHPP.Protocol.Strict;

namespace OHPP.Protocol.StrictCrypto;

/// <summary>Admitted writing purpose held by the caller (separate from grants).</summary>
public enum WriteIntents
{
    Request,
    Response,
}

/// <summary>
/// Independently held caller expectation for one credential instant:
/// exact expected key ID, raw public key, admitted purpose, trusted
/// receipt second, and credential validity facts. The validity interval
/// is half-open [ValidFromSeconds, ValidUntilSeconds) at both the signing
/// instant C and the receipt instant, and represents the effective active
/// interval for that exact qualification as established by the caller's
/// trust source. Any absent piece fails closed.
/// </summary>
public sealed record StrictCredentialExpectation(
    string KeyId,
    byte[] RawPublicKey,
    string Purpose,
    long? ReceiptSeconds,
    long ValidFromSeconds,
    long ValidUntilSeconds,
    WriteIntents Intent);

/// <summary>
/// Independently held local signing credential facts for the Requester's
/// own outgoing request: exact expected key ID, raw public key, and the
/// half-open validity interval [ValidFromSeconds, ValidUntilSeconds)
/// established by the caller's local trust source. Checked at signing
/// instant C only; no Resolver receipt fact is involved.
/// </summary>
public sealed record StrictLocalCredentialExpectation(
    string KeyId,
    byte[] RawPublicKey,
    long ValidFromSeconds,
    long ValidUntilSeconds);

/// <summary>Facade outcome. Verified means signature+binding only.</summary>
public enum StrictAuthStatus
{
    Verified,
    Refused,
}

/// <summary>
/// Verified output owning one immutable snapshot of the exact original
/// bytes that were authenticated (taken once at intake and reused for
/// digest, base, signature-bound output and paired context). Signature
/// success is distinct from later route/schema/authority decisions.
/// Checked field values are preserved alongside the snapshot for replay
/// detection at the authorized boundary. The carrier backing bytes are
/// the snapshot itself and are never exposed mutably.
/// </summary>
public sealed class StrictVerifiedMessage
{
    // Private association carrier: checked field values plus the owned
    // snapshot. No mutable byte-array alias is visible to the assembly;
    // association consumes only this private holder via the facade method.
    internal sealed class AssociationCarrier
    {
        internal AssociationCarrier(CapturedSignedRequest fields, byte[] ownedBody)
        {
            Fields = fields;
            OwnedBody = ownedBody;
        }
        internal CapturedSignedRequest Fields { get; }
        internal byte[] OwnedBody { get; }
    }

    private readonly byte[] _ownedBody;
    private readonly AssociationCarrier? _carrier;
    private readonly string? _checkedDigestField;

    internal StrictVerifiedMessage(StrictAuthStatus status, byte[] ownedBody, AssociationCarrier? carrier = null)
    {
        Status = status;
        _ownedBody = ownedBody;
        _carrier = carrier;
        _checkedDigestField = carrier?.Fields.ContentDigestField;
    }
    public StrictAuthStatus Status { get; }
    public ReadOnlySpan<byte> VerifiedBody => _ownedBody.AsSpan();
    public byte[] DetachedBodyCopy() => _ownedBody.ToArray();

    /// <summary>Checked original field values preserved for replay detection.</summary>
    public string? CheckedContentDigestField => _checkedDigestField;

    internal bool TryAssociateResponseBase(CapturedSignedResponse res, byte[] resOwnedSnapshot, out byte[] baseBytes)
    {
        baseBytes = Array.Empty<byte>();
        if (_carrier is null) return false;
        // Rebuild carrier fields over the owned snapshot only.
        var carrierFields = _carrier.Fields with { Body = _carrier.OwnedBody };
        return StrictSigningBase.TryBuildInboundResponseBaseFromSnapshots(carrierFields, res, resOwnedSnapshot, out baseBytes);
    }
}


/// <summary>
/// Inbound-only verified request proof (DEV2G finding 1 correction).
/// Constructible ONLY by successful inbound verification
/// (<see cref="StrictTransportAuth.VerifyRequestInbound"/>): private
/// constructor, no public factory. Owns the exact authenticated body and
/// the exact checked request fields (key ID, target URI, exchange,
/// signature input/signature, signed C/X), the trusted receipt second,
/// and an immutable copy of the exact expectation used (detached public
/// key). Locally-sent, response and refused results can never populate
/// this type. Generic <see cref="StrictVerifiedMessage"/> behavior for
/// existing callers is unchanged.
/// </summary>
public sealed class StrictInboundVerifiedRequest
{
    private readonly byte[] _ownedBody;
    private readonly byte[] _publicKey;
    internal StrictInboundVerifiedRequest(CapturedSignedRequest fields, byte[] ownedBody,
        long receiptSeconds, StrictCredentialExpectation expectation)
    {
        Fields = fields with { Body = ownedBody.ToArray() };
        _ownedBody = ownedBody.ToArray();
        ReceiptSeconds = receiptSeconds;
        _publicKey = expectation.RawPublicKey.ToArray();
        Expectation = expectation with { RawPublicKey = _publicKey.ToArray(), ReceiptSeconds = receiptSeconds };
    }
    /// <summary>Exact checked request fields over the owned snapshot.</summary>
    public CapturedSignedRequest Fields { get; }
    public long ReceiptSeconds { get; }
    /// <summary>Immutable copy of the expectation used at verification (detached key).</summary>
    public StrictCredentialExpectation Expectation { get; }
    public ReadOnlySpan<byte> VerifiedBody => _ownedBody.AsSpan();
    public byte[] DetachedBodyCopy() => _ownedBody.ToArray();
    /// <summary>Signed creation second C (from verified fields).</summary>
    public long SignedCreated => Fields.Created;
    /// <summary>Signed expiry second X (from verified fields).</summary>
    public long SignedExpires => Fields.Expires;
}

/// <summary>
/// Transport authentication facade (ST-05) combining canonical-base
/// reconstruction with strict Ed25519 verification, in bounded parts:
/// Resolver ingress (<see cref="VerifyRequest"/>, trusted receipt facts),
/// Requester-held sent record (<see cref="RecordLocallySentRequest"/>,
/// locally provisioned expectations, no Resolver receipt required), and
/// exact paired-response association (<see cref="VerifyResponseForRequest"/>)
/// against either held context. Whole-header/framing checks, grants,
/// replay state, lifecycle and body schema remain caller concerns.
/// </summary>
public static class StrictTransportAuth
{
    private const int MaxBodyBytes = StrictCanonicalJson.MaxBodyBytes;

    /// <summary>Resolver ingress: trusted receipt second is a held fact.</summary>
    public static StrictVerifiedMessage VerifyRequest(
        CapturedSignedRequest req, StrictCredentialExpectation expect, string expectedTargetUri)
        => VerifyInboundCore(req, expect, expectedTargetUri) is { } ok
            ? new StrictVerifiedMessage(StrictAuthStatus.Verified, ok.Owned,
                new StrictVerifiedMessage.AssociationCarrier(req with { Body = ok.Owned }, ok.Owned))
            : Refused();

    /// <summary>
    /// Inbound-only verification: same core as <see cref="VerifyRequest"/>,
    /// returning the bound proof type consumers (Resolver Offer service)
    /// must use. Returns null on any refusal (no proof object exists).
    /// Qualification (principal/origin mapping) is supplied by the Resolver
    /// owner from its own trust records at this call; the proof retains the
    /// exact expectation identity used for verification.
    /// </summary>
    public static StrictInboundVerifiedRequest? VerifyRequestInbound(
        CapturedSignedRequest req, StrictCredentialExpectation expect, string expectedTargetUri)
    {
        if (VerifyInboundCore(req, expect, expectedTargetUri) is not { } ok) return null;
        return new StrictInboundVerifiedRequest(req, ok.Owned, expect.ReceiptSeconds!.Value, expect);
    }

    private sealed record InboundCoreOk(byte[] Owned);
    private static InboundCoreOk? VerifyInboundCore(
        CapturedSignedRequest req, StrictCredentialExpectation expect, string expectedTargetUri)
    {
        if (!ExpectationOk(expect, "request-signature", WriteIntents.Request)) return null;
        if (!string.Equals(req.KeyId, expect.KeyId, StringComparison.Ordinal)) return null;
        if (!string.Equals(req.TargetUri, expectedTargetUri, StringComparison.Ordinal)) return null;
        if (!WindowOk(expect, req.Created, req.Expires)) return null;
        if (!SnapshotWithinCap(req.Body, out var owned)) return null;
        if (!StrictSigningBase.TryBuildInboundRequestBaseFromSnapshot(req, owned, out var baseBytes)) return null;
        if (!IsCanonicalSignature(req.Signature)) return null;
        var sig = DecodeSignature(req.Signature);
        if (sig is null) return null;
        if (!StrictEd25519.Verify(expect.RawPublicKey, baseBytes, sig)) return null;
        return new InboundCoreOk(owned);
    }

    /// <summary>
    /// Requester-held locally sent record: verifies the Requester's own
    /// exact outgoing original against locally provisioned expectations
    /// (own key, target, signing instant) without any Resolver receipt
    /// fact. Forms the same immutable correlation context for response
    /// association. The signing instant C is checked against the caller's
    /// validity interval; no receipt inequality is required here.
    /// </summary>
    public static StrictVerifiedMessage RecordLocallySentRequest(
        CapturedSignedRequest sent, StrictLocalCredentialExpectation localExpect, string expectedTargetUri)
    {
        if (string.IsNullOrEmpty(localExpect.KeyId) || localExpect.RawPublicKey.Length != 32) return Refused();
        if (!string.Equals(sent.KeyId, localExpect.KeyId, StringComparison.Ordinal)) return Refused();
        if (!string.Equals(sent.TargetUri, expectedTargetUri, StringComparison.Ordinal)) return Refused();
        if (!ValidWindow(sent.Created, sent.Expires)) return Refused();
        // Local qualification at signing instant C only (half-open interval).
        if (!(localExpect.ValidFromSeconds <= sent.Created && sent.Created < localExpect.ValidUntilSeconds)) return Refused();
        if (!SnapshotWithinCap(sent.Body, out var owned)) return Refused();
        if (!StrictSigningBase.TryBuildInboundRequestBaseFromSnapshot(sent, owned, out var baseBytes)) return Refused();
        if (!IsCanonicalSignature(sent.Signature)) return Refused();
        var sig = DecodeSignature(sent.Signature);
        if (sig is null) return Refused();
        if (!StrictEd25519.Verify(localExpect.RawPublicKey, baseBytes, sig)) return Refused();
        var carrier = new StrictVerifiedMessage.AssociationCarrier(sent with { Body = owned }, owned);
        return new StrictVerifiedMessage(StrictAuthStatus.Verified, owned, carrier);
    }

    public static StrictVerifiedMessage VerifyResponseForRequest(
        StrictVerifiedMessage heldRequest, CapturedSignedResponse res, StrictCredentialExpectation expect)
    {
        if (heldRequest.Status != StrictAuthStatus.Verified) return Refused();
        if (!ExpectationOk(expect, "response-signature", WriteIntents.Response)) return Refused();
        if (!string.Equals(res.KeyId, expect.KeyId, StringComparison.Ordinal)) return Refused();
        if (!WindowOk(expect, res.Created, res.Expires)) return Refused();
        if (!IsCanonicalSignature(res.Signature)) return Refused();
        if (!SnapshotWithinCap(res.Body, out var resOwned)) return Refused();
        if (!heldRequest.TryAssociateResponseBase(res, resOwned, out var baseBytes)) return Refused();
        var sig = DecodeSignature(res.Signature);
        if (sig is null) return Refused();
        if (!StrictEd25519.Verify(expect.RawPublicKey, baseBytes, sig)) return Refused();
        return new StrictVerifiedMessage(StrictAuthStatus.Verified, resOwned);
    }

    private static StrictVerifiedMessage Refused() => new(StrictAuthStatus.Refused, Array.Empty<byte>());

    private static bool SnapshotWithinCap(byte[] body, out byte[] owned)
    {
        owned = Array.Empty<byte>();
        if (body.Length > MaxBodyBytes) return false;
        owned = body.ToArray();
        return true;
    }

    private static bool ValidWindow(long created, long expires) =>
        created >= 0 && created <= 999999999999999L && expires >= 0 && expires <= 999999999999999L
        && expires > created && expires - created <= 60;

    private static bool ExpectationOk(StrictCredentialExpectation expect, string purpose, WriteIntents intent)
    {
        if (string.IsNullOrEmpty(expect.KeyId)) return false;
        if (expect.RawPublicKey.Length != 32) return false;
        if (!string.Equals(expect.Purpose, purpose, StringComparison.Ordinal)) return false;
        if (expect.Intent != intent) return false;
        if (expect.ReceiptSeconds is null) return false;
        if (expect.ValidFromSeconds > expect.ValidUntilSeconds) return false;
        return true;
    }

    private static bool WindowOk(StrictCredentialExpectation expect, long created, long expires)
    {
        var receipt = expect.ReceiptSeconds!.Value;
        // Half-open credential interval [ValidFrom, ValidUntil) at both C
        // and receipt; signature lifetime C <= receipt < X separately.
        return created <= receipt && receipt < expires
            && expect.ValidFromSeconds <= created && created < expect.ValidUntilSeconds
            && expect.ValidFromSeconds <= receipt && receipt < expect.ValidUntilSeconds;
    }

    private static bool IsCanonicalSignature(string field)
    {
        if (field.Length != 95) return false;
        if (!field.StartsWith("ohpp=:", StringComparison.Ordinal) || !field.EndsWith(":", StringComparison.Ordinal)) return false;
        return DecodeSignature(field) is not null;
    }

    private static byte[]? DecodeSignature(string field)
    {
        if (field.Length != 95) return null;
        var inner = field["ohpp=:".Length..^1];
        try
        {
            var decoded = Convert.FromBase64String(inner);
            return decoded.Length == 64 && Convert.ToBase64String(decoded) == inner ? decoded : null;
        }
        catch (FormatException) { return null; }
    }
}
