using OHPP.Protocol.Models;

namespace OHPP.Sdk;

/// <summary>
/// Primary interface for Requester applications to interact with an OHPP Resolver.
/// </summary>
public interface IOhppRequesterClient
{
    /// <summary>
    /// Sends a participation request to the Resolver for the given user.
    /// Returns the request ID for subsequent status polling.
    /// </summary>
    Task<ParticipationResult> SendRequestAsync(
        ParticipationRequest request,
        string resolverBaseUrl,
        string accessToken,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Polls the Resolver for the current status of a participation request.
    /// The result is a transport response. Verify a resolved attestation separately
    /// and use the signed inner decision.
    /// </summary>
    Task<RequestStatusResult> GetStatusAsync(
        string requestId,
        string resolverBaseUrl,
        string accessToken,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Cancels a pending participation request.
    /// </summary>
    Task<CancelResult> CancelRequestAsync(
        string requestId,
        string resolverBaseUrl,
        string accessToken,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Verifies an attestation envelope's outer signature against the Resolver's JWKS.
    /// When the envelope carries direct-device proof, that proof is verified as well
    /// and any failure is rejected without falling back to the Resolver-only evidence.
    /// </summary>
    Task<VerificationResult> VerifyAttestationAsync(
        AttestationEnvelope envelope,
        string resolverBaseUrl,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Verifies the signed attestation and any supplied device proof against the Resolver's
    /// JWKS, binding the signed request ID to <paramref name="expectedRequestId"/>.
    /// Accepts any supported resolution method with valid evidence.
    /// </summary>
    Task<VerificationResult> VerifyRequestAttestationAsync(
        AttestationEnvelope envelope,
        string expectedRequestId,
        string resolverBaseUrl,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(VerificationResult.Invalid(
            "VerifyRequestAttestationAsync is not implemented by this client; request binding cannot be verified."));
    }

    /// <summary>
    /// Verifies an attestation envelope and requires direct-device proof
    /// bound to <paramref name="expectedRequestId"/>. A missing or invalid
    /// device proof is rejected; there is no fallback to Resolver-only evidence.
    /// </summary>
    Task<VerificationResult> VerifyDirectDeviceAttestationAsync(
        AttestationEnvelope envelope,
        string expectedRequestId,
        string resolverBaseUrl,
        CancellationToken cancellationToken = default)
    {
        // Fail closed: only a concrete implementation that verifies the device
        // proof may succeed here. Never silently accept outer-only evidence.
        return Task.FromResult(VerificationResult.Invalid(
            "VerifyDirectDeviceAttestationAsync is not implemented by this client; direct device proof cannot be verified."));
    }

    /// <summary>
    /// Verifies an attestation envelope for a request-bound direct-only
    /// policy, binding it to <paramref name="expectedRequestId"/>. A
    /// verified signed <c>direct</c> result (for example a Resolver-trusted
    /// authenticated browser response with no device proof) satisfies it;
    /// automated, delegated, unknown, mismatched or blank-ID results are
    /// rejected. When the envelope carries device proof, that proof must
    /// also verify; a supplied invalid proof is rejected with no fallback.
    /// No device proof is required.
    /// </summary>
    Task<VerificationResult> VerifyDirectAttestationAsync(
        AttestationEnvelope envelope,
        string expectedRequestId,
        string resolverBaseUrl,
        CancellationToken cancellationToken = default)
    {
        // Fail closed: only a concrete implementation that verifies the
        // signed method, the request binding and any supplied device proof
        // may succeed here, mirroring VerifyDirectDeviceAttestationAsync.
        return Task.FromResult(VerificationResult.Invalid(
            "VerifyDirectAttestationAsync is not implemented by this client; direct-only proof cannot be verified."));
    }

    /// <summary>
    /// Discovers the Resolver's service metadata from /.well-known/ohpp/metadata.
    /// </summary>
    Task<ServiceMetadata?> DiscoverMetadataAsync(
        string resolverBaseUrl,
        CancellationToken cancellationToken = default);
}
