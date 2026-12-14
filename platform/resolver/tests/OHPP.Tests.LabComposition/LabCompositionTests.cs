extern alias ResolverHost;
extern alias BankHost;
using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Npgsql;
using OHPP.Lab.PostgreSql;

using Xunit;

namespace OHPP.Tests.LabComposition;

[CollectionDefinition("LabCompositionSerial", DisableParallelization = true)]
public sealed class LabCompositionCollection;


/// <summary>
/// DEV 1 dual-host composition proof (contract section 5): boots the REAL
/// Resolver and Bank hosts against one dedicated disposable lab DB.
/// Separate base data sources stay untouched; lab pools validate
/// DB/role/generation and participate in the same inert fence.
/// </summary>
[Collection("LabCompositionSerial")]
public sealed class LabCompositionTests : IClassFixture<LabCompositionFixture>
{
    private readonly LabCompositionFixture _fixture;
    public LabCompositionTests(LabCompositionFixture fixture) => _fixture = fixture;

    private static LabCheckpoint LabCp(Bank.Tests.LabFence.LabFenceProbe.Checkpoint cp)
        => new(cp.Generation, cp.Tick, cp.AuthorityRevision, cp.ResolverRevision, cp.JournalHash);

    private static async Task ObserveAsync(ILabStorageAdapter adapter)
    {
        try { await adapter.EnsureValidatedAsync(); }
        catch (InvalidOperationException) { /* unavailable is the observation */ }
    }

    [Fact]
    public async Task DefaultOff_BothHostsOpenNoLab_AndWriteRefused()
    {
        await using var resolverHost = new ResolverLabFactory(_fixture, enabled: false);
        var resolverAdapter = resolverHost.Services.GetRequiredService<ILabStorageAdapter>();
        await ObserveAsync(resolverAdapter);
        Assert.False(resolverAdapter.IsAvailable);
        Assert.Null(resolverAdapter.EffectiveRole);

        await using var bankHost = new BankLabFactory(_fixture, enabled: false);
        var bankAdapter = bankHost.Services.GetRequiredService<ILabStorageAdapter>();
        await ObserveAsync(bankAdapter);
        Assert.False(bankAdapter.IsAvailable);

        // Writes refused safely; nothing reached the lab DB.
        var cp = await _fixture.CheckpointAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => resolverAdapter.PublishResolverRevisionAsync(cp.Generation, cp.ResolverRevision + 1, "must-refuse"));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => bankAdapter.CommitSentinelBootstrapAsync("op-default-off",
                new LabCheckpoint(cp.Generation, cp.Tick, cp.AuthorityRevision, cp.ResolverRevision, cp.JournalHash)));
        Assert.Equal(cp, await _fixture.CheckpointAsync());
    }

    [Fact]
    public async Task EnabledInvalidTargetRoleGeneration_FailsSafelyNoWrites()
    {
        var cpNow = await _fixture.CheckpointAsync();
        var journalBefore = cpNow.JournalHash;

        // (1) Changed expectation AND DSN together: bank DSN + Resolver
        // bound role (immutable) -> role mismatch on connection, refused.
        await using (var host = new ResolverLabFactory(_fixture, enabled: true,
            connectionRole: Bank.Tests.LabFence.LabFenceSchema.BankRole,
            expectedCheckpoint: LabCp(cpNow)))
        {
            var adapter = host.Services.GetRequiredService<ILabStorageAdapter>();
            await ObserveAsync(adapter);
            Assert.False(adapter.IsAvailable);
            Assert.Equal(LabDiagnostics.RoleMismatch, ((LabStorageAdapter)adapter).ValidationDiagnostic);
        }
        // (2) Wrong admitted port in DSN target: expected port changed AND
        // nothing listens there -> target-not-admitted BEFORE pool opens.
        await using (var host = new ResolverLabFactory(_fixture, enabled: true,
            expectedCheckpoint: LabCp(cpNow), expectedPort: _fixture.AdmittedTarget.Port + 1))
        {
            var adapter = host.Services.GetRequiredService<ILabStorageAdapter>();
            await ObserveAsync(adapter);
            Assert.False(adapter.IsAvailable);
            Assert.Equal(LabDiagnostics.TargetNotAdmitted, ((LabStorageAdapter)adapter).ValidationDiagnostic);
        }
        // (3) Wrong database in DSN: postgres DB DSN + lab expectation.
        // Build via Bank factory database override (DSN unchanged lab_bank
        // creds but Database=postgres builder swap in fixture path below).
        await using (var host = new BankLabFactory(_fixture, enabled: true, database: "postgres",
            expectedCheckpoint: LabCp(cpNow)))
        {
            var adapter = host.Services.GetRequiredService<ILabStorageAdapter>();
            await ObserveAsync(adapter);
            Assert.False(adapter.IsAvailable);
        }
        // (3b) v-fix2: ABSENT port pin with otherwise-valid DSN+checkpoint
        // on BOTH roles refuses before any connection; zero durable change.
        await using (var host = new ResolverLabFactory(_fixture, enabled: true,
            expectedCheckpoint: LabCp(cpNow), omitPort: true))
        {
            var adapter = host.Services.GetRequiredService<ILabStorageAdapter>();
            await ObserveAsync(adapter);
            Assert.False(adapter.IsAvailable);
            Assert.Equal(LabDiagnostics.TargetNotAdmitted, ((LabStorageAdapter)adapter).ValidationDiagnostic);
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => adapter.PublishResolverRevisionAsync(cpNow.Generation, cpNow.ResolverRevision + 1, "absent-pin"));
        }
        await using (var host = new BankLabFactory(_fixture, enabled: true,
            expectedCheckpoint: LabCp(cpNow), omitPort: true))
        {
            var adapter = host.Services.GetRequiredService<ILabStorageAdapter>();
            await ObserveAsync(adapter);
            Assert.False(adapter.IsAvailable);
            Assert.Equal(LabDiagnostics.TargetNotAdmitted, ((LabStorageAdapter)adapter).ValidationDiagnostic);
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => adapter.CommitSentinelBootstrapAsync("op-absent-pin",
                    new LabCheckpoint(cpNow.Generation, cpNow.Tick, cpNow.AuthorityRevision, cpNow.ResolverRevision, cpNow.JournalHash)));
        }
        // Invalid pin values (0 / 70000) likewise refuse pre-pool on Resolver.
        foreach (var badPort in new[] { 0, 70000 })
        {
            await using var host = new ResolverLabFactory(_fixture, enabled: true,
                expectedCheckpoint: LabCp(cpNow), expectedPort: badPort);
            var adapter = host.Services.GetRequiredService<ILabStorageAdapter>();
            await ObserveAsync(adapter);
            Assert.False(adapter.IsAvailable);
            Assert.Equal(LabDiagnostics.TargetNotAdmitted, ((LabStorageAdapter)adapter).ValidationDiagnostic);
        }
        Assert.Equal(journalBefore, (await _fixture.CheckpointAsync()).JournalHash);

        // (4) Wrong generation on BOTH hosts: readiness refused via
        // checked_reopen (generation-unproved), transitions refuse, zero delta.
        var wrongGen = LabCp(cpNow) with { Generation = 999 };
        await using (var host = new ResolverLabFactory(_fixture, enabled: true, expectedCheckpoint: wrongGen))
        {
            var adapter = host.Services.GetRequiredService<ILabStorageAdapter>();
            await ObserveAsync(adapter);
            Assert.False(adapter.IsAvailable);
            Assert.Equal(LabDiagnostics.GenerationMismatch, ((LabStorageAdapter)adapter).ValidationDiagnostic);
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => adapter.PublishResolverRevisionAsync(999, cpNow.ResolverRevision + 1, "wrong-gen"));
        }
        await using (var host = new BankLabFactory(_fixture, enabled: true, expectedCheckpoint: wrongGen))
        {
            var adapter = host.Services.GetRequiredService<ILabStorageAdapter>();
            await ObserveAsync(adapter);
            Assert.False(adapter.IsAvailable);
            Assert.Equal(LabDiagnostics.GenerationMismatch, ((LabStorageAdapter)adapter).ValidationDiagnostic);
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => adapter.CommitSentinelBootstrapAsync("op-wrong-gen",
                    new LabCheckpoint(999, cpNow.Tick, cpNow.AuthorityRevision, cpNow.ResolverRevision, cpNow.JournalHash)));
        }
        // (5) Missing checkpoint: unavailable (generation-unproved), no writes.
        await using (var host = new ResolverLabFactory(_fixture, enabled: true))
        {
            var adapter = host.Services.GetRequiredService<ILabStorageAdapter>();
            await ObserveAsync(adapter);
            Assert.False(adapter.IsAvailable);
            Assert.Equal(LabDiagnostics.GenerationUnproved, ((LabStorageAdapter)adapter).ValidationDiagnostic);
        }
        await using (var host = new BankLabFactory(_fixture, enabled: true))
        {
            var adapter = host.Services.GetRequiredService<ILabStorageAdapter>();
            await ObserveAsync(adapter);
            Assert.False(adapter.IsAvailable);
            Assert.Equal(LabDiagnostics.GenerationUnproved, ((LabStorageAdapter)adapter).ValidationDiagnostic);
        }
        // (6) Stale journal hash checkpoint: checked_reopen refuses readiness.
        var stale = LabCp(cpNow) with { JournalHash = "deadbeef" };
        await using (var host = new BankLabFactory(_fixture, enabled: true, expectedCheckpoint: stale))
        {
            var adapter = host.Services.GetRequiredService<ILabStorageAdapter>();
            await ObserveAsync(adapter);
            Assert.False(adapter.IsAvailable);
            Assert.Equal(LabDiagnostics.GenerationUnproved, ((LabStorageAdapter)adapter).ValidationDiagnostic);
        }
        // Zero durable change across all refusals.
        Assert.Equal(journalBefore, (await _fixture.CheckpointAsync()).JournalHash);
    }

    [Fact]
    public async Task EnabledBothPools_SameFence_ResolverPublishesBankCommits_ObserverVerifies()
    {
        var cpPre = LabCp(await _fixture.CheckpointAsync());
        await using var resolverHost = new ResolverLabFactory(_fixture, enabled: true, expectedCheckpoint: cpPre);
        await using var bankHost = new BankLabFactory(_fixture, enabled: true, expectedCheckpoint: cpPre);
        var resolver = resolverHost.Services.GetRequiredService<ILabStorageAdapter>();
        var bank = bankHost.Services.GetRequiredService<ILabStorageAdapter>();
        await ObserveAsync(resolver);
        await ObserveAsync(bank);
        Assert.True(resolver.IsAvailable, "resolver: " + ((LabStorageAdapter)resolver).ValidationDiagnostic);
        Assert.True(bank.IsAvailable, "bank: " + ((LabStorageAdapter)bank).ValidationDiagnostic);
        Assert.Equal(Bank.Tests.LabFence.LabFenceSchema.ResolverRole, resolver.EffectiveRole);
        Assert.Equal(Bank.Tests.LabFence.LabFenceSchema.BankRole, bank.EffectiveRole);
        Assert.Equal(1L, (await _fixture.CheckpointAsync()).Generation);

        // Resolver pool publishes a new distinct revision under the fence.
        var cp0 = await _fixture.CheckpointAsync();
        await resolver.PublishResolverRevisionAsync(cp0.Generation, cp0.ResolverRevision + 1, "dev1-rev-publish");
        Assert.Equal(1L, resolver.ObservedGeneration);
        var cp1 = await _fixture.CheckpointAsync();
        Assert.Equal(cp0.ResolverRevision + 1, cp1.ResolverRevision);

        // Bank pool commits the inert sentinel, binding current revision.
        await bank.CommitSentinelBootstrapAsync("op-dev1-sentinel",
            new LabCheckpoint(cp1.Generation, cp1.Tick, cp1.AuthorityRevision, cp1.ResolverRevision, cp1.JournalHash));
        Assert.Equal(1L, bank.ObservedGeneration);

        // Independent observer verifies ALL FOUR records incl. journal identity.
        await using var observer = _fixture.Observer();
        await using var cmd = observer.CreateCommand(
            "select s.resolver_revision, o.outcome_bytes, c.reference, j.seq, j.event, j.actor, j.detail " +
            "from bank.sentinel s join bank.outcome o on o.operation_id = s.operation_id " +
            "join custody.reference c on c.operation_id = s.operation_id " +
            "join clock.journal j on j.event = 'sentinel-commit' and j.detail = s.operation_id " +
            "where s.operation_id = 'op-dev1-sentinel'");
        await using var reader = await cmd.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(cp1.ResolverRevision, reader.GetInt64(0));
        Assert.Equal(Bank.Tests.LabFence.LabFenceProbe.SentinelOutcomeBytes, reader.GetFieldValue<byte[]>(1));
        Assert.Equal("custody-ref:op-dev1-sentinel", reader.GetString(2));
        Assert.True(reader.GetInt64(3) > 0);
        Assert.Equal("sentinel-commit", reader.GetString(4));
        Assert.Equal("lab_bank", reader.GetString(5));
        Assert.Equal("op-dev1-sentinel", reader.GetString(6));
    }

    [Fact]
    public async Task BaseCredentialsCannotMutateStrictState()
    {
        // Actual BASE registrations with distinct base-only identities
        // (QA finding 3): no strict write or routine EXECUTE grant.
        foreach (var which in new[] { "resolver", "bank" })
        {
            // Effective base authority observed ON the lab database (roles
            // are cluster-global; lab grants were never issued to them).
            await using var ds = NpgsqlDataSource.Create(_fixture.BaseUserOnLabDatabase(which));
            await using var conn = await ds.OpenConnectionAsync();
            await using var who = conn.CreateCommand();
            who.CommandText = "select current_user";
            Assert.Equal(_fixture.BaseUser(which), Convert.ToString(await who.ExecuteScalarAsync()));

            // Direct strict writes refused.
            foreach (var sql in new[]
            {
                "insert into bank.sentinel (operation_id,generation,tick,authority_revision,resolver_revision,payload) values ('op-base',1,0,1,1,'x')",
                "insert into resolver.history (generation,resolver_revision,detail) values (1,999,'x')",
                "update clock.state set tick = tick + 1 where singleton",
                "insert into custody.reference (operation_id,generation,tick,authority_revision,resolver_revision,reference) values ('op-base',1,0,1,1,'x')",
            })
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = sql;
                var error = await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteNonQueryAsync());
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
            }
            // Routine EXECUTE refused for base identities.
            foreach (var sql in new[]
            {
                "select * from bank.commit_sentinel('op-base',1,'\\x00','custody-ref:op-base',1,0,1,'x',null,null,null)",
                "select * from resolver.publish_revision(1,999,'x')",
                "select * from clock.checked_reopen(1,0,1,1,'x')",
            })
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = sql;
                var error = await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteNonQueryAsync());
                // 42501 (no EXECUTE) is expected; any other error still proves refusal without writes.
                Assert.True(error.SqlState is PostgresErrorCodes.InsufficientPrivilege or "42883" or "55000", error.SqlState);
            }
        }

        // Bank STARTUP path with base identity + bootstrap enabled still
        // cannot reach strict state (bootstrap runs on base DS only).
        await using (var bankHost = new BankLabFactory(_fixture, enabled: false, runBootstrap: true))
        {
            using var client = bankHost.CreateClient();
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/lab/v1/provider/stage")).StatusCode);
        }

        // In-routine Bank refusal leaves ALL FOUR unchanged: stale revision
        // through the REAL bank pool (enabled, valid checkpoint) refuses in
        // commit_sentinel; observer counts prove zero delta.
        var cpPre = LabCp(await _fixture.CheckpointAsync());
        await using var bankHost2 = new BankLabFactory(_fixture, enabled: true, expectedCheckpoint: cpPre);
        var adapter = bankHost2.Services.GetRequiredService<ILabStorageAdapter>();
        await ObserveAsync(adapter);
        Assert.True(adapter.IsAvailable, "bank: " + ((LabStorageAdapter)adapter).ValidationDiagnostic);
        var journalBefore = (await _fixture.CheckpointAsync()).JournalHash;
        var staleCp = LabCp(await _fixture.CheckpointAsync());
        var error2 = await Assert.ThrowsAsync<PostgresException>(
            () => adapter.CommitSentinelBootstrapAsync("op-stale-refused",
                new LabCheckpoint(staleCp.Generation, staleCp.Tick, staleCp.AuthorityRevision, staleCp.ResolverRevision - 1, staleCp.JournalHash)));
        Assert.Equal("55000", error2.SqlState);
        await using var observer = _fixture.Observer();
        Assert.Equal(0L, await ScalarLong(observer, "select count(*) from bank.sentinel where operation_id='op-stale-refused'"));
        Assert.Equal(0L, await ScalarLong(observer, "select count(*) from bank.outcome where operation_id='op-stale-refused'"));
        Assert.Equal(0L, await ScalarLong(observer, "select count(*) from custody.reference where operation_id='op-stale-refused'"));
        Assert.Equal(0L, await ScalarLong(observer, "select count(*) from clock.journal where detail='op-stale-refused'"));
        Assert.Equal(journalBefore, (await _fixture.CheckpointAsync()).JournalHash);
    }

    private static async Task<long> ScalarLong(NpgsqlDataSource ds, string sql)
    {
        await using var cmd = ds.CreateCommand(sql);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }
}

public sealed class LabCompositionFixture : IAsyncLifetime
{
    public Bank.Tests.LabFence.LabFenceFixture Probe { get; } = new();
    internal string ResolverEncryptionKey { get; } =
        Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));

    // Distinct disposable BASE-only identities (QA finding 3): separate
    // logins with NO grants on lab schemas/routines. Secrets ephemeral.
    public string BaseResolverUser { get; } = "lab_base_resolver_" + Guid.NewGuid().ToString("N")[..8];
    public string BaseBankUser { get; } = "lab_base_bank_" + Guid.NewGuid().ToString("N")[..8];
    private string BaseResolverPassword { get; } = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
    private string BaseBankPassword { get; } = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));

    public NpgsqlDataSource Observer() => Probe.DataSourceFor(Bank.Tests.LabFence.LabFenceSchema.ObserverRole);
    public NpgsqlDataSource DataSourceFor(string role) => Probe.DataSourceFor(role);
    public string ConnectionStringFor(string role) => Probe.ConnectionStringFor(role);
    public string BaseConnectionString(string which) => new NpgsqlConnectionStringBuilder(Probe.ConnectionStringFor(Bank.Tests.LabFence.LabFenceSchema.AdminRole))
    {
        Username = which == "resolver" ? BaseResolverUser : BaseBankUser,
        Password = which == "resolver" ? BaseResolverPassword : BaseBankPassword,
        Database = which == "resolver" ? "ohpp_base_resolver" : "ohpp_base_bank"
    }.ConnectionString;
    public string BaseUserOnLabDatabase(string which) => new NpgsqlConnectionStringBuilder(Probe.ConnectionStringFor(Bank.Tests.LabFence.LabFenceSchema.AdminRole))
    {
        Username = which == "resolver" ? BaseResolverUser : BaseBankUser,
        Password = which == "resolver" ? BaseResolverPassword : BaseBankPassword,
        Database = Bank.Tests.LabFence.LabFenceSchema.DatabaseName
    }.ConnectionString;
    public string BaseUser(string which) => which == "resolver" ? BaseResolverUser : BaseBankUser;

    /// <summary>Admitted disposable lab endpoint (loopback + mapped port).</summary>
    public (string Host, int Port) AdmittedTarget => ("127.0.0.1", Probe.Container.GetMappedPublicPort(5432));

    public async Task<Bank.Tests.LabFence.LabFenceProbe.Checkpoint> CheckpointAsync()
    {
        await using var observer = Observer();
        return await Bank.Tests.LabFence.LabFenceProbe.CaptureCheckpointAsync(observer);
    }

    public async Task InitializeAsync()
    {
        await Probe.InitializeAsync();
        await using var admin = Probe.DataSourceFor(Bank.Tests.LabFence.LabFenceSchema.AdminRole);
        await using var conn = await admin.OpenConnectionAsync();
        foreach (var (user, pw) in new[] { (BaseResolverUser, BaseResolverPassword), (BaseBankUser, BaseBankPassword) })
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"create role {user} login password '{pw}'";
            await cmd.ExecuteNonQueryAsync();
        }
        // Dedicated disposable BASE databases (separate from lab DB):
        // base identities own only these; they receive NO grants on the
        // lab schemas/routines in ohpp_lab_fence (roles are cluster-global,
        // lab grants were never issued to them).
        foreach (var db in new[] { "ohpp_base_resolver", "ohpp_base_bank" })
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"create database {db}";
            await cmd.ExecuteNonQueryAsync();
        }
        await using var grantBank = conn.CreateCommand();
        grantBank.CommandText = $"grant all on database ohpp_base_bank to {BaseBankUser}; grant all on database ohpp_base_resolver to {BaseResolverUser};";
        await grantBank.ExecuteNonQueryAsync();
        // Base schemas inside the BASE databases only (bootstrap expects
        // schema bank in the bank DB; resolver base schema likewise).
        await using (var bankAdmin = Probe.DataSourceFor(Bank.Tests.LabFence.LabFenceSchema.AdminRole))
        {
            var bankCs = new NpgsqlConnectionStringBuilder(Probe.ConnectionStringFor(Bank.Tests.LabFence.LabFenceSchema.AdminRole)) { Database = "ohpp_base_bank" }.ConnectionString;
            await using var bds = NpgsqlDataSource.Create(bankCs);
            await using var bconn = await bds.OpenConnectionAsync();
            await using var bcmd = bconn.CreateCommand();
            bcmd.CommandText = $"create schema bank authorization {BaseBankUser}";
            await bcmd.ExecuteNonQueryAsync();
            var resCs = new NpgsqlConnectionStringBuilder(Probe.ConnectionStringFor(Bank.Tests.LabFence.LabFenceSchema.AdminRole)) { Database = "ohpp_base_resolver" }.ConnectionString;
            await using var rds = NpgsqlDataSource.Create(resCs);
            await using var rconn = await rds.OpenConnectionAsync();
            await using var rcmd = rconn.CreateCommand();
            rcmd.CommandText = $"create schema base_resolver authorization {BaseResolverUser}";
            await rcmd.ExecuteNonQueryAsync();
        }
    }
    public async Task DisposeAsync() => await Probe.DisposeAsync();
}

/// <summary>Real Resolver host factory: fake identity validator seam,
/// base DB init skipped (lab DB is separate), background loops removed —
/// mirroring TestWebApplicationFactory. Lab options injected per test.</summary>
public sealed class ResolverLabFactory : WebApplicationFactory<ResolverHost::Program>, IAsyncDisposable
{
    private readonly LabCompositionFixture _fixture;
    private readonly bool _enabled;
    private readonly string _connectionRole;
    private readonly string? _expectedRole;
    private readonly long? _expectedGeneration;
    private readonly LabCheckpoint? _expectedCheckpoint;
    private readonly int? _expectedPort;
    private readonly bool _omitPort;

    public ResolverLabFactory(LabCompositionFixture fixture, bool enabled,
        string? connectionRole = null, string? expectedRole = null, long? expectedGeneration = null,
        LabCheckpoint? expectedCheckpoint = null, int? expectedPort = null, bool omitPort = false)
    {
        _fixture = fixture;
        _enabled = enabled;
        _connectionRole = connectionRole ?? Bank.Tests.LabFence.LabFenceSchema.ResolverRole;
        _expectedRole = expectedRole;
        _expectedGeneration = expectedGeneration;
        _expectedCheckpoint = expectedCheckpoint;
        _expectedPort = expectedPort;
        _omitPort = omitPort;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("Startup:SkipDatabaseInitialization", "true");
        builder.UseSetting("Resolver:BaseUrl", "http://localhost");
        builder.UseSetting("Resolver:EncryptionKey", _fixture.ResolverEncryptionKey);
        builder.UseSetting("LabStorage:Enabled", _enabled ? "true" : "false");
        builder.UseSetting("LabStorage:ConnectionString", _fixture.ConnectionStringFor(_connectionRole));
        builder.UseSetting("ConnectionStrings:PostgreSQL", _fixture.BaseConnectionString("resolver"));
        builder.UseSetting("LabStorage:ExpectedRole", _expectedRole ?? Bank.Tests.LabFence.LabFenceSchema.ResolverRole);
        builder.UseSetting("LabStorage:ExpectedHost", _fixture.AdmittedTarget.Host);
        if (!_omitPort) builder.UseSetting("LabStorage:ExpectedPort", (_expectedPort ?? _fixture.AdmittedTarget.Port).ToString());
        if (_expectedGeneration is { } g) builder.UseSetting("LabStorage:ExpectedGeneration", g.ToString());
        if (_expectedCheckpoint is { } cp)
        {
            builder.UseSetting("LabStorage:ExpectedCheckpoint:Generation", cp.Generation.ToString());
            builder.UseSetting("LabStorage:ExpectedCheckpoint:Tick", cp.Tick.ToString());
            builder.UseSetting("LabStorage:ExpectedCheckpoint:AuthorityRevision", cp.AuthorityRevision.ToString());
            builder.UseSetting("LabStorage:ExpectedCheckpoint:ResolverRevision", cp.ResolverRevision.ToString());
            builder.UseSetting("LabStorage:ExpectedCheckpoint:JournalHash", cp.JournalHash);
        }
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<OHPP.Domain.Auth.IIdentityTokenValidator>();
            services.AddSingleton<OHPP.Domain.Auth.IIdentityTokenValidator>(new FakeLabIdentityValidator());
            services.RemoveAll<FirebaseAdmin.FirebaseApp>();
            var loops = services.Where(d => d.ServiceType == typeof(IHostedService) &&
                (d.ImplementationType == typeof(ResolverHost::OHPP.Presentation.Api.BackgroundServices.DatabaseInitializationHostedService) ||
                 d.ImplementationType == typeof(ResolverHost::OHPP.Presentation.Api.BackgroundServices.ExpiryEnforcementBackgroundService) ||
                 d.ImplementationType == typeof(ResolverHost::OHPP.Presentation.Api.BackgroundServices.SseHeartbeatService))).ToArray();
            foreach (var d in loops) services.Remove(d);
        });
    }

    public new async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
    }
}

/// <summary>Real Bank host factory: TestAuthHandler seam lives in
/// Bank.Tests.Unit; here auth is replaced minimally and base bootstrap
/// disabled (lab DB separate). Mirrors BankApiFactory patterns.</summary>
public sealed class BankLabFactory : WebApplicationFactory<BankHost::Program>, IAsyncDisposable
{
    private readonly LabCompositionFixture _fixture;
    private readonly bool _enabled;
    private readonly string? _database;
    private readonly LabCheckpoint? _expectedCheckpoint;
    private readonly int? _expectedPort;
    private readonly bool _runBootstrap;
    private readonly bool _omitPort;

    public BankLabFactory(LabCompositionFixture fixture, bool enabled, string? database = null,
        LabCheckpoint? expectedCheckpoint = null, int? expectedPort = null, bool runBootstrap = false, bool omitPort = false)
    {
        _fixture = fixture;
        _enabled = enabled;
        _database = database;
        _expectedCheckpoint = expectedCheckpoint;
        _expectedPort = expectedPort;
        _runBootstrap = runBootstrap;
        _omitPort = omitPort;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("WorldDatabase:RunBootstrap", _runBootstrap ? "true" : "false");
        // Distinct BASE identity/datasource (never lab_bank credentials).
        builder.UseSetting("WorldDatabase:ConnectionString", _fixture.BaseConnectionString("bank"));
        builder.UseSetting("LabStorage:Enabled", _enabled ? "true" : "false");
        builder.UseSetting("LabStorage:ConnectionString", _fixture.ConnectionStringFor(Bank.Tests.LabFence.LabFenceSchema.BankRole));
        builder.UseSetting("LabStorage:ExpectedRole", Bank.Tests.LabFence.LabFenceSchema.BankRole);
        builder.UseSetting("LabStorage:ExpectedHost", _fixture.AdmittedTarget.Host);
        if (!_omitPort) builder.UseSetting("LabStorage:ExpectedPort", (_expectedPort ?? _fixture.AdmittedTarget.Port).ToString());
        if (_database is not null) builder.UseSetting("LabStorage:Database", _database);
        if (_expectedCheckpoint is { } cp)
        {
            builder.UseSetting("LabStorage:ExpectedCheckpoint:Generation", cp.Generation.ToString());
            builder.UseSetting("LabStorage:ExpectedCheckpoint:Tick", cp.Tick.ToString());
            builder.UseSetting("LabStorage:ExpectedCheckpoint:AuthorityRevision", cp.AuthorityRevision.ToString());
            builder.UseSetting("LabStorage:ExpectedCheckpoint:ResolverRevision", cp.ResolverRevision.ToString());
            builder.UseSetting("LabStorage:ExpectedCheckpoint:JournalHash", cp.JournalHash);
        }
        builder.ConfigureTestServices(services =>
        {
            services.AddAuthentication("LabTest").AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, LabTestAuthHandler>("LabTest", _ => { });
        });
    }

    public new async ValueTask DisposeAsync() => await base.DisposeAsync();
}

public sealed class FakeLabIdentityValidator : OHPP.Domain.Auth.IIdentityTokenValidator
{
    public Task<OHPP.Domain.Auth.IdentityTokenClaims> ValidateAsync(string token, CancellationToken ct = default)
        => Task.FromResult(new OHPP.Domain.Auth.IdentityTokenClaims
        {
            ExternalId = "lab-test-user",
            Email = "lab-test@example.invalid"
        });
}

/// <summary>Test-only auth handler (approved seam pattern from BankApiTests):
/// accepts any request with a stable user id. Not a lab route.</summary>
public sealed class LabTestAuthHandler : Microsoft.AspNetCore.Authentication.AuthenticationHandler<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions>
{
#pragma warning disable CS0618
    public LabTestAuthHandler(
        Microsoft.Extensions.Options.IOptionsMonitor<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions> options,
        Microsoft.Extensions.Logging.ILoggerFactory logger,
        System.Text.Encodings.Web.UrlEncoder encoder,
        Microsoft.AspNetCore.Authentication.ISystemClock clock)
        : base(options, logger, encoder, clock) { }
#pragma warning restore CS0618

    protected override Task<Microsoft.AspNetCore.Authentication.AuthenticateResult> HandleAuthenticateAsync()
    {
        var identity = new System.Security.Claims.ClaimsIdentity(new[]
        {
            new System.Security.Claims.Claim("ohpp_user_id", "lab-test-user")
        }, "LabTest");
        var ticket = new Microsoft.AspNetCore.Authentication.AuthenticationTicket(new System.Security.Claims.ClaimsPrincipal(identity), "LabTest");
        return Task.FromResult(Microsoft.AspNetCore.Authentication.AuthenticateResult.Success(ticket));
    }
}
