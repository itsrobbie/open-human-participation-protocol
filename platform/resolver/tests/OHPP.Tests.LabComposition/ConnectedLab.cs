extern alias BankHost;
extern alias ResolverHost;
using System.Text;
using System.Text.Json;
using Bank.Domain.StrictLab;
using Bank.Infrastructure.StrictLab;
using Bank.Services.StrictLab;
using Bank.Tests.LabFence;
using Bank.Tests.Unit.StrictLab;
using Microsoft.Extensions.Options;
using Npgsql;
using OHPP.Lab.PostgreSql;
using OHPP.Lab.PostgreSql.ScriptedChoice;
using OHPP.Protocol.Strict;
using OHPP.Protocol.StrictCrypto;
using Xunit;
using static Bank.Tests.Unit.StrictLab.StrictLabInventory;
using Api = ResolverHost::OHPP.Presentation.Api.Strict;
using Transactions = BankHost::Bank.Presentation.StrictLab.LabBankTransactions;

namespace OHPP.Tests.LabComposition;

/// <summary>One disposable primary per attempt. The controller advances a synthetic
/// clock separately from the two application roles and reads via an observer.</summary>
internal sealed class ConnectedLab : IPaymentPeer, IAsyncDisposable, IReceiptSigner,
    Api.IStrictLabResponseSigner, Api.ILabCheckpointSource
{
    private const string BankClock = "lab-clock-bank", ResolverClock = "lab-clock-resolver";
    private readonly JourneyPrimary fx = new();
    private readonly StrictLabTestKeys keys = new();
    private LabStorageAdapter bank = null!, resolver = null!;
    private LabCheckpoint current = null!;
    private JourneyTls? tls;
    private ScriptedChoiceMethod method = null!;
    private StrictProviderStore provider = null!;
    private StrictRef reference = null!;
    private string principal = null!;
    private StageHistory? stage;
    private ApprovalHistory? approval;
    public PaymentScenario Run { get; private set; } = null!;
    public string Kid => Run.Run.Receipt.Kid;
    public byte[] SignReceipt(ReadOnlySpan<byte> bytes) => Run.SignReceipt(bytes);
    public byte[] Sign(ReadOnlySpan<byte> bytes) => Run.SignResponse(bytes);
    public ValueTask<LabCheckpoint> CurrentAsync(CancellationToken ct) => ValueTask.FromResult(current);

    public async Task InitializeAsync()
    {
        await fx.InitializeAsync();
        await using var admin = fx.DataSourceFor(LabFenceSchema.AdminRole);
        await StrictLabPostgresTransaction.EnsureSchemaAsync(admin);
        await using var setup = admin.CreateCommand(StrictLabPostgresJournal.SchemaDdl + """

            insert into bank_lab.payment_account(operation_id,source_id,currency,balance)
                values ('lab-operation','lab-source','GBP',10000);
            grant usage on schema bank_lab to lab_bank, lab_observer;
            grant select on all tables in schema bank_lab to lab_bank;
            grant select on bank_lab.payment_account, bank_lab.payment_events, bank_lab.debits to lab_observer;
            grant insert on bank_lab.initiations, bank_lab.selections, bank_lab.intents,
                bank_lab.expected_intents, bank_lab.payment_events, bank_lab.debits to lab_bank;
            grant update on bank_lab.expected_intents, bank_lab.payment_account to lab_bank;
            do $$
            declare rel text;
            begin
              foreach rel in array array['initiations','selections','intents','expected_intents',
                                         'payment_account','payment_events','debits'] loop
                execute format('create trigger fenced before insert or update or delete on bank_lab.%I
                           for each row execute function clock.require_fence()',rel);
              end loop;
            end $$;
            insert into resolver.strict_admissions values
              ('lab-bank','lab-resolver','https://lab-resolver.invalid','lab-tenant','lab-bank',1,
               'bank-http',true,1,2000000000,2000000100,true);
            insert into resolver.strict_producers values
              ('lab-bank','lab-resolver','https://lab-resolver.invalid','lab-tenant','lab-bank',1,
               'ohpp.lab-staged-choice',1,'script',7,true,true,true,2000000000,2000000100);
            insert into resolver.strict_capability_scopes values
              ('lab-bank','lab-resolver','https://lab-resolver.invalid','lab-tenant','lab-bank',1,
               'ohpp.lab-scripted-choice','1','ohpp.lab-bank-intent',1,'lab-policy','1',1,true,'["decision-bound"]');
            insert into resolver.strict_capability_methods values
              ('lab-bank','lab-resolver','https://lab-resolver.invalid','lab-tenant','lab-bank',1,
               'ohpp.lab-scripted-choice','1','ohpp.lab-bank-intent',1,'lab-policy','1',
               'ohpp.lab-staged-choice',1,true,'["decision-bound"]');
            """);
        await setup.ExecuteNonQueryAsync();
        var cp = await Move(0);
        bank = BankStore(cp);
        resolver = fx.Adapter(cp);
        await bank.EnsureValidatedAsync();
        await resolver.EnsureValidatedAsync();
        provider = new(resolver);
        Run = new(keys, (second, order) => new Transactions(bank,
            async _ => (await Move(second), order!.Value)), Seed, new StrictLabPostgresJournal()) { Peer = this };
    }

    private LabStorageAdapter BankStore(LabCheckpoint cp) =>
        new(Options.Create(new LabStorageOptions { Enabled = true, ExpectedPort = fx.CurrentPort,
            ConnectionString = fx.ConnectionStringFor(LabFenceSchema.BankRole), ExpectedCheckpoint = cp }),
            LabFenceSchema.BankRole);

    private async Task Seed(StrictLabHeldSnapshotJson snapshot)
    {
        await using var admin = fx.DataSourceFor(LabFenceSchema.AdminRole);
        await using var command = admin.CreateCommand("insert into bank_lab.held_config(id,config) values (1,$1::jsonb)");
        command.Parameters.AddWithValue(JsonSerializer.Serialize(snapshot));
        await command.ExecuteNonQueryAsync();
    }

    private async Task<LabCheckpoint> Move(long second)
    {
        var cp = await fx.CheckpointAsync();
        Assert.True(cp.Tick <= T + second);
        if (cp.Tick < T + second)
        {
            await using var control = fx.DataSourceFor(LabFenceSchema.ClockRole);
            await using var connection = await control.OpenConnectionAsync();
            await using var tx = await connection.BeginTransactionAsync();
            await LabFenceProbe.AdvanceTickAsync(connection, tx, cp, T + second, "journey");
            await tx.CommitAsync();
            cp = await fx.CheckpointAsync();
        }
        return current = new(cp.Generation, cp.Tick, cp.AuthorityRevision, cp.ResolverRevision, cp.JournalHash);
    }

    private static string Text(byte[] input) => Encoding.UTF8.GetString(input);
    private static ChoiceEvent At(int sec, string source = ResolverClock) => new(source, Ms(sec), Ms(sec), sec * 10);
    private static OriginalEvent Original(StrictLabStamp stamp) =>
        new(new(stamp.At.SourceId, stamp.At.LoMs, stamp.At.HiMs, stamp.Order), Text(stamp.Bytes));

    public async Task PrepareAsync(StrictLabHeldSnapshotJson snapshot, string capabilities, string intent)
    {
        var run = Run.Run;
        reference = new(BankId, ResolverId, ResolverOrigin, TenantId, BankId, 1, run.Operation, run.Attempt);
        principal = snapshot.ResolverPrincipalKid;
        var grant = new ChoiceGrant(7, Ms(0), Ms(100));
        ChoiceKey Key(StrictLabKey key) => new(key.Kid, key.Point, grant);
        var pins = new ChoicePins(reference, new(run.Producer, 7), grant,
            new(CapabilityKid, keys.PointOf(keys.CapabilitySigner), grant),
            new(IntentKid, keys.PointOf(keys.IntentSigner), grant), Key(run.Review), Key(run.Choice),
            new(CredentialId, snapshot.EnrollmentRecord.PaymentPoint, grant), Key(run.Receipt), Key(run.Proof),
            run.AppraisalPolicyId, OperationId, RequestId, snapshot.ExpectedChallenge,
            snapshot.ExpectedDiscoveryNonce, EnrollmentRecordId, 1, ScriptDigestExpected);
        await Move(10);
        method = new(pins, new(At(3, BankClock) with { Order = 3 }, new(At(5), capabilities), At(6, BankClock),
            new(At(8, BankClock), intent), new(At(10), intent), Text(StrictLabShapes.EnrollmentRecordJcs(snapshot.EnrollmentRecord)),
            Text(StrictLabShapes.QualificationJcs(snapshot.Qualification)), Text(StrictLabShapes.FloorJcs(snapshot.Floor))));
        var admission = new Api.StrictLabHttpAdmission(ResolverOrigin, BankId,
            new(run.RequestKid, run.RequestPublic, "request-signature", null, T, T + 100, WriteIntents.Request),
            new(run.ResponseKid, run.ResponsePublic, "response-signature", null, T, T + 100, WriteIntents.Response));
        var service = new Api.StrictSessionBackend(admission, new(resolver, method.ValidateAction), this);
        tls = await JourneyTls.StartAsync(new(admission, this, new TimedResponse(service, this), () => current.Tick));
    }

    // The independent clock advances after the recorded snapshot and before
    // the Read signature. It cannot be supplied by either HTTP participant.
    private sealed class TimedResponse(Api.IStrictLabBackend service, ConnectedLab lab) : Api.IStrictLabBackend
    {
        public async Task<Api.StrictLabResult> ExecuteAsync(StrictInboundVerifiedRequest request, string caller,
            CancellationToken ct)
        {
            var response = await service.ExecuteAsync(request, caller, ct);
            if (request.Fields.TargetUri == ResolverOrigin + "/ohpp/strict/1/read") await lab.Move(33);
            return response;
        }
    }

    public async Task<StrictLabExchange> ExchangeAsync(CapturedSignedRequest request, int offset)
    {
        await Move(offset);
        var response = await tls!.SendAsync(request);
        Assert.True(response.Status == 200, Text(response.Body));
        var arrival = offset == 32 ? 34 : offset;
        await Move(arrival);
        return new(request, response, ProvClock(arrival));
    }

    private ProviderCall Peer => new(reference,
        JsonSerializer.Deserialize<JsonElement>(Run.History.Open.Response.Body).GetProperty("binding").GetString()!,
        Run.Run.Producer);

    private ChoiceHistory History(string begin)
    {
        var h = Run.History;
        return new(new(At(11), Text(h.Offer.Response.Body)), new(At(13), Text(h.Open.Request.Body)),
            Original(h.Begin!), new(At(15, BankClock), begin), Original(h.ReviewEnabled!), Original(h.Choice!),
            approval, h.SessionActive);
    }

    public async Task<byte[]> StageAsync(byte[] request, string begin, string confirm)
    {
        await using var channel = await JourneyChannel.StartAsync("lab-resolver.invalid", Run.Producer.Principal,
            async (actor, path, input) =>
            {
                Assert.Equal("/lab/v1/provider/stage", path);
                var peer = Peer with { Principal = actor };
                Assert.Null((await provider.ReceiveAsync(peer, input, await Move(25))).Error);
                var projection = await Run.Service(26).ResolverContextAsync(new(Scope, principal, RequestId));
                Assert.NotNull(projection.Body);
                var h = Run.History;
                approval = new(Original(h.Confirm!), new(At(20, BankClock), confirm), Original(h.GrantReceived!),
                    Original(h.Decision!), Text(projection.Body));
                stage = new(Original(h.StageSent!), Original(h.Stage!), Original(h.Checked!), At(27), "r1");
                var result = await provider.StageAsync(peer, input, await Move(27), method.Issue(History(begin), stage, this));
                Assert.Null(result.Error);
                return result.Body!;
            });
        var bytes = await channel.PostAsync("/lab/v1/provider/stage", request);
        var reply = JsonSerializer.Deserialize<JsonElement>(bytes);
        var frame = StrictLabEncoding.DecodeB64(reply.GetProperty("frame").GetString()!)!;
        Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(new { frame = StrictLabEncoding.B64(frame),
            stageCommit = StrictLabEncoding.Commitment("ohpp.lab.1.stage", request), v = 1 }), bytes);
        return frame;
    }

    public async Task SubmitAsync(byte[] submission, string proof, string begin)
    {
        await using var channel = await JourneyChannel.StartAsync("lab-resolver.invalid", Run.Producer.Principal,
            async (actor, path, input) =>
            {
                Assert.Equal("/lab/v1/provider/submit", path);
                var events = new SubmissionHistory(new(At(29, "lab-clock-choice"), proof),
                    new(At(30, "lab-clock-choice"), Text(submission)), At(31));
                var result = await provider.SubmitAsync(Peer with { Principal = actor }, input, await Move(31),
                    method.Verify(History(begin), stage, events, T + 31));
                Assert.Null(result.Error);
                return result.Body!;
            });
        var ack = await channel.PostAsync("/lab/v1/provider/submit", submission);
        Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(new { closed = T + 31,
            proofCommit = StrictLabEncoding.Commitment("ohpp.strict.1.proof", Encoding.ASCII.GetBytes(proof)),
            state = "recorded" }), ack);
    }

    public async Task<string> SendIntake(byte[] body)
    {
        const string route = "/lab/v1/attempts/" + RequestId + "/intake";
        await using var channel = await JourneyChannel.StartAsync("lab-bank.invalid", Run.Relay.Principal,
            async (actor, path, input) =>
            {
                Assert.Equal(route, path);
                var caller = new StrictLabCaller(Scope, actor, RequestId);
                Assert.Equal(StrictLabOutcome.Committed, (await Run.Service(36).ArriveAsync(caller, input)).Outcome);
                var acceptance = await Run.Service(37).AcceptAsync(caller, input);
                Assert.Equal(StrictLabOutcome.Committed, acceptance.Outcome);
                return JsonSerializer.SerializeToUtf8Bytes(new { acceptanceId = acceptance.AcceptanceId, v = 1 });
            });
        var ack = await channel.PostAsync(route, body);
        var id = JsonSerializer.Deserialize<JsonElement>(ack).GetProperty("acceptanceId").GetString();
        Assert.NotNull(id);
        return id;
    }


    private sealed class ReadOnlyAuthority(StrictLabRun run) : IStrictLabAuthority
    {
        public StrictLabRun Run => run;
        public Task<StrictLabHistory?> ReadAsync(IStrictLabTransaction tx, CancellationToken ct) =>
            throw new InvalidOperationException("Prior service state unavailable during recovery.");
    }

    // Retain the independent checkpoint before stopping the primary. A fresh
    // Bank has only public role pins, no prior signer or process-local history.
    public async Task<StrictLabPayments> ReopenBank()
    {
        await using var observer = fx.Observer();
        async Task<(DateTime Boot, string Head)> Anchor()
        {
            await using var query = observer.CreateCommand("""
                select pg_postmaster_start_time(),encode(head,'hex')
                  from bank_lab.payment_account where operation_id='lab-operation' and terminal='posted'
                """);
            await using var rows = await query.ExecuteReaderAsync();
            Assert.True(await rows.ReadAsync());
            return (rows.GetDateTime(0), rows.GetString(1));
        }
        var before = await Anchor();
        Assert.Equal(64, before.Head.Length);
        var checkpoint = current;
        await bank.DisposeAsync();
        await using (var admin = fx.DataSourceFor(LabFenceSchema.AdminRole))
        await using (var request = admin.CreateCommand("create table clock.journey_restart as select true as ready"))
            await request.ExecuteNonQueryAsync();

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (true)
        {
            await Task.Delay(200, deadline.Token);
            try
            {
                var after = await Anchor();
                if (after.Boot == before.Boot) continue;
                Assert.Equal(before.Head, after.Head);
                break;
            }
            catch (NpgsqlException ex) when (ex.IsTransient || ex.SqlState is "57P03" or "57P01") { }
        }
        bank = BankStore(checkpoint);
        await bank.EnsureValidatedAsync();
        Assert.True(bank.IsAvailable);
        return new(new Transactions(bank, async _ => (await Move(39), 390)),
            new StrictLabPostgresJournal(), new ReadOnlyAuthority(Run.Run), null, null);
    }

    public async Task Observe(int balance, int debits, int counter, string? state)
    {
        await using var observer = fx.Observer();
        await using var query = observer.CreateCommand("""
            select balance, (select count(*) from bank_lab.debits), counter, terminal
            from bank_lab.payment_account where operation_id = 'lab-operation'
            """);
        await using var rows = await query.ExecuteReaderAsync();
        Assert.True(await rows.ReadAsync());
        Assert.Equal(balance, rows.GetInt64(0));
        Assert.Equal(debits, rows.GetInt64(1));
        Assert.Equal(counter, rows.GetInt64(2));
        Assert.Equal(state, rows.IsDBNull(3) ? null : rows.GetString(3));
    }

    public async ValueTask DisposeAsync()
    {
        if (tls != null) await tls.DisposeAsync();
        if (resolver != null) await resolver.DisposeAsync();
        if (bank != null) await bank.DisposeAsync();
        keys.Dispose();

    }
}
