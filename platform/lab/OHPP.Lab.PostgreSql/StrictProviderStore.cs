using System.Text.Json;
using Npgsql;
using OHPP.Protocol.Strict;

namespace OHPP.Lab.PostgreSql;

/// <summary>Principal comes exclusively from the admitted provider channel.</summary>
public sealed record ProviderCall(StrictRef Reference, string Binding, string Principal);
public sealed record ProviderStage(long Received, long Saved, byte[] Original, byte[] Frame);
public sealed record ProofVerdict(string Decision, long DecisionTime, byte[] Proof);
public delegate ProofVerdict? CheckSubmission(OpenedAttempt attempt, ReadOnlyMemory<byte> original, ProviderStage? stage);
public delegate byte[]? IssueFrame(OpenedAttempt attempt, ReadOnlyMemory<byte> original, long received, long now);

/// <summary>Store original provider messages separately from their acknowledgements.
/// Only the scoped requester can retrieve proof bytes through a signed Read.</summary>
public sealed class StrictProviderStore(LabStorageAdapter adapter)
{
    private sealed record Entry(long Tick, byte[] Request, byte[] Data);
    public Task<SessionReply> ReceiveAsync(ProviderCall peer, byte[] request, LabCheckpoint cp, CancellationToken ct = default) =>
        Execute(peer, "arrival", request, cp, null, null, ct);
    public Task<SessionReply> StageAsync(ProviderCall peer, byte[] request, LabCheckpoint cp, IssueFrame issue, CancellationToken ct = default) =>
        Execute(peer, "stage", request, cp, issue, null, ct);
    public Task<SessionReply> ReadStageAsync(ProviderCall peer, byte[] request, LabCheckpoint cp, CancellationToken ct = default) =>
        Execute(peer, "stage-read", request, cp, null, null, ct);
    public Task<SessionReply> SubmitAsync(ProviderCall peer, byte[] request, LabCheckpoint cp, CheckSubmission verify, CancellationToken ct = default) =>
        Execute(peer, "recorded", request, cp, null, verify, ct);

    private async Task<SessionReply> Execute(ProviderCall peer, string command, byte[] request, LabCheckpoint cp,
        IssueFrame? issue, CheckSubmission? verify, CancellationToken ct)
    {
        if (request.Length < 1 || request.Length > (command switch { "stage-read" => 4096, "recorded" => 98304, _ => 65536 }))
            return new("E03");
        var bytes = request.ToArray();
        var context = JsonSerializer.Serialize(new { peer.Reference, peer.Binding, peer.Principal, command, checkpoint = cp });
        await adapter.EnsureValidatedAsync(ct);
        await using var conn = await adapter.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        NpgsqlCommand Access(byte[]? record = null)
        {
            var cmd = new NpgsqlCommand("select * from resolver.provider_access($1::jsonb,$2,$3)", conn, tx);
            cmd.Parameters.AddWithValue(context);
            cmd.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Bytea, record is null ? DBNull.Value : bytes);
            cmd.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Bytea, (object?)record ?? DBNull.Value);
            return cmd;
        }

        var entries = new Dictionary<string, Entry>();
        OpenedAttempt? attempt = null;
        await using (var query = Access())
        await using (var rows = await query.ExecuteReaderAsync(ct))
        {
            while (await rows.ReadAsync(ct))
            {
                if (!rows.IsDBNull(0)) return new(rows.GetString(0));
                attempt ??= JsonSerializer.Deserialize<OpenedAttempt>(rows.GetFieldValue<byte[]>(1));
                if (!rows.IsDBNull(2))
                    entries.Add(rows.GetString(2), new(rows.GetInt64(3), rows.GetFieldValue<byte[]>(4), rows.GetFieldValue<byte[]>(5)));
            }
        }
        if (attempt is null || attempt.Opened > cp.Tick) return new("E09");
        var arrival = entries.GetValueOrDefault("arrival");
        var saved = entries.GetValueOrDefault("stage");
        var terminal = entries.GetValueOrDefault("recorded");
        if (saved is not null && (arrival is null || arrival.Tick > saved.Tick ||
            !arrival.Request.AsSpan().SequenceEqual(saved.Request))) return new("E09");
        if (command == "stage-read" && saved is not null)
        {
            var expected = JsonSerializer.SerializeToUtf8Bytes(new { binding = peer.Binding,
                @ref = OpenedAttempt.WireRef(peer.Reference), stageCommit = StageCommit(saved.Request), v = 1 });
            return bytes.AsSpan().SequenceEqual(expected) ? StageReply(saved.Request, saved.Data) : new("E05");
        }
        if (entries.TryGetValue(command, out var prior) && bytes.AsSpan().SequenceEqual(prior.Request))
            return command switch {
                "arrival" => new(null, []),
                "stage" => StageReply(bytes, prior.Data),
                _ => Ack(JsonSerializer.Deserialize<RecordedDecision>(prior.Data)!)
            };
        if (terminal is not null) return new(command == "recorded" ? "E06" : "E10");
        if (cp.Tick >= attempt.Until) return new("E07");
        if (command == "stage-read") return new("E05");
        byte[] content;
        SessionReply reply;
        if (command == "recorded")
        {
            var stage = saved is null ? null : new ProviderStage(arrival!.Tick, saved.Tick, saved.Request, saved.Data);
            var verdict = verify!(attempt, bytes, stage);
            if (verdict is null || verdict.Decision is not ("approve" or "deny") ||
                verdict.DecisionTime < attempt.Opened || verdict.DecisionTime > cp.Tick ||
                verdict.Proof.Length is < 1 or > 131072 || verdict.Decision == "deny" && saved is not null)
                return new("E06");
            var result = new RecordedDecision(verdict.Decision, cp.Tick, Encode(verdict.Proof),
                StrictSigningBase.Commitment("ohpp.strict.1.proof", verdict.Proof));
            content = JsonSerializer.SerializeToUtf8Bytes(result);
            reply = Ack(result);
        }
        else if (arrival is not null && !arrival.Request.AsSpan().SequenceEqual(bytes)) return new("E06");
        else if (command == "arrival")
        {
            content = [];
            reply = new(null, []);
        }
        else
        {
            if (arrival is null) return new("E09");
            var frame = issue!(attempt, bytes, arrival.Tick, cp.Tick);
            if (frame is null || frame.Length is < 1 or > 32768) return new("E06");
            content = frame;
            reply = StageReply(bytes, frame);
        }
        await using var insert = Access(content);
        if (await insert.ExecuteScalarAsync(ct) is not DBNull) return new("E09");
        await tx.CommitAsync(ct);
        return reply;
    }

    private static string Encode(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+','-').Replace('/','_');
    private static string StageCommit(byte[] request) => StrictSigningBase.Commitment("ohpp.lab.1.stage", request);
    private static SessionReply StageReply(byte[] request, byte[] frame) =>
        new(null, JsonSerializer.SerializeToUtf8Bytes(new { frame = Encode(frame), stageCommit = StageCommit(request), v = 1 }));
    private static SessionReply Ack(RecordedDecision result) =>
        new(null, JsonSerializer.SerializeToUtf8Bytes(new { closed = result.Closed, proofCommit = result.ProofCommit, state = "recorded" }));
}
