using System.Security.Cryptography;
using Bank.Tests.LabFence;
using Microsoft.Extensions.Options;
using Npgsql;
using OHPP.Lab.PostgreSql;
using Xunit;

namespace OHPP.Tests.LabComposition;

// Only available inside journey.sh's private, portless network namespace.
internal sealed class JourneyPrimary
{
    private readonly Dictionary<string, string> passwords = new();
    public int CurrentPort => 5432;
    public string ConnectionStringFor(string role) => new NpgsqlConnectionStringBuilder {
        Port = CurrentPort, Host = "127.0.0.1", Database = LabFenceSchema.DatabaseName, Username = role,
        Password = passwords[role], Pooling = false
    }.ConnectionString;
    public NpgsqlDataSource DataSourceFor(string role) => NpgsqlDataSource.Create(ConnectionStringFor(role));
    public NpgsqlDataSource Observer() => DataSourceFor(LabFenceSchema.ObserverRole);
    public async Task<LabFenceProbe.Checkpoint> CheckpointAsync()
    {
        await using var observer = Observer();
        return await LabFenceProbe.CaptureCheckpointAsync(observer);
    }

    public LabStorageAdapter Adapter(LabCheckpoint cp) => new(Options.Create(new LabStorageOptions {
        Enabled = true, ExpectedPort = CurrentPort, ConnectionString = ConnectionStringFor(LabFenceSchema.ResolverRole),
        ExpectedCheckpoint = cp
    }), LabFenceSchema.ResolverRole);

    public async Task InitializeAsync()
    {
        passwords.Add(LabFenceSchema.AdminRole, (await File.ReadAllTextAsync("/run/lab-pg")).Trim());
        foreach (var role in new[] { LabFenceSchema.ResolverRole, LabFenceSchema.BankRole,
                                    LabFenceSchema.ObserverRole, LabFenceSchema.ClockRole })
            passwords.Add(role, Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant());
        await using var admin = DataSourceFor(LabFenceSchema.AdminRole);
        await using var connection = await admin.OpenConnectionAsync();
        await using var identity = new NpgsqlCommand("""
            select current_database()='ohpp_lab_fence' and current_user='postgres'
                and inet_server_addr()='127.0.0.1'::inet and inet_server_port()=5432
                and current_setting('server_version_num')::int / 10000 = 17 and not pg_is_in_recovery()
                and current_setting('listen_addresses')='127.0.0.1'
                and current_setting('fsync')='on' and current_setting('synchronous_commit')='on'
                and current_setting('full_page_writes')='on'
            """, connection);
        Assert.Equal(true, await identity.ExecuteScalarAsync());
        await using var setup = new NpgsqlCommand(LabFenceSchema.ProvisionSqlFor(passwords)
            + "\n" + StrictOfferSchema.ProvisionSql, connection);
        await setup.ExecuteNonQueryAsync();
    }
}
