using System.Net;
using System.Security.Cryptography;
using Docker.DotNet;
using Docker.DotNet.Models;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace Bank.Tests.LabFence;

/// <summary>
/// Dedicated disposable PostgreSQL 17 instance for the inert fence slice, v3.
/// QA residual 1: loopback-only publishing (WithCreateParameterModifier sets
/// HostIP 127.0.0.1 on the generated 5432/tcp binding, dynamic host port
/// retained) asserted from the ACTUAL created container via Docker inspect
/// before any admin SQL; per-fixture random credentials per role (generated
/// in-process, never logged, never in source or evidence). Identity (DB,
/// major version, admin role, mapped endpoint) is verified on the same
/// admin connection before provisioning.
/// </summary>
public sealed class LabFenceFixture : IAsyncLifetime
{
    private readonly Dictionary<string, string> _passwords = new()
    {
        [LabFenceSchema.AdminRole] = NewPassword(),
        [LabFenceSchema.ClockRole] = NewPassword(),
        [LabFenceSchema.ResolverRole] = NewPassword(),
        [LabFenceSchema.BankRole] = NewPassword(),
        [LabFenceSchema.ObserverRole] = NewPassword(),
    };

    private static string NewPassword() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

    private readonly PostgreSqlContainer _postgres;

    public LabFenceFixture()
    {
        _postgres = new PostgreSqlBuilder()
            .WithImage(LabFenceSchema.Image)
            .WithDatabase(LabFenceSchema.DatabaseName)
            .WithUsername(LabFenceSchema.AdminRole)
            .WithPassword(_passwords[LabFenceSchema.AdminRole])
            .WithCommand("-c", "synchronous_commit=on", "-c", "fsync=on", "-c", "full_page_writes=on")
            .WithCreateParameterModifier(parameters =>
            {
                // Loopback-only publishing: force HostIP on the generated
                // 5432/tcp binding; HostPort stays empty so Docker assigns
                // a dynamic host port (retained via GetMappedPublicPort).
                if (parameters.HostConfig?.PortBindings is not { } bindings) return;
                if (bindings.TryGetValue("5432/tcp", out var list) && list is { Count: > 0 })
                {
                    foreach (var binding in list) binding.HostIP = "127.0.0.1";
                }
                else
                {
                    bindings["5432/tcp"] = new List<PortBinding> { new() { HostIP = "127.0.0.1", HostPort = "" } };
                }
            })
            .Build();
    }

    public PostgreSqlContainer Container => _postgres;
    public string ContainerId => _postgres.Id;

    public string ConnectionStringFor(string role)
    {
        var builder = new NpgsqlConnectionStringBuilder(_postgres.GetConnectionString())
        {
            Username = role,
            Password = _passwords[role],
            Database = LabFenceSchema.DatabaseName
        };
        return builder.ConnectionString;
    }

    public NpgsqlDataSource DataSourceFor(string role) =>
        NpgsqlDataSource.Create(ConnectionStringFor(role));

    /// <summary>Inspect the ACTUAL created container and assert the 5432/tcp
    /// publishing is loopback-only (HostIP 127.0.0.1) with a dynamic host
    /// port equal to the mapped public port. Called after StartAsync and
    /// BEFORE any admin SQL (QA residual 1).</summary>
    public async Task AssertLoopbackPublishingAsync(CancellationToken ct = default)
    {
        using var docker = new DockerClientConfiguration(new Uri("unix:///var/run/docker.sock")).CreateClient();
        var inspect = await docker.Containers.InspectContainerAsync(_postgres.Id, ct);
        Assert.Equal(_postgres.Id, inspect.ID);
        IList<PortBinding>? published = null;
        var hasPublished = inspect.NetworkSettings?.Ports?.TryGetValue("5432/tcp", out published) == true;
        Assert.True(hasPublished, "5432/tcp is not published on the created container");
        Assert.True(published is { Count: 1 }, "expected exactly one 5432/tcp host binding");
        var binding = published![0];
        Assert.Equal("127.0.0.1", binding.HostIP);
        Assert.False(string.IsNullOrWhiteSpace(binding.HostPort), "dynamic host port was not retained");
        Assert.Equal(binding.HostPort, _postgres.GetMappedPublicPort(5432).ToString());
        // Create-time HostConfig must agree (loopback pinned at creation).
        var created = inspect.HostConfig?.PortBindings;
        IList<PortBinding>? createdList = null;
        var hasCreated = created?.TryGetValue("5432/tcp", out createdList) == true;
        Assert.True(hasCreated && createdList is { Count: > 0 }, "create-time 5432/tcp PortBindings missing");
        Assert.Equal("127.0.0.1", createdList![0].HostIP);
    }

    public async Task AssertIdentityAsync(NpgsqlConnection connection, CancellationToken ct = default)
    {
        static async Task<string> Scalar(NpgsqlConnection c, string sql, CancellationToken ct)
        {
            await using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            return Convert.ToString(await cmd.ExecuteScalarAsync(ct))!;
        }

        var database = await Scalar(connection, "select current_database()", ct);
        if (database != LabFenceSchema.DatabaseName)
            throw new InvalidOperationException($"lab fence database mismatch: '{database}'");

        var versionNum = Convert.ToInt64(await Scalar(connection, "show server_version_num", ct));
        if (versionNum is < 170000 or > 179999)
            throw new InvalidOperationException($"lab fence requires PostgreSQL 17.x, got server_version_num {versionNum}");

        var currentUser = await Scalar(connection, "select current_user", ct);
        if (currentUser != LabFenceSchema.AdminRole)
            throw new InvalidOperationException($"lab fence admin identity mismatch: '{currentUser}'");

        var builder = new NpgsqlConnectionStringBuilder(connection.ConnectionString);
        var mappedPort = _postgres.GetMappedPublicPort(5432);
        if (builder.Port != mappedPort)
            throw new InvalidOperationException($"lab fence endpoint port mismatch: connection {builder.Port} vs container mapped {mappedPort}");
        if (builder.Host is not ("127.0.0.1" or "localhost"))
            throw new InvalidOperationException($"lab fence endpoint host is not loopback: '{builder.Host}'");
        if (!IPAddress.TryParse(builder.Host, out _) && builder.Host != "localhost")
            throw new InvalidOperationException($"lab fence endpoint host is not loopback: '{builder.Host}'");
    }

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        // Loopback publishing asserted from the actual container BEFORE admin SQL.
        await AssertLoopbackPublishingAsync();
        await using var admin = DataSourceFor(LabFenceSchema.AdminRole);
        await using var conn = await admin.OpenConnectionAsync();
        await AssertIdentityAsync(conn);
        await using var provision = conn.CreateCommand();
        // Provisioning SQL is built with the per-fixture random passwords;
        // the SQL text (roles/DDL/routines) is identical in shape to v2 but
        // contains no fixed credential literals (QA residual 1).
        provision.CommandText = LabFenceSchema.ProvisionSqlFor(_passwords);
        await provision.ExecuteNonQueryAsync();
    }

    public async Task DisposeAsync() => await _postgres.DisposeAsync();
}
