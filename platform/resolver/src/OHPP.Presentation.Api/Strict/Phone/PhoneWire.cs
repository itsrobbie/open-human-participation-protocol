using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using OHPP.Protocol.Strict;

namespace OHPP.Presentation.Api.Strict.Phone;

internal sealed class PhoneFailure(int status) : Exception
{
    internal int Status => status;
}

internal static class PhoneWire
{
    internal const long Max = 9007199254740991;
    private static readonly JsonSerializerOptions Options = new() { MaxDepth = 16, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    internal static void Require([DoesNotReturnIf(false)] bool condition, int status = 400)
    {
        if (!condition) throw new PhoneFailure(status);
    }

    internal static bool Id(string s) => s is { Length: > 0 and <= 128 } && char.IsAsciiLetterOrDigit(s[0])
        && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');
    internal static string Field(JsonElement obj, string key) => obj.GetProperty(key).GetString() ?? throw new PhoneFailure(400);
    internal static string C(string domain, byte[] original) => StrictSigningBase.Commitment("ohpp.pc1." + domain, original);
    internal static string C(string domain, string token) => C(domain, Encoding.ASCII.GetBytes(token));

    private static string B64(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+','-').Replace('/','_');
    internal static byte[] Decode(string value, int cap, int min = 1)
    {
        Require(value.Length <= (cap * 4 + 2) / 3 && value.Length % 4 != 1);
        var raw = Convert.FromBase64String(value.Replace('-','+').Replace('_','/') + new string('=', (4 - value.Length % 4) % 4));
        Require(raw.Length >= min && raw.Length <= cap && B64(raw) == value);
        return raw;
    }

    // Closed ASCII JCS subset. Rebuilding is only for comparison and fresh output.
    internal static byte[] Json(object value)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            Write(writer, JsonSerializer.SerializeToElement(value, Options));
        return stream.ToArray();
    }

    private static void Write(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                string? last = null;
                foreach (var item in element.EnumerateObject().OrderBy(x => x.Name, StringComparer.Ordinal))
                {
                    Require(last != item.Name && item.Name.All(char.IsAscii));
                    writer.WritePropertyName(last = item.Name);
                    Write(writer, item.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                Require(element.GetArrayLength() <= 16);
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray()) Write(writer, item);
                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                var value = element.GetString()!;
                Require(value.All(char.IsAscii));
                writer.WriteStringValue(value);
                break;
            case JsonValueKind.Number:
                Require(element.TryGetInt64(out var number) && number is >= 0 and <= Max);
                writer.WriteNumberValue(number);
                break;
            default: throw new PhoneFailure(400);
        }
    }

    internal static JsonElement Parse(byte[] original)
    {
        var obj = JsonSerializer.Deserialize<JsonElement>(original, Options);
        Require(obj.ValueKind == JsonValueKind.Object && original.AsSpan().SequenceEqual(Json(obj)));
        var v = obj.GetProperty("v").GetInt64();
        Require(v > 0);
        Require(v == 1, 422);
        return obj;
    }

    internal static void Equal(JsonElement obj, object expected) =>
        Require(Encoding.UTF8.GetBytes(obj.GetRawText()).AsSpan().SequenceEqual(Json(expected)));

    internal static ECDsa PublicKey(string point)
    {
        var bytes = Decode(point,65,65);
        Require(bytes[0] == 4);
        return ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = bytes[1..33], Y = bytes[33..] } });
    }

    private static byte[] Header(PhonePoint key, string role) =>
        Json(new { alg = "ES256", kid = key.Kid, typ = "ohpp.pc1." + role });

    internal static JsonElement Verify(string token, PhonePoint key, string role)
    {
        Require(token.Length <= 24576 && token.All(char.IsAscii));
        var parts = token.Split('.');
        Require(parts.Length == 3 && Decode(parts[0],512).AsSpan().SequenceEqual(Header(key, role)));
        var payload = Parse(Decode(parts[1],16384));
        using var verifier = PublicKey(key.Point);
        Require(verifier.VerifyData(Encoding.ASCII.GetBytes(token[..token.LastIndexOf('.')]), Decode(parts[2],64,64),
            HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
        return payload;
    }

    internal static string Issue(IPhoneSigner signer, IPhoneLease lease, PhonePoint key, object payload)
    {
        var input = B64(Header(key,"receipt")) + "." + B64(Json(payload));
        var signature = signer.SignReceipt(lease, key, Encoding.ASCII.GetBytes(input));
        Require(signature.Length == 64,503);
        var token = input + "." + B64(signature);
        try { Equal(Verify(token,key,"receipt"), payload); }
        catch (PhoneFailure) { throw new PhoneFailure(503); }
        return token;
    }
}
