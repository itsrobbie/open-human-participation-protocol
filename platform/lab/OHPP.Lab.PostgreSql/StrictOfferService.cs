using System.Text;
using OHPP.Protocol.Strict;
using OHPP.Protocol.StrictCrypto;
using Npgsql;

namespace OHPP.Lab.PostgreSql;

/// <summary>
/// Resolver-side durable Offer service (DEV2G). ONE owned authenticated
/// input: checked canonical original + independently held credential
/// context (+ optional custody expectation for guarded reopen). Production
/// code intakes + parses that same body, derives tuple, exact Operation
/// subobject bytes and ST-07 operation commitment. No independent
/// body/identifier/time/reply/hash arguments exist at this boundary.
/// </summary>
public interface IStrictOfferService
{
    Task<StrictOfferOutcome> ReserveOfferAsync(VerifiedOfferInput input, LabCheckpoint checkpoint, CancellationToken ct = default);
    Task<StrictOfferOutcome> ReserveOfferAsync(VerifiedOfferInput input, LabCheckpoint checkpoint, OfferCustodyExpectation? custody, CancellationToken ct = default);
}

/// <summary>
/// DEV2G-fix (finding 1): the ONLY owned Offer input is a request-only
/// <see cref="StrictVerifiedMessage"/> produced by the reviewed codec
/// (<see cref="StrictTransportAuth.VerifyRequest"/>) over the exact
/// signed original, plus the independently held credential expectation
/// and origin/principal/target bindings. No caller-supplied body,
/// credential-ID string, generation or message-window argument exists:
/// the service re-intakes the verified bytes, parses the Offer, binds
/// credential=expectation.KeyId, origin/principal/target from the held
/// context, requires Operation.generation == fenced checkpoint
/// generation, pins expectation.ReceiptSeconds == checkpoint.Tick and
/// the half-open message window C &lt;= tick &lt; X inside the fence
/// (in-fence recheck of the signed lifetime, ST-15 gate 2).
/// </summary>
/// <summary>Inbound-only bound Offer input (finding 1 correction): the
/// proof itself carries verified body/fields/C/X/receipt/expectation.
/// Origin/principal are the Resolver owner's independent qualification
/// mapping asserted equal to the proof's verified target/key context and
/// to the parsed Operation inside the service; no separable credential,
/// window or target arguments reach authorization.</summary>
public sealed record VerifiedOfferInput(
    StrictInboundVerifiedRequest VerifiedRequest,
    string Origin,
    string Principal);

/// <summary>Offer-specific custody expectation (all three originals + metadata).</summary>
/// <summary>Held custody expectation (finding 4): SHA-256 over all three
/// originals + issued/until/custody + exact journal sequence. JournalSeq is
/// null on the same-boot path; required on the post-restart retained path.</summary>
public sealed record OfferCustodyExpectation(
    string OperationMd5, string RequestMd5, string ResponseMd5,
    long Issued, long Until, string CustodyRef, long? JournalSeq = null);

public sealed record StrictOfferOutcome(string Outcome, long Generation, long Tick,
    byte[]? StoredResponseBody, long? Issued, long? Until, string? CustodyRef)
{
    public bool Offered => Outcome is "created" or "exact-retry";
}

public sealed class StrictOfferService(LabStorageAdapter adapter) : IStrictOfferService
{
    /// <summary>Reserve with no custody expectation (first write path).</summary>
    public Task<StrictOfferOutcome> ReserveOfferAsync(VerifiedOfferInput input, LabCheckpoint checkpoint, CancellationToken ct = default)
        => ReserveOfferAsync(input, checkpoint, custody: null, ct);

    public async Task<StrictOfferOutcome> ReserveOfferAsync(VerifiedOfferInput input, LabCheckpoint checkpoint, OfferCustodyExpectation? custody, CancellationToken ct = default)
    {
        await adapter.EnsureValidatedAsync(ct);
        await using var conn = await adapter.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var result = await ReserveInTransactionAsync(input, checkpoint, custody, conn, tx, ct);
        await tx.CommitAsync(ct);
        return result;
    }

    internal async Task<StrictOfferOutcome> ReserveInTransactionAsync(VerifiedOfferInput input,
        LabCheckpoint checkpoint, OfferCustodyExpectation? custody, NpgsqlConnection conn,
        NpgsqlTransaction tx, CancellationToken ct)
    {
        // Finding 1 gates (ST-15 order: authentication already proven by the
        // codec carrier; canonical intake + parse before any authority use).
        var proof = input.VerifiedRequest;
        if (!string.Equals(proof.Expectation.Purpose, "request-signature", StringComparison.Ordinal)
            || proof.Expectation.Intent != WriteIntents.Request
            || !string.Equals(proof.Fields.KeyId, proof.Expectation.KeyId, StringComparison.Ordinal)
            || !string.Equals(proof.Fields.TargetUri, input.Origin + "/ohpp/strict/1/offer", StringComparison.Ordinal))
            throw new InvalidOperationException("lab storage unavailable: " + LabDiagnostics.GenerationUnproved);
        var requestBody = proof.DetachedBodyCopy();
        if (!StrictCanonicalJson.TryIntake(requestBody, out var intake) || intake is null)
            throw new InvalidOperationException("lab storage unavailable: " + LabDiagnostics.GenerationUnproved);
        var parsed = StrictInboundParser.ParseOffer(intake);
        if (!parsed.Ok || parsed.Offer is null)
            throw new InvalidOperationException("lab storage unavailable: " + LabDiagnostics.GenerationUnproved);
        var op = parsed.Offer.Operation;
        // Bound credential/principal/origin/target + generation + fenced window.
        if (!string.Equals(input.Origin, op.Origin, StringComparison.Ordinal)
            || !string.Equals(input.Principal, op.Requester, StringComparison.Ordinal)
            || op.Generation != checkpoint.Generation
            || !(proof.SignedCreated <= proof.ReceiptSeconds && proof.ReceiptSeconds < proof.SignedExpires)
            || !(proof.Expectation.ValidFromSeconds <= proof.SignedCreated && proof.SignedCreated < proof.Expectation.ValidUntilSeconds)
            || !(proof.Expectation.ValidFromSeconds <= proof.ReceiptSeconds && proof.ReceiptSeconds < proof.Expectation.ValidUntilSeconds))
            throw new InvalidOperationException("lab storage unavailable: " + LabDiagnostics.GenerationUnproved);
        var operationBody = ExtractOperationSubobject(requestBody);
        var operationCommit = Commitment("ohpp.strict.1.operation", operationBody);

        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "select outcome, generation, tick, stored_response_body, issued, until, custody_ref " +
                          "from resolver.reserve_offer($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,$14,$15,$16,$17,$18,$19,$20,$21,$22,$23,$24,$25,$26,$27,$28,$29,$30,$31,$32,$33,$34,$35,$36,$37,$38,$39,$40)";
        object V(object? x) => x ?? DBNull.Value;
        cmd.Parameters.AddWithValue(op.Requester);
        cmd.Parameters.AddWithValue(op.Id);
        cmd.Parameters.AddWithValue(parsed.Offer.Attempt);
        cmd.Parameters.AddWithValue(op.Resolver);
        cmd.Parameters.AddWithValue(op.Origin);
        cmd.Parameters.AddWithValue(op.Scope);
        cmd.Parameters.AddWithValue(op.Target);
        cmd.Parameters.AddWithValue(proof.Expectation.KeyId);
        cmd.Parameters.AddWithValue(checkpoint.AuthorityRevision);
        cmd.Parameters.AddWithValue(op.Created);
        cmd.Parameters.AddWithValue(op.Deadline);
        cmd.Parameters.AddWithValue(operationBody);
        cmd.Parameters.AddWithValue(operationCommit);
        cmd.Parameters.AddWithValue(requestBody);
        cmd.Parameters.AddWithValue(checkpoint.Generation);
        cmd.Parameters.AddWithValue(checkpoint.Tick);
        cmd.Parameters.AddWithValue(checkpoint.AuthorityRevision);
        cmd.Parameters.AddWithValue(checkpoint.ResolverRevision);
        cmd.Parameters.AddWithValue(checkpoint.JournalHash);
        cmd.Parameters.AddWithValue(op.Profile.Id);
        cmd.Parameters.AddWithValue(op.ActionType.Id);
        cmd.Parameters.AddWithValue(op.Profile.Version.ToString());
        cmd.Parameters.AddWithValue("[" + string.Join(",", op.Methods.Select(m => "{\"id\":\"" + m.Id + "\",\"version\":" + m.Version + "}")) + "]");
        cmd.Parameters.AddWithValue(V(custody?.OperationMd5));
        cmd.Parameters.AddWithValue(V(custody?.RequestMd5));
        cmd.Parameters.AddWithValue(V(custody?.ResponseMd5));
        cmd.Parameters.AddWithValue(custody is null ? (object)DBNull.Value : custody.Issued);
        cmd.Parameters.AddWithValue(custody is null ? (object)DBNull.Value : custody.Until);
        cmd.Parameters.AddWithValue(V(custody?.CustodyRef));
        cmd.Parameters.AddWithValue(op.Generation);
        cmd.Parameters.AddWithValue(proof.Expectation.ValidFromSeconds);
        cmd.Parameters.AddWithValue(proof.Expectation.ValidUntilSeconds);
        cmd.Parameters.AddWithValue(op.ActionType.Version);
        cmd.Parameters.AddWithValue(op.Policy.Id);
        cmd.Parameters.AddWithValue(op.Policy.Version.ToString());
        cmd.Parameters.AddWithValue("[" + string.Join(",", op.Claims.Select(c => "\"" + c + "\"")) + "]");
        cmd.Parameters.AddWithValue(V(custody?.JournalSeq));
        cmd.Parameters.AddWithValue(proof.SignedCreated);
        cmd.Parameters.AddWithValue(proof.SignedExpires);
        cmd.Parameters.AddWithValue(proof.ReceiptSeconds);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("lab storage unavailable: " + LabDiagnostics.GenerationUnproved);
        var outcome = new StrictOfferOutcome(
            reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2),
            reader.IsDBNull(3) ? null : reader.GetFieldValue<byte[]>(3),
            reader.IsDBNull(4) ? null : reader.GetInt64(4),
            reader.IsDBNull(5) ? null : reader.GetInt64(5),
            reader.IsDBNull(6) ? null : reader.GetString(6));
        await reader.CloseAsync();
        return outcome;
    }

    public static byte[] ExtractOperationSubobject(byte[] requestBody)
    {
        var text = Encoding.UTF8.GetString(requestBody);
        var marker = "\"operation\":";
        var start = text.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0) throw new InvalidOperationException("operation subobject not found");
        start += marker.Length;
        var depth = 0; var inStr = false; var esc = false; var end = -1;
        for (var i = start; i < text.Length; i++)
        {
            var c = text[i];
            if (inStr) { if (esc) esc = false; else if (c == '\\') esc = true; else if (c == '"') inStr = false; continue; }
            if (c == '"') inStr = true;
            else if (c is '{' or '[') depth++;
            else if (c is '}' or ']') { depth--; if (depth == 0) { end = i; break; } }
        }
        if (end < 0) throw new InvalidOperationException("operation subobject not found");
        return Encoding.UTF8.GetBytes(text[start..(end + 1)]);
    }

    public static string Commitment(string domain, byte[] body)
    {
        var b64 = Convert.ToBase64String(body).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var preimage = $"{{\"data\":\"{b64}\",\"domain\":\"{domain}\"}}";
        var hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(preimage));
        return Convert.ToBase64String(hash).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>SHA-256 hex of bytes (custody expectation helper; new Offer-original hashes).</summary>
    public static string Sha256Hex(byte[] bytes) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
    [Obsolete("Use Sha256Hex")] public static string Md5Hex(byte[] bytes) => Sha256Hex(bytes);
}
