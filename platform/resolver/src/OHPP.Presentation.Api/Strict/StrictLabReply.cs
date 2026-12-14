using System.Text;
using System.Text.Json;
using OHPP.Protocol.Strict;

namespace OHPP.Presentation.Api.Strict;

/// <summary>A detached success snapshot or a closed error. Never serialize backend diagnostics.</summary>
internal sealed record StrictLabReply(int Status, byte[] Body, long Earliest = 0, long? PendingUntil = null)
{
    internal static StrictLabReply Error(string code)
    {
        int status = code switch
        {
            "E03" or "E04" => 400,
            "E05" => 404,
            "E06" or "E08" or "E10" => 409,
            "E07" or "E15" => 410,
            "E11" => 422,
            _ => 503
        };
        if (status == 503) code = "E09";
        return new(status, Encoding.ASCII.GetBytes("{\"code\":\"" + code + "\",\"v\":1}"));
    }

    // The backend owns the result, including binding, ownership and selected method.
    // Derive the signing limits from the exact bytes so a missing or divergent
    // pending deadline cannot turn an expired snapshot into a signable response.
    internal static StrictLabReply From(StrictLabResult result, string target)
    {
        if (result.Outcome != "ok") return Error(result.Outcome);
        if (result.Body is null || !StrictCanonicalJson.TryIntake(result.Body, out var intake) || intake is null)
            return Error("E09");
        var body = intake.DetachedCopy();
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !Number(root, "v", out var version) || version != 1 ||
            !Number(root, "until", out var until) ||
            !root.TryGetProperty("ref", out var reference) ||
            !HasFields(reference, "attempt", "generation", "operation", "origin", "requester", "resolver", "scope", "target"))
            return Error("E09");

        if (target == StrictLabIntake.Offer)
        {
            if (result.PendingUntil is not null || !Number(root, "issued", out var issued) ||
                issued >= until || until - issued > 60 ||
                !HasFields(root, "commit", "issued", "methods", "ref", "until", "v") ||
                root.GetProperty("methods").ValueKind != JsonValueKind.Array ||
                !root.GetProperty("methods").EnumerateArray().All(IsMethod))
                return Error("E09");
            return new(200, body, issued);
        }

        if (!Number(root, "opened", out var opened) || opened >= until || until - opened > 300 ||
            !root.TryGetProperty("method", out var method) || !IsMethod(method) ||
            !root.TryGetProperty("state", out var state) || state.ValueKind != JsonValueKind.String)
            return Error("E09");
        if (state.ValueEquals("pending"))
            return result.PendingUntil == until &&
                HasFields(root, "binding", "commit", "method", "opened", "ref", "state", "until", "v")
                ? new(200, body, opened, until) : Error("E09");

        if (result.PendingUntil is not null || !Number(root, "closed", out var closed) || closed < opened)
            return Error("E09");
        if (state.ValueEquals("recorded"))
            return closed < until && HasFields(root, "binding", "closed", "commit", "decision", "method",
                "opened", "proof", "proofCommit", "ref", "state", "until", "v")
                ? new(200, body, closed) : Error("E09");

        var terminal = state.ValueEquals("expired") && closed == until ||
            state.ValueEquals("cancelled") && closed < until;
        return terminal && HasFields(root, "binding", "closed", "commit", "method", "opened", "ref", "state", "until", "v")
            ? new(200, body, closed) : Error("E09");
    }

    // Canonical intake has already fixed member order and rejected duplicates.
    private static bool HasFields(JsonElement value, params string[] fields) =>
        value.ValueKind == JsonValueKind.Object &&
        value.EnumerateObject().Select(property => property.Name).SequenceEqual(fields, StringComparer.Ordinal);

    private static bool IsMethod(JsonElement value) => HasFields(value, "id", "version");

    private static bool Number(JsonElement root, string name, out long number)
    {
        number = 0;
        return root.TryGetProperty(name, out var value) &&
            value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out number);
    }
}
