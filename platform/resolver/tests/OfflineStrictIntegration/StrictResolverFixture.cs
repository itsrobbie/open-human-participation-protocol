using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Math.EC.Rfc8032;
using Microsoft.AspNetCore.Builder;

namespace OHPP.OfflineStrictIntegration;

/// <summary>Test-only strict transport fixture. Implements ST-04..ST-11 for the
/// synthetic method only, on ASP.NET TestServer (no listener). Fail-closed:
/// any unknown member, bad bound, bad signature or missing grant refuses.</summary>
public static class StrictJson
{
    public sealed class CanonException(string m) : Exception(m);

    public static string B64uEncode(ReadOnlySpan<byte> b)
        => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] B64uDecodeStrict(string s)
    {
        if (s.Length == 0 || s.Contains('=') || s.Contains('+') || s.Contains('/'))
            throw new CanonException("noncanonical b64u");
        foreach (var c in s)
            if (!(char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_')) throw new CanonException("b64u alphabet");
        var t = s.Replace('-', '+').Replace('_', '/');
        t += new string('=', (4 - t.Length % 4) % 4);
        byte[] b;
        try { b = Convert.FromBase64String(t); }
        catch { throw new CanonException("b64u decode"); }
        if (!string.Equals(B64uEncode(b), s, StringComparison.Ordinal)) throw new CanonException("b64u noncanonical trailing bits");
        return b;
    }

    // RFC 8785 JCS for the bounded value shapes used here (objects, arrays, strings, ints, bools, null).
    public static byte[] Jcs(object? v)
    {
        using var ms = new MemoryStream();
        Write(ms, v);
        return ms.ToArray();
    }

    public static byte[] JcsElement(JsonElement el)
    {
        using var ms = new MemoryStream();
        WriteElement(ms, el);
        return ms.ToArray();
    }

    static void Write(Stream s, object? v)
    {
        switch (v)
        {
            case null: s.Write(Encoding.ASCII.GetBytes("null")); break;
            case bool b: s.Write(Encoding.ASCII.GetBytes(b ? "true" : "false")); break;
            case string str: WriteString(s, str); break;
            case int i: s.Write(Encoding.ASCII.GetBytes(i.ToString(System.Globalization.CultureInfo.InvariantCulture))); break;
            case long l: s.Write(Encoding.ASCII.GetBytes(l.ToString(System.Globalization.CultureInfo.InvariantCulture))); break;
            case IReadOnlyDictionary<string, object?> d:
                s.WriteByte((byte)'{');
                var keys = d.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();
                for (int i = 0; i < keys.Length; i++)
                {
                    if (i > 0) s.WriteByte((byte)',');
                    WriteString(s, keys[i]); s.WriteByte((byte)':'); Write(s, d[keys[i]]);
                }
                s.WriteByte((byte)'}'); break;
            case System.Collections.IEnumerable e:
                s.WriteByte((byte)'['); bool first = true;
                foreach (var x in e) { if (!first) s.WriteByte((byte)','); first = false; Write(s, x); }
                s.WriteByte((byte)']'); break;
            default: throw new CanonException("jcs type " + v.GetType().Name);
        }
    }

    static void WriteElement(Stream s, JsonElement el)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.Object:
                s.WriteByte((byte)'{');
                var props = el.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal).ToArray();
                if (el.EnumerateObject().Count() != props.Length) throw new CanonException("dup");
                for (int i = 0; i < props.Length; i++)
                {
                    if (i > 0) s.WriteByte((byte)',');
                    WriteString(s, props[i].Name); s.WriteByte((byte)':'); WriteElement(s, props[i].Value);
                }
                s.WriteByte((byte)'}'); break;
            case JsonValueKind.Array:
                s.WriteByte((byte)'['); bool f = true;
                foreach (var x in el.EnumerateArray()) { if (!f) s.WriteByte((byte)','); f = false; WriteElement(s, x); }
                s.WriteByte((byte)']'); break;
            case JsonValueKind.String: WriteString(s, el.GetString()!); break;
            case JsonValueKind.Number:
                if (!el.TryGetInt64(out var n)) throw new CanonException("non-integer number");
                s.Write(Encoding.ASCII.GetBytes(n.ToString(System.Globalization.CultureInfo.InvariantCulture))); break;
            case JsonValueKind.True: s.Write(Encoding.ASCII.GetBytes("true")); break;
            case JsonValueKind.False: s.Write(Encoding.ASCII.GetBytes("false")); break;
            default: s.Write(Encoding.ASCII.GetBytes("null")); break;
        }
    }

    static void WriteString(Stream s, string str)
    {
        // JCS string escaping: minimal escapes per RFC 8785 / JSON.
        s.WriteByte((byte)'"');
        foreach (var c in str)
        {
            switch (c)
            {
                case '"': s.Write(Encoding.ASCII.GetBytes("\\\"")); break;
                case '\\': s.Write(Encoding.ASCII.GetBytes("\\\\")); break;
                case '\b': s.Write(Encoding.ASCII.GetBytes("\\b")); break;
                case '\f': s.Write(Encoding.ASCII.GetBytes("\\f")); break;
                case '\n': s.Write(Encoding.ASCII.GetBytes("\\n")); break;
                case '\r': s.Write(Encoding.ASCII.GetBytes("\\r")); break;
                case '\t': s.Write(Encoding.ASCII.GetBytes("\\t")); break;
                default:
                    if (c < 0x20) s.Write(Encoding.ASCII.GetBytes($"\\u{(int)c:x4}"));
                    else s.Write(Encoding.UTF8.GetBytes(c.ToString()));
                    break;
            }
        }
        s.WriteByte((byte)'"');
    }

    public static void RequireCanonical(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0 || bytes.Length > 262144) throw new CanonException("bound");
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) throw new CanonException("bom");
        if (bytes[^1] == (byte)'\n') throw new CanonException("final newline");
        JsonDocument doc;
        try { doc = JsonDocument.Parse(bytes.ToArray(), new JsonDocumentOptions { MaxDepth = 12 }); }
        catch { throw new CanonException("parse"); }
        using (doc)
        {
            CheckBounds(doc.RootElement, 1);
            var canon = JcsElement(doc.RootElement);
            if (!canon.AsSpan().SequenceEqual(bytes)) throw new CanonException("not canonical JCS");
        }
    }

    static void CheckBounds(JsonElement el, int depth)
    {
        if (depth > 12) throw new CanonException("depth");
        switch (el.ValueKind)
        {
            case JsonValueKind.Object:
                var seen = new HashSet<string>(StringComparer.Ordinal); int n = 0;
                foreach (var p in el.EnumerateObject())
                {
                    n++; if (n > 32) throw new CanonException("members");
                    if (!seen.Add(p.Name)) throw new CanonException("duplicate member");
                    if (Encoding.UTF8.GetByteCount(p.Name) > 4096) throw new CanonException("name bound");
                    CheckBounds(p.Value, depth + 1);
                }
                break;
            case JsonValueKind.Array:
                int c = 0; foreach (var x in el.EnumerateArray()) { if (++c > 64) throw new CanonException("array"); CheckBounds(x, depth + 1); }
                break;
            case JsonValueKind.Number:
                var raw = el.GetRawText();
                if (raw.Length == 0 || raw[0] == '-' || raw.Contains('.') || raw.Contains('e') || raw.Contains('E') || raw.Contains('+') || raw.Contains(' '))
                    throw new CanonException("integer form");
                if (raw.Length > 1 && raw[0] == '0') throw new CanonException("leading zero");
                if (!long.TryParse(raw, out var v) || v < 0 || v > 9007199254740991L) throw new CanonException("integer range");
                break;
            case JsonValueKind.String:
                if (Encoding.UTF8.GetByteCount(el.GetString()!) > 175000) throw new CanonException("string bound");
                break;
        }
    }

    public static Dictionary<string, object?> Obj(JsonElement el)
    {
        var d = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var p in el.EnumerateObject()) d[p.Name] = FromElement(p.Value);
        return d;
    }

    public static object? FromElement(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.Object => Obj(el),
        JsonValueKind.Array => el.EnumerateArray().Select(FromElement).ToArray(),
        JsonValueKind.String => el.GetString(),
        JsonValueKind.Number => el.GetInt64(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };

    public static string Commitment(string domain, ReadOnlySpan<byte> b)
    {
        var pre = Jcs(new Dictionary<string, object?> { ["data"] = B64uEncode(b), ["domain"] = domain });
        return B64uEncode(SHA256.HashData(pre));
    }

    public static void RequireExactKeys(JsonElement el, params string[] keys)
    {
        var actual = el.EnumerateObject().Select(p => p.Name).OrderBy(k => k, StringComparer.Ordinal).ToArray();
        var expect = keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();
        if (!actual.SequenceEqual(expect)) throw new CanonException("closed keys");
    }

    public static bool IsId(string s)
    {
        if (s.Length < 1 || s.Length > 128) return false;
        if (s[0] < 'a' || s[0] > 'z') return false;
        foreach (var c in s) if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '.' || c == '-')) return false;
        return true;
    }
}

/// <summary>Strict Ed25519 via BouncyCastle. Signing uses BC; verification additionally
/// enforces ST-05: canonical A and R decodes, non-identity prime-order points,
/// canonical S in [0,L), then BC pure verification. Fail-closed on any gap.</summary>
public static class StrictEd25519
{
    static readonly System.Numerics.BigInteger L = System.Numerics.BigInteger.Parse("1000000000000000000000000000000014def9dea2f79cd65812631a5cf5d3ed", System.Globalization.NumberStyles.HexNumber);

    public static (byte[] Pub, byte[] Priv) Generate()
    {
        var gen = new Org.BouncyCastle.Crypto.Generators.Ed25519KeyPairGenerator();
        gen.Init(new Org.BouncyCastle.Crypto.Parameters.Ed25519KeyGenerationParameters(new Org.BouncyCastle.Security.SecureRandom()));
        var kp = gen.GenerateKeyPair();
        return (((Ed25519PublicKeyParameters)kp.Public).GetEncoded(),
                ((Ed25519PrivateKeyParameters)kp.Private).GetEncoded());
    }

    public static byte[] Sign(byte[] privSeed32, ReadOnlySpan<byte> msg)
    {
        // Pure Ed25519 via BC instance Sign with null context (probed: empty ctx throws).
        var priv = new Ed25519PrivateKeyParameters(privSeed32, 0);
        var sig = new byte[64];
        priv.Sign(Org.BouncyCastle.Math.EC.Rfc8032.Ed25519.Algorithm.Ed25519, null, msg, sig.AsSpan());
        return sig;
    }

    public static bool VerifyStrict(ReadOnlySpan<byte> pub32, ReadOnlySpan<byte> msg, ReadOnlySpan<byte> sig64)
    {
        try
        {
            if (pub32.Length != 32 || sig64.Length != 64) return false;
            // Canonical S: little-endian S in [0,L)
            var sBytes = sig64.Slice(32).ToArray();
            var s = new System.Numerics.BigInteger(sBytes.Concat(new byte[] { 0 }).ToArray());
            if (s.Sign < 0 || s >= L) return false;
            // ST-05 full validation via BC: ValidatePublicKeyFull requires canonical decode,
            // non-identity prime-order A. R is validated by BC Verify (rejects small-order R
            // under full verification); also require ValidatePublicKeyFull on R bytes as point.
            if (!Ed25519.ValidatePublicKeyFull(pub32)) return false;
            var rBytes = sig64.Slice(0, 32);
            if (!Ed25519.ValidatePublicKeyFull(rBytes)) return false;
            // Canonical re-encode equality for A: BC full validation already enforces canonical
            // encoding; double-check via PublicPoint encode.
            var pp = Ed25519.ValidatePublicKeyFullExport(pub32);
            var re = new byte[32];
            Ed25519.EncodePublicPoint(pp, re.AsSpan());
            if (!re.AsSpan().SequenceEqual(pub32)) return false;
            return Ed25519.Verify(sig64, pub32, msg);
        }
        catch { return false; }
    }

}

/// <summary>One admitted credential: keyid -> public key + purpose grants.</summary>
public sealed record StrictCredential(string KeyId, byte[] Pub32, string Principal, string[] Grants);

public sealed class StrictClock
{
    public long Now;
    public StrictClock(long now) => Now = now;
}

/// <summary>In-memory Resolver state for the fixture. One operation namespace
/// keyed by (requester principal, operation id). Serialized by lock.</summary>
public sealed class StrictResolverState
{
    public required string Origin;
    public required string ResolverId;
    public required Dictionary<string, StrictCredential> Credentials; // keyid -> cred
    public required Dictionary<string, byte[]> ProducerKeys; // kid -> pub32 (pinned producer)
    public required byte[] ResponsePriv;
    public required string ResponseKid;
    public required StrictClock Clock;
    public string ProducerPrincipal = "fixture-attester";
    public int ProducerRevision = 1;
    public HashSet<string> ProducerGrants = new(StringComparer.Ordinal) { "submit" };
    public bool CapabilityKnown = true;
    public List<string> OfferedMethods = new() { "ohpp.test-signed-review" };
    // Pinned admitted tuple (ST-01/ST-02): wrong values return E05 before lookup.
    public string AdmittedRequester = "test-requester";
    public string AdmittedResolver = "test-resolver";
    public string AdmittedScope = "fixture-scope";
    public string AdmittedTarget = "test-bank";
    public long AdmittedGeneration = 1;
    public string AdmittedPolicyId = "fixture-policy";
    public long AdmittedPolicyVersion = 1;
    public string AdmittedProfileId = "ohpp.strict-decision";
    public long AdmittedProfileVersion = 1;
    public string AdmittedActionTypeId = "ohpp.test-marker";
    public long AdmittedActionTypeVersion = 1;
    public int OfferedMethodVersion = 1;
    public Dictionary<string, byte[]> ExchangeFingerprints = new(StringComparer.Ordinal); // exchKey -> fingerprint bytes
    public Dictionary<string, StoredOperation> Operations = new(StringComparer.Ordinal);
    public object Gate = new();

    public sealed class StoredOperation
    {
        public required Dictionary<string, object?> Operation;
        public required string Commit;
        public required byte[] OfferRequestBody;
        public required byte[] OfferBody;
        public long OfferIssued, OfferUntil;
        public int Reservations;
        public string? AttemptId, MethodId; public int MethodVersion;
        public byte[]? OpenBody, ProofBytes;
        public string? Binding, ProofCommit, Decision, State;
        public long Opened, Until, Closed;
        public string? ProducerKid;
        public long AcceptedClosedNote;
    }

    public static string OpKey(string requester, string opId) => requester + "|" + opId;
    public static string ExchKey(string origin, string principal, string exchangeB64) => origin + "|" + principal + "|" + exchangeB64;
}

public static class HttpSig
{
    public static string CanonicalSignatureField(ReadOnlySpan<byte> sig64) => "ohpp=:" + Convert.ToBase64String(sig64.ToArray()) + ":";
    public static bool TryParseCanonicalSignatureField(string? field, out byte[] sig64)
    {
        sig64 = Array.Empty<byte>();
        if (field == null) return false;
        if (!field.StartsWith("ohpp=:", StringComparison.Ordinal) || !field.EndsWith(":", StringComparison.Ordinal)) return false;
        var b64 = field["ohpp=:".Length..^1];
        byte[] decoded;
        try { decoded = Convert.FromBase64String(b64); } catch { return false; }
        if (decoded.Length != 64) return false;
        // Ordinal equality against canonical rebuilt string (padded base64, exact label).
        if (!string.Equals(field, CanonicalSignatureField(decoded), StringComparison.Ordinal)) return false;
        sig64 = decoded;
        return true;
    }
    public static string DigestB64(ReadOnlySpan<byte> body)
        => Convert.ToBase64String(SHA256.HashData(body));

    public static string RequestSigParams(long created, long expires, string keyid)
        => $"(\"@method\" \"@target-uri\" \"content-type\" \"content-digest\" \"ohpp-exchange\");created={created};expires={expires};keyid=\"{keyid}\";alg=\"ed25519\";tag=\"ohpp-strict-1-request\"";

    public static string RequestBase(string method, string targetUri, string contentType, string contentDigestB64, string exchange, long created, long expires, string keyid)
        => $"\"@method\": {method}\n\"@target-uri\": {targetUri}\n\"content-type\": {contentType}\n\"content-digest\": sha-256=:{contentDigestB64}:\n\"ohpp-exchange\": {exchange}\n" +
           $"\"@signature-params\": {RequestSigParams(created, expires, keyid)}";

    // Response signature-input VALUE (also the last line source). Base per ST-05.
    public static string ResponseSigParams(long c, long x, string keyid)
        => $"(\"@status\" \"content-type\" \"content-digest\" \"cache-control\" \"@method\";req \"@target-uri\";req \"content-digest\";req \"ohpp-exchange\";req \"content-type\";req \"signature-input\";req \"signature\";req);created={c};expires={x};keyid=\"{keyid}\";alg=\"ed25519\";tag=\"ohpp-strict-1-response\"";

    public static string ResponseSigInput(long c, long x, string keyid) => "ohpp=" + ResponseSigParams(c, x, keyid);

    public static string ResponseBase(int status, string method, string targetUri, string reqContentDigest, string respContentDigest, string reqSigInput, string reqSignature, string exchange, long c, long x, string keyid)
    {
        // ST-05 response base: LF-joined, no final LF. Covered request components carry ";req".
        var lines = new List<string>
        {
            $"\"@status\": {status}",
            "\"content-type\": application/json",
            $"\"content-digest\": sha-256=:{respContentDigest}:",
            "\"cache-control\": no-store",
            $"\"@method\";req: {method}",
            $"\"@target-uri\";req: {targetUri}",
            $"\"content-digest\";req: sha-256=:{reqContentDigest}:",
            $"\"ohpp-exchange\";req: {exchange}",
            "\"content-type\";req: application/json",
            $"\"signature-input\";req: {reqSigInput}",
            $"\"signature\";req: {reqSignature}",
        };
        return string.Join("\n", lines) + "\n\"@signature-params\": " + ResponseSigParams(c, x, keyid);
    }

}

/// <summary>Minimal ASP.NET endpoints for /ohpp/strict/1/{offer,open,read,cancel}.
/// TestServer only (no listener). Enforces ST-15 precedence for implemented routes:
/// ingress -> auth -> canonical/schema -> grants/ownership -> exchange -> state.</summary>
public static class StrictResolverEndpoints
{
    const string OfferPath = "/ohpp/strict/1/offer";
    const string OpenPath = "/ohpp/strict/1/open";
    const string ReadPath = "/ohpp/strict/1/read";
    const string CancelPath = "/ohpp/strict/1/cancel";

    public static void MapStrict(Microsoft.AspNetCore.Routing.IEndpointRouteBuilder app, StrictResolverState st)
    {
        app.MapPost(OfferPath, (Microsoft.AspNetCore.Http.HttpContext ctx) => Handle(ctx, st, "offer"));
        app.MapPost(OpenPath, (Microsoft.AspNetCore.Http.HttpContext ctx) => Handle(ctx, st, "open"));
        app.MapPost(ReadPath, (Microsoft.AspNetCore.Http.HttpContext ctx) => Handle(ctx, st, "read"));
        app.MapPost(CancelPath, (Microsoft.AspNetCore.Http.HttpContext ctx) => Handle(ctx, st, "cancel"));
    }

    static async System.Threading.Tasks.Task Handle(Microsoft.AspNetCore.Http.HttpContext ctx, StrictResolverState st, string route)
    {
        // --- E01 ingress: method/route handled by routing; media, size, dup headers ---
        var path = ctx.Request.Path.Value ?? "";
        var expectedPath = route == "offer" ? OfferPath : route == "open" ? OpenPath : route == "read" ? ReadPath : CancelPath;
        if (path != expectedPath) { await Empty(ctx, 404); return; }
        if (!string.Equals(ctx.Request.Method, "POST", StringComparison.Ordinal)) { ctx.Response.Headers["Allow"] = "POST"; await Empty(ctx, 405); return; }
        // Duplicate required headers -> E01 (TestServer surfaces combined; exact-dup detection via header count)
        foreach (var h in new[] { "Content-Type", "Content-Digest", "Signature-Input", "Signature", "Ohpp-Exchange" })
        {
            if (ctx.Request.Headers.TryGetValue(h, out var vals) && vals.Count != 1) { await Empty(ctx, 400); return; }
        }
        if (ctx.Request.Headers.ContainsKey("Authorization")) { await Empty(ctx, 400); return; }
        var ct = ctx.Request.Headers["Content-Type"].ToString();
        if (ct != "application/json") { await Empty(ctx, 415); return; }
        byte[] body;
        using (var ms = new MemoryStream()) { await ctx.Request.Body.CopyToAsync(ms); body = ms.ToArray(); }
        if (body.Length > 262144) { await Empty(ctx, 413); return; }
        var targetUri = st.Origin + path;
        if (ctx.Request.QueryString.HasValue) { await Empty(ctx, 404); return; }

        // --- E02 authentication: digest, signature, key, time ---
        var digestHdr = ctx.Request.Headers["Content-Digest"].ToString();
        var sigInput = ctx.Request.Headers["Signature-Input"].ToString();
        var sigHdr = ctx.Request.Headers["Signature"].ToString();
        var exchange = ctx.Request.Headers["Ohpp-Exchange"].ToString();
        if (!TryParseSigInput(sigInput, out var created, out var expires, out var keyid, out var tag, out var alg)
            || tag != "ohpp-strict-1-request" || alg != "ed25519") { await Empty(ctx, 401); return; }
        // Exact request header template (ST-05): reconstructed value must equal ingress value.
        if (!string.Equals(sigInput, "ohpp=" + HttpSig.RequestSigParams(created, expires, keyid), StringComparison.Ordinal)) { await Empty(ctx, 401); return; }
        if (!HttpSig.TryParseCanonicalSignatureField(sigHdr, out _)) { await Empty(ctx, 401); return; }
        if (!st.Credentials.TryGetValue(keyid, out var cred)) { await Empty(ctx, 401); return; }
        long receipt = st.Clock.Now;
        if (!(expires - created > 0 && expires - created <= 60)) { await Empty(ctx, 401); return; }
        if (!(created <= receipt && receipt < expires)) { await Empty(ctx, 401); return; }
        var expectDigest = "sha-256=:" + HttpSig.DigestB64(body) + ":";
        if (!string.Equals(digestHdr, expectDigest, StringComparison.Ordinal)) { await Empty(ctx, 401); return; }
        if (!HttpSig.TryParseCanonicalSignatureField(sigHdr, out var sigBytes)) { await Empty(ctx, 401); return; }
        var reqBase = HttpSig.RequestBase("POST", targetUri, "application/json", HttpSig.DigestB64(body), exchange, created, expires, keyid);
        if (!StrictEd25519.VerifyStrict(cred.Pub32, Encoding.UTF8.GetBytes(reqBase), sigBytes)) { await Empty(ctx, 401); return; }
        // Exchange must be D32 b64u
        try { var eb = StrictJson.B64uDecodeStrict(exchange); if (eb.Length != 32) { await Empty(ctx, 401); return; } }
        catch { await Empty(ctx, 401); return; }

        // --- E03/E04 canonical + schema (version check before full schema) ---
        JsonDocument doc;
        try { StrictJson.RequireCanonical(body); doc = JsonDocument.Parse(body); }
        catch { await SignedError(ctx, st, "E03", 400, targetUri, HttpSig.DigestB64(body), sigInput, sigHdr, exchange, created, expires); return; }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("v", out var vEl) || vEl.ValueKind != JsonValueKind.Number)
            { await SignedError(ctx, st, "E03", 400, targetUri, HttpSig.DigestB64(body), sigInput, sigHdr, exchange, created, expires); return; }
            long ver; try { ver = vEl.GetInt64(); } catch { await SignedError(ctx, st, "E03", 400, targetUri, HttpSig.DigestB64(body), sigInput, sigHdr, exchange, created, expires); return; }
            if (ver != 1)
            {
                if (ver > 0 && ver <= 9007199254740991L)
                    await SignedError(ctx, st, "E04", 400, targetUri, HttpSig.DigestB64(body), sigInput, sigHdr, exchange, created, expires);
                else
                    await SignedError(ctx, st, "E03", 400, targetUri, HttpSig.DigestB64(body), sigInput, sigHdr, exchange, created, expires);
                return;
            }
            // Route grants (ST-02) before lookup disclosure
            string[] need = route switch { "offer" => new[] { "offer-open" }, "open" => new[] { "offer-open", "read" }, "read" => new[] { "read" }, _ => new[] { "cancel", "read" } };
            if (!need.All(g => cred.Grants.Contains(g, StringComparer.Ordinal)))
            { await SignedError(ctx, st, "E05", 404, targetUri, HttpSig.DigestB64(body), sigInput, sigHdr, exchange, created, expires); return; }
            if (!PrincipalMatches(cred, root, route, st)) { await SignedError(ctx, st, "E05", 404, targetUri, HttpSig.DigestB64(body), sigInput, sigHdr, exchange, created, expires); return; }

            lock (st.Gate)
            {
                // Exchange reservation (ST-05): fingerprint over base+body+credential+signature
                var fpPre = StrictJson.Jcs(new Dictionary<string, object?> {
                    ["base"] = StrictJson.B64uEncode(Encoding.UTF8.GetBytes(reqBase)),
                    ["body"] = StrictJson.B64uEncode(body),
                    ["credential"] = keyid,
                    ["signature"] = StrictJson.B64uEncode(sigBytes) });
                var fp = SHA256.HashData(fpPre);
                var ekey = StrictResolverState.ExchKey(st.Origin, cred.Principal, exchange);
                if (st.ExchangeFingerprints.TryGetValue(ekey, out var existing))
                {
                    if (!existing.AsSpan().SequenceEqual(fp))
                    { SignedErrorSync(ctx, st, "E06", 409, targetUri, HttpSig.DigestB64(body), sigInput, sigHdr, exchange, created, expires); return; }
                }
                else st.ExchangeFingerprints[ekey] = fp;

                if (route == "offer") HandleOfferSync(ctx, st, root, body, cred, targetUri, sigInput, sigHdr, exchange, created, expires);
                else if (route == "open") HandleOpenSync(ctx, st, root, body, cred, targetUri, HttpSig.DigestB64(body), sigInput, sigHdr, exchange, created, expires);
                else if (route == "read") HandleReadSync(ctx, st, root, cred, targetUri, HttpSig.DigestB64(body), sigInput, sigHdr, exchange, created, expires, cancel: false);
                else HandleReadSync(ctx, st, root, cred, targetUri, HttpSig.DigestB64(body), sigInput, sigHdr, exchange, created, expires, cancel: true);
            }
        }
    }

    static bool PrincipalMatches(StrictCredential cred, JsonElement root, string route, StrictResolverState st)
    {
        // Requester principal must equal operation.requester (offer/open) or ref.requester (read/cancel).
        try
        {
            string? req = null, res = null, origin = null, scope = null, target = null;
            JsonElement holder;
            if (route is "offer" or "open")
            {
                if (!root.TryGetProperty("operation", out holder)) return false;
            }
            else
            {
                if (!root.TryGetProperty("ref", out holder)) return false;
            }
            if (!holder.TryGetProperty("requester", out var r) || r.ValueKind != JsonValueKind.String) return false;
            req = r.GetString();
            if (!string.Equals(req, cred.Principal, StringComparison.Ordinal)) return false;
            if (holder.TryGetProperty("resolver", out var rv) && rv.ValueKind == JsonValueKind.String) res = rv.GetString();
            if (holder.TryGetProperty("origin", out var ov) && ov.ValueKind == JsonValueKind.String) origin = ov.GetString();
            if (holder.TryGetProperty("scope", out var sv) && sv.ValueKind == JsonValueKind.String) scope = sv.GetString();
            if (holder.TryGetProperty("target", out var tv) && tv.ValueKind == JsonValueKind.String) target = tv.GetString();
            if (origin != null && !string.Equals(origin, st.Origin, StringComparison.Ordinal)) return false;
            // Pinned admitted tuple: resolver/scope/target/generation must equal admission (E05 otherwise).
            if (res != null && !string.Equals(res, st.AdmittedResolver, StringComparison.Ordinal)) return false;
            if (scope != null && !string.Equals(scope, st.AdmittedScope, StringComparison.Ordinal)) return false;
            if (target != null && !string.Equals(target, st.AdmittedTarget, StringComparison.Ordinal)) return false;
            if (holder.TryGetProperty("generation", out var gv) && gv.ValueKind == JsonValueKind.Number && gv.GetInt64() != st.AdmittedGeneration) return false;
            if (!string.Equals(req, st.AdmittedRequester, StringComparison.Ordinal)) return false;
            return true;
        }
        catch { return false; }
    }

    static string S(JsonElement e, string k) => e.GetProperty(k).GetString()!;
    static long L(JsonElement e, string k) => e.GetProperty(k).GetInt64();

    static void HandleOfferSync(Microsoft.AspNetCore.Http.HttpContext ctx, StrictResolverState st, JsonElement root, byte[] body, StrictCredential cred, string targetUri, string sigInput, string sigHdr, string exchange, long reqC, long reqX)
    {
        string digestB64 = HttpSig.DigestB64(body);
        try { StrictJson.RequireExactKeys(root, "v", "operation", "attempt"); }
        catch { SignedErrorSync(ctx, st, "E03", 400, targetUri, digestB64, sigInput, sigHdr, exchange, reqC, reqX); return; }
        var opEl = root.GetProperty("operation");
        try { StrictJson.RequireExactKeys(opEl, "id", "requester", "resolver", "origin", "scope", "target", "generation", "created", "deadline", "actionType", "action", "policy", "profile", "methods", "claims"); }
        catch { SignedErrorSync(ctx, st, "E03", 400, targetUri, digestB64, sigInput, sigHdr, exchange, reqC, reqX); return; }
        var opId = S(opEl, "id"); var attempt = root.GetProperty("attempt").GetString()!;
        try { if (StrictJson.B64uDecodeStrict(opId).Length != 32 || StrictJson.B64uDecodeStrict(attempt).Length != 32) throw new StrictJson.CanonException("d32"); }
        catch { SignedErrorSync(ctx, st, "E03", 400, targetUri, digestB64, sigInput, sigHdr, exchange, reqC, reqX); return; }
        long created = L(opEl, "created"), deadline = L(opEl, "deadline");
        var key = StrictResolverState.OpKey(cred.Principal, opId);
        long now = st.Clock.Now;
        // Existing operation: exact retry or conflict/expiry
        if (st.Operations.TryGetValue(key, out var existing))
        {
            if (existing.OfferRequestBody.AsSpan().SequenceEqual(body))
            {
                if (now >= existing.OfferUntil) { SignedErrorSync(ctx, st, "E07", 410, targetUri, digestB64, sigInput, sigHdr, exchange, reqC, reqX); return; }
                WriteSigned(ctx, st, 200, existing.OfferBody, targetUri, digestB64, sigInput, sigHdr, exchange, reqC, reqX);
                return;
            }
            // Same operation different body: check tuple ownership first (already), then conflict.
            SignedErrorSync(ctx, st, "E06", 409, targetUri, digestB64, sigInput, sigHdr, exchange, reqC, reqX); return;
        }
        // Fresh offer checks
        if (!(deadline - created > 0 && deadline - created <= 900) || !(created <= now && now < deadline))
        { SignedErrorSync(ctx, st, "E07", 410, targetUri, digestB64, sigInput, sigHdr, exchange, reqC, reqX); return; }
        if (!st.CapabilityKnown) { SignedErrorSync(ctx, st, "E09", 503, targetUri, digestB64, sigInput, sigHdr, exchange, reqC, reqX); return; }
        // Validate VIds shape minimally
        try { ValidateOperationShape(opEl); } catch { SignedErrorSync(ctx, st, "E03", 400, targetUri, digestB64, sigInput, sigHdr, exchange, reqC, reqX); return; }
        // Admitted selectors: exact policy/profile/action-type pins (unsupported -> E11).
        {
            var at = opEl.GetProperty("actionType"); var pol = opEl.GetProperty("policy"); var prof = opEl.GetProperty("profile");
            if (S(at, "id") != st.AdmittedActionTypeId || at.GetProperty("version").GetInt64() != st.AdmittedActionTypeVersion
                || S(pol, "id") != st.AdmittedPolicyId || pol.GetProperty("version").GetInt64() != st.AdmittedPolicyVersion
                || S(prof, "id") != st.AdmittedProfileId || prof.GetProperty("version").GetInt64() != st.AdmittedProfileVersion)
            { SignedErrorSync(ctx, st, "E11", 422, targetUri, digestB64, sigInput, sigHdr, exchange, reqC, reqX); return; }
            var claims = opEl.GetProperty("claims").EnumerateArray().Select(c => c.GetString()!).ToHashSet(StringComparer.Ordinal);
            if (!claims.Contains("action-reviewed") || !claims.Contains("decision-bound"))
            { SignedErrorSync(ctx, st, "E11", 422, targetUri, digestB64, sigInput, sigHdr, exchange, reqC, reqX); return; }
        }
        var opDict = StrictJson.Obj(opEl);
        var commit = StrictJson.Commitment("ohpp.strict.1.operation", StrictJson.Jcs(opDict));
        long issued = now, until = Math.Min(issued + 60, deadline);
        var refDict = new Dictionary<string, object?> {
            ["requester"] = S(opEl, "requester"), ["resolver"] = S(opEl, "resolver"), ["origin"] = S(opEl, "origin"),
            ["scope"] = S(opEl, "scope"), ["target"] = S(opEl, "target"), ["generation"] = L(opEl, "generation"),
            ["operation"] = opId, ["attempt"] = attempt };
        var methodsArr = st.OfferedMethods.Select(m => (object?)new Dictionary<string, object?> { ["id"] = m, ["version"] = 1L }).ToArray();
        var offerDict = new Dictionary<string, object?> { ["v"] = 1L, ["ref"] = refDict, ["commit"] = commit, ["issued"] = issued, ["until"] = until, ["methods"] = methodsArr };
        var offerBody = StrictJson.Jcs(offerDict);
        st.Operations[key] = new StrictResolverState.StoredOperation {
            Operation = opDict, Commit = commit, OfferRequestBody = body.ToArray(), OfferBody = offerBody,
            OfferIssued = issued, OfferUntil = until, Reservations = 1 };
        WriteSigned(ctx, st, 200, offerBody, targetUri, digestB64, sigInput, sigHdr, exchange, reqC, reqX);
    }

    static void ValidateOperationShape(JsonElement opEl)
    {
        foreach (var f in new[] { "requester", "resolver", "scope", "target" }) if (!StrictJson.IsId(S(opEl, f))) throw new StrictJson.CanonException("id");
        if (L(opEl, "generation") <= 0) throw new StrictJson.CanonException("gen");
        var at = opEl.GetProperty("actionType"); StrictJson.RequireExactKeys(at, "id", "version");
        if (!StrictJson.IsId(S(at, "id"))) throw new StrictJson.CanonException("vid");
        var pol = opEl.GetProperty("policy"); StrictJson.RequireExactKeys(pol, "id", "version");
        var prof = opEl.GetProperty("profile"); StrictJson.RequireExactKeys(prof, "id", "version");
        var methods = opEl.GetProperty("methods").EnumerateArray().ToArray();
        if (methods.Length < 1 || methods.Length > 64) throw new StrictJson.CanonException("methods");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in methods) { if (!seen.Add(S(m, "id") + ":" + m.GetProperty("version").GetInt64())) throw new StrictJson.CanonException("dup"); }
        var claims = opEl.GetProperty("claims").EnumerateArray().Select(c => c.GetString()!).ToArray();
        if (claims.Length < 1 || claims.Length > 64) throw new StrictJson.CanonException("claims");
        if (!claims.SequenceEqual(claims.OrderBy(c => c, StringComparer.Ordinal))) throw new StrictJson.CanonException("claims sorted");
        var act = StrictJson.B64uDecodeStrict(S(opEl, "action"));
        if (act.Length != 32) throw new StrictJson.CanonException("action d32");
    }

    static void HandleOpenSync(Microsoft.AspNetCore.Http.HttpContext ctx, StrictResolverState st, JsonElement root, byte[] body, StrictCredential cred, string targetUri, string digestB64, string sigInput, string sigHdr, string exchange, long reqC, long reqX)
    {
        try { StrictJson.RequireExactKeys(root, "v", "operation", "attempt", "offer", "method", "action"); }
        catch { SignedErrorSync(ctx, st, "E03", 400, targetUri, digestB64, sigInput, sigHdr, exchange, reqC, reqX); return; }
        var opEl = root.GetProperty("operation");
        var opId = S(opEl, "id"); var attempt = root.GetProperty("attempt").GetString()!;
        var key = StrictResolverState.OpKey(cred.Principal, opId);
        if (!st.Operations.TryGetValue(key, out var stored)) { SignedErrorSync(ctx, st, "E05", 404, targetUri, digestB64, sigInput, sigHdr, exchange, reqC, reqX); return; }
        // Exact Open retry (including after expiry) reads existing attempt
        if (stored.OpenBody != null && stored.OpenBody.AsSpan().SequenceEqual(body))
        {
            WriteStateSync(ctx, st, stored, targetUri, digestB64, sigInput, sigHdr, exchange, reqC, reqX);
            return;
        }
        long now = st.Clock.Now;
        if (stored.State != null) { SignedErrorSync(ctx, st, "E06", 409, targetUri, digestB64, sigInput, sigHdr, exchange, reqC, reqX); return; }
        if (now >= stored.OfferUntil) { SignedErrorSync(ctx, st, "E07", 410, targetUri, digestB64, sigInput, sigHdr, exchange, reqC, reqX); return; }
        // Offer digest must match stored offer body (E06 mismatch, E05 missing handled above)
        var offerDigest = StrictJson.Commitment("ohpp.strict.1.offer", stored.OfferBody);
        if (!string.Equals(S(root, "offer"), offerDigest, StringComparison.Ordinal)) { SignedErrorSync(ctx, st, "E06", 409, targetUri, digestB64, sigInput, sigHdr, exchange, reqC, reqX); return; }
        // Method must be offered
        var methodEl = root.GetProperty("method");
        string mid; long mver;
        try { mid = S(methodEl, "id"); mver = methodEl.GetProperty("version").GetInt64(); } catch { SignedErrorSync(ctx, st, "E03", 400, targetUri, digestB64, sigInput, sigHdr, exchange, reqC, reqX); return; }
        if (!st.OfferedMethods.Contains(mid, StringComparer.Ordinal) || mver != st.OfferedMethodVersion)
        { SignedErrorSync(ctx, st, "E11", 422, targetUri, digestB64, sigInput, sigHdr, exchange, reqC, reqX); return; }
        // Producer grant must be present/active for fixture
        if (!st.ProducerGrants.Contains("submit", StringComparer.Ordinal)) { SignedErrorSync(ctx, st, "E08", 409, targetUri, digestB64, sigInput, sigHdr, exchange, reqC, reqX); return; }
        // Action commitment before grammar (grammar owned by marker method; fixture checks commitment equality with operation)
        byte[] actionBytes;
        try { actionBytes = StrictJson.B64uDecodeStrict(S(root, "action")); if (actionBytes.Length < 1 || actionBytes.Length > 32768) throw new StrictJson.CanonException("action bound"); }
        catch { SignedErrorSync(ctx, st, "E03", 400, targetUri, digestB64, sigInput, sigHdr, exchange, reqC, reqX); return; }
        var actionCommit = StrictJson.Commitment("ohpp.strict.1.action", actionBytes);
        var storedAction = (string)stored.Operation["action"]!;
        if (!string.Equals(actionCommit, storedAction, StringComparison.Ordinal)) { SignedErrorSync(ctx, st, "E06", 409, targetUri, digestB64, sigInput, sigHdr, exchange, reqC, reqX); return; }
        // Grammar: exact marker action JCS {kind,name,value}
        try { StrictMarkerMethod.ValidateMarkerAction(actionBytes); }
        catch { SignedErrorSync(ctx, st, "E03", 400, targetUri, digestB64, sigInput, sigHdr, exchange, reqC, reqX); return; }
        // Commit Open before snapshot
        long opened = now;
        long deadline = (long)stored.Operation["deadline"]!;
        long until = Math.Min(opened + 300, deadline);
        var openIdentity = StrictJson.Commitment("ohpp.strict.1.open", body);
        var refDict = BuildRef(stored, attempt);
        var bindingPre = new Dictionary<string, object?> { ["v"] = 1L, ["ref"] = refDict, ["commit"] = stored.Commit, ["offer"] = offerDigest, ["open"] = openIdentity, ["method"] = new Dictionary<string, object?> { ["id"] = mid, ["version"] = mver }, ["opened"] = opened, ["until"] = until };
        var binding = StrictJson.Commitment("ohpp.strict.1.binding", StrictJson.Jcs(bindingPre));
        stored.OpenBody = body.ToArray(); stored.AttemptId = attempt; stored.MethodId = mid; stored.MethodVersion = (int)mver; stored.ProducerKid = StrictMarkerMethod.ProducerKid;
        stored.Binding = binding; stored.Opened = opened; stored.Until = until; stored.State = "pending";
        WriteStateSync(ctx, st, stored, targetUri, digestB64, sigInput, sigHdr, exchange, reqC, reqX);
    }

    static Dictionary<string, object?> BuildRef(StrictResolverState.StoredOperation stored, string attempt)
        => new() { ["requester"] = (string)stored.Operation["requester"]!, ["resolver"] = (string)stored.Operation["resolver"]!, ["origin"] = (string)stored.Operation["origin"]!, ["scope"] = (string)stored.Operation["scope"]!, ["target"] = (string)stored.Operation["target"]!, ["generation"] = (long)stored.Operation["generation"]!, ["operation"] = (string)stored.Operation["id"]!, ["attempt"] = attempt };

    static void WriteStateSync(Microsoft.AspNetCore.Http.HttpContext ctx, StrictResolverState st, StrictResolverState.StoredOperation stored, string targetUri, string reqDigest, string sigInput, string sigHdr, string exchange, long reqC, long reqX)
    {
        long now = st.Clock.Now;
        // Logical expiry
        string state = stored.State!;
        long closed = stored.Closed;
        if (state == "pending" && now >= stored.Until) { state = "expired"; closed = stored.Until; }
        // Pending signing deadline (ST-10): sign only strictly before until
        long respC = now;
        long respX = Math.Min(respC + 60, reqX);
        if (state == "pending" && respC >= stored.Until)
        { SignedErrorSync(ctx, st, "E09", 503, targetUri, reqDigest, sigInput, sigHdr, exchange, reqC, reqX); return; }
        if (respX <= respC) respX = respC + 1;
        var refDict = BuildRef(stored, stored.AttemptId!);
        var d = new Dictionary<string, object?> { ["v"] = 1L, ["ref"] = refDict, ["commit"] = stored.Commit, ["binding"] = stored.Binding!, ["method"] = new Dictionary<string, object?> { ["id"] = stored.MethodId!, ["version"] = (long)stored.MethodVersion }, ["opened"] = stored.Opened, ["until"] = stored.Until, ["state"] = state };
        if (state is "expired" or "cancelled") d["closed"] = closed;
        if (state == "recorded")
        {
            d["closed"] = stored.Closed; d["decision"] = stored.Decision!;
            d["proof"] = StrictJson.B64uEncode(stored.ProofBytes!); d["proofCommit"] = stored.ProofCommit!;
        }
        var body = StrictJson.Jcs(d);
        WriteSigned(ctx, st, 200, body, targetUri, reqDigest, sigInput, sigHdr, exchange, reqC, reqX, respC, respX);
    }

    static void HandleReadSync(Microsoft.AspNetCore.Http.HttpContext ctx, StrictResolverState st, JsonElement root, StrictCredential cred, string targetUri, string digestB64, string sigInput, string sigHdr, string exchange, long reqC, long reqX, bool cancel)
    {
        try { StrictJson.RequireExactKeys(root, "v", "ref", "commit"); }
        catch { SignedErrorSync(ctx, st, "E03", 400, targetUri, digestB64, sigInput, sigHdr, exchange, reqC, reqX); return; }
        var refEl = root.GetProperty("ref");
        try { StrictJson.RequireExactKeys(refEl, "requester", "resolver", "origin", "scope", "target", "generation", "operation", "attempt"); }
        catch { SignedErrorSync(ctx, st, "E03", 400, targetUri, digestB64, sigInput, sigHdr, exchange, reqC, reqX); return; }
        var opId = S(refEl, "operation"); var attempt = S(refEl, "attempt");
        var key = StrictResolverState.OpKey(cred.Principal, opId);
        if (!st.Operations.TryGetValue(key, out var stored)) { SignedErrorSync(ctx, st, "E05", 404, targetUri, digestB64, sigInput, sigHdr, exchange, reqC, reqX); return; }
        if (!string.Equals(S(root, "commit"), stored.Commit, StringComparison.Ordinal)) { SignedErrorSync(ctx, st, "E06", 409, targetUri, digestB64, sigInput, sigHdr, exchange, reqC, reqX); return; }
        if (stored.OpenBody == null || !string.Equals(stored.AttemptId, attempt, StringComparison.Ordinal)) { SignedErrorSync(ctx, st, "E05", 404, targetUri, digestB64, sigInput, sigHdr, exchange, reqC, reqX); return; }
        if (cancel && stored.State == "pending" && st.Clock.Now < stored.Until)
        {
            stored.State = "cancelled"; stored.Closed = st.Clock.Now;
        }
        WriteStateSync(ctx, st, stored, targetUri, digestB64, sigInput, sigHdr, exchange, reqC, reqX);
    }

    // ---- provider submission: Resolver resolves pinned producer key/principal itself ----
    public static string SubmitProof(StrictResolverState st, byte[] proofBytes)
    {
        lock (st.Gate)
        {
            var parsed = StrictMarkerMethod.ParseProof(proofBytes);
            if (parsed == null) return "E06";
            // Authenticated submitter relationship: proof kid must resolve in Resolver-owned
            // producer configuration to the pinned principal with submit grant. Caller
            // supplies bytes only; key/principal are never caller-supplied.
            var kid = StrictMarkerMethod.ProofKidOrNull(proofBytes);
            if (kid == null) return "E06";
            if (!st.ProducerKeys.TryGetValue(kid, out var pinnedPub)) return "E06";
            if (!string.Equals(kid, StrictMarkerMethod.ProducerKid, StringComparison.Ordinal)) return "E06";
            if (!string.Equals(st.ProducerPrincipal, StrictMarkerMethod.ProducerPrincipal, StringComparison.Ordinal)) return "E08";
            var binding = (string)parsed["binding"]!;
            StrictResolverState.StoredOperation? stored = null;
            foreach (var s in st.Operations.Values) if (s.Binding == binding) { stored = s; break; }
            if (stored == null) return "E05";
            // Attempt must be pinned to this producer (assignment recorded at Open).
            if (stored.ProducerKid != null && !string.Equals(stored.ProducerKid, kid, StringComparison.Ordinal)) return "E05";
            if (stored.State == "recorded")
            {
                // Duplicate branch scoped to the pinned producer: verify cryptographically
                // under the pinned key before acknowledging an exact duplicate.
                var dupVerdict = StrictMarkerMethod.VerifyProofForResolver(st, stored, proofBytes, pinnedPub);
                if (dupVerdict != "ok") return dupVerdict;
                if (stored.ProofBytes != null && stored.ProofBytes.AsSpan().SequenceEqual(proofBytes)) return "recorded";
                return "E06";
            }
            if (stored.State == "cancelled") return "E10";
            long now = st.Clock.Now;
            if (now >= stored.Until || stored.State != "pending") return stored.State == "pending" ? "E07" : "E10";
            if (!st.ProducerGrants.Contains("submit", StringComparer.Ordinal)) return "E08";
            var verdict = StrictMarkerMethod.VerifyProofForResolver(st, stored, proofBytes, pinnedPub);
            if (verdict != "ok") return verdict;
            var decision = (string)parsed["decision"]!;
            stored.State = "recorded"; stored.Decision = decision; stored.ProofBytes = proofBytes.ToArray();
            stored.ProofCommit = StrictJson.Commitment("ohpp.strict.1.proof", proofBytes);
            stored.Closed = now; stored.ProducerKid = kid;
            return "recorded";
        }
    }

    static bool TryParseSigInput(string s, out long created, out long expires, out string keyid, out string tag, out string alg)
    {
        created = expires = 0; keyid = ""; tag = ""; alg = "";
        try
        {
            // ohpp=("@method" ...);created=C;expires=X;keyid="K";alg="ed25519";tag="..."
            var parts = s.Split(';');
            foreach (var part in parts)
            {
                var t = part.Trim();
                if (t.StartsWith("created=", StringComparison.Ordinal)) created = long.Parse(t["created=".Length..]);
                else if (t.StartsWith("expires=", StringComparison.Ordinal)) expires = long.Parse(t["expires=".Length..]);
                else if (t.StartsWith("keyid=", StringComparison.Ordinal)) keyid = t["keyid=".Length..].Trim('"');
                else if (t.StartsWith("alg=", StringComparison.Ordinal)) alg = t["alg=".Length..].Trim('"');
                else if (t.StartsWith("tag=", StringComparison.Ordinal)) tag = t["tag=".Length..].Trim('"');
            }
            return created > 0 && expires > 0 && keyid.Length > 0;
        }
        catch { return false; }
    }

    static string ExtractSigValue(string sigHdr)
    {
        // ohpp=:BASE64:
        var i = sigHdr.IndexOf(':'); var j = sigHdr.LastIndexOf(':');
        if (i < 0 || j <= i) throw new FormatException("sig");
        return sigHdr.Substring(i + 1, j - i - 1);
    }

    static System.Threading.Tasks.Task Empty(Microsoft.AspNetCore.Http.HttpContext ctx, int status)
    { ctx.Response.StatusCode = status; ctx.Response.ContentLength = 0; return System.Threading.Tasks.Task.CompletedTask; }

    static async System.Threading.Tasks.Task SignedError(Microsoft.AspNetCore.Http.HttpContext ctx, StrictResolverState st, string code, int http, string targetUri, string reqDigest, string sigInput, string sigHdr, string exchange, long reqC, long reqX)
    {
        var body = StrictJson.Jcs(new Dictionary<string, object?> { ["v"] = 1L, ["code"] = code });
        WriteSigned(ctx, st, http, body, targetUri, reqDigest, sigInput, sigHdr, exchange, reqC, reqX);
        await System.Threading.Tasks.Task.CompletedTask;
    }

    static void SignedErrorSync(Microsoft.AspNetCore.Http.HttpContext ctx, StrictResolverState st, string code, int http, string targetUri, string reqDigest, string sigInput, string sigHdr, string exchange, long reqC, long reqX)
    {
        var body = StrictJson.Jcs(new Dictionary<string, object?> { ["v"] = 1L, ["code"] = code });
        WriteSigned(ctx, st, http, body, targetUri, reqDigest, sigInput, sigHdr, exchange, reqC, reqX);
    }

    static void WriteSigned(Microsoft.AspNetCore.Http.HttpContext ctx, StrictResolverState st, int status, byte[] body, string targetUri, string reqDigestB64, string reqSigInput, string reqSigHdr, string exchange, long reqC, long reqX, long? respC = null, long? respX = null)
    {
        long c = respC ?? st.Clock.Now;
        long x = respX ?? Math.Min(c + 60, reqX);
        if (x <= c) x = c + 1;
        if (c < reqC) c = reqC;
        if (x > reqX) x = reqX;
        var respDigest = HttpSig.DigestB64(body);
        var respBase = HttpSig.ResponseBase(status, "POST", targetUri, reqDigestB64, respDigest, reqSigInput, reqSigHdr, exchange, c, x, st.ResponseKid);
        var sig = StrictEd25519.Sign(st.ResponsePriv, Encoding.UTF8.GetBytes(respBase));
        var sigInputVal = HttpSig.ResponseSigInput(c, x, st.ResponseKid);
        ctx.Response.StatusCode = status;
        ctx.Response.Headers["Content-Type"] = "application/json";
        ctx.Response.Headers["Content-Digest"] = $"sha-256=:{respDigest}:";
        ctx.Response.Headers["Cache-Control"] = "no-store";
        ctx.Response.Headers["Signature-Input"] = sigInputVal;
        ctx.Response.Headers["Signature"] = HttpSig.CanonicalSignatureField(sig);
        ctx.Response.Body.WriteAsync(body, 0, body.Length).GetAwaiter().GetResult();
    }
}
