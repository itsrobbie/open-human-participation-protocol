using InsuranceClaims.Domain;
using OHPP.Protocol;
using OHPP.Protocol.Models;
using OHPP.Sdk;
using System.Text.Json;

namespace InsuranceClaims.Infrastructure;

/// <summary>
/// Opt-in allow-list of exact trusted HTTPS Resolver origins.
/// Active only when at least one origin is configured (Insurance:ResolverOrigins).
/// When inactive, legacy behaviour is preserved unchanged.
/// </summary>
public sealed class TrustedResolverOrigins
{
    private readonly HashSet<string> _origins = new(StringComparer.OrdinalIgnoreCase);

    public TrustedResolverOrigins(IEnumerable<string>? origins)
    {
        foreach (var value in origins ?? [])
            _origins.Add(Origin(value) ?? throw new ArgumentException("Expected an HTTPS Resolver origin."));
    }

    public bool IsActive => _origins.Count > 0;

    public bool IsAdmittedOrigin(string? value) => Origin(value) is { } origin && _origins.Contains(origin);

    private static string? Origin(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.UserInfo.Length > 0 || uri.PathAndQuery != "/" || uri.Fragment.Length > 0)
            return null;
        return uri.GetLeftPart(UriPartial.Authority);
    }
}

public sealed class OhppClaimsParticipationClient : IParticipationClient
{
    private readonly IOhppRequesterClient _client;
    private readonly string _resolverUrl;
    private readonly string _accessToken;
    private readonly string _appId;
    private readonly IInsuranceRegistrationStore _registrations;
    private readonly TrustedResolverOrigins _trustedOrigins;

    public OhppClaimsParticipationClient(IOhppRequesterClient client, IInsuranceRegistrationStore registrations, string resolverUrl, string accessToken, string appId)
        : this(client, registrations, resolverUrl, accessToken, appId, new TrustedResolverOrigins(null))
    {
    }

    public OhppClaimsParticipationClient(IOhppRequesterClient client, IInsuranceRegistrationStore registrations, string resolverUrl, string accessToken, string appId, TrustedResolverOrigins trustedOrigins)
    {
        _client = client;
        _resolverUrl = resolverUrl;
        _accessToken = accessToken;
        _appId = appId;
        _registrations = registrations;
        _trustedOrigins = trustedOrigins ?? new TrustedResolverOrigins(null);
    }

    private (string Origin, string Token, string User, ParticipationBinding? Binding)? Route(
        RegistrationResponse? registration, string userId)
    {
        if (!_trustedOrigins.IsActive)
        {
            var origin = string.IsNullOrWhiteSpace(_resolverUrl) ? registration?.ResolverBaseUrl ?? "" : _resolverUrl;
            return (origin, registration?.AccessToken ?? _accessToken, registration?.UserId ?? userId, null);
        }
        if (registration is null || !_trustedOrigins.IsAdmittedOrigin(registration.ResolverBaseUrl) ||
            string.IsNullOrWhiteSpace(registration.ChallengeId) || string.IsNullOrWhiteSpace(registration.AccessToken) ||
            string.IsNullOrWhiteSpace(registration.UserId))
            return null;
        return (registration.ResolverBaseUrl, registration.AccessToken, registration.UserId,
            new ParticipationBinding(registration.ResolverBaseUrl, registration.ChallengeId));
    }

    public async Task<ParticipationRequestResult> RequestAsync(InsuranceClaim claim, ParticipationScenario scenario, CancellationToken cancellationToken = default)
    {
        var registration = await _registrations.GetForAppUserAsync(claim.UserId, cancellationToken);
        if (Route(registration, claim.UserId) is not { } route)
            return new ParticipationRequestResult(false, Error: "No admitted Resolver registration for this user.");
        var request = new ParticipationRequestBuilder().ForUser(route.User).FromApp(_appId)
            .WithSummary($"Insurance claim {claim.ClaimNumber}").WithDescription(scenario.Description)
            .WithCategory("insurance-claim").OfType(scenario.RequestType);
        if (scenario.RequestType is RequestType.Select or RequestType.Multiselect)
        {
            foreach (var option in scenario.Options)
                request.AddOption(option.Key, option.Label);
        }
        else
        {
            request.WithPlaceholder(scenario.Options.Single().Label);
            if (scenario.RequestType == RequestType.Number)
            {
                request.WithKeyboard("decimal").WithInputValidation(new InputValidation
                {
                    Required = true,
                    Min = 0.01,
                    Max = 10_000
                });
            }
        }
        var result = await _client.SendRequestAsync(request.ExpiresIn(TimeSpan.FromMinutes(10)).Build(), route.Origin, route.Token, cancellationToken);
        return result.Success
            ? new ParticipationRequestResult(true, result.RequestId, Binding: route.Binding)
            : new ParticipationRequestResult(false, Error: result.Error);
    }

    public async Task<ParticipationStatus> GetStatusAsync(string requestId, string userId, CancellationToken cancellationToken = default, ParticipationBinding? binding = null)
    {
        var registration = await _registrations.GetForAppUserAsync(userId, cancellationToken);
        // The reference Resolver reuses a registration id on relink, so pin the challenge too.
        if (Route(registration, userId) is not { } route || route.Binding != binding)
            return new ParticipationStatus(false, IsAttestationValid: false, AttestationError: "Resolver link changed.");
        var resolverUrl = route.Origin;
        var result = await _client.GetStatusAsync(requestId, resolverUrl, route.Token, cancellationToken);

        // A lost synthetic registration or request cannot produce a decision. End the local
        // wait on refresh so the user can disconnect. Transient errors remain retryable.
        if (_trustedOrigins.IsActive && !result.Success && result.HttpStatusCode is 401 or 404)
            return new ParticipationStatus(false, IsExpired: true);

        // Only expose actionable fields from a verified decision bound to the polled request.
        if (result.Status != RequestStatus.Resolved)
        {
            return new ParticipationStatus(
                IsResolved: false,
                IsExpired: result.Status == RequestStatus.Expired);
        }

        if (result.Attestation?.InnerAttestation?.Decision is null)
        {
            var missing = VerificationResult.Invalid("Resolved response did not include an attestation.");
            return new ParticipationStatus(
                IsResolved: true,
                IsAttestationValid: missing.Valid,
                AttestationError: missing.Error);
        }

        var attestation = result.Attestation;
        if (!string.Equals(attestation.InnerAttestation.RequestId, requestId, StringComparison.Ordinal))
        {
            var mismatch = VerificationResult.Invalid(
                $"Attestation request ID '{attestation.InnerAttestation.RequestId}' does not match polled request '{requestId}'.");
            return new ParticipationStatus(
                IsResolved: true,
                IsAttestationValid: mismatch.Valid,
                AttestationError: mismatch.Error);
        }

        var verification = _trustedOrigins.IsActive
            ? await _client.VerifyDirectDeviceAttestationAsync(attestation, requestId, resolverUrl, cancellationToken)
            : await _client.VerifyAttestationAsync(attestation, resolverUrl, cancellationToken);
        if (!verification.Valid)
        {
            return new ParticipationStatus(
                IsResolved: true,
                IsAttestationValid: verification.Valid,
                AttestationError: verification.Error);
        }

        var decision = attestation.InnerAttestation.Decision;
        return new ParticipationStatus(
            IsResolved: true,
            SelectedOption: decision.SelectedOption,
            SelectedOptions: decision.SelectedOptions,
            Value: decision.Value,
            AttestationPayload: JsonSerializer.Serialize(attestation),
            IsAttestationValid: true);
    }
}
