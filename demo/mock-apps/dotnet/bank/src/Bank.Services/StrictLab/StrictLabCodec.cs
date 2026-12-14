using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Bank.Domain.StrictLab;

namespace Bank.Services.StrictLab;

/// <summary>
/// Exact v5 lab codecs for the first Bank slice. Input-parametric only:
/// no fixture context, no trust anchor, no verdict. Canonical JCS with
/// ordinal member order, unsigned safe integers only in closed v1 shapes,
/// duplicate-member and noncanonical rejection, domain-separated
/// commitments C(domain, bytes), and P-256 ES256 verification over the
/// exact received signing input.
/// </summary>
public static class StrictLabCodec
{
    public const long MaxSafeInteger = 9007199254740991L;
    public const int MaxTokenAsciiBytes = 24 * 1024;
    public const int MaxLabTokenAsciiBytes = 8192;
    public const int MaxHeaderDecodedBytes = 512;
    public const int MaxPayloadDecodedBytes = 16 * 1024;
    public const int MaxLabPayloadDecodedBytes = 5120;
    public const int MaxJsonDepth = 16;
    public const int MaxArrayCount = 16;

    public static readonly string[] LabRequiredClaims =
        { "exact-action-signature", "synthetic-attempt-binding" };

    // ---------- base64url / points ----------
    public static string B64(ReadOnlySpan<byte> bytes) =>
        Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    public static byte[]? DecodeB64(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length % 4 == 1) return null;
        foreach (var c in value)
            if (!(c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_')) return null;
        var padded = value.Replace('-', '+').Replace('_', '/');
        padded += (value.Length % 4) switch { 2 => "==", 3 => "=", _ => "" };
        try { var bytes = Convert.FromBase64String(padded); }
        catch (FormatException) { return null; }
        var decoded = Convert.FromBase64String(padded);
        return string.Equals(B64(decoded), value, StringComparison.Ordinal) ? decoded : null;
    }

    public static bool IsD32(string value) => DecodeB64(value) is { Length: 32 };
    public static bool IsNonce(string value) => DecodeB64(value) is { Length: 32 };

    public static bool IsPoint(byte[]? bytes) =>
        bytes is { Length: 65 } && bytes[0] == 0x04 && IsOnCurve(bytes);

    private static bool IsOnCurve(byte[] point)
    {
        try
        {
            using var ecdsa = ECDsa.Create();
            var parameters = new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = point.AsSpan(1, 32).ToArray(), Y = point.AsSpan(33, 32).ToArray() }
            };
            ecdsa.ImportParameters(parameters);
            return true;
        }
        catch (CryptographicException) { return false; }
    }

    // ---------- JCS ----------
    /// <summary>Canonicalize parsed JSON to JCS ordinal order. Numbers are
    /// re-emitted from their unsigned-safe integer value; fractional,
    /// exponent, signed and oversize lexemes fail via TryGetUInt64 +
    /// raw-text check in the closed-shape readers. Here booleans/null are
    /// rejected outright: strict v1 owns only objects/arrays/strings/uints.</summary>
    public static byte[]? Canonicalize(byte[] input)
    {
        if (input.Length == 0 || input.Length > 384 * 1024) return null;
        JsonDocument doc;
        try { doc = JsonDocument.Parse(input, new JsonDocumentOptions { MaxDepth = MaxJsonDepth }); }
        catch (JsonException) { return null; }
        using (doc)
        {
            if (!HasNoDuplicates(doc.RootElement, 1) || !WithinBounds(doc.RootElement, 1)) return null;
            using var ms = new MemoryStream();
            using var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            if (!WriteCanonical(w, doc.RootElement)) return null;
            w.Flush();
            return ms.ToArray();
        }
    }

    private static bool HasNoDuplicates(JsonElement el, int depth)
    {
        if (depth > MaxJsonDepth) return false;
        switch (el.ValueKind)
        {
            case JsonValueKind.Object:
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var p in el.EnumerateObject())
                {
                    if (!seen.Add(p.Name)) return false;
                    if (!HasNoDuplicates(p.Value, depth + 1)) return false;
                }
                return true;
            case JsonValueKind.Array:
                if (el.GetArrayLength() > MaxArrayCount) return false;
                foreach (var item in el.EnumerateArray())
                    if (!HasNoDuplicates(item, depth + 1)) return false;
                return true;
            default: return true;
        }
    }

    private static bool WithinBounds(JsonElement el, int depth)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var p in el.EnumerateObject())
                    if (!WithinBounds(p.Value, depth + 1)) return false;
                return true;
            case JsonValueKind.Array:
                foreach (var item in el.EnumerateArray())
                    if (!WithinBounds(item, depth + 1)) return false;
                return true;
            case JsonValueKind.Number:
                return TryUnsignedSafe(el, out _);
            case JsonValueKind.String:
                return true;
            default: return false; // true/false/null rejected in strict v1
        }
    }

    public static bool TryUnsignedSafe(JsonElement el, out long value)
    {
        value = 0;
        if (el.ValueKind != JsonValueKind.Number) return false;
        var raw = el.GetRawText();
        if (raw.Length == 0 || raw[0] is '-' or '0' && raw.Length > 1) return false;
        foreach (var c in raw) if (c is not (>= '0' and <= '9')) return false;
        if (!long.TryParse(raw, out var parsed) || parsed < 0 || parsed > MaxSafeInteger) return false;
        value = parsed;
        return true;
    }

    private static bool WriteCanonical(Utf8JsonWriter w, JsonElement el)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.Object:
                w.WriteStartObject();
                foreach (var p in el.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    w.WritePropertyName(p.Name);
                    if (!WriteCanonical(w, p.Value)) return false;
                }
                w.WriteEndObject();
                return true;
            case JsonValueKind.Array:
                w.WriteStartArray();
                foreach (var item in el.EnumerateArray())
                    if (!WriteCanonical(w, item)) return false;
                w.WriteEndArray();
                return true;
            case JsonValueKind.String:
                w.WriteStringValue(el.GetString());
                return true;
            case JsonValueKind.Number:
                if (!TryUnsignedSafe(el, out var n)) return false;
                w.WriteNumberValue(n);
                return true;
            default: return false;
        }
    }

    /// <summary>JCS bytes for a parsed element (assumed closed-shape valid).</summary>
    public static byte[] Jcs(JsonElement el)
    {
        using var ms = new MemoryStream();
        using var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        WriteCanonical(w, el);
        w.Flush();
        return ms.ToArray();
    }

    // ---------- commitments ----------
    /// <summary>C(domain, bytes) = B64(SHA256(UTF8 JCS {data:B64(bytes),domain})).</summary>
    public static string Commitment(string domain, ReadOnlySpan<byte> bytes)
    {
        var frame = "{\"data\":\"" + B64(bytes) + "\",\"domain\":\"" + domain + "\"}";
        return B64(SHA256.HashData(Encoding.UTF8.GetBytes(frame)));
    }

    public static string CommitmentOfJcs(string domain, byte[] jcsBytes) => Commitment(domain, jcsBytes);

    // ---------- ES256 ----------
    public enum TokenCheck { Pass, Invalid, Indeterminate }

    public static TokenCheck VerifyEs256(string token, string expectedKid, string expectedTyp, string pinnedPointB64Url, int maxTokenBytes, int maxPayloadBytes)
    {
        // SAME closed validator as custody recovery (Domain): exact
        // header kinds/shape, canonical segments, caller-supplied lab
        // bounds, independently pinned point.
        var check = StrictLabClosedVerifier.Verify(token, expectedKid, expectedTyp, pinnedPointB64Url, maxTokenBytes, maxPayloadBytes);
        return check switch
        {
            StrictLabClosedVerifier.Check.Pass => TokenCheck.Pass,
            StrictLabClosedVerifier.Check.Indeterminate => TokenCheck.Indeterminate,
            _ => TokenCheck.Invalid,
        };
    }

    public static byte[] ToDer(byte[] raw64)
    {
        if (raw64.Length != 64) throw new ArgumentException("raw64");
        static byte[] IntBytes(ReadOnlySpan<byte> value)
        {
            var start = 0;
            while (start < value.Length - 1 && value[start] == 0) start++;
            var body = value[start..];
            var pad = body[0] >= 0x80;
            var result = new byte[2 + (pad ? 1 : 0) + body.Length];
            result[0] = 0x02;
            result[1] = (byte)((pad ? 1 : 0) + body.Length);
            var offset = 2;
            if (pad) result[offset++] = 0;
            body.CopyTo(result.AsSpan(offset));
            return result;
        }
        var r = IntBytes(raw64.AsSpan(0, 32));
        var s = IntBytes(raw64.AsSpan(32, 32));
        var der = new byte[2 + r.Length + s.Length];
        der[0] = 0x30;
        der[1] = (byte)(r.Length + s.Length);
        r.CopyTo(der.AsSpan(2));
        s.CopyTo(der.AsSpan(2 + r.Length));
        return der;
    }

    public static string SignCompact(string headerJson, string payloadJson, byte[] rawSignature64)
    {
        var h = B64(Encoding.UTF8.GetBytes(headerJson));
        var p = B64(Encoding.UTF8.GetBytes(payloadJson));
        return h + "." + p + "." + B64(rawSignature64);
    }

    // ---------- primitive validators ----------
    public static bool IsId(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 128) return false;
        if (!IsAlnum(value[0])) return false;
        foreach (var c in value) if (!(IsAlnum(c) || c is '.' or '_' or '-')) return false;
        return true;
    }

    public static bool IsText(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 128) return false;
        if (value[0] == ' ' || value[^1] == ' ') return false;
        foreach (var c in value)
        {
            if (c < 0x20 || c > 0x7E || c is '<' or '>' or '&') return false;
        }
        return true;
    }

    public static bool IsOrigin(string? value)
    {
        if (string.IsNullOrEmpty(value) || !value.StartsWith("https://", StringComparison.Ordinal)) return false;
        var host = value[8..];
        if (host.Length == 0 || host.Length > 253 || host.Contains(':') || host.Contains('/') || host.Contains('@')) return false;
        if (host.EndsWith('.')) return false;
        var labels = host.Split('.');
        if (labels.Length < 2) return false;
        foreach (var label in labels)
        {
            if (label.Length is < 1 or > 63) return false;
            if (!IsAlnum(label[0]) || !IsAlnum(label[^1])) return false;
            foreach (var c in label) if (!(IsAlnum(c) || c == '-')) return false;
            if (c_is_upper(label)) return false;
        }
        return true;
    }

    private static bool c_is_upper(string s) => s.Any(c => c is >= 'A' and <= 'Z');
    private static bool IsAlnum(char c) => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9';

    public static string? GetString(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;

    public static bool TryGetUInt(JsonElement obj, string name, out long value)
    {
        value = 0;
        return obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) && TryUnsignedSafe(v, out value);
    }

    public static bool ExactKeys(JsonElement obj, params string[] expected)
    {
        if (obj.ValueKind != JsonValueKind.Object) return false;
        var names = obj.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        var exp = expected.OrderBy(n => n, StringComparer.Ordinal).ToArray();
        return names.SequenceEqual(exp);
    }
}
