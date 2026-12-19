using System.Text.Json;
using System.Text.Json.Serialization;
using OHPP.Domain.Participation;
using OHPP.Protocol.Models;
using OHPP.Protocol.Serialisation;

namespace OHPP.Presentation.Api.Controllers;

public sealed record HistoryEntry(
    Guid Id, Guid RequestId, Guid UserId, Guid AppRegistrationId, string Status, string AppId, string AppName,
    string ActionSummary, string Type, string? Category, string? ResolutionMethod, Guid? ResolvingDeviceId,
    DateTimeOffset CreatedAt, DateTimeOffset? ResolvedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AnswerSummary,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AttestationPayload)
{
    internal static HistoryEntry From(ParticipationRecord record, PendingRequest? request, bool includeProof = false)
    {
        var hidden = new HistoryEntry(record.Id, record.RequestId, record.UserId, record.AppRegistrationId,
            record.Status, record.AppId, record.AppName, "Question hidden", record.Type, null,
            record.ResolutionMethod, record.ResolvingDeviceId, record.CreatedAt, record.ResolvedAt, null, null);
        if (request is null || request.RequiresDevice || request.Id != record.RequestId || request.UserId != record.UserId
            || request.AppRegistrationId != record.AppRegistrationId || request.AppId != record.AppId)
            return hidden;

        try
        {
            using var document = JsonDocument.Parse(request.RequestPayload);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || IsPrivateOrAmbiguous(root))
                return hidden;

            var entry = hidden with { ActionSummary = record.ActionSummary, Category = record.Category };
            // The owner can see that a delegate answered, but only the requester receives that answer.
            if (record.Status != "Resolved" || record.DecisionPayload is null || request.DelegatedToUserId is not null
                || string.Equals(record.ResolutionMethod, "Delegated", StringComparison.OrdinalIgnoreCase))
                return entry;

            var type = record.Type.ToLowerInvariant();
            if (type is not ("select" or "multiselect") || !root.TryGetProperty("type", out var kind)
                || kind.ValueKind != JsonValueKind.String || kind.GetString() != type
                || !root.TryGetProperty("options", out var options) || options.ValueKind != JsonValueKind.Array)
                return entry;

            using var decision = JsonDocument.Parse(record.DecisionPayload);
            if (IsPrivateOrAmbiguous(decision.RootElement))
                return entry;
            var answer = decision.RootElement.Deserialize<Choice>(CamelCase);
            if (answer is null || answer.Value is not null)
                return entry;
            string[]? keys = (type, answer.SelectedOption, answer.Decision, answer.SelectedOptions) switch
            {
                ("select", { } key, null, null) => [key],
                ("select", null, { } legacy, null) => [legacy],
                ("multiselect", null, null, { Length: > 0 } selected) => selected,
                _ => null
            };
            if (keys is null || keys.Any(string.IsNullOrWhiteSpace) || keys.Distinct().Count() != keys.Length)
                return entry;

            var labels = new Dictionary<string, string>();
            foreach (var item in options.EnumerateArray())
            {
                var option = item.Deserialize<Option>(CamelCase);
                if (option is null || string.IsNullOrWhiteSpace(option.Key) || string.IsNullOrWhiteSpace(option.Label)
                    || !labels.TryAdd(option.Key, option.Label) || (option.FreeText && keys.Contains(option.Key)))
                    return entry;
            }
            if (!keys.All(labels.ContainsKey))
                return entry;

            return entry with
            {
                AnswerSummary = string.Join(", ", keys.Select(key => labels[key])),
                AttestationPayload = includeProof ? MatchingProof(record, keys) : null
            };
        }
        catch (JsonException)
        {
            return hidden;
        }
    }

    // Preserve the provider's signed audit envelope only for the same public
    // choice on detail. Never forward a client's raw decision payload.
    private static string? MatchingProof(ParticipationRecord record, string[] keys)
    {
        if (record.AttestationPayload is null)
            return null;
        try
        {
            var proof = OhppJsonSerialiser.Deserialise<AttestationEnvelope>(record.AttestationPayload);
            var inner = proof?.InnerAttestation;
            if (inner?.RequestId != record.RequestId.ToString() || inner.Decision is not { Value: null } choice
                || proof!.OuterSignature is null)
                return null;

            return (choice.SelectedOption, choice.SelectedOptions) switch
            {
                ({ } key, null) when keys is [var selected] && selected == key => OhppJsonSerialiser.Serialise(proof),
                (null, { } multiple) when keys.SequenceEqual(multiple) => OhppJsonSerialiser.Serialise(proof),
                _ => null
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsPrivateOrAmbiguous(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array)
            return value.EnumerateArray().Any(IsPrivateOrAmbiguous);
        if (value.ValueKind != JsonValueKind.Object)
            return false;

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in value.EnumerateObject())
        {
            if (!names.Add(field.Name))
                return true;

            var name = field.Name.ToLowerInvariant();
            if (name is "masked" or "secret" or "sensitive" or "protected" or "requiresdevice"
                && field.Value.ValueKind != JsonValueKind.False)
                return true;
            if (name is "category" or "keyboard" or "sensitivity"
                && field.Value.ValueKind == JsonValueKind.String
                && field.Value.GetString()!.Trim().ToLowerInvariant() is "secret" or "sensitive" or "protected" or "password" or "pin")
                return true;
            if (IsPrivateOrAmbiguous(field.Value))
                return true;
        }
        return false;
    }

    private static readonly JsonSerializerOptions CamelCase = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private sealed record Choice(string? SelectedOption, string? Decision, string[]? SelectedOptions, string? Value);
    private sealed record Option(string Key, string Label, bool FreeText);
}
