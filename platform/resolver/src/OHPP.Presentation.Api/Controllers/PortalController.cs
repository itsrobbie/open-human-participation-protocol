using Microsoft.AspNetCore.Mvc;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using System.Text.Json;
using OHPP.Domain.Auth;
using OHPP.Domain.Attestation;
using OHPP.Domain.Participation;
using OHPP.Domain.Registration;
using OHPP.Domain.Shared;
using OHPP.Presentation.Api.Filters;
using OHPP.Services.Participation;

namespace OHPP.Presentation.Api.Controllers;

[Route("api")]
[RequireTokenType(TokenType.IdentityProvider)]
public sealed class PortalController : OhppControllerBase
{
    private readonly IUserRepository _userRepo;
    private readonly IDeviceTokenRepository _deviceRepo;
    private readonly IAppRegistrationRepository _appRepo;
    private readonly IPendingRequestRepository _pendingRepo;
    private readonly IParticipationRecordRepository _recordRepo;
    private readonly ITokenGenerator _tokenGenerator;
    private readonly ICounterSigningService _counterSigningService;
    private readonly IClock _clock;
    private readonly ProviderParticipationService _providerParticipation;

    public PortalController(
        IUserRepository userRepo,
        IDeviceTokenRepository deviceRepo,
        IAppRegistrationRepository appRepo,
        IPendingRequestRepository pendingRepo,
        IParticipationRecordRepository recordRepo,
        ITokenGenerator tokenGenerator,
        ICounterSigningService counterSigningService,
        IClock clock,
        ProviderParticipationService providerParticipation)
    {
        _userRepo = userRepo;
        _deviceRepo = deviceRepo;
        _appRepo = appRepo;
        _pendingRepo = pendingRepo;
        _recordRepo = recordRepo;
        _tokenGenerator = tokenGenerator;
        _counterSigningService = counterSigningService;
        _clock = clock;
        _providerParticipation = providerParticipation;
    }

    // --- User Profile ---

    [HttpPost("users/me", Name = "CreateOrGetProfile")]
    public async Task<IActionResult> CreateOrGetProfile()
    {
        // User is already created/updated during token resolution in AuthenticationService.
        // This endpoint returns the current user record.
        var user = await _userRepo.GetByIdAsync(UserId);
        if (user is null)
            return NotFound();

        return Ok(user);
    }

    [HttpGet("users/me/summary", Name = "GetUserSummary")]
    public async Task<IActionResult> GetSummary()
    {
        var user = await _userRepo.GetByIdAsync(UserId);
        if (user is null) return NotFound();

        var pendingCount = await _pendingRepo.CountPendingByUserIdAsync(UserId);
        var apps = await _appRepo.GetByUserIdAsync(UserId);
        var devices = await _deviceRepo.GetActiveByUserIdAsync(UserId);

        return Ok(new
        {
            user.DisplayName,
            user.Email,
            pendingCount,
            activeApps = apps.Count(a => a.IsActive),
            activeDevices = devices.Count
        });
    }

    // --- History ---

    [HttpGet("history", Name = "GetParticipationHistory")]
    [ProducesResponseType(typeof(PagedResult<HistoryEntry>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetHistory([FromQuery] int page = 1, [FromQuery] int pageSize = 20)
    {
        var result = await _recordRepo.GetByUserIdAsync(UserId, page, pageSize);
        var requests = await _pendingRepo.GetHistoryRequestsAsync(UserId, result.Items.Select(r => r.RequestId).ToArray());
        return Ok(new PagedResult<HistoryEntry>
        {
            Items = result.Items.Select(r => HistoryEntry.From(r, requests.GetValueOrDefault(r.RequestId))).ToList(),
            TotalCount = result.TotalCount,
            Page = result.Page,
            PageSize = result.PageSize
        });
    }

    [HttpGet("history/{id:guid}", Name = "GetParticipationHistoryDetail")]
    [ProducesResponseType(typeof(HistoryEntry), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetHistoryDetail(Guid id)
    {
        var record = await _recordRepo.GetByRequestIdAsync(id);
        if (record is null || record.UserId != UserId)
            return NotFound();

        var request = await _pendingRepo.GetByIdAsync(id);
        return Ok(HistoryEntry.From(record, request, includeProof: true));
    }

    // --- Devices ---

    [HttpGet("devices", Name = "GetUserDevices")]
    public async Task<IActionResult> GetDevices()
    {
        // Only show active devices: a revoked device is not a "connected" device
        // and should not clutter the portal.
        var devices = await _deviceRepo.GetActiveByUserIdAsync(UserId);
        return Ok(devices.Select(d => new
        {
            d.Id, d.Name, d.DeviceType, d.IsActive,
            d.RegisteredAt, d.LastSeenAt,
            hasKey = d.PublicKey is not null
        }));
    }

    [HttpPost("devices/resume", Name = "ResumeDevice")]
    [ProducesResponseType(typeof(ResumeDeviceResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> ResumeDevice([FromBody] ResumeDeviceRequest request)
    {
        if (!Guid.TryParseExact(request.DeviceIdentifier, "D", out var install) || install == Guid.Empty ||
            request.Algorithm != "ES256" || !IsP256PublicKey(request.PublicKey))
            return BadRequest();

        var device = await _deviceRepo.GetByUserAndDeviceIdentifierAsync(UserId, request.DeviceIdentifier);
        if (device is null)
            return Ok(new ResumeDeviceResponse("new"));
        if (!device.IsActive)
            return Ok(new ResumeDeviceResponse("revoked"));
        if (device.PublicKey != request.PublicKey || device.KeyAlgorithm != request.Algorithm)
            return Ok(new ResumeDeviceResponse("changed"));

        var token = _tokenGenerator.GenerateDeviceToken();
        if (device.Id == Guid.Empty || string.IsNullOrWhiteSpace(token) ||
            !await _deviceRepo.TryRotateTokenAsync(device, token))
            return Conflict();

        return Ok(new ResumeDeviceResponse("ready", device.Id, token));
    }

    private static bool IsP256PublicKey(string pem)
    {
        if (string.IsNullOrWhiteSpace(pem) || !PemEncoding.TryFind(pem, out var fields) ||
            pem[fields.Label] != "PUBLIC KEY" || pem[fields.Location] != pem.Trim())
            return false;

        try
        {
            using var key = ECDsa.Create();
            key.ImportFromPem(pem);
            return key.ExportParameters(false).Curve.Oid.Value == ECCurve.NamedCurves.nistP256.Oid.Value;
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException)
        {
            return false;
        }
    }

    [HttpPost("devices", Name = "CreateDevice")]
    public async Task<IActionResult> CreateDevice([FromBody] CreateDeviceRequest request)
    {
        // Idempotent registration keyed on (user, stable install id): the same
        // physical device must never appear twice. When the client supplies a
        // DeviceIdentifier and a device already exists for it, reactivate and
        // return the existing device (rotating its token) instead of inserting
        // a duplicate. Clients that don't yet send an identifier fall back to
        // create (legacy behaviour).
        if (!string.IsNullOrWhiteSpace(request.DeviceIdentifier))
        {
            var existing = await _deviceRepo.GetByUserAndDeviceIdentifierAsync(
                UserId, request.DeviceIdentifier);
            if (existing is not null)
            {
                existing.Name = request.Name;
                existing.DeviceType = request.DeviceType;
                existing.IsActive = true;
                existing.DeviceToken = _tokenGenerator.GenerateDeviceToken();
                existing.LastSeenAt = DateTimeOffset.UtcNow;
                await _deviceRepo.UpdateAsync(existing);
                return Created($"/api/devices/{existing.Id}",
                    new { existing.Id, existing.Name, existing.DeviceToken });
            }
        }

        var device = new Device
        {
            Id = Guid.NewGuid(),
            UserId = UserId,
            Name = request.Name,
            DeviceType = request.DeviceType,
            DeviceIdentifier = string.IsNullOrWhiteSpace(request.DeviceIdentifier)
                ? null
                : request.DeviceIdentifier,
            DeviceToken = _tokenGenerator.GenerateDeviceToken(),
            IsActive = true,
            RegisteredAt = DateTimeOffset.UtcNow
        };

        await _deviceRepo.CreateAsync(device);
        return Created($"/api/devices/{device.Id}", new { device.Id, device.Name, device.DeviceToken });
    }

    [HttpDelete("devices/{id:guid}", Name = "RevokeDevice")]
    public async Task<IActionResult> RevokeDevice(Guid id)
    {
        var device = await _deviceRepo.GetByIdAsync(id);
        if (device is null || device.UserId != UserId)
            return NotFound();

        device.IsActive = false;
        await _deviceRepo.UpdateAsync(device);
        return NoContent();
    }

    // --- Registered Apps ---

    [HttpGet("registrations/apps", Name = "GetRegisteredApps")]
    public async Task<IActionResult> GetRegisteredApps()
    {
        // Only show active (non-revoked) registrations: a revoked app is not a
        // "connected" app and should not appear in the portal. Revoked rows are
        // retained for history but filtered from this list.
        var apps = await _appRepo.GetByUserIdAsync(UserId);
        return Ok(apps
            .Where(a => a.IsActive)
            .Select(a => new
            {
                a.Id, a.AppId, a.AppName, a.AppIcon,
                a.RegisteredAt, a.RevokedAt, a.IsActive
            }));
    }

    [HttpDelete("registrations/apps/{id:guid}", Name = "RevokeRegisteredApp")]
    public async Task<IActionResult> RevokeApp(Guid id)
    {
        var app = await _appRepo.GetByIdAsync(id);
        if (app is null || app.UserId != UserId)
            return NotFound();

        if (app.RevokedAt is not null)
            return Conflict(new { error = "App already revoked" });

        app.RevokedAt = DateTimeOffset.UtcNow;
        await _appRepo.UpdateAsync(app);
        await _pendingRepo.CancelAllForAppRegistrationAsync(id);

        return NoContent();
    }

    // --- Web Approvals (fallback — only available when no devices with keys exist) ---

    [HttpGet("web-approvals/status", Name = "GetWebApprovalsStatus")]
    public async Task<IActionResult> GetWebApprovalsStatus()
    {
        var enabled = !await HasActiveDeviceWithKeyAsync();
        return Ok(new
        {
            enabled,
            reason = enabled ? (string?)null : "Disabled — you have a registered device with a key"
        });
    }

    [HttpGet("web-approvals/pending", Name = "GetWebApprovalsPending")]
    public async Task<IActionResult> GetWebPending()
    {
        if (await HasActiveDeviceWithKeyAsync())
            return StatusCode(403, new { error = "Web approvals are disabled when you have registered devices" });

        var pending = await _pendingRepo.GetPendingByUserIdAsync(UserId);
        var delegated = await _pendingRepo.GetDelegatedPendingAsync(UserId, _clock.UtcNow, HttpContext.RequestAborted);

        // Device-bound cards retain routing metadata only, even after revocation.
        var enriched = pending.Concat(delegated).Select(p =>
        {
            var original = TryParseRequestPayload(p.RequestPayload);
            var payload = p.RequiresDevice ? null : original;
            return new
            {
                p.Id,
                p.AppId,
                actionSummary = p.RequiresDevice ? "Device required" : p.ActionSummary,
                description = payload?.Description,
                rationale = payload?.Rationale,
                category = original?.Action?.Category,
                requiresDevice = p.RequiresDevice,
                type = p.Type.ToLowerInvariant(),
                options = payload?.Options,
                placeholder = payload?.Placeholder,
                masked = payload?.Masked ?? false,
                keyboard = payload?.Keyboard,
                expiresAt = p.ExpiresAt,
                createdAt = p.CreatedAt,
                delegatedTo = p.DelegatedToUserId,
                delegatedToMe = p.UserId != UserId,
            };
        });

        return Ok(enriched);
    }

    [HttpPost("web-approvals/{requestId:guid}/delegate", Name = "DelegateWebApproval")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> WebDelegate(Guid requestId, [FromBody] WebDelegateRequest request)
    {
        if (await HasActiveDeviceWithKeyAsync())
            return StatusCode(403, new { error = "Web approvals are disabled when you have registered devices" });

        var result = await _providerParticipation.DelegateAsync(
            requestId, UserId, request.DelegateUserId, HttpContext.RequestAborted);

        return result.IsSuccess ? NoContent() : WebApprovalError(result.Error!);
    }

    [HttpPost("web-approvals/{requestId:guid}/resolve", Name = "ResolveWebApproval")]
    public async Task<IActionResult> WebResolve(Guid requestId, [FromBody] WebResolveRequest request)
    {
        if (await HasActiveDeviceWithKeyAsync())
            return StatusCode(403, new { error = "Web approvals are disabled when you have registered devices" });

        var pending = await _pendingRepo.GetByIdAsync(requestId);
        if (pending is null || (pending.UserId != UserId && pending.DelegatedToUserId != UserId))
            return NotFound();

        if (pending.RequiresDevice)
            return StatusCode(403, new { error = "This request requires the enrolled device" });

        if (pending.UserId != UserId)
        {
            if (request.SelectedOptions is not null || request.Value is not null)
                return BadRequest(new { error = "Only selectedOption is supported for a delegated decision" });

            var result = await _providerParticipation.ResolveDelegatedAsync(
                pending, UserId, request.SelectedOption, HttpContext.RequestAborted);
            return result.IsSuccess
                ? Ok(new { status = "resolved", selectedOption = request.SelectedOption, value = request.Value })
                : WebApprovalError(result.Error!);
        }

        if (pending.Status != "Pending"
            || (pending.ExpiresAt is { } expiry && expiry <= _clock.UtcNow))
            return Conflict(new { error = "The request is no longer pending" });

        if (pending.DelegatedToUserId is not null)
            return Conflict(new { error = "The request is assigned to its delegate" });

        // Validate the response against the request's options (for Select/Multiselect)
        var validationError = ValidateWebResponse(request, pending);
        if (validationError is not null)
            return BadRequest(new { error = validationError });

        // Build decision payload matching the protocol's attestation structure
        var now = _clock.UtcNow;
        var decisionPayload = JsonSerializer.Serialize(new
        {
            requestId = pending.Id.ToString(),
            selectedOption = request.SelectedOption,
            selectedOptions = request.SelectedOptions,
            value = request.Value,
            method = "WebApproval",
            decisionTimestamp = now.ToString("o")
        });
        var attestationResult = await _counterSigningService.CounterSignAsync(
            decisionPayload,
            "identity-provider-authenticated",
            $"web:{UserId}");
        if (attestationResult.IsFailure)
            return StatusCode(503, new { error = "Could not create the participation attestation" });

        // Always "Resolved" — the resolver does not interpret the answer semantically.
        // The requesting app reads the decision payload to determine what the user chose.
        var record = new ParticipationRecord
        {
            Id = Guid.NewGuid(),
            RequestId = pending.Id,
            UserId = UserId,
            AppRegistrationId = pending.AppRegistrationId,
            Status = "Resolved",
            AppId = pending.AppId,
            AppName = pending.AppId,
            ActionSummary = pending.ActionSummary,
            Type = pending.Type,
            DecisionPayload = decisionPayload,
            AttestationPayload = attestationResult.Value,
            ResolutionMethod = "WebApproval",
            CreatedAt = pending.CreatedAt,
            ResolvedAt = now
        };
        if (!await _pendingRepo.TryCompleteAsync(record, pending.DelegatedToUserId, _clock.UtcNow, HttpContext.RequestAborted))
            return Conflict(new { error = "The request is no longer pending" });

        return Ok(new { status = "resolved", selectedOption = request.SelectedOption, value = request.Value });
    }

    private IActionResult WebApprovalError(Error error) => error.Code switch
    {
        "VALIDATION_ERROR" => BadRequest(new { error = error.Message }),
        "NOT_FOUND" => NotFound(),
        "FORBIDDEN" => StatusCode(403, new { error = error.Message }),
        "CONFLICT" => Conflict(new { error = error.Message }),
        _ => StatusCode(503, new { error = "Could not create the participation attestation" })
    };

    private static string? ValidateWebResponse(WebResolveRequest request, PendingRequest pending)
    {
        var type = pending.Type.ToLowerInvariant();

        if (type is "select")
        {
            if (string.IsNullOrWhiteSpace(request.SelectedOption))
                return "selectedOption is required for Select type requests";

            // Validate against the request's options
            var payload = TryParseRequestPayload(pending.RequestPayload);
            if (payload?.Options is { Count: > 0 })
            {
                var validKeys = payload.Options.Select(o => o.Key).ToList();
                if (!validKeys.Contains(request.SelectedOption))
                    return $"'{request.SelectedOption}' is not a valid option. Valid options: {string.Join(", ", validKeys)}";
            }
        }
        else if (type is "multiselect")
        {
            if (request.SelectedOptions is null || request.SelectedOptions.Count == 0)
                return "selectedOptions is required for Multiselect type requests";
        }
        else if (type is "text" or "number" or "date" or "datetime")
        {
            if (string.IsNullOrWhiteSpace(request.Value))
                return "value is required for this request type";
        }
        // Signature type just requires submission (acknowledgement)

        return null;
    }

    private static ParsedRequestPayload? TryParseRequestPayload(string requestPayloadJson)
    {
        try
        {
            return JsonSerializer.Deserialize<ParsedRequestPayload>(requestPayloadJson, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });
        }
        catch
        {
            return null;
        }
    }

    private async Task<bool> HasActiveDeviceWithKeyAsync()
    {
        var devices = await _deviceRepo.GetActiveByUserIdAsync(UserId);
        return WebApprovalEligibility.HasActiveKeyedDevice(devices);
    }
}

public sealed record ResumeDeviceRequest(string DeviceIdentifier, string PublicKey, string Algorithm);
public sealed record ResumeDeviceResponse(
    string Status,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? Id = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DeviceToken = null);

public sealed record CreateDeviceRequest(string Name, string DeviceType, string? DeviceIdentifier = null);

public sealed record WebDelegateRequest(Guid DelegateUserId);

public sealed record WebResolveRequest(
    string? SelectedOption,
    IReadOnlyList<string>? SelectedOptions,
    string? Value
);

/// <summary>
/// Lightweight DTO for deserialising the stored RequestPayload JSON to expose to the portal.
/// Matches the ParticipationRequest structure from the SDK.
/// </summary>
internal sealed class ParsedRequestPayload
{
    public ParsedActionInfo? Action { get; set; }
    public string? Placeholder { get; set; }
    public bool Masked { get; set; }
    public string? Keyboard { get; set; }
    public IReadOnlyList<ParsedRequestOption>? Options { get; set; }

    // Convenience accessors for the enriched response
    public string? Description => Action?.Description;
    public string? Rationale => Action?.Rationale;
}

internal sealed class ParsedActionInfo
{
    public string? Summary { get; set; }
    public string? Description { get; set; }
    public string? Rationale { get; set; }
    public string? Category { get; set; }
}

internal sealed class ParsedRequestOption
{
    public required string Key { get; set; }
    public required string Label { get; set; }
    public bool FreeText { get; set; }
}
