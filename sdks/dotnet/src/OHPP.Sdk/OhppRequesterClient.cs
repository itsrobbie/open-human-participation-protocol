using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using OHPP.Protocol;
using OHPP.Protocol.Models;
using OHPP.Protocol.Serialisation;
using OHPP.Protocol.Validation;

namespace OHPP.Sdk;

/// <summary>
/// HTTP client implementation for communicating with an OHPP Resolver.
/// Handles request submission, status polling, cancellation, and attestation verification.
/// </summary>
public sealed class OhppRequesterClient : IOhppRequesterClient
{
    private readonly HttpClient _httpClient;
    private readonly EndpointDiscovery _discovery;

    public OhppRequesterClient(HttpClient httpClient, EndpointDiscovery discovery)
    {
        _httpClient = httpClient;
        _discovery = discovery;
    }

    public async Task<ParticipationResult> SendRequestAsync(
        ParticipationRequest request,
        string resolverBaseUrl,
        string accessToken,
        CancellationToken cancellationToken = default)
    {
        var metadata = await _discovery.GetMetadataAsync(resolverBaseUrl, cancellationToken);
        if (metadata is null)
            return ParticipationResult.Fail("Could not discover Resolver metadata");

        var range = metadata.ProtocolVersion;
        if (!ProtocolVersionCompatibility.IsSupported(request.Version, range?.Min, range?.Max))
            return ParticipationResult.Fail("Request version is incompatible with the Resolver's advertised protocol version range");

        var payload = OhppJsonSerialiser.Serialise(request);
        var body = new { payload };
        var json = OhppJsonSerialiser.Serialise(body);

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, metadata.Endpoints.Participate);
        httpRequest.Content = new StringContent(json, Encoding.UTF8, "application/json");
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        var response = await _httpClient.SendAsync(httpRequest, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            var error = TryExtractError(responseBody) ?? $"HTTP {(int)response.StatusCode}";
            return ParticipationResult.Fail(error, (int)response.StatusCode);
        }

        ParticipateResponse? result;
        try
        {
            result = OhppJsonSerialiser.Deserialise<ParticipateResponse>(responseBody);
        }
        catch (JsonException)
        {
            return ParticipationResult.Fail("Could not parse participation response");
        }
        if (string.IsNullOrWhiteSpace(result?.RequestId))
            return ParticipationResult.Fail("Response missing requestId");
        if (TryCanonicalUuid(request.Id, out var expected) && expected != NormalizeRequestId(result.RequestId))
            return ParticipationResult.Fail("Response requestId does not match submitted request id");

        return ParticipationResult.Ok(NormalizeRequestId(result.RequestId));
    }

    public async Task<RequestStatusResult> GetStatusAsync(
        string requestId,
        string resolverBaseUrl,
        string accessToken,
        CancellationToken cancellationToken = default)
    {
        var metadata = await _discovery.GetMetadataAsync(resolverBaseUrl, cancellationToken);
        if (metadata is null)
            return RequestStatusResult.Fail("Could not discover Resolver metadata");

        var url = metadata.Endpoints.ParticipateStatus.Replace("{requestId}", NormalizeRequestId(requestId));

        using var httpRequest = new HttpRequestMessage(HttpMethod.Get, url);
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        var response = await _httpClient.SendAsync(httpRequest, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            var error = TryExtractError(responseBody) ?? $"HTTP {(int)response.StatusCode}";
            return RequestStatusResult.Fail(error, (int)response.StatusCode);
        }

        StatusResponse? statusResponse;
        try
        {
            statusResponse = OhppJsonSerialiser.Deserialise<StatusResponse>(responseBody);
        }
        catch (JsonException)
        {
            return RequestStatusResult.Fail("Could not parse status response");
        }
        if (statusResponse is null)
            return RequestStatusResult.Fail("Could not parse status response");

        return RequestStatusResult.Ok(
            statusResponse.Status,
            statusResponse.Attestation,
            statusResponse.SelectedOption,
            statusResponse.SelectedOptions,
            statusResponse.Value);
    }

    public async Task<CancelResult> CancelRequestAsync(
        string requestId,
        string resolverBaseUrl,
        string accessToken,
        CancellationToken cancellationToken = default)
    {
        var metadata = await _discovery.GetMetadataAsync(resolverBaseUrl, cancellationToken);
        if (metadata is null)
            return CancelResult.Fail("Could not discover Resolver metadata");

        const string statusSegment = "/status";
        var statusUrl = metadata.Endpoints.ParticipateStatus.Replace("{requestId}", NormalizeRequestId(requestId));
        if (!Uri.TryCreate(statusUrl, UriKind.Absolute, out var statusUri)
            || !statusUri.AbsolutePath.EndsWith(statusSegment, StringComparison.Ordinal))
            return CancelResult.Fail("Resolver's participation status URL must end in /status to derive the cancel URL");

        var cancelUrl = new UriBuilder(statusUri)
        {
            Path = statusUri.AbsolutePath[..^statusSegment.Length] + "/cancel"
        }.Uri;
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, cancelUrl);
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        var response = await _httpClient.SendAsync(httpRequest, cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
            var error = TryExtractError(responseBody) ?? $"HTTP {(int)response.StatusCode}";
            return CancelResult.Fail(error, (int)response.StatusCode);
        }

        return CancelResult.Ok();
    }

    public async Task<VerificationResult> VerifyAttestationAsync(
        AttestationEnvelope envelope,
        string resolverBaseUrl,
        CancellationToken cancellationToken = default)
    {
        return await VerifyAsync(envelope, resolverBaseUrl, expectedRequestId: null,
            requireDirect: false, requireDeviceProof: false, cancellationToken);
    }

    public async Task<VerificationResult> VerifyRequestAttestationAsync(
        AttestationEnvelope envelope,
        string expectedRequestId,
        string resolverBaseUrl,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(expectedRequestId))
            return VerificationResult.Invalid("Expected request ID is required for request-bound verification.");

        return await VerifyAsync(envelope, resolverBaseUrl, expectedRequestId,
            requireDirect: false, requireDeviceProof: false, cancellationToken);
    }

    public async Task<VerificationResult> VerifyDirectDeviceAttestationAsync(
        AttestationEnvelope envelope,
        string expectedRequestId,
        string resolverBaseUrl,
        CancellationToken cancellationToken = default)
    {
        return await VerifyAsync(envelope, resolverBaseUrl, expectedRequestId,
            requireDirect: false, requireDeviceProof: true, cancellationToken);
    }

    public async Task<VerificationResult> VerifyDirectAttestationAsync(
        AttestationEnvelope envelope,
        string expectedRequestId,
        string resolverBaseUrl,
        CancellationToken cancellationToken = default)
    {
        // Request-bound direct-only: a blank expected ID can never bind.
        if (string.IsNullOrWhiteSpace(expectedRequestId))
            return VerificationResult.Invalid("Expected request ID is required for direct verification.");
        return await VerifyAsync(envelope, resolverBaseUrl, expectedRequestId,
            requireDirect: true, requireDeviceProof: false, cancellationToken);
    }

    private async Task<VerificationResult> VerifyAsync(
        AttestationEnvelope envelope,
        string resolverBaseUrl,
        string? expectedRequestId,
        bool requireDirect,
        bool requireDeviceProof,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        var metadata = await _discovery.GetMetadataAsync(resolverBaseUrl, cancellationToken);
        if (metadata is null)
            return VerificationResult.Invalid("Could not discover Resolver metadata");

        var jwksResponse = await _httpClient.GetAsync(metadata.Endpoints.Keys, cancellationToken);
        if (!jwksResponse.IsSuccessStatusCode)
            return VerificationResult.Invalid("Could not fetch Resolver JWKS");

        var jwksJson = await jwksResponse.Content.ReadAsStringAsync(cancellationToken);
        JwkSet? jwks;
        try
        {
            jwks = OhppJsonSerialiser.Deserialise<JwkSet>(jwksJson);
        }
        catch (JsonException)
        {
            return VerificationResult.Invalid("Could not parse JWKS response");
        }
        if (jwks is null)
            return VerificationResult.Invalid("Could not parse JWKS response");

        var keyId = envelope.OuterSignature.KeyId;
        var matchingKey = jwks.Keys.FirstOrDefault(k => k.Kid == keyId);
        if (matchingKey is null)
            return VerificationResult.Invalid($"Key '{keyId}' not found in Resolver JWKS");

        if (envelope.OuterSignature.Algorithm != SignatureAlgorithm.ES256)
            return VerificationResult.Invalid($"Unsupported signature algorithm '{envelope.OuterSignature.Algorithm}'");

        var payload = OhppJsonSerialiser.SerialiseCanonical(envelope.InnerAttestation);
        var payloadBytes = Encoding.UTF8.GetBytes(payload);
        byte[] signatureBytes;
        try
        {
            signatureBytes = Base64UrlDecode(envelope.OuterSignature.Value);
        }
        catch (FormatException)
        {
            return VerificationResult.Invalid("Outer signature is not valid base64url");
        }

        var isValid = VerifySignature(
            payloadBytes,
            signatureBytes,
            matchingKey,
            envelope.OuterSignature.Algorithm);
        if (!isValid)
            return VerificationResult.Invalid("Outer signature verification failed");

        // Signed method shape: the method label alone never qualifies.
        // Unknown, inconsistent or incomplete shapes cannot drive action.
        var shapeErrors = ResolutionInfoValidator.Validate(envelope.InnerAttestation);
        if (shapeErrors.Count > 0)
            return VerificationResult.Invalid($"Resolution method shape is invalid: {shapeErrors[0]}");

        // Delegated results additionally require the same issuer's
        // signature over the nested delegate attestation. This is
        // verified against the outer signer's JWKS key only; no other
        // provider is fetched and no cross-issuer chain is accepted.
        if (envelope.InnerAttestation.Resolution.Method == ResolutionMethod.Delegated)
        {
            var delegatedError = VerifyDelegatedSignature(envelope, matchingKey);
            if (delegatedError is not null)
                return VerificationResult.Invalid(delegatedError);
        }

        if (expectedRequestId is not null && !RequestIdsMatch(expectedRequestId, envelope.InnerAttestation.RequestId))
            return VerificationResult.Invalid("Attestation request ID does not match the expected request ID.");

        if (requireDirect && envelope.InnerAttestation.Resolution.Method != ResolutionMethod.Direct)
            return VerificationResult.Invalid("Resolution method is not direct.");

        if (envelope.DeviceAttestation is null)
        {
            return requireDeviceProof
                ? VerificationResult.Invalid("Direct device proof is required but was not supplied.")
                : VerificationResult.Verified();
        }

        var deviceError = VerifyDeviceAttestation(envelope, jwks);
        if (deviceError is not null)
            return VerificationResult.Invalid(deviceError);

        return VerificationResult.Verified();
    }

    private static string? VerifyDelegatedSignature(AttestationEnvelope envelope, Jwk outerKey)
    {
        var resolution = envelope.InnerAttestation.Resolution;
        var delegatedSignature = resolution.DelegatedSignature;
        var nested = resolution.DelegatedAttestation;
        if (delegatedSignature is null || nested is null)
            return "Delegated proof is incomplete.";
        if (delegatedSignature.Algorithm != SignatureAlgorithm.ES256)
            return "Delegated signature algorithm is not ES256.";
        if (!string.Equals(delegatedSignature.KeyId, envelope.OuterSignature.KeyId, StringComparison.Ordinal))
            return "Delegated signature key does not match the Resolver key.";
        // Parity with Node strictBase64urlDecode: only canonical unpadded
        // base64url is accepted, so padded, standard-alphabet, whitespace
        // and non-canonical trailing-bit spellings of the same ES256
        // bytes are rejected.
        if (!TryDecodeBase64Url(delegatedSignature.Value, out var delegatedBytes))
        {
            return "Delegated signature is not valid base64url.";
        }
        if (delegatedBytes.Length != 64)
            return "Delegated signature is not a valid ES256 signature.";
        byte[]? nestedPayload;
        try
        {
            nestedPayload = Encoding.UTF8.GetBytes(OhppJsonSerialiser.SerialiseCanonical(nested));
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException)
        {
            return "Delegated attestation could not be serialised for verification.";
        }
        return VerifySignature(nestedPayload, delegatedBytes, outerKey, SignatureAlgorithm.ES256)
            ? null
            : "Delegated signature verification failed.";
    }

    private static string? VerifyDeviceAttestation(AttestationEnvelope envelope, JwkSet jwks)
    {
        var device = envelope.DeviceAttestation!;
        if (!TryDecodeBase64Url(device.SignedInner, out var signedInnerBytes))
            return "Device attestation payload is not valid unpadded base64url.";
        if (device.OuterSignature.Algorithm != SignatureAlgorithm.ES256)
            return "Device attestation countersignature algorithm is not ES256.";
        if (!string.Equals(device.OuterSignature.KeyId, envelope.OuterSignature.KeyId, StringComparison.Ordinal))
            return "Device attestation countersignature key does not match the Resolver key.";
        var resolverKey = jwks.Keys.FirstOrDefault(k => k.Kid == device.OuterSignature.KeyId);
        if (resolverKey is null)
            return "Device attestation countersigning key was not found in Resolver JWKS.";
        if (!TryDecodeBase64Url(device.OuterSignature.Value, out var countersignature) || countersignature.Length != 64)
            return "Device attestation countersignature is not a valid ES256 signature.";
        if (!VerifySignature(signedInnerBytes, countersignature, resolverKey, SignatureAlgorithm.ES256))
            return "Device attestation countersignature verification failed.";

        JsonDocument signedInnerDoc;
        try
        {
            signedInnerDoc = JsonDocument.Parse(signedInnerBytes);
        }
        catch (JsonException)
        {
            return "Device attestation payload is not valid JSON.";
        }

        using (signedInnerDoc)
        {
            var root = signedInnerDoc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !TryGetString(root, "payload", out var payloadValue)
                || !root.TryGetProperty("signature", out var signatureElement) || signatureElement.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("publicKeyJwk", out var jwkElement) || jwkElement.ValueKind != JsonValueKind.Object)
                return "Device attestation is missing required fields.";
            if (!TryDecodeBase64Url(payloadValue, out var payloadBytes))
                return "Device signature payload is not valid unpadded base64url.";
            if (!TryGetString(signatureElement, "algorithm", out var deviceAlgorithm) || deviceAlgorithm != "ES256"
                || !TryGetString(signatureElement, "keyId", out var deviceKeyId)
                || !TryGetString(signatureElement, "value", out var deviceSignatureValue))
                return "Device signature is missing or unsupported.";
            if (!TryDecodeBase64Url(deviceSignatureValue, out var deviceSignature) || deviceSignature.Length != 64)
                return "Device signature is not a valid ES256 signature.";
            if (!TryGetString(jwkElement, "kid", out var jwkKid)
                || !TryGetString(jwkElement, "kty", out var kty)
                || !TryGetString(jwkElement, "crv", out var crv)
                || !TryGetString(jwkElement, "use", out var use)
                || !TryGetString(jwkElement, "alg", out var alg)
                || !TryGetString(jwkElement, "x", out var x)
                || !TryGetString(jwkElement, "y", out var y))
                return "Device public key is missing required fields.";
            if (kty != "EC" || crv != "P-256" || use != "sig" || alg != "ES256"
                || !string.Equals(jwkKid, deviceKeyId, StringComparison.Ordinal))
                return "Device public key does not match the device signature.";
            if (!TryDecodeBase64Url(x, out var xBytes) || xBytes.Length != 32
                || !TryDecodeBase64Url(y, out var yBytes) || yBytes.Length != 32)
                return "Device public key coordinates are not valid P-256 values.";
            if (!VerifyEcSignature(payloadBytes, deviceSignature, xBytes, yBytes))
                return "Device signature verification failed.";
            return VerifyPayloadMatchesInner(payloadBytes, envelope, deviceKeyId, deviceSignatureValue);
        }
    }

    private static string? VerifyPayloadMatchesInner(byte[] payloadBytes, AttestationEnvelope envelope, string deviceKeyId, string deviceSignatureValue)
    {
        var inner = envelope.InnerAttestation;
        const string mismatch = "Device-signed payload does not match the Resolver attestation.";
        JsonDocument payloadDoc;
        try
        {
            payloadDoc = JsonDocument.Parse(payloadBytes);
        }
        catch (JsonException)
        {
            return "Device-signed payload is not valid JSON.";
        }

        using (payloadDoc)
        {
            var root = payloadDoc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return mismatch;
            if (!TryGetString(root, "id", out var id) || id != inner.Id)
                return mismatch;
            if (!TryGetString(root, "requestId", out var requestId) || requestId != inner.RequestId)
                return mismatch;
            if (!TryGetString(root, "version", out var version) || version != inner.Version)
                return mismatch;
            if (!TryGetString(root, "issuedAt", out var issuedAtText) || !TryParseInstant(issuedAtText, out var issuedAt) || issuedAt != inner.IssuedAt)
                return mismatch;
            if (!root.TryGetProperty("decision", out var decision) || decision.ValueKind != JsonValueKind.Object)
                return mismatch;
            if (!TryGetOptionalString(decision, "selectedOption", out var selectedOption) || selectedOption != inner.Decision.SelectedOption)
                return mismatch;
            if (!TryGetStringArray(decision, "selectedOptions", out var selectedOptions) || !StringListsEqual(selectedOptions, inner.Decision.SelectedOptions))
                return mismatch;
            if (!TryGetOptionalString(decision, "value", out var value) || value != inner.Decision.Value)
                return mismatch;
            if (!TryGetString(decision, "timestamp", out var timestampText) || !TryParseInstant(timestampText, out var timestamp) || timestamp != inner.Decision.Timestamp)
                return mismatch;
            if (!root.TryGetProperty("resolution", out var resolution) || resolution.ValueKind != JsonValueKind.Object)
                return mismatch;
            if (!TryGetString(resolution, "method", out var method) || method != "direct" || inner.Resolution.Method != ResolutionMethod.Direct)
                return mismatch;
            if (!resolution.TryGetProperty("endpoint", out var endpoint) || endpoint.ValueKind != JsonValueKind.Object)
                return mismatch;
            if (!TryGetString(endpoint, "type", out var endpointType) || endpointType != inner.Resolution.Endpoint.Type)
                return mismatch;
            if (!TryGetString(endpoint, "id", out var endpointId) || endpointId != inner.Resolution.Endpoint.Id)
                return mismatch;
            if (deviceKeyId != inner.Signature.KeyId || deviceSignatureValue != inner.Signature.Value
                || endpointId != deviceKeyId
                || inner.Signature.Algorithm != SignatureAlgorithm.ES256)
                return mismatch;
            return null;
        }
    }

    private static bool TryGetString(JsonElement element, string propertyName, out string value)
    {
        value = string.Empty;
        if (!element.TryGetProperty(propertyName, out var property) || property.ValueKind != JsonValueKind.String)
            return false;
        value = property.GetString()!;
        return true;
    }

    private static bool TryGetOptionalString(JsonElement element, string propertyName, out string? value)
    {
        value = null;
        if (!element.TryGetProperty(propertyName, out var property) || property.ValueKind == JsonValueKind.Null)
            return true;
        if (property.ValueKind != JsonValueKind.String)
            return false;
        value = property.GetString();
        return true;
    }

    private static bool TryGetStringArray(JsonElement element, string propertyName, out IReadOnlyList<string>? value)
    {
        value = null;
        if (!element.TryGetProperty(propertyName, out var property) || property.ValueKind == JsonValueKind.Null)
            return true;
        if (property.ValueKind != JsonValueKind.Array)
            return false;
        var items = new List<string>();
        foreach (var item in property.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
                return false;
            items.Add(item.GetString()!);
        }
        value = items;
        return true;
    }

    private static bool StringListsEqual(IReadOnlyList<string>? left, IReadOnlyList<string>? right)
    {
        if (left is null || right is null)
            return left is null && right is null;
        return left.SequenceEqual(right);
    }

    private static bool TryParseInstant(string text, out DateTimeOffset value)
    {
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out value);
    }

    private static bool TryCanonicalUuid(string value, out string canonical)
    {
        if (Guid.TryParseExact(value, "D", out var g) || Guid.TryParseExact(value, "N", out g))
        {
            canonical = g.ToString("D");
            return true;
        }
        canonical = string.Empty;
        return false;
    }

    private static string NormalizeRequestId(string requestId) =>
        TryCanonicalUuid(requestId, out var canonical) ? canonical : requestId;

    private static bool RequestIdsMatch(string expected, string actual) =>
        NormalizeRequestId(expected) == NormalizeRequestId(actual);

    private static bool TryDecodeBase64Url(string? value, out byte[] bytes)
    {
        bytes = Array.Empty<byte>();
        if (string.IsNullOrEmpty(value) || value.Length % 4 == 1)
            return false;
        foreach (var c in value)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '-' && c != '_')
                return false;
        }
        try
        {
            bytes = Base64UrlDecode(value);
            return IsCanonicalBase64Url(value, bytes);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static bool IsCanonicalBase64Url(string value, byte[] bytes)
    {
        var reencoded = Convert.ToBase64String(bytes)
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return string.Equals(reencoded, value, StringComparison.Ordinal);
    }

    public async Task<ServiceMetadata?> DiscoverMetadataAsync(
        string resolverBaseUrl,
        CancellationToken cancellationToken = default)
    {
        return await _discovery.GetMetadataAsync(resolverBaseUrl, cancellationToken);
    }

    private static bool VerifySignature(byte[] payload, byte[] signature, Jwk key, SignatureAlgorithm algorithm)
    {
        try
        {
            if (algorithm != SignatureAlgorithm.ES256)
                return false;

            if (key.Crv != "P-256" || key.Kty != "EC")
                return false;

            return VerifyEcSignature(payload, signature, Base64UrlDecode(key.X), Base64UrlDecode(key.Y ?? string.Empty));
        }
        catch
        {
            return false;
        }
    }

    private static bool VerifyEcSignature(byte[] payload, byte[] signature, byte[] xBytes, byte[] yBytes)
    {
        try
        {
            using var ecdsa = System.Security.Cryptography.ECDsa.Create(new System.Security.Cryptography.ECParameters
            {
                Curve = System.Security.Cryptography.ECCurve.NamedCurves.nistP256,
                Q = new System.Security.Cryptography.ECPoint
                {
                    X = xBytes,
                    Y = yBytes
                }
            });

            return ecdsa.VerifyData(payload, signature, System.Security.Cryptography.HashAlgorithmName.SHA256);
        }
        catch
        {
            return false;
        }
    }

    private static string? TryExtractError(string responseBody)
    {
        try
        {
            var doc = System.Text.Json.JsonDocument.Parse(responseBody);
            if (doc.RootElement.TryGetProperty("error", out var errorProp))
                return errorProp.GetString();
            if (doc.RootElement.TryGetProperty("detail", out var detailProp))
                return detailProp.GetString();
        }
        catch
        {
            // Not JSON or no error property
        }
        return null;
    }

    private static byte[] Base64UrlDecode(string encoded)
    {
        var base64 = encoded.Replace('-', '+').Replace('_', '/');
        switch (base64.Length % 4)
        {
            case 2: base64 += "=="; break;
            case 3: base64 += "="; break;
        }
        return Convert.FromBase64String(base64);
    }

    private sealed class ParticipateResponse
    {
        public string? RequestId { get; init; }
    }

    private sealed class StatusResponse
    {
        public RequestStatus Status { get; init; }
        public AttestationEnvelope? Attestation { get; init; }
        public string? SelectedOption { get; init; }
        public IReadOnlyList<string>? SelectedOptions { get; init; }
        public string? Value { get; init; }
    }
}
