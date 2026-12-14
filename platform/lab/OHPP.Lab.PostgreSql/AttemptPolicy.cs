using System.Text;
using System.Text.Json;
using OHPP.Protocol.Strict;

namespace OHPP.Lab.PostgreSql;

/// <summary>The registered method validates its own opaque action grammar.</summary>
public delegate ProducerBinding? AdmitAction(StrictOperation operation, StrictVId method, ReadOnlyMemory<byte> action);
public sealed record ProducerBinding(string Principal, long Revision);
public sealed record OpenDecision(OpenedAttempt? Attempt, string? Error);
public sealed record RecordedDecision(string Decision, long Closed, string Proof, string ProofCommit);

/// <summary>All text fields are closed, canonical ST-06 identifiers or digests.</summary>
public sealed record OpenedAttempt(string Binding, string Commit, StrictVId Method,
    long Opened, StrictRef Reference, long Until, ProducerBinding Producer)
{
    internal static object WireRef(StrictRef r) => new {
        attempt = r.Attempt, generation = r.Generation, operation = r.Operation, origin = r.Origin,
        requester = r.Requester, resolver = r.Resolver, scope = r.Scope, target = r.Target
    };

    public byte[] Snapshot(long tick, RecordedDecision? result = null)
    {
        if (tick < Opened) throw new InvalidOperationException("Unproved attempt clock");
        var binding = Binding;
        var commit = Commit;
        var method = new { id = Method.Id, version = Method.Version };
        var opened = Opened;
        var @ref = WireRef(Reference);
        var until = Until;
        if (result is { } saved)
        {
            if (saved.Closed < opened || saved.Closed >= until || saved.Closed > tick)
                throw new InvalidOperationException("Unproved recorded time");
            return JsonSerializer.SerializeToUtf8Bytes(new { binding, closed = saved.Closed, commit,
                decision = saved.Decision, method, opened, proof = saved.Proof,
                proofCommit = saved.ProofCommit, @ref, state = "recorded", until, v = 1 });
        }
        return tick >= until
            ? JsonSerializer.SerializeToUtf8Bytes(new { binding, closed = until, commit, method,
                opened, @ref, state = "expired", until, v = 1 })
            : JsonSerializer.SerializeToUtf8Bytes(new { binding, commit, method, opened,
                @ref, state = "pending", until, v = 1 });
    }
}

public static class AttemptPolicy
{
    internal static StrictRef Reference(StrictOperation o, string attempt) =>
        new(o.Requester, o.Resolver, o.Origin, o.Scope, o.Target, o.Generation, o.Id, attempt);

    public static OpenDecision Admit(byte[] body, byte[] retainedOffer, long tick, AdmitAction validate)
    {
        if (!StrictCanonicalJson.TryIntake(body, out var input) || input is null ||
            StrictInboundParser.ParseOpen(input).Open is not { } request)
            return new(null, "E03");
        return Admit(request, body, retainedOffer, tick, validate);
    }

    internal static OpenDecision Admit(StrictOpenRequest request, byte[] body,
        byte[] retainedOffer, long tick, AdmitAction validate)
    {
        var op = request.Operation;
        var reference = Reference(op, request.Attempt);
        using var document = JsonDocument.Parse(retainedOffer);
        var offer = document.RootElement;
        var commit = StrictSigningBase.Commitment("ohpp.strict.1.operation",
            StrictOfferService.ExtractOperationSubobject(body));
        if (offer.GetProperty("commit").GetString() != commit ||
            offer.GetProperty("ref").GetRawText() != JsonSerializer.Serialize(OpenedAttempt.WireRef(reference)))
            return new(null, "E06");
        if (tick < offer.GetProperty("issued").GetInt64()) return new(null, "E09");
        if (tick >= offer.GetProperty("until").GetInt64() || tick >= op.Deadline) return new(null, "E07");
        if (StrictSigningBase.Commitment("ohpp.strict.1.offer", retainedOffer) != request.Offer)
            return new(null, "E06");
        var method = new { id = request.Method.Id, version = request.Method.Version };
        if (!offer.GetProperty("methods").EnumerateArray().Any(pair =>
                pair.GetProperty("id").GetString() == method.id && pair.GetProperty("version").GetInt64() == method.version))
            return new(null, "E11");
        var raw = request.Action.Replace('-', '+').Replace('_', '/');
        var action = Convert.FromBase64String(raw.PadRight((raw.Length + 3) / 4 * 4, '='));
        if (StrictSigningBase.Commitment("ohpp.strict.1.action", action) != op.Action)
            return new(null, "E06");
        var producer = validate(op, request.Method, action);
        if (producer is null) return new(null, "E03");
        if (string.IsNullOrWhiteSpace(producer.Principal) || producer.Revision < 1) return new(null, "E09");
        var until = Math.Min(op.Deadline, checked(tick + 300));
        var basis = JsonSerializer.SerializeToUtf8Bytes(new { commit, method, offer = request.Offer,
            open = StrictSigningBase.Commitment("ohpp.strict.1.open", body), opened = tick,
            @ref = OpenedAttempt.WireRef(reference), until, v = 1 });
        var binding = StrictSigningBase.Commitment("ohpp.strict.1.binding", basis);
        return new(new OpenedAttempt(binding, commit, request.Method, tick, reference, until, producer), null);
    }
}
