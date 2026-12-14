using Microsoft.Extensions.Options;
using Npgsql;

namespace OHPP.Lab.PostgreSql;

/// <summary>
/// DEV 1 scoped lab storage adapter (contract section 5). Admission order:
/// (1) validate admitted disposable target (loopback host/port + database,
///     immutable bound role expectation) from DSN text BEFORE opening any
///     pool; (2) on connection verify actual database + effective role;
/// (3) generation readiness ONLY via clock.checked_reopen with the
///     independently held ExpectedCheckpoint under the fence (no raw role
///     read; missing/mismatched stays unavailable). Diagnostics are stable
///     codes only — no driver/server text is appended. Default-off.
/// </summary>
public sealed class LabStorageAdapter : ILabStorageAdapter, IAsyncDisposable
{
    private readonly LabStorageOptions _options;
    private readonly string _boundRole;
    private readonly NpgsqlDataSource? _dataSource;
    private readonly Lazy<Task> _validated;

    public bool IsAvailable { get; private set; }
    public string? EffectiveRole { get; private set; }
    public long? ObservedGeneration { get; private set; }
    /// <summary>Stable diagnostic code (never raw provider text).</summary>
    public string? ValidationDiagnostic { get; private set; }

    public LabStorageAdapter(IOptions<LabStorageOptions> options, string boundHostRole)
    {
        _options = options.Value;
        _boundRole = boundHostRole;
        // Pre-DSN-open admitted-target validation (QA finding 1).
        if (_options.Enabled && IsAdmittedTarget(_options.ConnectionString, _options, out _))
        {
            try { _dataSource = NpgsqlDataSource.Create(_options.ConnectionString!); }
            catch { _dataSource = null; ValidationDiagnostic = LabDiagnostics.NoDataSource; }
        }
        else if (_options.Enabled)
        {
            ValidationDiagnostic = LabDiagnostics.TargetNotAdmitted;
        }
        _validated = new Lazy<Task>(ValidateAsync);
    }

    /// <summary>Validate DSN destination against the admitted disposable
    /// target BEFORE opening the pool: loopback host (expected), mandatory
    /// valid admitted port (1..65535) exactly equal to the DSN port, exact
    /// lab database. Missing/invalid port refuses without connecting.</summary>
    internal static bool IsAdmittedTarget(string? connectionString, LabStorageOptions options, out string diagnostic)
    {
        diagnostic = LabDiagnostics.TargetNotAdmitted;
        if (string.IsNullOrWhiteSpace(connectionString)) return false;
        NpgsqlConnectionStringBuilder builder;
        try { builder = new NpgsqlConnectionStringBuilder(connectionString); }
        catch { return false; }
        if (builder.Host is not ("127.0.0.1" or "localhost")) return false;
        if (!string.Equals(builder.Host, options.ExpectedHost, StringComparison.OrdinalIgnoreCase)
            && !(options.ExpectedHost == "127.0.0.1" && builder.Host == "localhost")) return false;
        // v-fix2: the admitted port is MANDATORY and must be valid.
        // Missing/invalid/out-of-range pins refuse before the pool opens;
        // the DSN port alone never admits the target.
        if (options.ExpectedPort is not { } port || port is < 1 or > 65535) return false;
        if (builder.Port != port) return false;
        if (builder.Database != LabStorageDefaults.DatabaseName) return false;
        if (builder.Database != options.Database) return false;
        return true;
    }

    private async Task ValidateAsync()
    {
        if (!_options.Enabled) { IsAvailable = false; ValidationDiagnostic = LabDiagnostics.Disabled; return; }
        if (_dataSource is null) { IsAvailable = false; ValidationDiagnostic ??= LabDiagnostics.NoDataSource; return; }
        try
        {
            await using var conn = await _dataSource.OpenConnectionAsync();
            await using var dbCmd = conn.CreateCommand();
            dbCmd.CommandText = "select current_database()";
            var db = Convert.ToString(await dbCmd.ExecuteScalarAsync());
            if (db != LabStorageDefaults.DatabaseName) { IsAvailable = false; ValidationDiagnostic = LabDiagnostics.DatabaseMismatch; return; }

            await using var roleCmd = conn.CreateCommand();
            roleCmd.CommandText = "select current_user";
            var role = Convert.ToString(await roleCmd.ExecuteScalarAsync());
            if (role != _boundRole) { IsAvailable = false; ValidationDiagnostic = LabDiagnostics.RoleMismatch; return; }
            EffectiveRole = role;

            // Generation readiness: ONLY via scoped checked_reopen with the
            // independently held checkpoint, under the fence (QA finding 2).
            // No raw clock.state read (observer-only since v4).
            var expected = _options.ExpectedCheckpoint;
            if (expected is null) { IsAvailable = false; ValidationDiagnostic = LabDiagnostics.GenerationUnproved; return; }
            if (expected.Generation != _options.ExpectedGeneration)
            { IsAvailable = false; ValidationDiagnostic = LabDiagnostics.GenerationMismatch; return; }
            await using var tx = await conn.BeginTransactionAsync();
            try
            {
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "select generation, tick, authority_revision, resolver_revision, journal_rows, journal_hash, sentinel_rows " +
                                  "from clock.checked_reopen($1,$2,$3,$4,$5)";
                cmd.Parameters.AddWithValue(expected.Generation);
                cmd.Parameters.AddWithValue(expected.Tick);
                cmd.Parameters.AddWithValue(expected.AuthorityRevision);
                cmd.Parameters.AddWithValue(expected.ResolverRevision);
                cmd.Parameters.AddWithValue(expected.JournalHash);
                await using var reader = await cmd.ExecuteReaderAsync();
                if (!await reader.ReadAsync()) { IsAvailable = false; ValidationDiagnostic = LabDiagnostics.GenerationUnproved; await tx.RollbackAsync(); return; }
                ObservedGeneration = reader.GetInt64(0);
            }
            catch (PostgresException)
            {
                IsAvailable = false; ValidationDiagnostic = LabDiagnostics.GenerationUnproved;
                await tx.RollbackAsync();
                return;
            }
            await tx.RollbackAsync();
            IsAvailable = true;
            ValidationDiagnostic = LabDiagnostics.Ready;
        }
        catch (PostgresException) { IsAvailable = false; ValidationDiagnostic = LabDiagnostics.ConnectionFailed; }
        catch (Exception) { IsAvailable = false; ValidationDiagnostic = LabDiagnostics.ConnectionFailed; }
    }

    public async Task EnsureValidatedAsync(CancellationToken ct = default)
    {
        await _validated.Value.WaitAsync(ct);
        if (!IsAvailable)
            throw new InvalidOperationException("lab storage unavailable: " + (ValidationDiagnostic ?? LabDiagnostics.GenerationUnproved));
    }

    public async Task PublishResolverRevisionAsync(long generation, long newRevision, string detail, CancellationToken ct = default)
    {
        await EnsureValidatedAsync(ct);
        if (generation != _options.ExpectedGeneration)
            throw new InvalidOperationException("lab storage unavailable: " + LabDiagnostics.GenerationMismatch);
        await using var conn = await _dataSource!.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "select resolver_revision from resolver.publish_revision($1, $2, $3)";
        cmd.Parameters.AddWithValue(generation);
        cmd.Parameters.AddWithValue(newRevision);
        cmd.Parameters.AddWithValue(detail);
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("lab storage unavailable: " + LabDiagnostics.GenerationUnproved);
        }
        await tx.CommitAsync(ct);
        ObservedGeneration = generation;
    }

    public async Task CommitSentinelBootstrapAsync(string operationId, LabCheckpoint checkpoint, CancellationToken ct = default)
    {
        await EnsureValidatedAsync(ct);
        if (checkpoint.Generation != _options.ExpectedGeneration)
            throw new InvalidOperationException("lab storage unavailable: " + LabDiagnostics.GenerationMismatch);
        await using var conn = await _dataSource!.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "select generation, tick, authority_revision, resolver_revision " +
                          "from bank.commit_sentinel($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11)";
        cmd.Parameters.AddWithValue(operationId);
        cmd.Parameters.AddWithValue(checkpoint.ResolverRevision);
        cmd.Parameters.AddWithValue(LabSentinelOutcome.Bytes);
        cmd.Parameters.AddWithValue("custody-ref:" + operationId);
        cmd.Parameters.AddWithValue(checkpoint.Generation);
        cmd.Parameters.AddWithValue(checkpoint.Tick);
        cmd.Parameters.AddWithValue(checkpoint.AuthorityRevision);
        cmd.Parameters.AddWithValue(checkpoint.JournalHash);
        cmd.Parameters.AddWithValue(DBNull.Value);
        cmd.Parameters.AddWithValue(DBNull.Value);
        cmd.Parameters.AddWithValue(DBNull.Value);
        long generation;
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("lab storage unavailable: " + LabDiagnostics.GenerationUnproved);
            generation = reader.GetInt64(0);
        }
        await tx.CommitAsync(ct);
        ObservedGeneration = generation;
    }

    /// <summary>The Bank host owns this connection only after the role, database
    /// and original checkpoint have been qualified. Each command additionally
    /// verifies its own current checkpoint under the transaction fence.</summary>
    public async Task<NpgsqlConnection> OpenBankConnectionAsync(CancellationToken ct)
    {
        await EnsureValidatedAsync(ct);
        if (_boundRole != LabStorageDefaults.BankRole || EffectiveRole != _boundRole)
            throw new InvalidOperationException(LabDiagnostics.RoleMismatch);
        return await OpenConnectionAsync(ct);
    }

    internal async Task<NpgsqlConnection> OpenConnectionAsync(CancellationToken ct = default)
        => await _dataSource!.OpenConnectionAsync(ct);

    public async ValueTask DisposeAsync()
    {
        if (_dataSource is not null) await _dataSource.DisposeAsync();
    }
}


public static class LabSentinelOutcome
{
    public static readonly byte[] Bytes =
        System.Text.Encoding.UTF8.GetBytes("{\"v\":1,\"kind\":\"lab-sentinel-outcome\",\"posting\":\"disabled\"}");
}
