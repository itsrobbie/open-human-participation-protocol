using System.Security.Cryptography;
using System.Text;

namespace OHPP.Protocol.Strict;

/// <summary>Unsigned outbound request context (no Signature yet exists).</summary>
public sealed record UnsignedRequest(
    string Method, string TargetUri, byte[] Body, string ContentType,
    string ExchangeId, string KeyId, long Created, long Expires);

/// <summary>Captured signed request: complete original fields, held as supplied.</summary>
public sealed record CapturedSignedRequest(
    string Method, string TargetUri, byte[] Body, string ContentType, string ContentDigestField,
    string ExchangeId, string KeyId, long Created, long Expires, string SignatureInput, string Signature);

/// <summary>Captured signed response: complete original fields for inbound reconstruction.</summary>
public sealed record CapturedSignedResponse(
    int Status, byte[] Body, string ContentType, string ContentDigestField, string CacheControl,
    string KeyId, long Created, long Expires, string SignatureInput)
{
    /// <summary>Captured Signature field value (required for facade verification; inbound base reconstruction alone does not need it to be valid).</summary>
    public string Signature { get; init; } = string.Empty;
}

/// <summary>
/// Side-effect-free ST-05 signing-base construction and ST-07 commitment.
/// Outbound (unsigned) construction derives the digest once from one owned
/// snapshot after ST-04 intake. Inbound reconstruction hashes bounded
/// original bytes and checks field equality before any canonical JSON
/// appraisal, preserving ST-15 order. No signature verification, algorithm
/// selection, keys, routing, grants or replay storage happens here.
/// </summary>
public static class StrictSigningBase
{
    private const string RequestComponents =
        "(\"@method\" \"@target-uri\" \"content-type\" \"content-digest\" \"ohpp-exchange\")";
    private const string ResponseComponents =
        "(\"@status\" \"content-type\" \"content-digest\" \"cache-control\" \"@method\";req \"@target-uri\";req \"content-digest\";req \"ohpp-exchange\";req \"content-type\";req \"signature-input\";req \"signature\";req)";
    private const int MaxHeaderValueBytes = 4096;
    private const int MaxBodyBytes = StrictCanonicalJson.MaxBodyBytes;

    public static string ContentDigest(ReadOnlySpan<byte> body) =>
        "sha-256=:" + Convert.ToBase64String(SHA256.HashData(body)) + ":";

    public static string RequestSignatureInput(long created, long expires, string keyId) =>
        $"ohpp={RequestComponents};created={FmtSeconds(created)};expires={FmtSeconds(expires)};keyid=\"{keyId}\";alg=\"ed25519\";tag=\"ohpp-strict-1-request\"";

    public static string ResponseSignatureInput(long created, long expires, string keyId) =>
        $"ohpp={ResponseComponents};created={FmtSeconds(created)};expires={FmtSeconds(expires)};keyid=\"{keyId}\";alg=\"ed25519\";tag=\"ohpp-strict-1-response\"";

    // Outbound: canonical-checked snapshot; digest derived once from it.
    public static bool TryBuildRequestBase(UnsignedRequest req, out byte[] baseBytes)
    {
        baseBytes = Array.Empty<byte>();
        if (!ValidWindow(req.Created, req.Expires)) return false;
        if (!ValidCommon(req.Method, req.TargetUri, req.ContentType, req.ExchangeId, req.KeyId)) return false;
        if (!TakeSnapshot(req.Body, out var owned, out var digest)) return false;
        var input = RequestSignatureInput(req.Created, req.Expires, req.KeyId);
        var text = string.Join("\n",
            $"\"@method\": {req.Method}",
            $"\"@target-uri\": {req.TargetUri}",
            $"\"content-type\": {req.ContentType}",
            $"\"content-digest\": {digest}",
            $"\"ohpp-exchange\": {req.ExchangeId}",
            $"\"@signature-params\": {input["ohpp=".Length..]}");
        baseBytes = Encoding.UTF8.GetBytes(text);
        _ = owned;
        return true;
    }

    // Inbound: hash bounded originals first, check captured field equality,
    // verify captured response Signature-Input, no ST-04 appraisal first.
    public static bool TryBuildInboundResponseBase(CapturedSignedRequest req, CapturedSignedResponse res, out byte[] baseBytes)
    {
        baseBytes = Array.Empty<byte>();
        if (!ValidWindow(req.Created, req.Expires) || !ValidWindow(res.Created, res.Expires)) return false;
        if (!(req.Created <= res.Created && res.Created < req.Expires && res.Expires <= req.Expires)) return false;
        if (!ValidCommon(req.Method, req.TargetUri, req.ContentType, req.ExchangeId, req.KeyId)) return false;
        if (!ValidResponseCommon(res)) return false;
        if (!IsCanonicalSignature(req.Signature)) return false;
        if (!string.Equals(req.SignatureInput, RequestSignatureInput(req.Created, req.Expires, req.KeyId), StringComparison.Ordinal)) return false;
        if (!string.Equals(res.SignatureInput, ResponseSignatureInput(res.Created, res.Expires, res.KeyId), StringComparison.Ordinal)) return false;
        if (req.Body.Length > MaxBodyBytes || res.Body.Length > MaxBodyBytes) return false;
        var reqOwned = req.Body.ToArray();
        var resOwned = res.Body.ToArray();
        var reqDigest = ContentDigest(reqOwned);
        var resDigest = ContentDigest(resOwned);
        if (!string.Equals(req.ContentDigestField, reqDigest, StringComparison.Ordinal)) return false;
        if (!string.Equals(res.ContentDigestField, resDigest, StringComparison.Ordinal)) return false;
        var text = string.Join("\n",
            $"\"@status\": {res.Status}",
            $"\"content-type\": {res.ContentType}",
            $"\"content-digest\": {res.ContentDigestField}",
            $"\"cache-control\": {res.CacheControl}",
            $"\"@method\";req: {req.Method}",
            $"\"@target-uri\";req: {req.TargetUri}",
            $"\"content-digest\";req: {req.ContentDigestField}",
            $"\"ohpp-exchange\";req: {req.ExchangeId}",
            $"\"content-type\";req: {req.ContentType}",
            $"\"signature-input\";req: {req.SignatureInput}",
            $"\"signature\";req: {req.Signature}",
            $"\"@signature-params\": {res.SignatureInput["ohpp=".Length..]}");
        baseBytes = Encoding.UTF8.GetBytes(text);
        return true;
    }

    /// <summary>
    /// Inbound request base reconstruction from captured fields: hashes the
    /// bounded original body first and requires exact digest-field equality,
    /// canonical Signature shape is NOT checked here (authentication is the
    /// caller's next step in ST-15 order). No ST-04 canonical appraisal runs
    /// before this point.
    /// </summary>
    public static bool TryBuildInboundRequestBase(CapturedSignedRequest req, out byte[] baseBytes)
    {
        baseBytes = Array.Empty<byte>();
        if (!ValidWindow(req.Created, req.Expires)) return false;
        if (!ValidCommon(req.Method, req.TargetUri, req.ContentType, req.ExchangeId, req.KeyId)) return false;
        if (!string.Equals(req.SignatureInput, RequestSignatureInput(req.Created, req.Expires, req.KeyId), StringComparison.Ordinal)) return false;
        if (req.Body.Length > MaxBodyBytes) return false;
        var owned = req.Body.ToArray();
        var digest = ContentDigest(owned);
        if (!string.Equals(req.ContentDigestField, digest, StringComparison.Ordinal)) return false;
        var text = string.Join("\n",
            $"\"@method\": {req.Method}",
            $"\"@target-uri\": {req.TargetUri}",
            $"\"content-type\": {req.ContentType}",
            $"\"content-digest\": {req.ContentDigestField}",
            $"\"ohpp-exchange\": {req.ExchangeId}",
            $"\"@signature-params\": {req.SignatureInput["ohpp=".Length..]}");
        baseBytes = Encoding.UTF8.GetBytes(text);
        return true;
    }

    /// <summary>Inbound request base from one facade-owned snapshot (no second caller read).</summary>
    public static bool TryBuildInboundRequestBaseFromSnapshot(CapturedSignedRequest req, byte[] ownedSnapshot, out byte[] baseBytes)
    {
        baseBytes = Array.Empty<byte>();
        if (!ValidWindow(req.Created, req.Expires)) return false;
        if (!ValidCommon(req.Method, req.TargetUri, req.ContentType, req.ExchangeId, req.KeyId)) return false;
        if (!string.Equals(req.SignatureInput, RequestSignatureInput(req.Created, req.Expires, req.KeyId), StringComparison.Ordinal)) return false;
        if (ownedSnapshot.Length > MaxBodyBytes) return false;
        if (!string.Equals(req.ContentDigestField, ContentDigest(ownedSnapshot), StringComparison.Ordinal)) return false;
        var text = string.Join("\n",
            $"\"@method\": {req.Method}",
            $"\"@target-uri\": {req.TargetUri}",
            $"\"content-type\": {req.ContentType}",
            $"\"content-digest\": {req.ContentDigestField}",
            $"\"ohpp-exchange\": {req.ExchangeId}",
            $"\"@signature-params\": {req.SignatureInput["ohpp=".Length..]}");
        baseBytes = Encoding.UTF8.GetBytes(text);
        return true;
    }

    /// <summary>Inbound response base where the request body comes only from its verified snapshot carrier.</summary>
    public static bool TryBuildInboundResponseBaseFromSnapshots(CapturedSignedRequest req, CapturedSignedResponse res, byte[] resOwnedSnapshot, out byte[] baseBytes)
    {
        baseBytes = Array.Empty<byte>();
        if (!ValidWindow(req.Created, req.Expires) || !ValidWindow(res.Created, res.Expires)) return false;
        if (!(req.Created <= res.Created && res.Created < req.Expires && res.Expires <= req.Expires)) return false;
        if (!ValidCommon(req.Method, req.TargetUri, req.ContentType, req.ExchangeId, req.KeyId)) return false;
        if (!ValidResponseCommon(res)) return false;
        if (!IsCanonicalSignature(req.Signature)) return false;
        if (!string.Equals(req.SignatureInput, RequestSignatureInput(req.Created, req.Expires, req.KeyId), StringComparison.Ordinal)) return false;
        if (!string.Equals(res.SignatureInput, ResponseSignatureInput(res.Created, res.Expires, res.KeyId), StringComparison.Ordinal)) return false;
        if (req.Body.Length > MaxBodyBytes || resOwnedSnapshot.Length > MaxBodyBytes) return false;
        if (!string.Equals(req.ContentDigestField, ContentDigest(req.Body), StringComparison.Ordinal)) return false;
        if (!string.Equals(res.ContentDigestField, ContentDigest(resOwnedSnapshot), StringComparison.Ordinal)) return false;
        var text = string.Join("\n",
            $"\"@status\": {res.Status}",
            $"\"content-type\": {res.ContentType}",
            $"\"content-digest\": {res.ContentDigestField}",
            $"\"cache-control\": {res.CacheControl}",
            $"\"@method\";req: {req.Method}",
            $"\"@target-uri\";req: {req.TargetUri}",
            $"\"content-digest\";req: {req.ContentDigestField}",
            $"\"ohpp-exchange\";req: {req.ExchangeId}",
            $"\"content-type\";req: {req.ContentType}",
            $"\"signature-input\";req: {req.SignatureInput}",
            $"\"signature\";req: {req.Signature}",
            $"\"@signature-params\": {res.SignatureInput["ohpp=".Length..]}");
        baseBytes = Encoding.UTF8.GetBytes(text);
        return true;
    }

    /// <summary>Generic ST-07 commitment. Domain must be bounded ASCII.</summary>
    public static string Commitment(string domain, ReadOnlySpan<byte> bytes)
    {
        if (!IsAsciiDomain(domain)) throw new ArgumentException("domain must be bounded ASCII", nameof(domain));
        var preimage = $"{{\"data\":\"{B64u(bytes)}\",\"domain\":{JsonString(domain)}}}";
        return B64u(SHA256.HashData(Encoding.UTF8.GetBytes(preimage)));
    }

    /// <summary>
    /// ST-05 exchange fingerprint with bounded inputs checked before
    /// Base64 expansion: signature must decode to 64 bytes (passed as raw
    /// bytes), credential must be a valid Id, body/base capped as transport
    /// originals. Returns null when bounded context is violated.
    /// </summary>
    public static string? ExchangeFingerprint(
        ReadOnlySpan<byte> baseBytes, ReadOnlySpan<byte> bodyBytes, string credentialKeyId, ReadOnlySpan<byte> signatureBytes)
    {
        if (baseBytes.Length == 0 || baseBytes.Length > MaxBodyBytes) return null;
        if (bodyBytes.Length == 0 || bodyBytes.Length > MaxBodyBytes) return null;
        if (signatureBytes.Length != 64) return null;
        if (!IsId(credentialKeyId)) return null;
        var preimage = $"{{\"base\":\"{B64u(baseBytes)}\",\"body\":\"{B64u(bodyBytes)}\",\"credential\":{JsonString(credentialKeyId)},\"signature\":\"{B64u(signatureBytes)}\"}}";
        return Commitment("ohpp.strict.1.exchange", Encoding.UTF8.GetBytes(preimage));
    }

    private static bool TakeSnapshot(byte[] body, out byte[] owned, out string digest)
    {
        owned = Array.Empty<byte>();
        digest = string.Empty;
        if (body.Length == 0 || body.Length > MaxBodyBytes) return false;
        if (!StrictCanonicalJson.TryIntake(body, out var intake) || intake is null) return false;
        owned = intake.DetachedCopy();
        digest = ContentDigest(owned);
        return true;
    }

    private static bool ValidWindow(long created, long expires) =>
        created >= 0 && created <= 999999999999999L && expires >= 0 && expires <= 999999999999999L
        && expires > created && expires - created <= 60;

    private static string FmtSeconds(long v) =>
        v.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static bool ValidCommon(string method, string targetUri, string contentType, string exchangeId, string keyId)
    {
        if (!string.Equals(method, "POST", StringComparison.Ordinal)) return false;
        if (!string.Equals(contentType, "application/json", StringComparison.Ordinal)) return false;
        if (!IsBoundedHttpsUri(targetUri)) return false;
        if (!IsId(keyId)) return false;
        if (!IsCanonicalD32(exchangeId)) return false;
        return true;
    }

    private static bool ValidResponseCommon(CapturedSignedResponse res)
    {
        if (!string.Equals(res.ContentType, "application/json", StringComparison.Ordinal)) return false;
        if (!string.Equals(res.CacheControl, "no-store", StringComparison.Ordinal)) return false;
        if (!IsId(res.KeyId)) return false;
        if (res.Status < 100 || res.Status > 599) return false;
        if (Encoding.UTF8.GetByteCount(res.ContentDigestField) > MaxHeaderValueBytes) return false;
        return true;
    }

    private static bool IsBoundedHttpsUri(string uri)
    {
        if (uri.Length == 0 || uri.Length > MaxHeaderValueBytes) return false;
        if (!uri.StartsWith("https://", StringComparison.Ordinal)) return false;
        var rest = uri["https://".Length..];
        if (rest.Length == 0 || !rest.Contains('/')) return false;
        foreach (var c in uri)
        {
            if (c <= 0x20 || c == 0x7F) return false;
            if (c > 0x7E) return false;
        }
        return true;
    }

    private static bool IsCanonicalD32(string value)
    {
        if (value.Length != 43) return false;
        try
        {
            var decoded = Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/') + "=");
            return decoded.Length == 32 && B64u(decoded) == value;
        }
        catch (FormatException) { return false; }
    }

    private static bool IsCanonicalSignature(string field)
    {
        // Exact total length first (6 prefix + 88 Base64 + 1 suffix = 95):
        // short or overlong fields refuse here without slicing or copying.
        if (field.Length != 95) return false;
        if (!field.StartsWith("ohpp=:", StringComparison.Ordinal) || !field.EndsWith(":", StringComparison.Ordinal)) return false;
        var inner = field["ohpp=:".Length..^1];
        if (inner.Length != 88) return false;
        try
        {
            var decoded = Convert.FromBase64String(inner);
            return decoded.Length == 64 && Convert.ToBase64String(decoded) == inner;
        }
        catch (FormatException) { return false; }
    }

    private static bool IsId(string value)
    {
        if (value.Length < 1 || value.Length > 128) return false;
        if (value[0] < 'a' || value[0] > 'z') return false;
        foreach (var c in value)
            if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '.' || c == '-')) return false;
        return true;
    }

    private static bool IsAsciiDomain(string domain)
    {
        if (domain.Length < 1 || domain.Length > 128) return false;
        foreach (var c in domain) if (c < 0x20 || c > 0x7E) return false;
        return true;
    }

    private static string B64u(ReadOnlySpan<byte> bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string JsonString(string value)
    {
        var sb = new StringBuilder(value.Length + 2);
        sb.Append('"');
        foreach (var c in value)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20) sb.Append($"\\u{(int)c:x4}");
                    else sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }
}
