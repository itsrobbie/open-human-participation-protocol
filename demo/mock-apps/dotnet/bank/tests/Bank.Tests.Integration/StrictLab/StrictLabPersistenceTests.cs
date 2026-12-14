using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Bank.Domain.StrictLab;
using Bank.Infrastructure;
using Bank.Infrastructure.StrictLab;
using Bank.Services.StrictLab;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

using Bank.Tests.Unit.StrictLab;

namespace Bank.Tests.Integration.StrictLab;

/// <summary>Disposable PostgreSQL fixture (cached postgres image). Real
/// fenced transactions, fresh-connection custody observation, purpose-
/// scoped synthetic credentials. The observer has separate read-only credentials.</summary>
public sealed class StrictLabPgFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder()
        .WithImage("postgres:17")
        .WithCommand("-c", "synchronous_commit=on", "-c", "fsync=on", "-c", "full_page_writes=on")
        .WithDatabase("ohpp_bank_lab_tests")
        .WithUsername("postgres")
        .WithPassword("postgres")
        .Build();

    public NpgsqlDataSource DataSource { get; private set; } = null!;
    public NpgsqlDataSource Observer { get; private set; } = null!;
    public StrictLabTestKeys Keys { get; } = new();

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        DataSource = NpgsqlDataSource.Create(_postgres.GetConnectionString());
        await StrictLabPostgresTransaction.EnsureSchemaAsync(DataSource);
        await using var admin = DataSource.CreateCommand(StrictLabPostgresJournal.SchemaDdl + """

            create role bank_observer login password 'observer';
            grant usage on schema bank_lab to bank_observer;
            grant select on all tables in schema bank_lab to bank_observer;
            """);
        await admin.ExecuteNonQueryAsync();
        Observer = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(_postgres.GetConnectionString())
            { Username = "bank_observer", Password = "observer" }.ConnectionString);
    }

    public async Task SeedAsync(StrictLabHeldSnapshotJson snapshot)
    {
        var json = JsonSerializer.Serialize(snapshot);
        await using var command = DataSource.CreateCommand(
            "insert into bank_lab.held_config(id, config) values (1, $1::jsonb) on conflict (id) do update set config = excluded.config");
        command.Parameters.AddWithValue(json);
        await command.ExecuteNonQueryAsync();
    }

    public async Task DisposeAsync()
    {
        await DataSource.DisposeAsync();
        await Observer.DisposeAsync();
        Keys.Dispose();
        await _postgres.DisposeAsync();
    }
}

public sealed partial class StrictLabPersistenceTests(StrictLabPgFixture fixture) : IClassFixture<StrictLabPgFixture>
{
    private StrictLabCeremony Ceremony(long seconds, long? order = null, bool rollback = false, bool failCommit = false)
        => new(new StrictLabTestRunner(fixture.DataSource, StrictLabInventory.Ms(seconds), order ?? seconds + 1)
            { RollbackNext = rollback, FailNextCommit = failCommit },
            new TestIntentSigner(fixture.Keys.IntentSigner, StrictLabInventory.IntentKid));

    private async Task SeedCleanAsync(Action<StrictLabHeldSnapshotJson>? mutate = null)
    {
        await fixture.SeedAsync(StrictLabInventory.Snapshot(fixture.Keys, mutate: mutate));
        await ClearCeremonyAsync();
    }

    private async Task ClearCeremonyAsync()
    {
        await using var wipe = fixture.DataSource.CreateCommand(
            "delete from bank_lab.initiations; delete from bank_lab.selections; delete from bank_lab.intents; delete from bank_lab.expected_intents");
        await wipe.ExecuteNonQueryAsync();
    }

    private async Task<long> CountAsync(string table)
    {
        await using var command = fixture.Observer.CreateCommand($"select count(*) from {table}");
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private StrictLabOriginator Originator() =>
        new(StrictLabInventory.OriginatorNamespace, StrictLabInventory.OriginatorPrincipal, StrictLabInventory.Scope);

    private string CapsToken() => fixture.Keys.SignToken(fixture.Keys.CapabilitySigner, StrictLabInventory.CapabilityKid,
        StrictLabShapes.CapabilitiesTyp,
        StrictLabInventory.CapabilitiesJcs(StrictLabInventory.CapIssuedAt, StrictLabInventory.CapExpiresAt, StrictLabInventory.DiscoveryNonce));

    private async Task SetupToSelectionAsync()
    {
        var c4 = Ceremony(4);
        Assert.Equal(StrictLabOutcome.Committed, (await c4.RecordInitiationAsync(StrictLabInventory.InitiationBytes(), Originator())).Outcome);
        var c6 = Ceremony(6);
        Assert.Equal(StrictLabOutcome.Committed, (await c6.SelectAsync(StrictLabInventory.OperationId, CapsToken(), Originator())).Outcome);
    }
    private async Task SetupToIntentAsync()
    {
        var c4 = Ceremony(4);
        Assert.Equal(StrictLabOutcome.Committed, (await c4.RecordInitiationAsync(StrictLabInventory.InitiationBytes(), Originator())).Outcome);
        var c6 = Ceremony(6);
        Assert.Equal(StrictLabOutcome.Committed, (await c6.SelectAsync(StrictLabInventory.OperationId, CapsToken(), Originator())).Outcome);
        var c8 = Ceremony(8);
        Assert.Equal(StrictLabOutcome.Committed, (await c8.IssueIntentAsync(StrictLabInventory.OperationId, Originator())).Outcome);
    }

    [Fact]
    public async Task Intent_ForcedRollback_ReleasesNoBytes()
    {
        await SeedCleanAsync();
        await Ceremony(4).RecordInitiationAsync(StrictLabInventory.InitiationBytes(), Originator());
        var capsToken = fixture.Keys.SignToken(fixture.Keys.CapabilitySigner, StrictLabInventory.CapabilityKid, StrictLabShapes.CapabilitiesTyp,
            StrictLabInventory.CapabilitiesJcs(StrictLabInventory.CapIssuedAt, StrictLabInventory.CapExpiresAt, StrictLabInventory.DiscoveryNonce));
        await Ceremony(6).SelectAsync(StrictLabInventory.OperationId, capsToken, Originator());
        var rolled = await Ceremony(8, rollback: true).IssueIntentAsync(StrictLabInventory.OperationId, Originator());
        // Rollback releases no token: either Hold or a thrown uncertainty
        // mapped by the runner; custody must show zero committed intents.
        Assert.NotEqual(StrictLabOutcome.Committed, rolled.Outcome);
        Assert.Equal(0, await CountAsync("bank_lab.intents"));
    }

    [Fact]
    public async Task ConcurrentInitiationDuplicates_RecoverSingleOriginal()
    {
        await SeedCleanAsync();
        var bytes = StrictLabInventory.InitiationBytes();
        var tasks = Enumerable.Range(0, 4)
            .Select(_ => Task.Run(() => Ceremony(4).RecordInitiationAsync(bytes, Originator())))
            .ToArray();
        var results = await Task.WhenAll(tasks);
        Assert.All(results, r => Assert.True(r.Outcome is StrictLabOutcome.Committed or StrictLabOutcome.RecoveredOriginal, r.Outcome.ToString()));
        Assert.All(results, r => Assert.Equal(StrictLabInventory.OperationId, r.OperationId));
        Assert.Equal(1, await CountAsync("bank_lab.initiations"));
    }

    [Fact]
    public async Task F1_InitiationRowPinsFullNamespaceKey()
    {
        await SeedCleanAsync();
        var c4 = Ceremony(4);
        Assert.Equal(StrictLabOutcome.Committed, (await c4.RecordInitiationAsync(StrictLabInventory.InitiationBytes(), Originator())).Outcome);
        await using var cmd = fixture.Observer.CreateCommand(
            "select subject_id, request_id, originator_namespace from bank_lab.initiations where operation_id='lab-operation'");
        await using var reader = await cmd.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(StrictLabInventory.SubjectId, reader.GetString(0));
        Assert.Equal(StrictLabInventory.RequestId, reader.GetString(1));
        Assert.Equal(StrictLabInventory.OriginatorNamespace, reader.GetString(2));
    }

    [Fact]
    public async Task F4_LostAckAfterActualCommit_RecoversExactIntentZeroDuplicates()
    {
        await SeedCleanAsync();
        await SetupToSelectionAsync();
        // First issuance: commit succeeds server-side but the ack is lost
        // (runner commits, then reports uncertainty to the caller).
        var c8a = Ceremony(8, failCommit: true);
        var first = await c8a.IssueIntentAsync(StrictLabInventory.OperationId, Originator());
        // Uncertain commit: caller must NOT receive a token.
        Assert.Equal(StrictLabOutcome.Hold, first.Outcome);
        Assert.Null(first.IntentToken);
        Assert.Equal(1, await CountAsync("bank_lab.intents"));
        // Reconcile under the same authorized identity: exact original.
        var c8b = Ceremony(20);
        var recovered = await c8b.IssueIntentAsync(StrictLabInventory.OperationId, Originator());
        Assert.Equal(StrictLabOutcome.RecoveredOriginal, recovered.Outcome);
        Assert.NotNull(recovered.IntentToken);
        Assert.Equal(1, await CountAsync("bank_lab.intents"));
        await using var cmd = fixture.Observer.CreateCommand("select intent_token, request_id, challenge, intent_digest from bank_lab.intents");
        await using var reader = await cmd.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(recovered.IntentToken, reader.GetString(0));
        Assert.Equal(StrictLabInventory.RequestId, reader.GetString(1));
        Assert.Equal(StrictLabInventory.Challenge, reader.GetString(2));
        Assert.Equal(recovered.IntentDigest, reader.GetString(3));
        Assert.Equal(1, await CountAsync("bank_lab.selections"));
    }

    [Fact]
    public async Task F4_MissingIntentRowAfterCommittedIssuance_HoldsNoMint()
    {
        await SeedCleanAsync();
        await SetupToSelectionAsync();
        var c8 = Ceremony(8);
        var issued = await c8.IssueIntentAsync(StrictLabInventory.OperationId, Originator());
        Assert.Equal(StrictLabOutcome.Committed, issued.Outcome);
        // Simulate custody loss of the intent row only.
        await using (var del = fixture.DataSource.CreateCommand("delete from bank_lab.intents"))
            await del.ExecuteNonQueryAsync();
        var c8b = Ceremony(8);
        var r = await c8b.IssueIntentAsync(StrictLabInventory.OperationId, Originator());
        // A committed issuance is expected in custody: missing row holds,
        // never mints a fresh token under a new identity.
        Assert.Equal(StrictLabOutcome.Hold, r.Outcome);
        Assert.Null(r.IntentToken);
        Assert.Equal(0, await CountAsync("bank_lab.intents"));
    }

    [Fact]
    public async Task F4_CorruptPredecessorSelectionBytes_CustodyFailsClosed()
    {
        await SeedCleanAsync();
        await SetupToSelectionAsync();
        var c8 = Ceremony(8);
        var issued = await c8.IssueIntentAsync(StrictLabInventory.OperationId, Originator());
        Assert.Equal(StrictLabOutcome.Committed, issued.Outcome);
        // Corrupt the stored Capabilities bytes (digest column untouched):
        // custody must recompute from bytes and fail, disclosing nothing.
        await using (var upd = fixture.DataSource.CreateCommand(
            "update bank_lab.selections set capabilities_bytes = decode('deadbeef','hex') where operation_id='lab-operation'"))
            await upd.ExecuteNonQueryAsync();
        var c8b = Ceremony(8);
        var r = await c8b.IssueIntentAsync(StrictLabInventory.OperationId, Originator());
        Assert.Equal(StrictLabOutcome.Hold, r.Outcome);
        Assert.Null(r.IntentToken);
    }

    [Fact]
    public async Task F4_ClonedIntentTokenUnderWrongOperation_Holds()
    {
        await SeedCleanAsync();
        await SetupToSelectionAsync();
        var c8 = Ceremony(8);
        var issued = await c8.IssueIntentAsync(StrictLabInventory.OperationId, Originator());
        Assert.Equal(StrictLabOutcome.Committed, issued.Outcome);
        // Clone the row under a different operation id (request/challenge
        // uniqueness relaxed by direct SQL rewrite of operation only).
        await using (var ins = fixture.DataSource.CreateCommand(
            "update bank_lab.intents set operation_id='other-operation' where operation_id='lab-operation'"))
            await ins.ExecuteNonQueryAsync();
        var c8b = Ceremony(8);
        var r = await c8b.IssueIntentAsync(StrictLabInventory.OperationId, Originator());
        Assert.Equal(StrictLabOutcome.Hold, r.Outcome);
        Assert.Null(r.IntentToken);
    }

    [Fact]
    public async Task R5_RecoveredTokenUsesSameClosedValidator()
    {
        await SeedCleanAsync();
        await SetupToIntentAsync();
        // Keep the digest and issuance marker consistent with the corrupted signature.
        await using var cmd = fixture.DataSource.CreateCommand("select intent_token from bank_lab.intents");
        var token = (string)(await cmd.ExecuteScalarAsync())!;
        var parts = token.Split('.');
        var signature = StrictLabEncoding.DecodeB64(parts[2])!;
        signature[0] ^= 1;
        var badSig = StrictLabEncoding.B64(signature);
        var badToken = parts[0] + "." + parts[1] + "." + badSig;
        await using var upd = fixture.DataSource.CreateCommand("with changed as (update bank_lab.intents set intent_token=$1, intent_digest=$2 where operation_id='lab-operation' returning operation_id) update bank_lab.expected_intents set issued_intent_digest=$2 where operation_id in (select operation_id from changed)");
        upd.Parameters.AddWithValue(badToken);
        upd.Parameters.AddWithValue(StrictLabEncoding.Commitment("ohpp.pc1.intent", Encoding.UTF8.GetBytes(badToken)));
        await upd.ExecuteNonQueryAsync();
        var c8b = Ceremony(8);
        var r = await c8b.IssueIntentAsync(StrictLabInventory.OperationId, Originator());
        Assert.Equal(StrictLabOutcome.Hold, r.Outcome);
        Assert.Null(r.IntentToken);
    }

    [Fact]
    public async Task ConcurrentSelections_RecoverOneOriginal()
    {
        await SeedCleanAsync();
        var c4 = Ceremony(4);
        Assert.Equal(StrictLabOutcome.Committed, (await c4.RecordInitiationAsync(StrictLabInventory.InitiationBytes(), Originator())).Outcome);
        // Race two identical selections; exactly one commits, the other
        // recovers the original through
        // the ordinary fenced path.
        var ca = Ceremony(6);
        var cb = Ceremony(6);
        var sharedToken = CapsToken();
        var results = await Task.WhenAll(
            Task.Run(() => ca.SelectAsync(StrictLabInventory.OperationId, sharedToken, Originator())),
            Task.Run(() => cb.SelectAsync(StrictLabInventory.OperationId, sharedToken, Originator())));
        Assert.Equal(new[] { StrictLabOutcome.Committed, StrictLabOutcome.RecoveredOriginal }, results.Select(r => r.Outcome).Order());
        Assert.All(results, r => Assert.Equal(results[0].CapabilitiesDigest, r.CapabilitiesDigest));
        Assert.Equal(1, await CountAsync("bank_lab.selections"));
    }

    [Fact]
    public async Task R2X_RequestMetadataChange_RetainsBusinessIdentity()
    {
        await SeedCleanAsync();
        var bytes = StrictLabInventory.InitiationBytes();
        var c4 = Ceremony(4);
        var first = await c4.RecordInitiationAsync(bytes, Originator());
        Assert.Equal(StrictLabOutcome.Committed, first.Outcome);
        // Change ONLY the held request metadata (subject/request checked
        // context): the same initiation bytes must still resolve to the
        // same business identity, not fall into uniqueness-conflict hold.
        var snap = StrictLabInventory.Snapshot(fixture.Keys);
        snap.ExpectedRequestId = "lab-request-2";
        await fixture.SeedAsync(snap);
        var c4b = Ceremony(4);
        var r = await c4b.RecordInitiationAsync(bytes, Originator());
        Assert.Equal(StrictLabOutcome.RecoveredOriginal, r.Outcome);
        Assert.Equal(first.OperationId, r.OperationId);
        Assert.Equal(1, await CountAsync("bank_lab.initiations"));
    }

}
