using System.Security.Cryptography;
using System.Text;
using Npgsql;
using Xunit;

namespace Bank.Tests.LabFence;

/// <summary>
/// Inert fence assertions v4 (contract section 5; v3 QA open subparts):
/// explicit READ COMMITTED in every fresh-state routine (refused even
/// with a matching snapshot), no writable GUC — the checkpoint is
/// validated INSIDE each scoped read/write under its exclusive fence
/// (incl. outcome/custody/journal identity); ordinary roles get a real
/// SECURITY DEFINER checked read, raw grants only for the observer;
/// reply delivered through a controlled transport adapter so dropping
/// it leaves the ACTUAL requester result unknown. Prior v3 cases
/// preserved. Legitimate role flows only. Posting disabled.
/// </summary>
public abstract class LabFenceTestBase
{
    protected readonly LabFenceFixture _fixture;
    protected static readonly TimeSpan Timeout = TimeSpan.FromSeconds(25);

    protected LabFenceTestBase(LabFenceFixture fixture) => _fixture = fixture;

    protected NpgsqlDataSource Observer() => _fixture.DataSourceFor(LabFenceSchema.ObserverRole);
    protected NpgsqlDataSource Admin() => _fixture.DataSourceFor(LabFenceSchema.AdminRole);
    protected NpgsqlDataSource Bank() => _fixture.DataSourceFor(LabFenceSchema.BankRole);
    protected NpgsqlDataSource Clock() => _fixture.DataSourceFor(LabFenceSchema.ClockRole);
    protected NpgsqlDataSource Resolver() => _fixture.DataSourceFor(LabFenceSchema.ResolverRole);

    private async Task<LabFenceProbe.Checkpoint> CheckpointAsync() =>
        await LabFenceProbe.CaptureCheckpointAsync(Observer());
    protected Task<LabFenceProbe.Checkpoint> Checkpoint() => CheckpointAsync();
    protected Task<LabFenceProbe.State> State(NpgsqlDataSource ds) => ReadStateAsync(ds);

    // SQL outcome hash is md5(encode(outcome_bytes,'hex')) over the hex TEXT bytes.
    protected static string SqlOutcomeHash(byte[] bytes)
    {
        var hex = Convert.ToHexString(bytes).ToLowerInvariant();
        return Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(hex))).ToLowerInvariant();
    }

    protected static async Task<long> ScalarLongAsync(NpgsqlDataSource ds, string sql, CancellationToken ct = default)
    {
        await using var cmd = ds.CreateCommand(sql);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
    }

    protected static async Task<string> ScalarStringAsync(NpgsqlDataSource ds, string sql, CancellationToken ct = default)
    {
        await using var cmd = ds.CreateCommand(sql);
        return Convert.ToString(await cmd.ExecuteScalarAsync(ct))!;
    }

    protected static async Task AssertCurrentUserAsync(NpgsqlDataSource ds, string role, CancellationToken ct = default)
    {
        await using var cmd = ds.CreateCommand("select current_user");
        Assert.Equal(role, Convert.ToString(await cmd.ExecuteScalarAsync(ct)));
    }

    protected sealed record FullRow(long Generation, long Tick, long Authority, long ResolverRev,
        string Payload, byte[] OutcomeBytes, long OutcomeTick, string CustodyRef, long CustodyTick, long JournalSeq);

    /// <summary>Observer-only raw full read (independent oracle): separate
    /// counts for sentinel/outcome/custody/journal + journal identity.</summary>
    protected static async Task<(FullRow? Row, long JournalRows)> ReadFullAsync(NpgsqlDataSource ds, string op, CancellationToken ct = default)
    {
        long sCount, oCount, cCount, jCount;
        await using (var c = ds.CreateCommand("select count(*) from bank.sentinel where operation_id = $1")) { c.Parameters.AddWithValue(op); sCount = Convert.ToInt64(await c.ExecuteScalarAsync(ct)); }
        await using (var c = ds.CreateCommand("select count(*) from bank.outcome where operation_id = $1")) { c.Parameters.AddWithValue(op); oCount = Convert.ToInt64(await c.ExecuteScalarAsync(ct)); }
        await using (var c = ds.CreateCommand("select count(*) from custody.reference where operation_id = $1")) { c.Parameters.AddWithValue(op); cCount = Convert.ToInt64(await c.ExecuteScalarAsync(ct)); }
        await using (var c = ds.CreateCommand("select count(*) from clock.journal where event = 'sentinel-commit' and detail = $1")) { c.Parameters.AddWithValue(op); jCount = Convert.ToInt64(await c.ExecuteScalarAsync(ct)); }
        Assert.True(sCount == oCount && oCount == cCount && cCount == jCount,
            $"partial transition for {op}: sentinel={sCount} outcome={oCount} custody={cCount} journal={jCount}");
        if (sCount == 0) return (null, 0);
        await using var cmd = ds.CreateCommand("""
            select s.generation, s.tick, s.authority_revision, s.resolver_revision, s.payload,
                   o.outcome_bytes, o.tick, c.reference, c.tick,
                   (select j.seq from clock.journal j where j.event='sentinel-commit' and j.detail=$1)
            from bank.sentinel s, bank.outcome o, custody.reference c
            where s.operation_id = $1 and o.operation_id = $1 and c.operation_id = $1
            """);
        cmd.Parameters.AddWithValue(op);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        Assert.True(await r.ReadAsync(ct));
        return (new FullRow(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetString(4),
            r.GetFieldValue<byte[]>(5), r.GetInt64(6), r.GetString(7), r.GetInt64(8), r.GetInt64(9)), jCount);
    }

    protected static void AssertZeroTransition(FullRow? row, long journalRows)
    {
        Assert.Null(row);
        Assert.Equal(0L, journalRows);
    }

    protected static void AssertFullEqual(FullRow expected, FullRow? actual)
    {
        Assert.NotNull(actual);
        Assert.Equal(expected.Generation, actual!.Generation);
        Assert.Equal(expected.Tick, actual.Tick);
        Assert.Equal(expected.Authority, actual.Authority);
        Assert.Equal(expected.ResolverRev, actual.ResolverRev);
        Assert.Equal(expected.Payload, actual.Payload);
        Assert.Equal(expected.OutcomeBytes, actual.OutcomeBytes);
        Assert.Equal(expected.OutcomeTick, actual.OutcomeTick);
        Assert.Equal(expected.CustodyRef, actual.CustodyRef);
        Assert.Equal(expected.CustodyTick, actual.CustodyTick);
        Assert.Equal(expected.JournalSeq, actual.JournalSeq);
    }

    private async Task<LabFenceProbe.State> ReadStateAsync(NpgsqlDataSource ds, CancellationToken ct = default)
    {
        await using var conn = await ds.OpenConnectionAsync(ct);
        return await LabFenceProbe.ReadStateAsync(conn, ct);
    }

    protected async Task WaitUntilReadyAsync(CancellationToken ct = default)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(30);
        while (true)
        {
            try
            {
                await using var admin = Admin();
                await using var conn = await admin.OpenConnectionAsync(ct);
                await _fixture.AssertIdentityAsync(conn, ct);
                return;
            }
            catch (Exception ex) when (ex is NpgsqlException or IOException or TimeoutException or InvalidOperationException)
            {
                if (DateTimeOffset.UtcNow >= deadline) throw;
                await Task.Delay(250, ct);
            }
        }
    }

    protected static async Task<T> WithReadyRetryAsync<T>(Func<Task<T>> probe, CancellationToken ct = default)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(30);
        while (true)
        {
            try { return await probe(); }
            catch (Exception ex) when (ex is NpgsqlException or IOException or TimeoutException)
            {
                if (DateTimeOffset.UtcNow >= deadline) throw;
                await Task.Delay(250, ct);
            }
        }
    }

    protected async Task AssertObservedContentionAsync(int writerPid, int contenderPid)
    {
        var deadline = DateTimeOffset.UtcNow + Timeout;
        var observed = false;
        while (DateTimeOffset.UtcNow < deadline && !observed)
        {
            await using var admin = Admin();
            await using var conn = await admin.OpenConnectionAsync();
            await using var hold = conn.CreateCommand();
            hold.CommandText = "select count(*) from pg_locks where locktype='advisory' and classid=7 and objid=42424242 and granted and mode='ExclusiveLock' and pid = $1";
            hold.Parameters.AddWithValue(writerPid);
            await using var wait = conn.CreateCommand();
            wait.CommandText = "select count(*) from pg_locks where locktype='advisory' and classid=7 and objid=42424242 and not granted and pid = $1";
            wait.Parameters.AddWithValue(contenderPid);
            observed = Convert.ToInt64(await hold.ExecuteScalarAsync()) >= 1
                       && Convert.ToInt64(await wait.ExecuteScalarAsync()) >= 1;
            if (!observed) await Task.Delay(50);
        }
        Assert.True(observed, "database did not observe writer holding / contender waiting on the fence");
    }

    /// <summary>Controlled replay-transport adapter (QA residual 3): the
    /// server-side commit result is delivered ONLY through this channel.
    /// Normal delivery returns it to the requester; a dropped channel
    /// returns None and the requester result stays unknown.</summary>
    protected sealed class ReplyTransport
    {
        private readonly bool _drop;
        public ReplyTransport(bool drop) => _drop = drop;
        public Task<(long, long, long, long)?> DeliverAsync((long Generation, long Tick, long Authority, long ResolverRevision) serverResult)
            => Task.FromResult<(long, long, long, long)?>(_drop ? null : serverResult);
    }

    protected sealed class Requester
    {
        public (long, long, long, long)? Result { get; private set; }
        public async Task<(long, long, long, long)?> SendAsync(Func<Task<(long, long, long, long)>> submit, ReplyTransport transport)
        {
            var serverResult = await submit();
            Result = await transport.DeliverAsync(serverResult);
            return Result;
        }
    }

}

public sealed class LabFenceTests : LabFenceTestBase, IClassFixture<LabFenceFixture>
{
    public LabFenceTests(LabFenceFixture fixture) : base(fixture) { }

    [Fact]
    public async Task IdentityLoopbackGrants_RawReadsObserverOnly()
    {
        await _fixture.AssertLoopbackPublishingAsync();
        await using (var admin = Admin())
        {
            await AssertCurrentUserAsync(admin, LabFenceSchema.AdminRole);
            Assert.Equal(LabFenceSchema.DatabaseName, await ScalarStringAsync(admin, "select current_database()"));
            var v = await ScalarLongAsync(admin, "show server_version_num");
            Assert.InRange(v, 170000, 179999);
        }
        foreach (var (dsFactory, role) in new (Func<NpgsqlDataSource>, string)[]
        {
            (() => Clock(), LabFenceSchema.ClockRole),
            (() => Resolver(), LabFenceSchema.ResolverRole),
            (() => Bank(), LabFenceSchema.BankRole),
            (() => Observer(), LabFenceSchema.ObserverRole),
        })
        {
            await using var ds = dsFactory();
            await AssertCurrentUserAsync(ds, role);
        }

        // Direct writes refused for every login role.
        foreach (var (dsFactory, sql) in new (Func<NpgsqlDataSource>, string)[]
        {
            (() => Bank(), "insert into bank.sentinel (operation_id, generation, tick, authority_revision, resolver_revision, payload) values ('op-direct',1,0,1,1,'x')"),
            (() => Clock(), "insert into clock.journal (generation,tick,authority_revision,resolver_revision,actor,event,detail) values (1,0,1,1,'x','y','z')"),
            (() => Resolver(), "insert into resolver.history (generation,resolver_revision,detail) values (1,999,'forged')"),
            (() => Observer(), "update clock.state set tick = tick + 1 where singleton"),
        })
        {
            await using var ds = dsFactory();
            await using var conn = await ds.OpenConnectionAsync();
            await using var tx = await conn.BeginTransactionAsync();
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            var error = await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteNonQueryAsync());
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
            await tx.RollbackAsync();
        }

        // Raw table READS: observer only. Ordinary roles refused (42501).
        foreach (var factory in new Func<NpgsqlDataSource>[] { () => Bank(), () => Clock(), () => Resolver() })
        {
            await using var ds = factory();
            await using var conn = await ds.OpenConnectionAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "select tick from clock.state where singleton";
            var error = await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteScalarAsync());
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
        }
        Assert.Equal(1L, (await State(Observer())).Generation);

        await using (var admin = Admin())
        {
            Assert.Equal(0L, await ScalarLongAsync(admin,
                "select count(*) from pg_tables t join pg_roles r on r.rolname = t.tableowner " +
                "where t.schemaname in ('clock','resolver','bank','custody') and r.rolname <> 'postgres'"));
            Assert.Equal(6L, await ScalarLongAsync(admin,
                "select count(*) from pg_trigger where tgrelid in (select oid from pg_class where relnamespace in " +
                "(select oid from pg_namespace where nspname in ('clock','resolver','bank','custody'))) and not tgisinternal"));
            // No writable marker function/GUC remains in the schema.
            Assert.Equal(0L, await ScalarLongAsync(admin,
                "select count(*) from pg_proc p join pg_namespace n on n.oid = p.pronamespace " +
                "where n.nspname = 'clock' and p.proname in ('require_checked_reopen')"));
        }
    }

    [Fact]
    public async Task OpenTransactionBeforeAuthorityChange_WriterDeclinesStaleAndNull()
    {
        var s0 = await State(Observer());
        var writerOpen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checkpoint = await Checkpoint();

        async Task<string> WriterAsync()
        {
            await using var ds = Bank();
            await using var conn = await ds.OpenConnectionAsync();
            await using var tx = await conn.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted);
            writerOpen.TrySetResult();
            await release.Task;
            try
            {
                await LabFenceProbe.CommitSentinelAsync(conn, tx, checkpoint, "op-open-stale",
                    checkpoint.Generation == s0.Generation ? s0.ResolverRevision : -1);
                await tx.CommitAsync();
                return "committed";
            }
            catch (PostgresException ex)
            {
                await tx.RollbackAsync();
                return ex.SqlState;
            }
        }

        var writer = Task.Run(WriterAsync);
        await writerOpen.Task.WaitAsync(Timeout);
        await using (var resolver = Resolver())
        await using (var conn = await resolver.OpenConnectionAsync())
        await using (var tx = await conn.BeginTransactionAsync())
        {
            await LabFenceProbe.PublishResolverRevisionAsync(conn, tx, s0.Generation, s0.ResolverRevision + 1, "rev-publish-open-tx");
            await tx.CommitAsync();
        }
        release.TrySetResult();
        Assert.Equal("55000", await writer.WaitAsync(Timeout));
        await using (var observer = Observer()) AssertZeroTransition((await ReadFullAsync(observer, "op-open-stale")).Row, (await ReadFullAsync(observer, "op-open-stale")).JournalRows);

        var cp = await Checkpoint();
        await using (var bank = Bank())
        await using (var conn = await bank.OpenConnectionAsync())
        await using (var tx = await conn.BeginTransactionAsync())
        {
            var error = await Assert.ThrowsAsync<PostgresException>(
                () => LabFenceProbe.CommitSentinelAsync(conn, tx, cp, "op-null-authority", null));
            Assert.Equal("55000", error.SqlState);
            await tx.RollbackAsync();
        }
        await using (var observer = Observer()) AssertZeroTransition((await ReadFullAsync(observer, "op-null-authority")).Row, 0);

        var cp3 = await Checkpoint();
        await using (var bank = Bank())
        await using (var conn = await bank.OpenConnectionAsync())
        await using (var tx = await conn.BeginTransactionAsync())
        {
            await LabFenceProbe.CommitSentinelAsync(conn, tx, cp3, "op-open-current", cp3.ResolverRevision);
            await tx.CommitAsync();
        }
        await using (var observer = Observer())
        {
            var (view, _) = await ReadFullAsync(observer, "op-open-current");
            Assert.NotNull(view);
            Assert.Equal(cp3.ResolverRevision, view!.ResolverRev);
        }
    }

    [Fact]
    public async Task WrongIsolationRefusedEvenWithMatchingSnapshot_AllFourAbsent()
    {
        // QA residual 1: REPEATABLE READ refused by explicit isolation
        // check even when the supplied checkpoint MATCHES the frozen
        // snapshot. Zero transition afterwards (all four record types).
        var cp = await Checkpoint();
        await using (var bank = Bank())
        await using (var conn = await bank.OpenConnectionAsync())
        await using (var tx = await conn.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead))
        {
            // Snapshot matches cp exactly (no intervening publish).
            var snapshot = await State(Observer());
            Assert.Equal(cp.ResolverRevision, snapshot.ResolverRevision);
            var error = await Assert.ThrowsAsync<PostgresException>(
                () => LabFenceProbe.CommitSentinelAsync(conn, tx, cp, "op-wrong-isolation", cp.ResolverRevision));
            Assert.Equal("55000", error.SqlState);
            Assert.Contains("READ COMMITTED required", error.MessageText, StringComparison.OrdinalIgnoreCase);
            await tx.RollbackAsync();
        }
        await using (var observer = Observer()) AssertZeroTransition((await ReadFullAsync(observer, "op-wrong-isolation")).Row, 0);

        // Checked READ also refuses wrong isolation with matching checkpoint.
        var cp2 = await Checkpoint();
        await using (var bank = Bank())
        await using (var conn = await bank.OpenConnectionAsync())
        await using (var tx = await conn.BeginTransactionAsync(System.Data.IsolationLevel.Serializable))
        {
            var error = await Assert.ThrowsAsync<PostgresException>(
                () => LabFenceProbe.ReadSentinelCheckedAsync(conn, tx, cp2, "op-open-current",
                    SqlOutcomeHash(LabFenceProbe.SentinelOutcomeBytes), "custody-ref:op-open-current"));
            Assert.Equal("55000", error.SqlState);
            Assert.Contains("READ COMMITTED required", error.MessageText, StringComparison.OrdinalIgnoreCase);
            await tx.RollbackAsync();
        }
        // Clock advance also refuses wrong isolation.
        var cp3 = await Checkpoint();
        await using (var clock = Clock())
        await using (var conn = await clock.OpenConnectionAsync())
        await using (var tx = await conn.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead))
        {
            var error = await Assert.ThrowsAsync<PostgresException>(
                () => LabFenceProbe.AdvanceTickAsync(conn, tx, cp3, cp3.Tick + 1, "rr-refused"));
            Assert.Equal("55000", error.SqlState);
            await tx.RollbackAsync();
        }
    }

    [Fact]
    public async Task RoutineThenBarrier_CommitAndRollback_ObservedContentionAndFourRowOutcomes()
    {
        await using (var admin = Admin())
        {
            Assert.Equal("on", await ScalarStringAsync(admin, "show synchronous_commit"));
            Assert.Equal("on", await ScalarStringAsync(admin, "show fsync"));
            Assert.Equal("on", await ScalarStringAsync(admin, "show full_page_writes"));
        }

        async Task RunVariantAsync(string operationId, bool commit, string expectedJournalOrder)
        {
            var cp = await Checkpoint();
            var routineDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var allowFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int writerPid = -1, contenderPid = -1;

            async Task WriterAsync()
            {
                await using var ds = Bank();
                await using var conn = await ds.OpenConnectionAsync();
                await using (var pidCmd = conn.CreateCommand()) { pidCmd.CommandText = "select pg_backend_pid()"; writerPid = Convert.ToInt32(await pidCmd.ExecuteScalarAsync()); }
                await using var tx = await conn.BeginTransactionAsync();
                await LabFenceProbe.CommitSentinelAsync(conn, tx, cp, operationId, cp.ResolverRevision);
                routineDone.TrySetResult();
                await allowFinish.Task;
                if (commit) await tx.CommitAsync(); else await tx.RollbackAsync();
            }

            async Task ContenderAsync()
            {
                await using var ds = Clock();
                await using var conn = await ds.OpenConnectionAsync();
                await using (var pidCmd = conn.CreateCommand()) { pidCmd.CommandText = "select pg_backend_pid()"; contenderPid = Convert.ToInt32(await pidCmd.ExecuteScalarAsync()); }
                await using var tx = await conn.BeginTransactionAsync();
                await using var fence = conn.CreateCommand();
                fence.Transaction = tx;
                fence.CommandText = "select pg_advisory_xact_lock(7::int, 42424242::int)";
                await fence.ExecuteNonQueryAsync();
                var cpNow = await Checkpoint();
                await LabFenceProbe.AdvanceTickAsync(conn, tx, cpNow, cpNow.Tick + 1, "contender-after-" + operationId);
                await tx.CommitAsync();
            }

            var writer = Task.Run(WriterAsync);
            await routineDone.Task.WaitAsync(Timeout);
            var contender = Task.Run(ContenderAsync);
            var pidDeadline = DateTimeOffset.UtcNow + Timeout;
            while ((writerPid < 0 || contenderPid < 0) && DateTimeOffset.UtcNow < pidDeadline) await Task.Delay(25);
            Assert.True(writerPid > 0 && contenderPid > 0);
            await AssertObservedContentionAsync(writerPid, contenderPid);

            await using (var observer = Observer())
            {
                var (row, journal) = await ReadFullAsync(observer, operationId);
                AssertZeroTransition(row, journal);
            }

            allowFinish.TrySetResult();
            await writer.WaitAsync(Timeout);
            await contender.WaitAsync(Timeout);

            await using var reader = Observer();
            if (commit)
            {
                var (view, _) = await ReadFullAsync(reader, operationId);
                Assert.NotNull(view);
                Assert.Equal(expectedJournalOrder, await ScalarStringAsync(reader,
                    "select string_agg(event || ':' || actor || ':' || detail, ',' order by seq) from clock.journal " +
                    "where (event='sentinel-commit' and detail='" + operationId + "') " +
                    "or (event='tick-advance' and actor='lab_clock' and detail like '%contender-after-" + operationId + "%')"));
            }
            else
            {
                var (row, journal) = await ReadFullAsync(reader, operationId);
                AssertZeroTransition(row, journal);
                Assert.Equal(1L, await ScalarLongAsync(reader,
                    "select count(*) from clock.journal where event='tick-advance' and detail like '%contender-after-" + operationId + "%'"));
            }
        }

        var cp0 = await Checkpoint();
        await RunVariantAsync("op-barrier-commit", commit: true,
            "sentinel-commit:lab_bank:op-barrier-commit,tick-advance:lab_clock:tick=" + (cp0.Tick + 1) + ";label=contender-after-op-barrier-commit");
        await RunVariantAsync("op-barrier-rollback", commit: false, "");
    }

    [Fact]
    public async Task ConnectionLossAfterRoutine_AllFourRecordsAbsent_FenceReleased()
    {
        var cp = await Checkpoint();
        var routineDone = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var writerThrew = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task WriterAsync()
        {
            var threw = false;
            try
            {
                await using var ds = Bank();
                await using var conn = await ds.OpenConnectionAsync();
                await using var tx = await conn.BeginTransactionAsync();
                int pid;
                await using (var pidCmd = conn.CreateCommand()) { pidCmd.Transaction = tx; pidCmd.CommandText = "select pg_backend_pid()"; pid = Convert.ToInt32(await pidCmd.ExecuteScalarAsync()); }
                await LabFenceProbe.CommitSentinelAsync(conn, tx, cp, "op-conn-loss", cp.ResolverRevision);
                routineDone.TrySetResult(pid);
                while (true)
                {
                    await using var ping = conn.CreateCommand();
                    ping.Transaction = tx;
                    ping.CommandText = "select 1";
                    _ = await ping.ExecuteScalarAsync();
                    await Task.Delay(50);
                }
            }
            catch (Exception ex) when (ex is NpgsqlException or IOException or OperationCanceledException or System.Net.Sockets.SocketException or ObjectDisposedException)
            {
                threw = true;
            }
            writerThrew.TrySetResult(threw);
        }
        var writer = Task.Run(WriterAsync);
        var pid = await routineDone.Task.WaitAsync(Timeout);
        await using (var admin = Admin())
        await using (var conn = await admin.OpenConnectionAsync())
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "select pg_terminate_backend($1) from pg_stat_activity where pid = $1 and datname = current_database() and usename = 'lab_bank'";
            cmd.Parameters.AddWithValue(pid);
            Assert.Equal(1L, Convert.ToInt64(await cmd.ExecuteScalarAsync()));
        }
        Assert.True(await writerThrew.Task.WaitAsync(Timeout));
        await writer.WaitAsync(Timeout);

        await using (var observer = Observer())
        {
            var (row, journal) = await ReadFullAsync(observer, "op-conn-loss");
            AssertZeroTransition(row, journal);
        }
        var beforeTick = (await State(Observer())).Tick;
        var cp2 = await Checkpoint();
        await using (var clock = Clock())
        await using (var conn = await clock.OpenConnectionAsync())
        await using (var tx = await conn.BeginTransactionAsync())
        {
            await LabFenceProbe.AdvanceTickAsync(conn, tx, cp2, beforeTick + 1, "after-loss");
            await tx.CommitAsync();
        }
        Assert.Equal(beforeTick + 1, (await State(Observer())).Tick);
        await using (var observer = Observer())
            Assert.Equal(1L, await ScalarLongAsync(observer,
                "select count(*) from clock.journal where actor='lab_clock' and detail like '%label=after-loss%'"));
    }

    [Fact]
    public async Task DroppedReplyThroughTransport_RequesterUnknownUntilObserverReconciles()
    {
        async Task<(long, long, long, long)> SubmitAsync(string operationId, LabFenceProbe.Checkpoint cp)
        {
            await using var bank = Bank();
            await using var conn = await bank.OpenConnectionAsync();
            await using var tx = await conn.BeginTransactionAsync();
            var result = await LabFenceProbe.CommitSentinelAsync(conn, tx, cp, operationId, cp.ResolverRevision);
            await tx.CommitAsync();
            return result;
        }

        // Normal delivery: requester RECEIVES the actual server result.
        var cpOk = await Checkpoint();
        var okRequester = new Requester();
        var okResult = await okRequester.SendAsync(() => SubmitAsync("op-reply-ok", cpOk), new ReplyTransport(drop: false));
        Assert.NotNull(okRequester.Result);
        Assert.Equal(okResult, okRequester.Result);
        Assert.Equal((cpOk.Generation, cpOk.Tick, cpOk.AuthorityRevision, cpOk.ResolverRevision), okRequester.Result!.Value);

        // Dropped reply: ACTUAL requester result stays unknown (None).
        var cp = await Checkpoint();
        var requester = new Requester();
        var delivered = await requester.SendAsync(() => SubmitAsync("op-lost-ack", cp), new ReplyTransport(drop: true));
        Assert.Null(delivered);
        Assert.Null(requester.Result);

        // Distinct observers reconcile the single original incl. journal identity.
        FullRow? first;
        long journalCount;
        await using (var observer = Observer()) (first, journalCount) = await ReadFullAsync(observer, "op-lost-ack");
        Assert.NotNull(first);
        Assert.Equal(1L, journalCount);
        Assert.Equal(cp.Generation, first!.Generation);
        Assert.Equal(cp.ResolverRevision, first.ResolverRev);
        Assert.Equal(LabFenceProbe.SentinelOutcomeBytes, first.OutcomeBytes);
        Assert.Equal("custody-ref:op-lost-ack", first.CustodyRef);
        Assert.Equal(first.Tick, first.OutcomeTick);
        Assert.Equal(first.Tick, first.CustodyTick);
        Assert.True(first.JournalSeq > 0);

        await using (var observer2 = Observer())
        {
            var (again, _) = await ReadFullAsync(observer2, "op-lost-ack");
            AssertFullEqual(first!, again); // incl. identical journal seq identity
        }

        // Checked read reconciles the same original (ordinary role path).
        var cpNow = await Checkpoint();
        await using (var bank = Bank())
        await using (var conn = await bank.OpenConnectionAsync())
        await using (var tx = await conn.BeginTransactionAsync())
        {
            var row = await LabFenceProbe.ReadSentinelCheckedAsync(conn, tx, cpNow, "op-lost-ack",
                SqlOutcomeHash(LabFenceProbe.SentinelOutcomeBytes), "custody-ref:op-lost-ack");
            Assert.Equal(first.JournalSeq, row.JournalSeq);
            Assert.Equal(first.OutcomeBytes, row.OutcomeBytes);
            Assert.Equal(first.CustodyRef, row.CustodyRef);
            await tx.RollbackAsync();
        }

        // Duplicate refused; original retained.
        var cpDup = await Checkpoint();
        await using (var bank = Bank())
        await using (var conn = await bank.OpenConnectionAsync())
        await using (var tx = await conn.BeginTransactionAsync())
        {
            var error = await Assert.ThrowsAsync<PostgresException>(
                () => LabFenceProbe.CommitSentinelAsync(conn, tx, cpDup, "op-lost-ack", cpDup.ResolverRevision));
            Assert.Equal(PostgresErrorCodes.UniqueViolation, error.SqlState);
            await tx.RollbackAsync();
        }
        await using (var observer = Observer())
            AssertFullEqual(first!, (await ReadFullAsync(observer, "op-lost-ack")).Row);
    }

    [Fact]
    public async Task MissingCustody_ZeroAllFourRecords()
    {
        var cp = await Checkpoint();
        var beforeJournal = await ScalarLongAsync(Observer(), "select count(*) from clock.journal");
        await using (var bank = Bank())
        await using (var conn = await bank.OpenConnectionAsync())
        await using (var tx = await conn.BeginTransactionAsync())
        {
            var error = await Assert.ThrowsAsync<PostgresException>(
                () => LabFenceProbe.CommitSentinelAsync(conn, tx, cp, "op-custody-missing", cp.ResolverRevision,
                    custodyRef: null));
            Assert.Equal("55000", error.SqlState);
            await tx.RollbackAsync();
        }
        await using (var observer = Observer())
        {
            var (row, journal) = await ReadFullAsync(observer, "op-custody-missing");
            AssertZeroTransition(row, journal);
            Assert.Equal(beforeJournal, await ScalarLongAsync(observer, "select count(*) from clock.journal"));
        }

        var cp2 = await Checkpoint();
        await using (var bank = Bank())
        await using (var conn = await bank.OpenConnectionAsync())
        await using (var tx = await conn.BeginTransactionAsync())
        {
            await LabFenceProbe.CommitSentinelAsync(conn, tx, cp2, "op-custody-linked", cp2.ResolverRevision);
            await tx.CommitAsync();
        }
        await using (var observer = Observer())
        {
            var (view, journal) = await ReadFullAsync(observer, "op-custody-linked");
            Assert.NotNull(view);
            Assert.Equal(1L, journal);
            Assert.Equal("custody-ref:op-custody-linked", view!.CustodyRef);
            Assert.Equal(LabFenceProbe.SentinelOutcomeBytes, view.OutcomeBytes);
        }
    }

}

/// <summary>v6: same-store restart fact isolated in its OWN disposable
/// fixture/container so unanchored bootstrap tests in LabFenceTests can
/// never depend on shared-boot order (QA v5 residual).</summary>
public sealed class LabFenceRestartTests : LabFenceTestBase, IClassFixture<LabFenceFixture>
{
    public LabFenceRestartTests(LabFenceFixture fixture) : base(fixture) { }

    [Fact]
    public async Task Restart_PreStopCheckpointEnforced_CheckedReadAndWriteHeldOnMismatch()
    {
        var beforeState = await State(Observer());
        var cpBefore = await Checkpoint();
        await using (var bank = Bank())
        await using (var conn = await bank.OpenConnectionAsync())
        await using (var tx = await conn.BeginTransactionAsync())
        {
            await LabFenceProbe.CommitSentinelAsync(conn, tx, cpBefore, "op-restart", cpBefore.ResolverRevision);
            await tx.CommitAsync();
        }

        // PRE-STOP checkpoint + exact outcome/custody/journal identities.
        var preStopCheckpoint = await Checkpoint();
        var expectedOutcomeHash = SqlOutcomeHash(LabFenceProbe.SentinelOutcomeBytes);
        FullRow? beforeView;
        string journalOrderBefore;
        long journalRowsBefore, journalSeqBefore;
        await using (var observer = Observer())
        {
            (beforeView, _) = await ReadFullAsync(observer, "op-restart");
            journalSeqBefore = beforeView!.JournalSeq;
            journalRowsBefore = await ScalarLongAsync(observer, "select count(*) from clock.journal");
            await using var jc = observer.CreateCommand(
                "select string_agg(seq || ':' || event || ':' || actor || ':' || detail, ',' order by seq) from clock.journal");
            journalOrderBefore = Convert.ToString(await jc.ExecuteScalarAsync())!;
        }
        Assert.NotNull(beforeView);
        Assert.Equal("non-financial-sentinel:op-restart", beforeView!.Payload);

        await _fixture.Container.StopAsync();
        await _fixture.Container.StartAsync();
        await WaitUntilReadyAsync();
        await Task.Delay(300);

        FullRow? afterView;
        string journalOrderAfter;
        await using (var observer = Observer())
        {
            afterView = await WithReadyRetryAsync(() => ReadFullAsync(observer, "op-restart")).ContinueWith(t => t.Result.Row);
            await using var jc = observer.CreateCommand(
                "select string_agg(seq || ':' || event || ':' || actor || ':' || detail, ',' order by seq) from clock.journal");
            journalOrderAfter = Convert.ToString(await jc.ExecuteScalarAsync())!;
            Assert.Equal(journalRowsBefore, await ScalarLongAsync(observer, "select count(*) from clock.journal"));
        }
        AssertFullEqual(beforeView!, afterView);
        Assert.Equal(journalOrderBefore, journalOrderAfter);
        Assert.Equal(beforeState.Generation, (await State(Observer())).Generation);

        var wrongGeneration = preStopCheckpoint with { Generation = preStopCheckpoint.Generation + 999 };
        var wrongHash = preStopCheckpoint with { JournalHash = "deadbeef" };
        var absent = new LabFenceProbe.Checkpoint(0, 0, 0, 0, "");
        var wrongCustody = preStopCheckpoint;

        // (a) CHECKED READ held: wrong checkpoint returns NOTHING.
        await using (var bank = Bank())
        await using (var conn = await bank.OpenConnectionAsync())
        await using (var tx = await conn.BeginTransactionAsync())
        {
            var error = await Assert.ThrowsAsync<PostgresException>(
                () => LabFenceProbe.ReadSentinelCheckedAsync(conn, tx, wrongGeneration, "op-restart",
                    expectedOutcomeHash, "custody-ref:op-restart"));
            Assert.Equal("55000", error.SqlState);
            Assert.Contains("unproved continuity", error.MessageText, StringComparison.OrdinalIgnoreCase);
            await tx.RollbackAsync();
        }
        // (b) Checked read held on wrong outcome hash / wrong custody.
        await using (var bank = Bank())
        await using (var conn = await bank.OpenConnectionAsync())
        await using (var tx = await conn.BeginTransactionAsync())
        {
            var error = await Assert.ThrowsAsync<PostgresException>(
                () => LabFenceProbe.ReadSentinelCheckedAsync(conn, tx, preStopCheckpoint, "op-restart",
                    "deadbeef", "custody-ref:op-restart"));
            Assert.Equal("55000", error.SqlState);
            await tx.RollbackAsync();
        }
        await using (var bank = Bank())
        await using (var conn = await bank.OpenConnectionAsync())
        await using (var tx = await conn.BeginTransactionAsync())
        {
            var error = await Assert.ThrowsAsync<PostgresException>(
                () => LabFenceProbe.ReadSentinelCheckedAsync(conn, tx, wrongCustody, "op-restart",
                    expectedOutcomeHash, "custody-ref:WRONG"));
            Assert.Equal("55000", error.SqlState);
            await tx.RollbackAsync();
        }
        // (b2) v5 sole residual: MISSING-ONE retained proof holds the read.
        // Neither null field may skip its comparison.
        await using (var bank = Bank())
        await using (var conn = await bank.OpenConnectionAsync())
        await using (var tx = await conn.BeginTransactionAsync())
        {
            var error = await Assert.ThrowsAsync<PostgresException>(
                () => LabFenceProbe.ReadSentinelCheckedAsync(conn, tx, preStopCheckpoint, "op-restart",
                    null, "custody-ref:op-restart"));
            Assert.Equal("55000", error.SqlState);
            Assert.Contains("retained proof incomplete", error.MessageText, StringComparison.OrdinalIgnoreCase);
            await tx.RollbackAsync();
        }
        await using (var bank = Bank())
        await using (var conn = await bank.OpenConnectionAsync())
        await using (var tx = await conn.BeginTransactionAsync())
        {
            var error = await Assert.ThrowsAsync<PostgresException>(
                () => LabFenceProbe.ReadSentinelCheckedAsync(conn, tx, preStopCheckpoint, "op-restart",
                    expectedOutcomeHash, null));
            Assert.Equal("55000", error.SqlState);
            Assert.Contains("retained proof incomplete", error.MessageText, StringComparison.OrdinalIgnoreCase);
            await tx.RollbackAsync();
        }
        await using (var bank = Bank())
        await using (var conn = await bank.OpenConnectionAsync())
        await using (var tx = await conn.BeginTransactionAsync())
        {
            var error = await Assert.ThrowsAsync<PostgresException>(
                () => LabFenceProbe.ReadSentinelCheckedAsync(conn, tx, preStopCheckpoint, "op-restart",
                    null, null));
            Assert.Equal("55000", error.SqlState);
            await tx.RollbackAsync();
        }
        // (c) Absent checkpoint holds read and write.
        await using (var bank = Bank())
        await using (var conn = await bank.OpenConnectionAsync())
        await using (var tx = await conn.BeginTransactionAsync())
        {
            var error = await Assert.ThrowsAsync<PostgresException>(
                () => LabFenceProbe.ReadSentinelCheckedAsync(conn, tx, absent, "op-restart",
                    expectedOutcomeHash, "custody-ref:op-restart"));
            Assert.Equal("55000", error.SqlState);
            await tx.RollbackAsync();
        }
        // (d) WRITE held on mismatched checkpoint (same-schema), zero delta.
        await using (var bank = Bank())
        await using (var conn = await bank.OpenConnectionAsync())
        await using (var tx = await conn.BeginTransactionAsync())
        {
            var error = await Assert.ThrowsAsync<PostgresException>(
                () => LabFenceProbe.CommitSentinelAsync(conn, tx, wrongGeneration, "op-quarantined", wrongGeneration.ResolverRevision));
            Assert.Equal("55000", error.SqlState);
            Assert.Contains("unproved continuity", error.MessageText, StringComparison.OrdinalIgnoreCase);
            await tx.RollbackAsync();
        }
        await using (var bank = Bank())
        await using (var conn = await bank.OpenConnectionAsync())
        await using (var tx = await conn.BeginTransactionAsync())
        {
            var error = await Assert.ThrowsAsync<PostgresException>(
                () => LabFenceProbe.CommitSentinelAsync(conn, tx, wrongHash, "op-quarantined", wrongHash.ResolverRevision));
            Assert.Equal("55000", error.SqlState);
            await tx.RollbackAsync();
        }
        // (d2) v5 sole residual: WRITE path requires BOTH retained fields
        // for the known retained operation (op-restart). Missing-one and
        // mismatched values hold the write with zero delta.
        foreach (var (label, outcomeHash, custodyRef) in new (string, string?, string?)[]
        {
            ("missing-outcome", null, "custody-ref:op-restart"),
            ("missing-custody", expectedOutcomeHash, null),
            ("missing-both", null, null),
            ("wrong-outcome", "deadbeef", "custody-ref:op-restart"),
            ("wrong-custody", expectedOutcomeHash, "custody-ref:WRONG"),
        })
        {
            await using var bank = Bank();
            await using var conn = await bank.OpenConnectionAsync();
            await using var tx = await conn.BeginTransactionAsync();
            var error = await Assert.ThrowsAsync<PostgresException>(
                () => LabFenceProbe.CommitSentinelAsync(conn, tx, preStopCheckpoint, "op-quarantined-write",
                    preStopCheckpoint.ResolverRevision,
                    retainedOperationId: "op-restart",
                    expectedOutcomeHash: outcomeHash, expectedCustodyRef: custodyRef));
            Assert.Equal("55000", error.SqlState);
            await tx.RollbackAsync();
            await using var observer = Observer();
            var (row, journal) = await ReadFullAsync(observer, "op-quarantined-write");
            AssertZeroTransition(row, journal);
            Assert.Equal(journalRowsBefore, await ScalarLongAsync(observer, "select count(*) from clock.journal"));
        }
        // (e) No session state can confer reauthorization: setting any
        // custom GUC (or attempting the removed marker) changes nothing —
        // writers still validate the checkpoint itself.
        await using (var bank = Bank())
        await using (var conn = await bank.OpenConnectionAsync())
        await using (var tx = await conn.BeginTransactionAsync())
        {
            await using var guc = conn.CreateCommand();
            guc.Transaction = tx;
            guc.CommandText = "select set_config('lab.continuity_checked', '1', true)";
            _ = await guc.ExecuteScalarAsync();
            var error = await Assert.ThrowsAsync<PostgresException>(
                () => LabFenceProbe.CommitSentinelAsync(conn, tx, wrongGeneration, "op-quarantined", wrongGeneration.ResolverRevision));
            Assert.Equal("55000", error.SqlState);
            await tx.RollbackAsync();
        }
        await using (var observer = Observer())
        {
            var (row, journal) = await ReadFullAsync(observer, "op-quarantined");
            AssertZeroTransition(row, journal);
            Assert.Equal(journalRowsBefore, await ScalarLongAsync(observer, "select count(*) from clock.journal"));
        }

        // (h) v6 sole v5 residual: FULL OMISSION after restart. The
        // caller supplies an otherwise-valid pre-stop checkpoint but
        // omits the ENTIRE retained checkpoint (no retained operation,
        // no anchors) — trying to classify the continuation as initial
        // work. Mode is derived inside the routine from boot identity
        // (stored pg_postmaster_start_time vs current), so omission is
        // refused with zero durable change (observer-verified).
        await using (var bank = Bank())
        await using (var conn = await bank.OpenConnectionAsync())
        await using (var tx = await conn.BeginTransactionAsync())
        {
            var error = await Assert.ThrowsAsync<PostgresException>(
                () => LabFenceProbe.CommitSentinelAsync(conn, tx, preStopCheckpoint, "op-full-omission",
                    preStopCheckpoint.ResolverRevision));
            Assert.Equal("55000", error.SqlState);
            Assert.Contains("restart detected", error.MessageText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("boot identity changed", error.MessageText, StringComparison.OrdinalIgnoreCase);
            await tx.RollbackAsync();
        }
        await using (var observer = Observer())
        {
            var (row, journal) = await ReadFullAsync(observer, "op-full-omission");
            AssertZeroTransition(row, journal);
            Assert.Equal(journalRowsBefore, await ScalarLongAsync(observer, "select count(*) from clock.journal"));
        }

        // (f) Good PRE-STOP checkpoint returns original bytes via CHECKED READ.
        await using (var bank = Bank())
        await using (var conn = await bank.OpenConnectionAsync())
        await using (var tx = await conn.BeginTransactionAsync())
        {
            var row = await LabFenceProbe.ReadSentinelCheckedAsync(conn, tx, preStopCheckpoint, "op-restart",
                expectedOutcomeHash, "custody-ref:op-restart");
            Assert.Equal(journalSeqBefore, row.JournalSeq);
            Assert.Equal(LabFenceProbe.SentinelOutcomeBytes, row.OutcomeBytes);
            Assert.Equal("custody-ref:op-restart", row.CustodyRef);
            Assert.Equal(beforeView.Payload, row.Payload);
            await tx.RollbackAsync();
        }
        // (g) Good checkpoint writes (op-restart-after) via the writer path.
        await using (var bank = Bank())
        await using (var conn = await bank.OpenConnectionAsync())
        await using (var tx = await conn.BeginTransactionAsync())
        {
            await LabFenceProbe.CommitSentinelAsync(conn, tx, preStopCheckpoint, "op-restart-after", preStopCheckpoint.ResolverRevision,
                retainedOperationId: "op-restart",
                expectedOutcomeHash: expectedOutcomeHash, expectedCustodyRef: "custody-ref:op-restart");
            await tx.CommitAsync();
        }
        await using (var observer = Observer())
        {
            var (view, _) = await ReadFullAsync(observer, "op-restart-after");
            Assert.NotNull(view);
            Assert.Equal("non-financial-sentinel:op-restart-after", view!.Payload);
            Assert.Equal(preStopCheckpoint.Tick, view.Tick);
            Assert.Equal(preStopCheckpoint.ResolverRevision, view.ResolverRev);
            Assert.Equal(LabFenceProbe.SentinelOutcomeBytes, view.OutcomeBytes);
        }

        // Separate wrong-database scope check retained.
        {
            var builder = new NpgsqlConnectionStringBuilder(_fixture.ConnectionStringFor(LabFenceSchema.AdminRole))
            { Database = "postgres" };
            await using var wrongDs = NpgsqlDataSource.Create(builder.ConnectionString);
            await using var conn = await wrongDs.OpenConnectionAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "select tick from clock.state where singleton";
            var error = await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteScalarAsync());
            Assert.Equal(PostgresErrorCodes.UndefinedTable, error.SqlState);
        }
    }
}
