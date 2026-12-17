using OHPP.Domain.Auth;
using OHPP.Domain.Participation;
using OHPP.Domain.Registration;
using OHPP.Domain.Shared;

namespace OHPP.Services.Participation;

public sealed class ParticipationRequestService : IParticipationRequestService
{
    private readonly IPendingRequestRepository _pendingRequestRepo;
    private readonly IDeviceTokenRepository _deviceTokenRepo;
    private readonly IAppRegistrationRepository _appRegistrationRepo;
    private readonly IRateLimitStore _rateLimitStore;
    private readonly INotificationService _notificationService;
    private readonly INotificationChannel _notificationChannel;
    private readonly IRequestValidator _requestValidator;
    private readonly IRequestDeserialiser _requestDeserialiser;
    private readonly IClock _clock;
    private readonly ProviderParticipationService? _providerParticipation;

    private const int MaxPendingRequestsPerUser = 50;
    private static readonly TimeSpan RateLimitWindow = TimeSpan.FromMinutes(1);

    public ParticipationRequestService(
        IPendingRequestRepository pendingRequestRepo,
        IDeviceTokenRepository deviceTokenRepo,
        IAppRegistrationRepository appRegistrationRepo,
        IRateLimitStore rateLimitStore,
        INotificationService notificationService,
        INotificationChannel notificationChannel,
        IRequestValidator requestValidator,
        IRequestDeserialiser requestDeserialiser,
        IClock clock,
        ProviderParticipationService? providerParticipation = null)
    {
        _pendingRequestRepo = pendingRequestRepo;
        _deviceTokenRepo = deviceTokenRepo;
        _appRegistrationRepo = appRegistrationRepo;
        _rateLimitStore = rateLimitStore;
        _notificationService = notificationService;
        _notificationChannel = notificationChannel;
        _requestValidator = requestValidator;
        _requestDeserialiser = requestDeserialiser;
        _clock = clock;
        _providerParticipation = providerParticipation;
    }

    public async Task<Result<PendingRequest>> SubmitRequestAsync(
        Guid appRegistrationId,
        Guid userId,
        string appId,
        string requestPayloadJson,
        CancellationToken cancellationToken = default)
    {
        // Deserialise request
        var request = _requestDeserialiser.Deserialise(requestPayloadJson);
        if (request is null)
            return Error.Validation("Invalid request payload JSON", new[]
            {
                new ValidationFailure { Field = "body", Message = "Could not deserialise request" }
            });

        // Validate userId matches request
        if (request.UserId != userId.ToString())
            return Error.Validation("User ID mismatch", new[]
            {
                new ValidationFailure { Field = "validation.userId", Message = "Does not match authenticated user" }
            });

        // Check app registration is still active (not revoked)
        var appRegistration = await _appRegistrationRepo.GetByIdAsync(appRegistrationId, cancellationToken);
        if (appRegistration is null || !appRegistration.IsActive)
            return Error.Unauthorized("App registration is revoked or not found");

        // The payload appId must match the authenticated registration.
        if (!string.Equals(request.AppId, appRegistration.AppId, StringComparison.Ordinal)
            || !string.Equals(request.AppId, appId, StringComparison.Ordinal))
            return Error.Forbidden("Request appId does not match the authenticated app registration");

        // Validate request payload using protocol validator
        var validationErrors = _requestValidator.Validate(requestPayloadJson, _clock.UtcNow);
        if (validationErrors.Count > 0)
        {
            var failures = validationErrors
                .Select(e => new ValidationFailure { Field = "request", Message = e })
                .ToArray();
            return Error.Validation("Request validation failed", failures);
        }

        // A client-supplied UUID becomes the request identity; legacy opaque
        // ids keep a Resolver-allocated id.
        Guid? requestedId = Guid.TryParseExact(request.Id, "D", out var dFormat) ? dFormat
            : Guid.TryParseExact(request.Id, "N", out var nFormat) ? nFormat
            : null;
        if (requestedId.HasValue
            && await _pendingRequestRepo.GetByIdAsync(requestedId.Value, cancellationToken) is not null)
            return Error.Conflict("A request with this id already exists");

        // Rate limit check
        var rateLimitKey = $"participation:{appId}:{userId}";
        if (await _rateLimitStore.IsRateLimitedAsync(rateLimitKey, MaxPendingRequestsPerUser, RateLimitWindow, cancellationToken))
            return Error.RateLimited("Participation request rate limit exceeded");

        var (requiresDevice, eligibleDevice) = _providerParticipation is null
            ? (false, null)
            : await _providerParticipation.GetDeviceRequirementAsync(userId, appId, request.Category, cancellationToken);

        var pendingRequest = new PendingRequest
        {
            Id = requestedId ?? Guid.NewGuid(),
            AppRegistrationId = appRegistrationId,
            UserId = userId,
            Status = "Pending",
            RequestPayload = requestPayloadJson,
            AppId = appId,
            ActionSummary = request.Summary,
            Type = request.Type,
            CreatedAt = _clock.UtcNow,
            ExpiresAt = request.Expiry,
            ResolvedAt = null,
            RequiresDevice = requiresDevice,
            RequiredDeviceId = eligibleDevice?.Id,
            RequiredDevicePublicKey = eligibleDevice?.PublicKey,
            RequiredDeviceType = eligibleDevice?.DeviceType
        };

        try
        {
            pendingRequest = await _pendingRequestRepo.CreateAsync(pendingRequest, cancellationToken);
        }
        catch (DuplicateRequestException)
        {
            return Error.Conflict("A request with this id already exists");
        }

        // Increment rate limit counter
        await _rateLimitStore.IncrementAsync(rateLimitKey, RateLimitWindow, cancellationToken);

        if (_providerParticipation is not null)
        {
            try
            {
                if (await _providerParticipation.TryApplyRuleAsync(pendingRequest, cancellationToken))
                    return pendingRequest;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The request was accepted before the optional rule ran. A
                // completion may have committed even if its response failed.
                try
                {
                    // Read fresh storage, not the same tracked pending entity.
                    var saved = await _pendingRequestRepo.GetByIdForAppAsync(
                        pendingRequest.Id, appRegistrationId, cancellationToken);
                    if (saved is not null && saved.Status != "Pending")
                        return pendingRequest;
                }
                catch (Exception readError) when (readError is not OperationCanceledException)
                {
                    // If storage is unavailable, still deliver a best-effort
                    // notification. Clients read the current state on open.
                }
            }
        }

        // Notify devices (fire-and-forget — failure is non-fatal)
        try
        {
            await _notificationService.NotifyNewRequestAsync(userId, pendingRequest, cancellationToken);
        }
        catch
        {
            // Notification failure should not fail request submission
        }

        return pendingRequest;
    }
}
