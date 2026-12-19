using System.Text.Json;
using OHPP.Domain.Attestation;
using OHPP.Domain.Auth;
using OHPP.Domain.Participation;
using OHPP.Domain.Shared;
using OHPP.Protocol;
using OHPP.Protocol.Models;
using OHPP.Protocol.Serialisation;

namespace OHPP.Services.Participation;

/// <summary>
/// Shared web-approval eligibility predicate, mirroring the Portal rule:
/// a user with an active keyed device participates by device, not browser.
/// </summary>
public static class WebApprovalEligibility
{
    public static bool HasActiveKeyedDevice(IReadOnlyList<Device> devices) =>
        devices.Any(device => device.IsActive && device.PublicKey is not null);
}

public sealed class ProviderParticipationService(
    IPendingRequestRepository requests,
    IRuleRepository rules,
    IUserRepository users,
    ICounterSigningService signer,
    IClock clock,
    IDeviceTokenRepository devices,
    IReadOnlyList<DeviceRequiredScope>? deviceRequiredScopes = null)
{
    public async Task<(bool Required, Device? EligibleDevice)> GetDeviceRequirementAsync(
        Guid userId, string appId, string? category, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(category))
            return (false, null);

        var matchingScopes = deviceRequiredScopes?.Where(scope => scope.AppId == appId && scope.Category == category)
            .ToArray() ?? [];
        // Only unanimous operator opt-in can allow CLI. Owner requirements always mean iOS.
        var iosOnly = matchingScopes.Any(scope => !scope.AllowCli)
            || (await rules.GetByUserIdAsync(userId, cancellationToken)).Any(rule =>
                rule.UserId == userId && rule.Enabled && rule.AuthLevel == ParticipationRule.RequiredDeviceAuthLevel
                && rule.AppId == appId && !rule.AutoRespondEnabled
                && rule.Conditions.Count == 1 && rule.Conditions.Any(condition =>
                    condition.Field == "category" && condition.Operator == "equals" && condition.Value == category));
        if (!iosOnly && matchingScopes.Length == 0)
            return (false, null);

        var enrollments = await devices.GetActiveByUserIdAsync(userId, cancellationToken);
        var eligible = enrollments.Where(device => device.UserId == userId && device.IsActive
            && (device.DeviceType == "ios" || (!iosOnly && device.DeviceType == "cli"))
            && device.KeyAlgorithm == "ES256"
            && !string.IsNullOrWhiteSpace(device.PublicKey)).Take(2).ToArray();

        // A scoped rule cannot silently choose between multiple enrollments.
        return (true, eligible.Length == 1 ? eligible[0] : null);
    }

    public async Task<bool> TryApplyRuleAsync(PendingRequest pending, CancellationToken cancellationToken = default)
    {
        if (pending.RequiresDevice || !IsLive(pending, clock.UtcNow) || pending.DelegatedToUserId is not null)
            return false;

        var request = ReadSelect(pending);
        if (request is null)
            return false;

        var candidates = await rules.GetByUserIdAsync(pending.UserId, cancellationToken);
        var rule = FindWinningRule(candidates, pending, request);
        if (rule is null || rule.AppId != pending.AppId || rule.AuthLevel != "none" || !rule.AutoRespondEnabled
            || !HasConsentedOption(request, rule) || !string.IsNullOrEmpty(rule.AutoRespondValue)
            || string.IsNullOrWhiteSpace(rule.Name))
            return false;

        var now = clock.UtcNow;
        if (!IsLive(pending, now))
            return false;

        var decision = new DecisionInfo { SelectedOption = rule.AutoRespondOption, Timestamp = now };
        var attestation = await signer.SignRuleAsync(pending.Id, decision, rule.Id, rule.Name, cancellationToken);
        return attestation.IsSuccess
            && await CompleteAsync(pending, decision, "AutoApproved", attestation.Value!, cancellationToken);
    }

    public async Task<Result<bool>> DelegateAsync(
        Guid requestId, Guid ownerId, Guid delegateUserId, CancellationToken cancellationToken = default)
    {
        if (delegateUserId == Guid.Empty || delegateUserId == ownerId)
            return Error.Validation("Choose another local user to delegate to", []);

        var pending = await requests.GetByIdAsync(requestId, cancellationToken);
        if (pending is null || pending.UserId != ownerId)
            return Error.NotFound("Request not found");
        if (pending.RequiresDevice)
            return Error.Forbidden("This request requires the enrolled device");
        if (!IsLive(pending, clock.UtcNow) || pending.DelegatedToUserId is not null)
            return Error.Conflict("The request is no longer available for delegation");
        if (ReadSelect(pending) is null)
            return Error.Validation("Only select requests support delegation", []);

        if (await users.GetByIdAsync(delegateUserId, cancellationToken) is null)
            return Error.NotFound("Delegate user not found");

        // Reject an unusable delegation before storage: a delegate with an
        // active keyed device cannot answer in the browser (see Portal),
        // which would strand the request. The error stays generic so it
        // discloses nothing about the delegate's devices.
        var delegateDevices = await devices.GetActiveByUserIdAsync(delegateUserId, cancellationToken);
        if (WebApprovalEligibility.HasActiveKeyedDevice(delegateDevices))
            return Error.Validation("That user cannot accept this delegation", []);

        if (!await requests.TryDelegateAsync(requestId, ownerId, delegateUserId, clock.UtcNow, cancellationToken))
            return Error.Conflict("The request is no longer available for delegation");

        return true;
    }

    public async Task<Result<bool>> ResolveDelegatedAsync(PendingRequest pending, Guid actorId, string? selectedOption,
        CancellationToken cancellationToken = default)
    {
        if (actorId == pending.UserId || pending.DelegatedToUserId != actorId)
            return Error.NotFound("Request not found");

        if (pending.RequiresDevice)
            return Error.Forbidden("This request requires the enrolled device");

        var now = clock.UtcNow;
        if (!IsLive(pending, now))
            return Error.Conflict("The request is no longer pending");
        if (!AllowsAnswer(ReadSelect(pending), selectedOption))
            return Error.Validation("Choose an offered select option", []);

        var decision = new DecisionInfo { SelectedOption = selectedOption, Timestamp = now };
        var attestation = await signer.SignDelegatedAsync(pending.Id, decision, actorId, cancellationToken);
        if (attestation.IsFailure)
            return attestation.Error!;

        if (!await CompleteAsync(pending, decision, "Delegated", attestation.Value!, cancellationToken))
            return Error.Conflict("The request is no longer pending");

        return true;
    }

    private async Task<bool> CompleteAsync(PendingRequest pending, DecisionInfo decision, string method, string attestation,
        CancellationToken cancellationToken)
    {
        var record = new ParticipationRecord
        {
            Id = Guid.NewGuid(),
            RequestId = pending.Id,
            UserId = pending.UserId,
            AppRegistrationId = pending.AppRegistrationId,
            Status = "Resolved",
            AppId = pending.AppId,
            AppName = pending.AppId,
            ActionSummary = pending.ActionSummary,
            Type = pending.Type,
            DecisionPayload = JsonSerializer.Serialize(new
            {
                requestId = pending.Id.ToString(),
                selectedOption = decision.SelectedOption,
                method,
                decisionTimestamp = decision.Timestamp.ToString("o")
            }),
            AttestationPayload = attestation,
            ResolutionMethod = method,
            CreatedAt = pending.CreatedAt,
            ResolvedAt = decision.Timestamp
        };

        return await requests.TryCompleteAsync(record, pending.DelegatedToUserId, clock.UtcNow, cancellationToken);
    }

    private static bool IsLive(PendingRequest request, DateTimeOffset now) =>
        request.Status == "Pending" && (request.ExpiresAt is null || request.ExpiresAt > now);

    private static ParticipationRequest? ReadSelect(PendingRequest pending)
    {
        if (!string.Equals(pending.Type, "select", StringComparison.OrdinalIgnoreCase))
            return null;

        try
        {
            var request = OhppJsonSerialiser.Deserialise<ParticipationRequest>(pending.RequestPayload);
            return request is { Type: RequestType.Select, Options.Count: > 0, Action: not null } ? request : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // Check the winning rule after scope and priority resolution. A renamed
    // choice must leave the question pending, never fall through to another rule.
    private static bool HasConsentedOption(ParticipationRequest request, ParticipationRule rule)
    {
        var labels = rule.Conditions.Where(c => c.Field == ParticipationRule.ConsentedLabelField).ToArray();
        if (labels is not [{ Operator: "equals" } label] || string.IsNullOrWhiteSpace(label.Value)
            || string.IsNullOrWhiteSpace(rule.AutoRespondOption))
            return false;

        var offered = request.Options!.Where(o => o?.Key == rule.AutoRespondOption).Take(2).ToArray();
        return offered is [{ FreeText: false } option] && option.Label == label.Value;
    }

    private static bool AllowsAnswer(ParticipationRequest? request, string? answer) =>
        !string.IsNullOrWhiteSpace(answer)
        && request?.Options?.Any(option => option is not null && !option.FreeText && option.Key == answer) == true;

    private static ParticipationRule? FindWinningRule(
        IReadOnlyList<ParticipationRule> rules, PendingRequest pending, ParticipationRequest request)
    {
        var relevant = rules.Where(rule => rule.Enabled && rule.UserId == pending.UserId
            && rule.AuthLevel != ParticipationRule.RequiredDeviceAuthLevel
            && (rule.AppId is null || rule.AppId == pending.AppId));

        foreach (var priority in relevant.OrderBy(rule => rule.Priority).GroupBy(rule => rule.Priority))
        {
            ParticipationRule? winner = null;
            foreach (var rule in priority)
            {
                var matches = rule.Conditions
                    .Where(condition => condition.Field != ParticipationRule.ConsentedLabelField)
                    .Select(condition => Matches(condition, pending, request)).ToArray();
                // An unsupported condition or an ambiguous priority leaves the request for human review.
                if (matches.Contains(null))
                    return null;
                if (matches.Contains(false))
                    continue;
                if (winner is not null)
                    return null;

                winner = rule;
            }

            if (winner is not null)
                return winner;
        }

        return null;
    }

    private static bool? Matches(RuleCondition condition, PendingRequest pending, ParticipationRequest request)
    {
        if (condition.Operator != "equals" || string.IsNullOrWhiteSpace(condition.Value))
            return null;

        return condition.Field switch
        {
            "appId" => pending.AppId == condition.Value,
            "type" => condition.Value == "select",
            "category" => request.Action.Category == condition.Value,
            "summary" => request.Action.Summary == condition.Value,
            "description" => request.Action.Description == condition.Value,
            _ => null
        };
    }
}
