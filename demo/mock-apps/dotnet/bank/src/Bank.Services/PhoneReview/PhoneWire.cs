using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Bank.Domain.PhoneReview;
using OHPP.Protocol.Strict;

namespace Bank.Services.PhoneReview;

internal sealed class PhoneRefusal(string error) : Exception
{
    public string Error => error;
}

// Restricted v5 JCS subset. Every signed value is rebuilt from closed fields
// and compared to the original. The original is always the signature input.
internal static class PhoneWire
{
    internal const long Max = 9007199254740991;
    private static readonly JsonSerializerOptions Names = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    internal static void Check([DoesNotReturnIf(false)] bool condition, string error = "unavailable")
    {
        if (!condition) throw new PhoneRefusal(error);
    }
    internal static bool Id(string s) => s is { Length: > 0 and <= 128 } && char.IsAsciiLetterOrDigit(s[0])
        && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
    internal static bool Text(string s) => s is { Length: > 0 and <= 128 } && s == s.Trim()
        && s.All(c => c is >= ' ' and <= '~' and not '<' and not '>' and not '&');
    internal static bool Origin(string s)
    {
        if (!s.StartsWith("https://", StringComparison.Ordinal)) return false;
        var host = s[8..];
        var labels = host.Split('.');
        return host.Length <= 253 && labels.Length >= 2 && !System.Net.IPAddress.TryParse(host, out _)
            && labels.All(l => l.Length is > 0 and <= 63 && l[0] != '-' && l[^1] != '-'
                && l.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-'));
    }
    internal static string B64(ReadOnlySpan<byte> bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+','-').Replace('/','_');
    internal static byte[] Decode(string value, int max, int min = 1)
    {
        Check(value.Length <= (max * 4 + 2) / 3 && value.Length % 4 != 1, "invalid");
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(value.Replace('-', '+').Replace('_','/') + new string('=', (4 - value.Length % 4) % 4));
        }
        catch (FormatException) { throw new PhoneRefusal("invalid"); }
        Check(bytes.Length >= min && bytes.Length <= max && B64(bytes) == value, "invalid");
        return bytes;
    }
    internal static void D32(string s) => Decode(s, 32, 32);
    internal static string C(string kind, byte[] bytes) => StrictSigningBase.Commitment("ohpp.pc1." + kind, bytes);
    internal static string C(string kind, string token) => C(kind, Encoding.ASCII.GetBytes(token));
    internal static PhoneRef Reference(string kind, string id, byte[] original) => new(id, C("record." + kind, original));
    internal static byte[] Json(object value)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            Write(writer, JsonSerializer.SerializeToElement(value, Names), 0);
        return stream.ToArray();
    }

    private static void Write(Utf8JsonWriter writer, JsonElement node, int depth)
    {
        Check(depth <= 16, "invalid");
        switch (node.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var pair in node.EnumerateObject().OrderBy(x => x.Name, StringComparer.Ordinal))
                {
                    Check(seen.Add(pair.Name), "invalid");
                    writer.WritePropertyName(pair.Name);
                    Write(writer, pair.Value, depth + 1);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                Check(node.GetArrayLength() <= 16, "invalid");
                writer.WriteStartArray();
                foreach (var item in node.EnumerateArray()) Write(writer, item, depth + 1);
                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                writer.WriteStringValue(node.GetString());
                break;
            case JsonValueKind.Number:
                Check(node.TryGetInt64(out var n) && n is >= 0 and <= Max, "invalid");
                writer.WriteNumberValue(n);
                break;
            default: throw new PhoneRefusal("invalid");
        }
    }
    internal static void Equal(byte[] bytes, object expected, string error = "invalid")
        => Check(bytes.AsSpan().SequenceEqual(Json(expected)), error);

    internal static JsonElement Parse(byte[] original, bool versioned = true)
    {
        var root = JsonSerializer.Deserialize<JsonElement>(original, new JsonSerializerOptions { MaxDepth = 16 });
        Check(root.ValueKind == JsonValueKind.Object, "invalid");
        Equal(original, root);
        if (versioned)
        {
            var field = root.GetProperty("v");
            Check(field.ValueKind == JsonValueKind.Number, "invalid");
            var version = field.GetInt64();
            Check(version > 0, "invalid");
            Check(version == 1, "unsupported");
        }
        return root;
    }
    internal static string Field(JsonElement value, string name)
    {
        Check(value.ValueKind == JsonValueKind.Object, "invalid");
        var field = value.GetProperty(name);
        Check(field.ValueKind == JsonValueKind.String, "invalid");
        return field.GetString()!;
    }

    internal static ECDsa Point(string point)
    {
        var raw = Decode(point, 65, 65);
        Check(raw[0] == 4, "invalid");
        try
        {
            return ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = raw[1..33], Y = raw[33..] } });
        }
        catch (CryptographicException) { throw new PhoneRefusal("invalid"); }
    }

    private static byte[] Header(string kid, string kind) => Json(new { alg = "ES256", kid, typ = "ohpp.pc1." + kind });
    internal static JsonElement Verify(string token, string kid, string point, string kind)
    {
        Check(token.Length <= 24576 && token.All(char.IsAscii), "invalid");
        var parts = token.Split('.');
        Check(parts.Length == 3 && Decode(parts[0], 512).AsSpan().SequenceEqual(Header(kid, kind)), "invalid");
        var payload = Parse(Decode(parts[1], 16384));
        var signature = Decode(parts[2], 64, 64);
        using var publicKey = Point(point);
        Check(publicKey.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), signature,
            HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation), "invalid");
        return payload;
    }

    internal static string Issue(IPhoneTransaction tx, PhoneKey key, string kind, object payload)
    {
        var body = Json(payload);
        var input = B64(Header(key.Kid, kind)) + "." + B64(body);
        var signature = tx.Sign(key, Encoding.ASCII.GetBytes(input));
        Check(signature.Length == 64);
        var token = input + "." + B64(signature);
        try { Equal(body, Verify(token, key.Kid, key.Point, kind)); }
        catch (PhoneRefusal) { throw new PhoneRefusal("unavailable"); }
        return token;
    }
}
