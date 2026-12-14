using System.Text.Json;
using Npgsql;
using OHPP.Protocol.Strict;
using OHPP.Protocol.StrictCrypto;

namespace OHPP.Lab.PostgreSql;

public sealed record SessionReply(string? Error, byte[]? Body = null, long? PendingUntil = null);

/// <summary>Application requests arrive as verified originals. Route, grant,
/// exchange, operation and snapshot are resolved under one generation fence.</summary>
public sealed class StrictSessionStore(LabStorageAdapter adapter, AdmitAction validate)
{
    private sealed record Held(string? Error, byte[]? Operation, byte[]? Offer, byte[]? Open, byte[]? State, byte[]? Result);

    public async Task<SessionReply> DispatchAsync(VerifiedOfferInput input, LabCheckpoint cp,
        CancellationToken ct = default)
    {
        var proof = input.VerifiedRequest;
        var fields = proof.Fields with { Body = proof.DetachedBodyCopy() };
        var prefix = input.Origin + "/ohpp/strict/1/";
        if (!fields.TargetUri.StartsWith(prefix, StringComparison.Ordinal)) return new("E05");
        var route = fields.TargetUri[prefix.Length..];
        if (!StrictCanonicalJson.TryIntake(fields.Body, out var json) || json is null) return new("E03");
        var parsed = route switch
        {
            "offer" => StrictInboundParser.ParseOffer(json),
            "open" => StrictInboundParser.ParseOpen(json),
            "read" => StrictInboundParser.ParseRead(json),
            _ => null
        };
        if (parsed is null) return new("E05");
        if (!parsed.Ok)
            return new(parsed.Failure == StrictInboundParser.Failure.UnsupportedVersion ? "E04" : "E03");
        var reference = parsed.Open is { } o ? AttemptPolicy.Reference(o.Operation, o.Attempt)
            : parsed.Offer is { } f ? AttemptPolicy.Reference(f.Operation, f.Attempt) : parsed.Read!.Ref;
        if (reference.Origin != input.Origin || reference.Requester != input.Principal) return new("E05");
        if (!StrictSigningBase.TryBuildInboundRequestBase(fields, out var basis)) return new("E02");
        var fingerprint = StrictSigningBase.ExchangeFingerprint(basis, fields.Body, fields.KeyId,
            Convert.FromBase64String(fields.Signature[6..^1]));
        if (fingerprint is null) return new("E02");
        var context = JsonSerializer.Serialize(new {
            route, reference, checkpoint = cp, key = fields.KeyId, fingerprint, exchange = fields.ExchangeId,
            start = proof.Expectation.ValidFromSeconds, end = proof.Expectation.ValidUntilSeconds,
            created = proof.SignedCreated, expires = proof.SignedExpires, receipt = proof.ReceiptSeconds
        });

        await adapter.EnsureValidatedAsync(ct);
        await using var conn = await adapter.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        async Task<Held> Access(byte[]? original = null, byte[]? state = null)
        {
            await using var cmd = new NpgsqlCommand(
                "select * from resolver.session_access($1::jsonb,$2,$3)", conn, tx);
            cmd.Parameters.AddWithValue(context);
            cmd.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Bytea, (object?)original ?? DBNull.Value);
            cmd.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Bytea, (object?)state ?? DBNull.Value);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("Missing session result");
            byte[]? Bytes(int i) => reader.IsDBNull(i) ? null : reader.GetFieldValue<byte[]>(i);
            return new(reader.IsDBNull(0) ? null : reader.GetString(0), Bytes(1), Bytes(2), Bytes(3), Bytes(4), Bytes(5));
        }

        var held = await Access();
        SessionReply reply;
        if (held.Error is not null) reply = new(held.Error);
        else if (route == "offer")
        {
            var outcome = await new StrictOfferService(adapter).ReserveInTransactionAsync(input, cp, null, conn, tx, ct);
            reply = outcome.Offered ? new(null, outcome.StoredResponseBody) : new(outcome.Outcome switch
            {
                "e05" => "E05", "conflict" => "E06", "expired" => "E07",
                "live-exists" or "cap" => "E10", "incompatible" => "E11", _ => "E09"
            });
        }
        else if (held.Operation is null || held.Offer is null) reply = new("E09");
        else if (parsed.Open is { } fresh && held.Open is null)
        {
            var decision = AttemptPolicy.Admit(fresh, fields.Body, held.Offer, cp.Tick, validate);
            if (decision.Attempt is not { } admitted) reply = new(decision.Error);
            else
            {
                var saved = await Access(fields.Body, JsonSerializer.SerializeToUtf8Bytes(admitted));
                reply = saved.Error is not null ? new(saved.Error) : Snapshot(saved, reference, cp.Tick);
            }
        }
        else if (parsed.Open is not null && !fields.Body.AsSpan().SequenceEqual(held.Open)
                 || parsed.Read is { } read && read.Commit != StrictSigningBase.Commitment("ohpp.strict.1.operation", held.Operation))
            reply = new("E06");
        else reply = Snapshot(held, reference, cp.Tick);

        await tx.CommitAsync(ct);
        return reply;
    }

    private static SessionReply Snapshot(Held held, StrictRef reference, long tick)
    {
        if (held.State is null || held.Open is null ||
            JsonSerializer.Deserialize<OpenedAttempt>(held.State) is not { } attempt ||
            attempt.Reference != reference || attempt.Opened > tick)
            return new("E09");
        var result = held.Result is null ? null : JsonSerializer.Deserialize<RecordedDecision>(held.Result)
            ?? throw new InvalidOperationException("Result unavailable");
        return new(null, attempt.Snapshot(tick, result), result is null && tick < attempt.Until ? attempt.Until : null);
    }
}
