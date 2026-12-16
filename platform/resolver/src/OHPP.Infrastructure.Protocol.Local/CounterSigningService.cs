using System.Text;
using System.Text.Json;
using OHPP.Domain.Attestation;
using OHPP.Domain.Shared;
using OHPP.Protocol;
using OHPP.Protocol.Models;
using OHPP.Protocol.Serialisation;

namespace OHPP.Infrastructure.Protocol.Local;

public sealed class CounterSigningService : ICounterSigningService
{
    private readonly IKeyStore _keyStore;
    private readonly ISigner _signer;
    private readonly IKeyEncryptor _keyEncryptor;
    private readonly IClock _clock;

    public CounterSigningService(
        IKeyStore keyStore,
        ISigner signer,
        IKeyEncryptor keyEncryptor,
        IClock clock)
    {
        _keyStore = keyStore;
        _signer = signer;
        _keyEncryptor = keyEncryptor;
        _clock = clock;
    }

    public Task<Result<string>> CounterSignAsync(
        string innerAttestationJson,
        string deviceSignature,
        string deviceKeyId,
        CancellationToken cancellationToken = default,
        Guid? boundRequestId = null)
    {
        // Legacy entry point: only a genuine direct answer (Portal
        // "WebApproval" included) may pass. Rule/delegated results are
        // provider-only (see SignRuleAsync/SignDelegatedAsync); a client
        // payload claiming them, or carrying stray rule/delegation data,
        // must never be counter-signed as direct.
        if (!TryBuildLegacyDirectAttestation(
                innerAttestationJson, deviceSignature, deviceKeyId, boundRequestId, out var inner, out var error))
        {
            return Task.FromResult(Result<string>.Failure(error!));
        }

        return SignEnvelopeAsync(inner!, null, null, cancellationToken);
    }

    public Task<Result<string>> SignRuleAsync(
        Guid requestId,
        DecisionInfo decision,
        Guid ruleId,
        string ruleDescription,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ruleDescription))
        {
            return Task.FromResult(Result<string>.Failure(Error.Validation(
                "Rule description is required",
                [new ValidationFailure { Field = "ruleDescription", Message = "A nonblank rule description is required" }])));
        }

        if (ruleId == Guid.Empty)
        {
            return Task.FromResult(Result<string>.Failure(Error.Validation(
                "Rule ID is required",
                [new ValidationFailure { Field = "ruleId", Message = "Rule ID must not be empty" }])));
        }

        var inner = new ParticipationAttestation
        {
            Id = Guid.NewGuid().ToString(),
            RequestId = requestId.ToString(),
            Version = ProtocolConstants.Version,
            Decision = decision,
            Resolution = new ResolutionInfo
            {
                Method = ResolutionMethod.AutoApproved,
                Endpoint = new EndpointInfo { Type = "rule", Id = ruleId.ToString() },
                AutoApproveRule = ruleDescription
            },
            Signature = new SignatureInfo
            {
                Algorithm = SignatureAlgorithm.ES256,
                Value = "provider-rule-attested",
                KeyId = "rule:" + ruleId
            },
            IssuedAt = decision.Timestamp
        };

        return SignEnvelopeAsync(inner, null, null, cancellationToken);
    }

    public Task<Result<string>> SignDelegatedAsync(
        Guid requestId,
        DecisionInfo decision,
        Guid delegateUserId,
        CancellationToken cancellationToken = default)
    {
        if (delegateUserId == Guid.Empty)
        {
            return Task.FromResult(Result<string>.Failure(Error.Validation(
                "Delegate user ID is required",
                [new ValidationFailure { Field = "delegateUserId", Message = "Delegate user ID must not be empty" }])));
        }

        // Delegated proof is a detached ES256 signature by the same active
        // provider key over the nested attestation's canonical bytes.
        return SignDelegatedEnvelopeAsync(requestId, decision, delegateUserId, cancellationToken);
    }

    public Task<Result<string>> CounterSignDeviceAsync(
        ParticipationAttestation innerAttestation,
        string signedPayload,
        Jwk publicKeyJwk,
        CancellationToken cancellationToken = default) =>
        SignEnvelopeAsync(innerAttestation, signedPayload, publicKeyJwk, cancellationToken);

    private async Task<Result<string>> SignDelegatedEnvelopeAsync(
        Guid requestId,
        DecisionInfo decision,
        Guid delegateUserId,
        CancellationToken cancellationToken)
    {
        var delegateEndpointId = "web:" + delegateUserId;
        var nestedAttestation = new ParticipationAttestation
        {
            Id = Guid.NewGuid().ToString(),
            RequestId = requestId.ToString(),
            Version = ProtocolConstants.Version,
            Decision = decision,
            Resolution = new ResolutionInfo
            {
                Method = ResolutionMethod.Direct,
                Endpoint = new EndpointInfo { Type = "browser", Id = delegateEndpointId }
            },
            Signature = new SignatureInfo
            {
                Algorithm = SignatureAlgorithm.ES256,
                Value = "identity-provider-authenticated",
                KeyId = delegateEndpointId
            },
            IssuedAt = decision.Timestamp
        };

        return await SignEnvelopeAsync(
            new ParticipationAttestation
            {
                Id = Guid.NewGuid().ToString(),
                RequestId = requestId.ToString(),
                Version = ProtocolConstants.Version,
                Decision = decision,
                Resolution = new ResolutionInfo
                {
                    Method = ResolutionMethod.Delegated,
                    Endpoint = new EndpointInfo { Type = "browser", Id = delegateEndpointId },
                    DelegatedTo = delegateUserId.ToString(),
                    DelegatedAttestation = nestedAttestation
                },
                Signature = new SignatureInfo
                {
                    Algorithm = SignatureAlgorithm.ES256,
                    Value = "provider-delegated-attested",
                    KeyId = delegateEndpointId
                },
                IssuedAt = decision.Timestamp
            },
            null,
            null,
            cancellationToken,
            (canonicalNested, decryptedPrivateKey, _) => _signer.Sign(canonicalNested, decryptedPrivateKey));
    }

    private async Task<Result<string>> SignEnvelopeAsync(
        ParticipationAttestation innerAttestation,
        string? signedPayload,
        Jwk? publicKeyJwk,
        CancellationToken cancellationToken,
        Func<string, string, SigningKey, string>? nestedSignatureFactory = null)
    {
        var activeKey = await _keyStore.GetActiveKeyAsync(cancellationToken);
        if (activeKey is null || (signedPayload is not null && activeKey.Algorithm != "ES256")
            || (nestedSignatureFactory is not null && activeKey.Algorithm != "ES256"))
        {
            return Error.ServiceUnavailable("No compatible active resolver signing key available");
        }

        var decryptedPrivateKey = _keyEncryptor.Decrypt(activeKey.PrivateKeyPem);

        if (nestedSignatureFactory is not null)
        {
            // Detached delegated signature: the same active provider key
            // signs the nested attestation's canonical bytes before the
            // outer signature covers the whole inner attestation.
            var nested = innerAttestation.Resolution.DelegatedAttestation!;
            var canonicalNested = OhppJsonSerialiser.SerialiseCanonical(nested);
            innerAttestation = WithDelegatedSignature(innerAttestation, new SignatureInfo
            {
                Algorithm = SignatureAlgorithm.ES256,
                Value = nestedSignatureFactory(canonicalNested, decryptedPrivateKey, activeKey),
                KeyId = activeKey.KeyId
            });
        }

        var canonicalInnerAttestation = OhppJsonSerialiser.SerialiseCanonical(innerAttestation);
        var resolverSignature = _signer.Sign(canonicalInnerAttestation, decryptedPrivateKey);

        DeviceAttestation? deviceAttestation = null;
        if (signedPayload is not null)
        {
            var signedInner = OhppJsonSerialiser.Serialise(new
            {
                Payload = EncodeUtf8(signedPayload),
                innerAttestation.Signature,
                PublicKeyJwk = publicKeyJwk
            });
            deviceAttestation = new DeviceAttestation
            {
                SignedInner = EncodeUtf8(signedInner),
                OuterSignature = new SignatureInfo
                {
                    Algorithm = SignatureAlgorithm.ES256,
                    Value = _signer.Sign(signedInner, decryptedPrivateKey),
                    KeyId = activeKey.KeyId
                }
            };
        }

        var signedEnvelope = new AttestationEnvelope
        {
            InnerAttestation = innerAttestation,
            OuterSignature = new SignatureInfo
            {
                Algorithm = ParseAlgorithm(activeKey.Algorithm),
                Value = resolverSignature,
                KeyId = activeKey.KeyId
            },
            IssuedAt = _clock.UtcNow,
            DeviceAttestation = deviceAttestation
        };

        return OhppJsonSerialiser.Serialise(signedEnvelope);
    }

    private bool TryBuildLegacyDirectAttestation(
        string innerAttestationJson,
        string deviceSignature,
        string deviceKeyId,
        Guid? boundRequestId,
        out ParticipationAttestation? innerAttestation,
        out Error? error)
    {
        innerAttestation = null;
        error = null;

        if (string.IsNullOrWhiteSpace(deviceKeyId))
        {
            error = LegacyValidationError("deviceKeyId", "A nonblank device key ID is required");
            return false;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(innerAttestationJson);
        }
        catch (JsonException)
        {
            error = LegacyValidationError("attestationPayloadJson", "Legacy attestation payload must be valid JSON");
            return false;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = LegacyValidationError("attestationPayloadJson", "Legacy attestation payload must be a JSON object");
                return false;
            }

            // Legacy admission is direct-only. Absent method and the Portal
            // "WebApproval" spelling keep their existing direct meaning;
            // every other spelling (rule, delegated, unknown) is rejected
            // rather than silently mapped to direct.
            var method = GetString(root, "method") ??
                (root.TryGetProperty("method", out var methodElement) && methodElement.ValueKind != JsonValueKind.Null
                    ? ""
                    : null);
            var isWebApproval = deviceKeyId.StartsWith("web:", StringComparison.Ordinal);
            var allowed = method is null
                || string.Equals(method, "Direct", StringComparison.Ordinal)
                || string.Equals(method, "WebApproval", StringComparison.Ordinal);
            if (!allowed || (string.Equals(method, "WebApproval", StringComparison.Ordinal) && !isWebApproval))
            {
                error = LegacyValidationError("method",
                    "Only direct legacy responses can be counter-signed; rule and delegated methods require provider signing");
                return false;
            }

            if (HasNonNullProperty(root, "autoApproveRule") || HasNonNullProperty(root, "delegatedTo") ||
                HasNonNullProperty(root, "delegatedAttestation") || HasNonNullProperty(root, "delegatedSignature"))
            {
                error = LegacyValidationError("method",
                    "Direct legacy responses must not carry rule or delegation data");
                return false;
            }

            var requestId = boundRequestId?.ToString() ?? GetString(root, "requestId") ?? Guid.NewGuid().ToString();
            var decisionTimestamp = DateTimeOffset.TryParse(
                GetString(root, "decisionTimestamp"),
                out var parsedTimestamp)
                ? parsedTimestamp
                : _clock.UtcNow;
            var selectedOption = GetString(root, "selectedOption") ?? GetString(root, "decision");
            var selectedOptions = root.TryGetProperty("selectedOptions", out var selectedOptionsElement) &&
                                  selectedOptionsElement.ValueKind == JsonValueKind.Array
                ? selectedOptionsElement.EnumerateArray()
                    .Where(item => item.ValueKind == JsonValueKind.String)
                    .Select(item => item.GetString()!)
                    .ToArray()
                : null;

            innerAttestation = new ParticipationAttestation
            {
                Id = Guid.NewGuid().ToString(),
                RequestId = requestId,
                Version = ProtocolConstants.Version,
                Decision = new DecisionInfo
                {
                    SelectedOption = selectedOption,
                    SelectedOptions = selectedOptions,
                    Value = GetString(root, "value"),
                    Timestamp = decisionTimestamp
                },
                Resolution = new ResolutionInfo
                {
                    Method = ResolutionMethod.Direct,
                    Endpoint = new EndpointInfo
                    {
                        Type = isWebApproval ? "browser" : "device",
                        Id = deviceKeyId
                    }
                },
                Signature = new SignatureInfo
                {
                    Algorithm = SignatureAlgorithm.ES256,
                    Value = deviceSignature,
                    KeyId = deviceKeyId
                },
                IssuedAt = decisionTimestamp
            };
            return true;
        }
    }

    private static Error LegacyValidationError(string field, string message) =>
        Error.Validation("Invalid legacy attestation", [new ValidationFailure { Field = field, Message = message }]);

    private static bool HasNonNullProperty(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var value) && value.ValueKind != JsonValueKind.Null;

    private static ParticipationAttestation WithDelegatedSignature(
        ParticipationAttestation attestation,
        SignatureInfo delegatedSignature)
    {
        var resolution = attestation.Resolution;
        return new ParticipationAttestation
        {
            Id = attestation.Id,
            RequestId = attestation.RequestId,
            Version = attestation.Version,
            Decision = attestation.Decision,
            Resolution = new ResolutionInfo
            {
                Method = resolution.Method,
                Endpoint = resolution.Endpoint,
                AutoApproveRule = resolution.AutoApproveRule,
                DelegatedTo = resolution.DelegatedTo,
                DelegatedAttestation = resolution.DelegatedAttestation,
                DelegatedSignature = delegatedSignature
            },
            Signature = attestation.Signature,
            IssuedAt = attestation.IssuedAt
        };
    }

    private static string EncodeUtf8(string value) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(value)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string? GetString(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static SignatureAlgorithm ParseAlgorithm(string algorithm) =>
        string.Equals(algorithm, "EdDSA", StringComparison.Ordinal)
            ? SignatureAlgorithm.EdDSA
            : SignatureAlgorithm.ES256;
}
