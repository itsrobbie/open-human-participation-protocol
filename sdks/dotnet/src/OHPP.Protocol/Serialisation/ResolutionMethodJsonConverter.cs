using System.Text.Json;
using System.Text.Json.Serialization;

namespace OHPP.Protocol.Serialisation;

/// <summary>
/// Exact wire converter for <see cref="ResolutionMethod" />.
/// <see cref="ResolutionMethod.AutoApproved" /> uses the canonical
/// <c>auto-approved</c> spelling; <see cref="ResolutionMethod.LegacyAutoApproved" />
/// uses the historical <c>autoApproved</c> spelling. The two are distinct
/// values with distinct spellings: neither is ever mapped onto the other,
/// so bytes covered by an existing signature keep their original spelling.
/// </summary>
internal sealed class ResolutionMethodJsonConverter : JsonConverter<ResolutionMethod>
{
    public override ResolutionMethod Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
            throw new JsonException($"Unsupported resolution method token '{reader.TokenType}'");

        return reader.GetString() switch
        {
            "direct" => ResolutionMethod.Direct,
            "auto-approved" => ResolutionMethod.AutoApproved,
            "autoApproved" => ResolutionMethod.LegacyAutoApproved,
            "delegated" => ResolutionMethod.Delegated,
            var value => throw new JsonException($"Unsupported resolution method '{value}'")
        };
    }

    public override void Write(Utf8JsonWriter writer, ResolutionMethod value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value switch
        {
            ResolutionMethod.Direct => "direct",
            ResolutionMethod.AutoApproved => "auto-approved",
            ResolutionMethod.LegacyAutoApproved => "autoApproved",
            ResolutionMethod.Delegated => "delegated",
            _ => throw new JsonException($"Unsupported resolution method '{value}'")
        });
    }
}
