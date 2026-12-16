using System.Text.Json;
using OHPP.Domain.Attestation;
using OHPP.Domain.Auth;
using OHPP.Domain.Participation;
using OHPP.Domain.Shared;
using OHPP.Protocol.Serialisation;

namespace OHPP.Services.Attestation;

public sealed class AttestationProcessingService : IAttestationProcessingService
{
    internal const int MaxTextDecisionLength = 5000;

    private readonly IDeviceTokenRepository _deviceRepo;
    private readonly IPendingRequestRepository _pendingRequestRepo;
    private readonly ISignatureVerifier _signatureVerifier;
    private readonly ICounterSigningService _counterSigningService;
    private readonly IClock _clock;

    public AttestationProcessingService(
        IDeviceTokenRepository deviceRepo,
        IPendingRequestRepository pendingRequestRepo,
        ISignatureVerifier signatureVerifier,
        ICounterSigningService counterSigningService,
        IClock clock)
    {
        _deviceRepo = deviceRepo;
        _pendingRequestRepo = pendingRequestRepo;
        _signatureVerifier = signatureVerifier;
        _counterSigningService = counterSigningService;
        _clock = clock;
    }

    public async Task<Result<string>> ProcessDeviceAttestationAsync(
        Guid deviceId,
        Guid userId,
        string requestId,
        string attestationPayloadJson,
        string deviceSignature,
        CancellationToken cancellationToken = default)
    {
        var device = await _deviceRepo.GetByIdAsync(deviceId, cancellationToken);
        if (device is null || !device.IsActive || device.UserId != userId)
        {
            return Error.NotFound("Device not found");
        }

        if (string.IsNullOrEmpty(device.PublicKey))
        {
            return Error.Validation("Device has no registered public key", new List<ValidationFailure>
            {
                new() { Field = "deviceId", Message = "Device does not have a public key registered" }
            });
        }

        if (!Guid.TryParse(requestId, out var parsedRequestId))
        {
            return Error.Validation("Invalid request ID format", new List<ValidationFailure>
            {
                new() { Field = "requestId", Message = "Request ID must be a valid GUID" }
            });
        }

        var request = await _pendingRequestRepo.GetByIdAsync(parsedRequestId, cancellationToken);
        if (request is null)
        {
            return Error.NotFound("Request not found");
        }

        if (request.UserId != userId)
        {
            return Error.NotFound("Request not found");
        }

        if (request.Status != "Pending")
        {
            return Error.Conflict($"Request is in '{request.Status}' state and cannot be attested");
        }

        if (request.RequiresDevice && (request.RequiredDeviceId != device.Id
            || request.RequiredDevicePublicKey != device.PublicKey
            || device.DeviceType is not ("ios" or "cli")
            || device.DeviceType != (request.RequiredDeviceType ?? "ios")))
            return Error.Forbidden("This request requires the enrolled device");

        var payloadResult = ParsePayload(attestationPayloadJson);
        if (payloadResult.IsFailure)
        {
            return payloadResult.Error!;
        }

        var payload = payloadResult.Value;
        var decisionPayload = attestationPayloadJson;
        Result<string> counterSignResult;
        if (DeviceProofInput.IsDeviceProof(payload))
        {
            var verified = DeviceProofInput.Verify(payload, attestationPayloadJson, deviceSignature, device,
                request, _clock.UtcNow);
            if (verified.IsFailure)
            {
                return verified.Error!;
            }

            var (attestation, publicKeyJwk) = verified.Value;
            decisionPayload = OhppJsonSerialiser.Serialise(attestation.Decision);
            counterSignResult = await _counterSigningService.CounterSignDeviceAsync(
                attestation, attestationPayloadJson, publicKeyJwk, cancellationToken);
        }
        else
        {
            if (request.RequiresDevice)
                return Error.Forbidden("This request requires structured device evidence");

            if (!_signatureVerifier.Verify(attestationPayloadJson, deviceSignature, device.PublicKey))
            {
                return Error.Unauthorized("Device signature verification failed");
            }

            var validationError = ValidateLegacyPayload(payload, request);
            if (validationError is not null)
            {
                return validationError;
            }

            counterSignResult = await _counterSigningService.CounterSignAsync(
                attestationPayloadJson, deviceSignature, device.Id.ToString(), cancellationToken, request.Id);
        }

        if (counterSignResult.IsFailure)
        {
            return counterSignResult.Error!;
        }

        var resolvedAt = _clock.UtcNow;
        var record = new ParticipationRecord
        {
            Id = Guid.NewGuid(),
            RequestId = parsedRequestId,
            UserId = userId,
            AppRegistrationId = request.AppRegistrationId,
            Status = "Resolved",
            AppId = request.AppId,
            AppName = request.AppId,
            ActionSummary = request.ActionSummary,
            Type = request.Type,
            DecisionPayload = decisionPayload,
            AttestationPayload = counterSignResult.Value,
            ResolutionMethod = "Device",
            ResolvingDeviceId = deviceId,
            CreatedAt = request.CreatedAt,
            ResolvedAt = resolvedAt
        };
        if (!await _pendingRequestRepo.TryCompleteAsync(
                record, null, resolvedAt, cancellationToken))
        {
            return Error.Conflict("The request is no longer pending");
        }

        return counterSignResult.Value!;
    }

    private static Result<JsonElement> ParsePayload(string json)
    {
        try
        {
            var payload = JsonSerializer.Deserialize<JsonElement>(json);
            if (payload.ValueKind == JsonValueKind.Object)
                return payload;
        }
        catch (JsonException)
        {
        }

        return Error.Validation("Invalid attestation payload JSON", new List<ValidationFailure>
        {
            new() { Field = "attestationPayloadJson", Message = "Payload must be a JSON object" }
        });
    }

    private static Error? ValidateLegacyPayload(JsonElement payload, PendingRequest request)
    {
        if (payload.TryGetProperty("decisionTimestamp", out var timestampElement))
        {
            if (DateTimeOffset.TryParse(timestampElement.GetString(), out var decisionTimestamp))
            {
                if (decisionTimestamp < request.CreatedAt)
                {
                    return Error.Validation("Decision timestamp is before request creation", new List<ValidationFailure>
                    {
                        new() { Field = "decisionTimestamp", Message = "Decision timestamp cannot be before request creation time" }
                    });
                }

                if (request.ExpiresAt.HasValue && decisionTimestamp > request.ExpiresAt.Value)
                {
                    return Error.Validation("Decision timestamp is after request expiry", new List<ValidationFailure>
                    {
                        new() { Field = "decisionTimestamp", Message = "Decision timestamp cannot be after request expiry time" }
                    });
                }
            }
        }

        if (payload.TryGetProperty("type", out var typeElement))
        {
            var attestationType = typeElement.GetString();

            if (attestationType == "Select" && payload.TryGetProperty("decision", out var decisionElement))
            {
                var selectedOption = decisionElement.GetString();
                if (selectedOption is not null)
                {
                    var validationResult = ValidateSelectOption(selectedOption, request.RequestPayload);
                    if (validationResult is not null)
                    {
                        return validationResult;
                    }
                }
            }

            if (attestationType == "Text" && payload.TryGetProperty("decision", out var textDecisionElement))
            {
                var textValue = textDecisionElement.GetString();
                if (textValue is not null && textValue.Length > MaxTextDecisionLength)
                {
                    return Error.Validation("Text decision exceeds maximum length", new List<ValidationFailure>
                    {
                        new() { Field = "decision", Message = $"Text decision must not exceed {MaxTextDecisionLength} characters" }
                    });
                }
            }
        }

        // Legacy client submissions are direct-only. Absent method keeps
        // its existing meaning; "Direct" is the proper direct spelling.
        // Rule/delegated claims (in any spelling) and unknown methods are
        // provider-only and rejected here, as is any stray rule or
        // delegation data on an otherwise direct payload, so a client can
        // never obtain a counter-signed non-direct result through this path.
        if (payload.TryGetProperty("method", out var methodElement) &&
            methodElement.ValueKind != JsonValueKind.Null)
        {
            var method = methodElement.ValueKind == JsonValueKind.String ? methodElement.GetString() : null;
            if (!string.Equals(method, "Direct", StringComparison.Ordinal))
            {
                return Error.Validation("Only direct legacy responses are accepted", new List<ValidationFailure>
                {
                    new() { Field = "method", Message = "Legacy submissions must use method 'Direct' or omit the method; rule and delegated methods require provider signing" }
                });
            }
        }

        foreach (var strayField in new[] { "autoApproveRule", "delegatedTo", "delegatedAttestation", "delegatedSignature" })
        {
            if (payload.TryGetProperty(strayField, out var strayElement) &&
                strayElement.ValueKind != JsonValueKind.Null)
            {
                return Error.Validation("Direct legacy responses must not carry rule or delegation data", new List<ValidationFailure>
                {
                    new() { Field = strayField, Message = $"The '{strayField}' field is not accepted on a direct legacy response" }
                });
            }
        }

        return null;
    }

    private static Error? ValidateSelectOption(string selectedOption, string requestPayload)
    {
        try
        {
            var requestData = JsonSerializer.Deserialize<JsonElement>(requestPayload);
            if (requestData.TryGetProperty("options", out var optionsElement) && optionsElement.ValueKind == JsonValueKind.Array)
            {
                var validKeys = new List<string>();
                foreach (var option in optionsElement.EnumerateArray())
                {
                    if (option.TryGetProperty("key", out var keyElement))
                    {
                        var key = keyElement.GetString();
                        if (key is not null)
                        {
                            validKeys.Add(key);
                        }
                    }
                }

                if (validKeys.Count > 0 && !validKeys.Contains(selectedOption))
                {
                    return Error.Validation("Selected option is not in the original request options", new List<ValidationFailure>
                    {
                        new() { Field = "decision", Message = $"Option '{selectedOption}' is not a valid choice" }
                    });
                }
            }
        }
        catch (JsonException)
        {
            // If we can't parse the request payload, skip option validation
        }

        return null;
    }
}
