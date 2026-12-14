using System.Security.Cryptography;
using System.Text;

namespace Bank.Domain.StrictLab;

/// <summary>Domain-level encoding/commitment primitives shared by the
/// Services codec and the Infrastructure custody participant. Layering:
/// Infrastructure references Domain only, never Services.</summary>
public static class StrictLabEncoding
{
    public static string B64(ReadOnlySpan<byte> bytes) =>
        Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    public static byte[]? DecodeB64(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length % 4 == 1) return null;
        foreach (var c in value)
            if (!(c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_')) return null;
        var padded = value.Replace('-', '+').Replace('_', '/');
        padded += (value.Length % 4) switch { 2 => "==", 3 => "=", _ => "" };
        byte[] decoded;
        try { decoded = Convert.FromBase64String(padded); }
        catch (FormatException) { return null; }
        return string.Equals(B64(decoded), value, StringComparison.Ordinal) ? decoded : null;
    }

    public static string Commitment(string domain, ReadOnlySpan<byte> bytes)
    {
        var frame = "{\"data\":\"" + B64(bytes) + "\",\"domain\":\"" + domain + "\"}";
        return B64(SHA256.HashData(Encoding.UTF8.GetBytes(frame)));
    }
}

/// <summary>Closed compact-JWS ES256 verification shared verbatim by the
/// Services codec (fresh issuance) and the Infrastructure custody
/// verifier (recovery): exact header shape/kinds, canonical segments,
/// lab bounds, pinned point. No header substring acceptance.</summary>
public static class StrictLabClosedVerifier
{
    public enum Check { Pass, Invalid, Indeterminate }

    public static Check Verify(string token, string expectedKid, string expectedTyp, string pinnedPointB64Url, int maxTokenBytes, int maxPayloadBytes)
    {
        if (string.IsNullOrEmpty(token) || System.Text.Encoding.ASCII.GetByteCount(token) > maxTokenBytes) return Check.Invalid;
        foreach (var c in token) if (c > 0x7F) return Check.Invalid;
        var segments = token.Split('.');
        if (segments.Length != 3) return Check.Invalid;
        var headerBytes = StrictLabEncoding.DecodeB64(segments[0]);
        var payloadBytes = StrictLabEncoding.DecodeB64(segments[1]);
        var signature = StrictLabEncoding.DecodeB64(segments[2]);
        if (headerBytes is null || headerBytes.Length > 512) return Check.Invalid;
        if (payloadBytes is null || payloadBytes.Length > maxPayloadBytes) return Check.Invalid;
        if (signature is null || signature.Length != 64) return Check.Invalid;
        // Canonical header/payload bytes (ordinal re-emission equals input).
        if (!IsCanonical(headerBytes) || !IsCanonical(payloadBytes)) return Check.Invalid;
        using var headerDoc = System.Text.Json.JsonDocument.Parse(headerBytes);
        var h = headerDoc.RootElement;
        if (h.ValueKind != System.Text.Json.JsonValueKind.Object || h.EnumerateObject().Count() != 3) return Check.Invalid;
        if (!h.TryGetProperty("alg", out var alg) || alg.ValueKind != System.Text.Json.JsonValueKind.String || alg.GetString() != "ES256") return Check.Invalid;
        if (!h.TryGetProperty("kid", out var kid) || kid.ValueKind != System.Text.Json.JsonValueKind.String || kid.GetString() != expectedKid) return Check.Invalid;
        if (!h.TryGetProperty("typ", out var typ) || typ.ValueKind != System.Text.Json.JsonValueKind.String || typ.GetString() != expectedTyp) return Check.Invalid;
        var point = StrictLabEncoding.DecodeB64(pinnedPointB64Url);
        if (point is not { Length: 65 } || point[0] != 0x04) return Check.Indeterminate;
        try
        {
            using var ecdsa = System.Security.Cryptography.ECDsa.Create();
            ecdsa.ImportParameters(new System.Security.Cryptography.ECParameters
            {
                Curve = System.Security.Cryptography.ECCurve.NamedCurves.nistP256,
                Q = new System.Security.Cryptography.ECPoint { X = point.AsSpan(1, 32).ToArray(), Y = point.AsSpan(33, 32).ToArray() }
            });
            var verified = ecdsa.VerifyData(
                System.Text.Encoding.ASCII.GetBytes(segments[0] + "." + segments[1]),
                StrictLabDer.ToDer(signature), System.Security.Cryptography.HashAlgorithmName.SHA256,
                System.Security.Cryptography.DSASignatureFormat.Rfc3279DerSequence);
            return verified ? Check.Pass : Check.Invalid;
        }
        catch (System.Security.Cryptography.CryptographicException) { return Check.Invalid; }
    }

    private static bool IsCanonical(byte[] bytes)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(bytes, new System.Text.Json.JsonDocumentOptions { MaxDepth = 16 });
            if (!WithinFramingBounds(doc.RootElement, 1)) return false;
            using var ms = new System.IO.MemoryStream();
            using (var w = new System.Text.Json.Utf8JsonWriter(ms, new System.Text.Json.JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            {
                if (!Write(w, doc.RootElement)) return false;
            }
            return ms.ToArray().AsSpan().SequenceEqual(bytes);
        }
        catch { return false; }
    }

    private static bool WithinFramingBounds(System.Text.Json.JsonElement el, int depth)
    {
        if (depth > 16) return false;
        switch (el.ValueKind)
        {
            case System.Text.Json.JsonValueKind.Object:
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var prop in el.EnumerateObject())
                {
                    if (!seen.Add(prop.Name)) return false;
                    if (!WithinFramingBounds(prop.Value, depth + 1)) return false;
                }
                return true;
            case System.Text.Json.JsonValueKind.Array:
                if (el.GetArrayLength() > 16) return false;
                foreach (var item in el.EnumerateArray())
                    if (!WithinFramingBounds(item, depth + 1)) return false;
                return true;
            default: return true;
        }
    }

    private static bool Write(System.Text.Json.Utf8JsonWriter w, System.Text.Json.JsonElement el)
    {
        switch (el.ValueKind)
        {
            case System.Text.Json.JsonValueKind.Object:
                w.WriteStartObject();
                foreach (var prop in el.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    w.WritePropertyName(prop.Name);
                    if (!Write(w, prop.Value)) return false;
                }
                w.WriteEndObject();
                return true;
            case System.Text.Json.JsonValueKind.Array:
                w.WriteStartArray();
                foreach (var item in el.EnumerateArray()) if (!Write(w, item)) return false;
                w.WriteEndArray();
                return true;
            case System.Text.Json.JsonValueKind.String:
                w.WriteStringValue(el.GetString());
                return true;
            case System.Text.Json.JsonValueKind.Number:
                var raw = el.GetRawText();
                foreach (var c in raw) if (c is not (>= '0' and <= '9')) return false;
                if (!long.TryParse(raw, out var n) || n < 0 || n > 9007199254740991L) return false;
                w.WriteNumberValue(n);
                return true;
            default: return false;
        }
    }
}

public static class StrictLabDer
{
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
}
