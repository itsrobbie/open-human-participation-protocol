using System.Text;
using Npgsql;

namespace Bank.Tests.LabFence;

/// <summary>
/// Test-only caller wrappers for the v4 storage routines. Ordinary roles
/// have NO raw table reads (observer only) and NO writable marker: each
/// scoped read/write routine itself requires READ COMMITTED, acquires
/// the fence, and validates the independently held checkpoint (state +
/// journal + outcome/custody identity) inside the same invocation.
/// Posting stays disabled; the only payload is a non-financial sentinel.
/// </summary>
public static class LabFenceProbe
{
    public static readonly byte[] SentinelOutcomeBytes =
        Encoding.UTF8.GetBytes("{\"v\":1,\"kind\":\"lab-sentinel-outcome\",\"posting\":\"disabled\"}");

    public sealed record State(long Generation, long Tick, long AuthorityRevision, long ResolverRevision, string UpdatedBy);
    public sealed record Checkpoint(long Generation, long Tick, long AuthorityRevision, long ResolverRevision, string JournalHash);

    /// <summary>Observer-only raw state read (independent oracle).
    /// Ordinary writer roles must NOT use this; they use checked routines.</summary>
    public static async Task<State> ReadStateAsync(NpgsqlConnection connection, CancellationToken ct = default)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "select generation, tick, authority_revision, resolver_revision, updated_by " +
                          "from clock.state where singleton";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("clock.state is empty");
        return new State(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetString(4));
    }

    public static async Task<Checkpoint> CaptureCheckpointAsync(NpgsqlDataSource observer, CancellationToken ct = default)
    {
        await using var conn = await observer.OpenConnectionAsync(ct);
        var state = await ReadStateAsync(conn, ct);
        var hash = await JournalHashAsync(observer, ct);
        return new Checkpoint(state.Generation, state.Tick, state.AuthorityRevision, state.ResolverRevision, hash);
    }

    /// <summary>Clock transition with in-routine checkpoint validation
    /// (routine: READ COMMITTED + fence + validate + monotonic write).</summary>
    public static async Task AdvanceTickAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Checkpoint checkpoint,
        long newTick, string label, CancellationToken ct = default)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "select generation, tick, authority_revision, resolver_revision " +
                          "from clock.advance_tick($1, $2, $3, $4, $5, $6, $7)";
        cmd.Parameters.AddWithValue(newTick);
        cmd.Parameters.AddWithValue(label);
        cmd.Parameters.AddWithValue(checkpoint.Generation);
        cmd.Parameters.AddWithValue(checkpoint.Tick);
        cmd.Parameters.AddWithValue(checkpoint.AuthorityRevision);
        cmd.Parameters.AddWithValue(checkpoint.ResolverRevision);
        cmd.Parameters.AddWithValue(checkpoint.JournalHash);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("advance_tick returned no row");
    }

    /// <summary>Distinct Resolver authority publication (routine requires
    /// READ COMMITTED + fence + monotonic revision).</summary>
    public static async Task PublishResolverRevisionAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction,
        long generation, long resolverRevision, string detail, CancellationToken ct = default)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "select resolver_revision from resolver.publish_revision($1, $2, $3)";
        cmd.Parameters.AddWithValue(generation);
        cmd.Parameters.AddWithValue(resolverRevision);
        cmd.Parameters.AddWithValue(detail);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("publish_revision returned no row");
    }

    /// <summary>Complete atomic transition via the bank routine: the
    /// routine itself validates the checkpoint under the fence before
    /// writing sentinel+outcome+custody+journal. Expected Resolver
    /// revision equals checkpoint.ResolverRevision (null-safe in SQL);
    /// pass <paramref name="expectedResolverRevision"/> explicitly to
    /// exercise stale/null refusal.</summary>
    public static async Task<(long Generation, long Tick, long Authority, long ResolverRevision)> CommitSentinelAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Checkpoint checkpoint,
        string operationId, long? expectedResolverRevision, byte[]? outcomeBytes = null, string? custodyRef = "",
        string? retainedOperationId = null, string? expectedOutcomeHash = null, string? expectedCustodyRef = null,
        CancellationToken ct = default)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "select generation, tick, authority_revision, resolver_revision " +
                          "from bank.commit_sentinel($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11)";
        cmd.Parameters.AddWithValue(operationId);
        cmd.Parameters.AddWithValue(expectedResolverRevision is { } v ? (object)v : DBNull.Value);
        cmd.Parameters.AddWithValue(outcomeBytes ?? SentinelOutcomeBytes);
        cmd.Parameters.AddWithValue(custodyRef is null ? (object)DBNull.Value : custodyRef.Length == 0 ? "custody-ref:" + operationId : custodyRef);
        cmd.Parameters.AddWithValue(checkpoint.Generation);
        cmd.Parameters.AddWithValue(checkpoint.Tick);
        cmd.Parameters.AddWithValue(checkpoint.AuthorityRevision);
        cmd.Parameters.AddWithValue(checkpoint.JournalHash);
        cmd.Parameters.AddWithValue((object?)retainedOperationId ?? DBNull.Value);
        cmd.Parameters.AddWithValue((object?)expectedOutcomeHash ?? DBNull.Value);
        cmd.Parameters.AddWithValue((object?)expectedCustodyRef ?? DBNull.Value);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("commit_sentinel returned no row");
        return (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3));
    }

    public sealed record CheckedRow(long Generation, long Tick, long Authority, long ResolverRev,
        string Payload, byte[] OutcomeBytes, long OutcomeTick, string CustodyRef, long CustodyTick, long JournalSeq);

    /// <summary>Ordinary-role checked read: returns original bytes ONLY
    /// after in-routine validation of checkpoint + outcome hash +
    /// custody link under the fence. Wrong/absent checkpoint raises
    /// 55000 and returns nothing.</summary>
    public static async Task<CheckedRow> ReadSentinelCheckedAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Checkpoint checkpoint,
        string operationId, string? expectedOutcomeHash, string? expectedCustodyRef, CancellationToken ct = default)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "select generation, tick, authority_revision, resolver_revision, payload, " +
                          "outcome_bytes, outcome_tick, custody_ref, custody_tick, journal_seq " +
                          "from bank.read_sentinel_checked($1,$2,$3,$4,$5,$6,$7,$8)";
        cmd.Parameters.AddWithValue(operationId);
        cmd.Parameters.AddWithValue(checkpoint.Generation);
        cmd.Parameters.AddWithValue(checkpoint.Tick);
        cmd.Parameters.AddWithValue(checkpoint.AuthorityRevision);
        cmd.Parameters.AddWithValue(checkpoint.ResolverRevision);
        cmd.Parameters.AddWithValue(checkpoint.JournalHash);
        cmd.Parameters.AddWithValue((object?)expectedOutcomeHash ?? DBNull.Value);
        cmd.Parameters.AddWithValue((object?)expectedCustodyRef ?? DBNull.Value);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("read_sentinel_checked returned no row");
        return new CheckedRow(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3),
            reader.GetString(4), reader.GetFieldValue<byte[]>(5), reader.GetInt64(6), reader.GetString(7),
            reader.GetInt64(8), reader.GetInt64(9));
    }

    /// <summary>Checked reopen observation (routine: isolation + fence +
    /// validator). Returns proven tuple only on exact match.</summary>
    public static async Task CheckedReopenAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Checkpoint checkpoint, CancellationToken ct = default)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "select generation, tick, authority_revision, resolver_revision, " +
                          "journal_rows, journal_hash, sentinel_rows from clock.checked_reopen($1,$2,$3,$4,$5)";
        cmd.Parameters.AddWithValue(checkpoint.Generation);
        cmd.Parameters.AddWithValue(checkpoint.Tick);
        cmd.Parameters.AddWithValue(checkpoint.AuthorityRevision);
        cmd.Parameters.AddWithValue(checkpoint.ResolverRevision);
        cmd.Parameters.AddWithValue(checkpoint.JournalHash);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("checked_reopen returned no row");
    }

    public static async Task<string> JournalHashAsync(NpgsqlDataSource observer, CancellationToken ct = default)
    {
        await using var cmd = observer.CreateCommand(
            "select md5(coalesce(string_agg(seq || ':' || generation || ':' || tick || ':' || " +
            "authority_revision || ':' || resolver_revision || ':' || actor || ':' || " +
            "event || ':' || detail, ',' order by seq), '')) from clock.journal");
        return Convert.ToString(await cmd.ExecuteScalarAsync(ct))!;
    }
}
