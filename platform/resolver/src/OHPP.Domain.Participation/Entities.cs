namespace OHPP.Domain.Participation;

public sealed class PendingRequest
{
    public Guid Id { get; set; }
    public Guid AppRegistrationId { get; set; }
    public Guid UserId { get; set; }
    public required string Status { get; set; }
    public required string RequestPayload { get; set; }
    public required string AppId { get; set; }
    public required string ActionSummary { get; set; }
    public required string Type { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }
    public Guid? DelegatedToUserId { get; set; }
    public bool RequiresDevice { get; init; }
    public Guid? RequiredDeviceId { get; init; }
    public string? RequiredDevicePublicKey { get; init; }
    // Bindings created before device types were stored were iOS-only.
    public string? RequiredDeviceType { get; init; }
}

public sealed class DeviceParticipationRequest
{
    public required Guid RequestId { get; init; }
    public required string AppId { get; init; }
    public required string Summary { get; init; }
    public string? Description { get; init; }
    public string? Rationale { get; init; }
    public string? Category { get; init; }
    public required string Type { get; init; }
    public IReadOnlyList<DeviceRequestOption>? Options { get; init; }
    public bool Masked { get; init; }
    public DateTimeOffset? Expiry { get; init; }
    public DateTimeOffset ReceivedAt { get; init; }
    public string? TransactionId { get; init; }
    public string? TransactionLabel { get; init; }
    public bool RequiresDevice { get; init; }
}

public sealed class DeviceRequestOption
{
    public required string Key { get; init; }
    public required string Label { get; init; }
    public bool FreeText { get; init; }
    public string? Placeholder { get; init; }
}

public sealed class ParticipationRecord
{
    public Guid Id { get; set; }
    public Guid RequestId { get; set; }
    public Guid UserId { get; set; }
    public Guid AppRegistrationId { get; set; }
    public required string Status { get; set; }
    public required string AppId { get; set; }
    public required string AppName { get; set; }
    public required string ActionSummary { get; set; }
    public required string Type { get; set; }
    public string? Category { get; set; }
    public string? DecisionPayload { get; set; }
    public string? AttestationPayload { get; set; }
    public string? ResolutionMethod { get; set; }
    public Guid? ResolvingDeviceId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }
}

public sealed class ParticipationRule
{
    public const string ConsentedLabelField = "autoRespondOptionLabel";
    public const string RequiredDeviceAuthLevel = "requiredDevice";

    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public required string Name { get; set; }
    public string? AppId { get; set; }
    public required int Priority { get; set; }
    public required string AuthLevel { get; set; }
    public bool AutoRespondEnabled { get; set; }
    public string? AutoRespondOption { get; set; }
    public string? AutoRespondValue { get; set; }
    public bool Enabled { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public ICollection<RuleCondition> Conditions { get; set; } = new List<RuleCondition>();
}

public sealed class RuleCondition
{
    public Guid Id { get; set; }
    public Guid RuleId { get; set; }
    public required string Field { get; set; }
    public required string Operator { get; set; }
    public required string Value { get; set; }
}

public sealed class NotificationPreference
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public required string AppId { get; set; }
    public bool PushEnabled { get; set; } = true;
    public bool SoundEnabled { get; set; } = true;
    public bool BadgeEnabled { get; set; } = true;
    public DateTimeOffset UpdatedAt { get; set; }
}
