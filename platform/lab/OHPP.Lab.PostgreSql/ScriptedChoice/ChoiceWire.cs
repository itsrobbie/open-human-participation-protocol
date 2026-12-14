using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OHPP.Protocol.Strict;

namespace OHPP.Lab.PostgreSql.ScriptedChoice;

internal static class ChoiceWire
{
    internal sealed class Refusal(string code) : Exception
    {
        internal string Code => code;
    }

    internal static void Require([DoesNotReturnIf(false)] bool ok, string error = "E06")
    {
        if (!ok) throw new Refusal(error);
    }

    internal static string Id(string value)
    {
        Require(value is { Length: > 0 and <= 128 } && char.IsAsciiLetterOrDigit(value[0]) &&
            value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-'));
        return value;
    }

    internal static string B64(ReadOnlySpan<byte> bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal static byte[] Decode(string value, int size)
    {
        Require(value != null && value.Length == (size * 4 + 2) / 3);
        var text = value.Replace('-', '+').Replace('_', '/');
        var buffer = new byte[size];
        Require(Convert.TryFromBase64String(text.PadRight((text.Length + 3) / 4 * 4, '='), buffer, out int n)
            && n == size && B64(buffer) == value);
        return buffer;
    }

    internal static string Original(ReadOnlySpan<byte> bytes, int limit)
    {
        Require(bytes.Length > 0 && bytes.Length <= limit, "E03");
        var owned = bytes.ToArray();
        Require(!owned.AsSpan().ContainsAnyExceptInRange((byte)32, (byte)126), "E03");
        return Encoding.ASCII.GetString(owned);
    }

    internal static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);
    internal static string Encode(string text) => B64(Bytes(text));
    internal static string Digest(string domain, string text) => StrictSigningBase.Commitment(domain, Bytes(text));

    // All generated records use ordinal field order and closed ASCII scalars.
    // A supplied token or JSON body must equal the exact expected encoding.
    internal static string Json(object fields)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(fields);
        Require(StrictCanonicalJson.TryIntake(bytes, out _), "E09");
        return Encoding.ASCII.GetString(bytes);
    }

    internal static JsonElement Parse(string original, int limit, string error = "E06")
    {
        Require(original is { Length: > 0 } && original.Length <= limit && original.All(char.IsAscii)
            && StrictCanonicalJson.TryIntake(Bytes(original), out _), error);
        var root = JsonSerializer.Deserialize<JsonElement>(original);
        Require(root.ValueKind == JsonValueKind.Object, error);
        return root;
    }

    internal static string Field(JsonElement value, string name)
    {
        Require(value.ValueKind == JsonValueKind.Object);
        Require(value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String);
        return field.GetString()!;
    }

    internal static ECDsa PublicKey(ChoiceKey key)
    {
        var point = Decode(key.Point, 65);
        Require(point[0] == 4);
        return ECDsa.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = point[1..33], Y = point[33..] }
        });
    }

    private static string Input(ChoiceKey key, string typ, object fields, bool final)
    {
        var header = Json(new { alg = "ES256", kid = Id(key.Kid), typ });
        var payload = Json(fields);
        Require(header.Length <= (final ? 256 : 512) && payload.Length <= (final ? 49152 : 5120));
        return Encode(header) + "." + Encode(payload);
    }

    // Exact prefix equality checks both canonical segments including the full closed
    // header. Verify the original input, with no S normalization or key discovery.
    internal static void VerifyToken(string token, ChoiceKey key, string typ, object fields, bool final = false)
    {
        Require(token is { Length: > 0 } && token.Length <= (final ? 65536 : 8192));
        var input = Input(key, typ, fields, final);
        Require(token.Length == input.Length + 87 && token[input.Length] == '.' &&
            token.StartsWith(input, StringComparison.Ordinal));
        var signature = Decode(token[(input.Length + 1)..], 64);
        using var verifier = PublicKey(key);
        Require(verifier.VerifyData(Bytes(token[..input.Length]), signature, HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
    }

    internal const string ReceiptType = "ohpp.pc1.receipt";

    internal static string SignReceipt(IReceiptSigner signer, ChoiceKey key, object fields)
    {
        try
        {
            Require(signer.Kid == key.Kid);
            var input = Input(key, ReceiptType, fields, false);
            var signature = signer.SignReceipt(Bytes(input));
            Require(signature is { Length: 64 });
            var token = input + "." + B64(signature);
            VerifyToken(token, key, ReceiptType, fields);
            return token;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw new Refusal("E09");
        }
    }
}
