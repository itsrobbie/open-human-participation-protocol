using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OHPP.Domain.Auth;
using OHPP.Domain.Participation;
using OHPP.Domain.Shared;
using OHPP.Protocol;
using OHPP.Protocol.Models;

namespace OHPP.Services.Attestation;

internal static class DeviceProofInput
{
    private static readonly TimeSpan FutureClockTolerance = TimeSpan.FromSeconds(30);
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

    public static bool IsDeviceProof(JsonElement payload) =>
        payload.TryGetProperty("resolution", out _) || payload.TryGetProperty("issuedAt", out _) ||
        (payload.TryGetProperty("id", out _) && payload.TryGetProperty("version", out _)) ||
        payload.EnumerateObject().Any(field => field.NameEquals("decision") && field.Value.ValueKind == JsonValueKind.Object);

    public static Result<(ParticipationAttestation Attestation, Jwk PublicKey)> Verify(
        JsonElement payload, string signedPayload, string signature, Device device, PendingRequest request,
        DateTimeOffset now)
    {
        if (device.KeyAlgorithm != "ES256" ||
            !TryDecodeSignature(signature, out var signatureBytes))
        {
            return Error.Unauthorized("Device signature verification failed");
        }

        try
        {
            var attestation = ReadAttestation(payload, signature, device.Id.ToString(), request, now);
            if (attestation is null)
            {
                return Error.Validation("Invalid device attestation context or decision",
                    [new() { Field = "attestationPayloadJson", Message = "Signed fields must match the enrolled device and pending request" }]);
            }

            using var key = ECDsa.Create();
            key.ImportFromPem(device.PublicKey);
            var parameters = key.ExportParameters(false);
            if (parameters.Curve.Oid.Value != ECCurve.NamedCurves.nistP256.Oid.Value ||
                parameters.Q.X is not { Length: 32 } x || parameters.Q.Y is not { Length: 32 } y ||
                !key.VerifyData(StrictUtf8.GetBytes(signedPayload), signatureBytes, HashAlgorithmName.SHA256,
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            {
                return Error.Unauthorized("Device signature verification failed");
            }

            return (attestation, new Jwk
            {
                Kid = attestation.Signature.KeyId,
                Kty = "EC",
                Crv = "P-256",
                Use = "sig",
                Alg = "ES256",
                X = Encode(x),
                Y = Encode(y)
            });
        }
        catch (Exception exception) when (exception is ArgumentException or CryptographicException)
        {
            return Error.Unauthorized("Device signature verification failed");
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return Error.Validation("Invalid device attestation JSON",
                [new() { Field = "attestationPayloadJson", Message = "Signed fields could not be read" }]);
        }
    }

    private static ParticipationAttestation? ReadAttestation(
        JsonElement payload, string signature, string deviceId, PendingRequest request, DateTimeOffset now)
    {
        if (!HasFields(payload, "id", "requestId", "version", "decision", "resolution", "issuedAt"))
            return null;

        var id = ReadString(payload.GetProperty("id"));
        var requestId = ReadString(payload.GetProperty("requestId"));
        var version = ReadString(payload.GetProperty("version"));
        if (id is not { Length: 36 } || !Guid.TryParseExact(id, "D", out _) || id[14] != '4' ||
            char.ToLowerInvariant(id[19]) is not ('8' or '9' or 'a' or 'b') ||
            requestId != request.Id.ToString() || version != ProtocolConstants.Version ||
            !TryReadUtc(payload.GetProperty("issuedAt"), out var issuedAt) ||
            issuedAt < request.CreatedAt || issuedAt > request.ExpiresAt || issuedAt > now + FutureClockTolerance)
        {
            return null;
        }

        var resolution = payload.GetProperty("resolution");
        if (!HasFields(resolution, "method", "endpoint") || ReadString(resolution.GetProperty("method")) != "direct")
            return null;

        var endpoint = resolution.GetProperty("endpoint");
        if (!HasFields(endpoint, "type", "id") || ReadString(endpoint.GetProperty("type")) != "device" ||
            ReadString(endpoint.GetProperty("id")) != deviceId)
        {
            return null;
        }

        var decision = ReadDecision(payload.GetProperty("decision"), request, issuedAt);
        if (decision is null)
            return null;

        return new ParticipationAttestation
        {
            Id = id,
            RequestId = requestId,
            Version = version,
            Decision = decision,
            Resolution = new ResolutionInfo
            {
                Method = ResolutionMethod.Direct,
                Endpoint = new EndpointInfo { Type = "device", Id = deviceId }
            },
            Signature = new SignatureInfo { Algorithm = SignatureAlgorithm.ES256, Value = signature, KeyId = deviceId },
            IssuedAt = issuedAt
        };
    }

    private static DecisionInfo? ReadDecision(JsonElement decision, PendingRequest request, DateTimeOffset issuedAt)
    {
        if (decision.ValueKind != JsonValueKind.Object || decision.EnumerateObject().Count() != 2 ||
            !decision.TryGetProperty("timestamp", out var timestamp) ||
            !TryReadUtc(timestamp, out var decisionTime) || decisionTime != issuedAt)
        {
            return null;
        }

        var type = request.Type.ToLowerInvariant();
        if (type == "select" && decision.TryGetProperty("selectedOption", out var selected) &&
            ReadString(selected) is { Length: > 0 } option && HasOptions(request, [option]))
        {
            return new DecisionInfo { SelectedOption = option, Timestamp = decisionTime };
        }

        if (type == "multiselect" && decision.TryGetProperty("selectedOptions", out var selectedOptions) &&
            selectedOptions.ValueKind == JsonValueKind.Array)
        {
            var options = selectedOptions.EnumerateArray().Select(ReadString).ToArray();
            if (options.Length > 0 && options.All(option => !string.IsNullOrEmpty(option)) &&
                options.Distinct(StringComparer.Ordinal).Count() == options.Length && HasOptions(request, options))
            {
                return new DecisionInfo { SelectedOptions = options.Select(option => option!).ToArray(), Timestamp = decisionTime };
            }
        }

        if (decision.TryGetProperty("value", out var valueElement) &&
            ReadString(valueElement) is { Length: > 0 } value && IsValidValue(type, request, valueElement, value))
        {
            return new DecisionInfo { Value = value, Timestamp = decisionTime };
        }

        return null;
    }

    private static bool IsValidValue(string type, PendingRequest request, JsonElement element, string value) => type switch
    {
        "select" or "multiselect" => value.Length <= AttestationProcessingService.MaxTextDecisionLength &&
                                  HasOptions(request, []),
        "text" => value.Length <= AttestationProcessingService.MaxTextDecisionLength,
        "number" => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) &&
                    double.IsFinite(number),
        "date" => DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _),
        "datetime" => element.TryGetDateTimeOffset(out _),
        "signature" => true,
        _ => false
    };

    private static bool HasOptions(PendingRequest request, IReadOnlyList<string?> selected)
    {
        using var document = JsonDocument.Parse(request.RequestPayload);
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("options", out var options) || options.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var keys = new HashSet<string>(StringComparer.Ordinal);
        var allowsFreeText = false;
        foreach (var option in options.EnumerateArray())
        {
            if (option.ValueKind != JsonValueKind.Object || !option.TryGetProperty("key", out var key) ||
                ReadString(key) is not { Length: > 0 } name)
            {
                return false;
            }

            keys.Add(name);
            allowsFreeText |= option.TryGetProperty("freeText", out var freeText) && freeText.ValueKind == JsonValueKind.True;
        }

        return selected.Count == 0 ? allowsFreeText : selected.All(key => key is not null && keys.Contains(key));
    }

    private static bool HasFields(JsonElement element, params string[] fields) =>
        element.ValueKind == JsonValueKind.Object && element.EnumerateObject().Count() == fields.Length &&
        fields.All(field => element.TryGetProperty(field, out _));

    private static string? ReadString(JsonElement value) =>
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool TryReadUtc(JsonElement value, out DateTimeOffset timestamp)
    {
        timestamp = default;
        return ReadString(value) is { } text &&
               (text.EndsWith('Z') || text.EndsWith("+00:00", StringComparison.Ordinal)) &&
               value.TryGetDateTimeOffset(out timestamp);
    }

    private static bool TryDecodeSignature(string signature, out byte[] bytes)
    {
        bytes = new byte[64];
        return signature.Length == 86 &&
               Convert.TryFromBase64String(signature.Replace('-', '+').Replace('_', '/') + "==", bytes, out var written) &&
               written == bytes.Length && Encode(bytes) == signature;
    }

    private static string Encode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
