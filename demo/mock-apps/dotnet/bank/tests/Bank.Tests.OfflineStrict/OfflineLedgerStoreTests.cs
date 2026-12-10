using Xunit;

namespace Bank.Tests.OfflineStrict;

public sealed class OfflineLedgerStoreTests : System.IDisposable
{
    private readonly string _dir;
    public OfflineLedgerStoreTests()
    {
        _dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ohpp-ledger-" + System.Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(_dir);
    }
    public void Dispose()
    {
        try { OfflineLedgerStore.ClearSharedGateForTest(_dir); } catch { }
        try { System.IO.Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static LedgerSnapshot Synthetic(string body, long availableMinor = 8766, long amountMinor = 1234)
    {
        var ev = new LedgerEvent("ledger-event-1", "debit", amountMinor, availableMinor, body, "checkpoint-1");
        return new LedgerSnapshot("fixture-operation", "fixture-request", 1, "GBP", availableMinor, body, ev);
    }

    [Fact]
    public async Task Dispose_WaitsForWriterGateBeforeReleasingTheFileLock()
    {
        using var store = OfflineLedgerStore.OpenFresh(_dir);
        using var started = new System.Threading.ManualResetEventSlim();
        using var completed = new System.Threading.ManualResetEventSlim();
        Task disposeTask;
        bool completedWhileHeld;
        lock (store.WriterGate)
        {
            disposeTask = Task.Factory.StartNew(() =>
            {
                started.Set();
                store.Dispose();
                completed.Set();
            }, System.Threading.CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Assert.True(started.Wait(TimeSpan.FromSeconds(5)));
            completedWhileHeld = completed.Wait(TimeSpan.FromMilliseconds(250));
        }

        await disposeTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(completedWhileHeld);
    }

    [Fact]
    public void Commit_ReopenRetainsOriginalAndIndependentDebit()
    {
        var body = "exact-body-1234";
        using var store = OfflineLedgerStore.OpenFresh(_dir);
        var result = store.Commit(Synthetic(body));
        Assert.Equal(LedgerCommitStatus.Committed, result.Status);
        var gen1 = store.Generation;
        Assert.True(gen1 > 0);
        var checkpoint = result.Checkpoint;
        Assert.False(string.IsNullOrWhiteSpace(checkpoint));
        store.Dispose();
        using var reopened = new OfflineLedgerStore(_dir, gen1, checkpoint);
        var read = reopened.Read();
        Assert.Equal(LedgerContinuity.ProvedExisting, read.Continuity);
        Assert.Equal(LedgerReadStatus.Found, read.Status);
        Assert.NotNull(read.Snapshot);
        Assert.Equal(body, read.Snapshot!.BodyOriginalBytes);
        Assert.Equal("GBP", read.Snapshot.Currency);
        Assert.Equal(8766, read.Snapshot.AvailableMinor);
        Assert.Equal(1234, read.Snapshot.LedgerEvent.AmountMinor);
        Assert.Equal(8766, read.Snapshot.LedgerEvent.BalanceAfterMinor);
        Assert.Equal(checkpoint, read.Checkpoint);
        Assert.Equal(checkpoint, read.Snapshot.LedgerEvent.Checkpoint);
    }

    [Fact]
    public void Commit_BeforeIrreversibleBoundaryFailureChangesNothing()
    {
        using var store = OfflineLedgerStore.OpenFresh(_dir);
        var ok = store.Commit(Synthetic("first-body"));
        Assert.Equal(LedgerCommitStatus.Committed, ok.Status);
        var checkpointBefore = ok.Checkpoint;
        var genBefore = store.Generation;
        var failed = store.Commit(Synthetic("second-body", 5000, 9999), forceBoundaryFailure: true);
        Assert.Equal(LedgerCommitStatus.Rejected, failed.Status);
        Assert.Equal(genBefore, store.Generation);
        var read = store.Read();
        Assert.Equal(LedgerReadStatus.Found, read.Status);
        Assert.Equal("first-body", read.Snapshot!.BodyOriginalBytes);
        Assert.Equal(8766, read.Snapshot.AvailableMinor);
        Assert.Equal(checkpointBefore, read.Checkpoint);
    }

    [Fact]
    public void Commit_SecondOrStaleWriterCannotChangeState()
    {
        var body = "holder-body";
        using var holder = OfflineLedgerStore.OpenFresh(_dir);
        var result = holder.Commit(Synthetic(body));
        Assert.Equal(LedgerCommitStatus.Committed, result.Status);
        var second = new OfflineLedgerStore(_dir);
        var rejected = second.Commit(Synthetic("intruder-body", 100, 100));
        Assert.Equal(LedgerCommitStatus.Rejected, rejected.Status);
        second.Dispose();
        var read = holder.Read();
        Assert.Equal(LedgerReadStatus.Found, read.Status);
        Assert.Equal(body, read.Snapshot!.BodyOriginalBytes);
        Assert.Equal(8766, read.Snapshot.AvailableMinor);
        Assert.Equal(result.Checkpoint, read.Checkpoint);
    }

    [Fact]
    public void Read_MissingRequiredOriginalOrContinuity_FailsClosed()
    {
        using var store = OfflineLedgerStore.OpenFresh(_dir);
        var ok = store.Commit(Synthetic("continuity-body"));
        Assert.Equal(LedgerCommitStatus.Committed, ok.Status);
        store.Dispose();
        var file = System.IO.Path.Combine(_dir, "offline-ledger.snapshot");
        Assert.True(System.IO.File.Exists(file));
        var bytes = System.IO.File.ReadAllBytes(file);
        Assert.NotEmpty(bytes);
        System.IO.File.WriteAllBytes(file, System.Text.Encoding.UTF8.GetBytes("tampered"));
        using var reopened = new OfflineLedgerStore(_dir);
        var read = reopened.Read();
        Assert.Equal(LedgerReadStatus.Unavailable, read.Status);
        Assert.Null(read.Snapshot);
        var rejected = reopened.Commit(Synthetic("after-tamper-body", 5000, 100));
        Assert.Equal(LedgerCommitStatus.Rejected, rejected.Status);
    }
    [Fact]
    public void Read_MutatedBodyFieldLeavingHeaderIntact_FailsClosed()
    {
        using var store = OfflineLedgerStore.OpenFresh(_dir);
        var ok = store.Commit(Synthetic("body-original"));
        Assert.Equal(LedgerCommitStatus.Committed, ok.Status);
        var expectedGen = store.Generation;
        var expectedCheckpoint = ok.Checkpoint;
        store.Dispose();
        var file = System.IO.Path.Combine(_dir, "offline-ledger.snapshot");
        var text = System.IO.File.ReadAllText(file);
        // Mutate one validly encoded body field but keep header intact.
        var firstPipe = text.IndexOf('|');
        var secondPipe = text.IndexOf('|', firstPipe + 1);
        Assert.True(firstPipe > 0 && secondPipe > firstPipe);
        var header = text.Substring(0, secondPipe);
        var payload = text.Substring(secondPipe + 1);
        var colon = payload.IndexOf(':');
        Assert.True(colon > 0);
        var body = payload.Substring(colon + 1);
        var fields = body.Split(';');
        Assert.Equal(12, fields.Length);
        fields[5] = System.Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("body-mutated"));
        var mutatedPayload = payload.Substring(0, colon + 1) + string.Join(";", fields);
        System.IO.File.WriteAllText(file, header + "|" + mutatedPayload);
        using var reopened = new OfflineLedgerStore(_dir, expectedGen, expectedCheckpoint);
        var read = reopened.Read();
        Assert.Equal(LedgerReadStatus.Unavailable, read.Status);
        Assert.Null(read.Snapshot);
    }

    [Fact]
    public void Read_RestoredOlderSnapshotWithExpectedCheckpoint_FailsClosed()
    {
        using var store = OfflineLedgerStore.OpenFresh(_dir);
        var first = store.Commit(Synthetic("gen1-body", 9000, 1000));
        Assert.Equal(LedgerCommitStatus.Committed, first.Status);
        var gen1File = System.IO.File.ReadAllBytes(System.IO.Path.Combine(_dir, "offline-ledger.snapshot"));
        var gen1 = store.Generation;
        var gen1Checkpoint = first.Checkpoint;
        var second = store.Commit(Synthetic("gen2-body", 8766, 1234));
        Assert.Equal(LedgerCommitStatus.Committed, second.Status);
        var expectedGen = store.Generation;
        var expectedCheckpoint = second.Checkpoint;
        Assert.Equal(gen1 + 1, expectedGen);
        store.Dispose();
        var file = System.IO.Path.Combine(_dir, "offline-ledger.snapshot");
        // Restore whole earlier valid snapshot.
        System.IO.File.WriteAllBytes(file, gen1File);
        using var reopened = new OfflineLedgerStore(_dir, expectedGen, expectedCheckpoint);
        var read = reopened.Read();
        Assert.Equal(LedgerReadStatus.Unavailable, read.Status);
        Assert.Null(read.Snapshot);
        // Missing file with expected checkpoint is also unavailable.
        System.IO.File.Delete(file);
        using var reopenedMissing = new OfflineLedgerStore(_dir, expectedGen, expectedCheckpoint);
        Assert.Equal(LedgerReadStatus.Unavailable, reopenedMissing.Read().Status);
        _ = gen1Checkpoint;
    }


    // R3 (QA finding 3): missing snapshot with a retained checkpoint must
    // fail closed on writes and must not recreate bytes. Uses only the
    // current (pre-fix) store API so this is genuine behavioral RED.
    [Fact]
    public void Read_MissingSnapshotWithCheckpoint_StopsWrites()
    {
        using var store = OfflineLedgerStore.OpenFresh(_dir);
        var ok = store.Commit(Synthetic("missing-checkpoint-original"));
        Assert.Equal(LedgerCommitStatus.Committed, ok.Status);
        var expectedGen = store.Generation;
        var expectedCheckpoint = ok.Checkpoint;
        var file = System.IO.Path.Combine(_dir, "offline-ledger.snapshot");
        Assert.True(System.IO.File.Exists(file));
        var originalBytes = System.IO.File.ReadAllBytes(file);
        Assert.NotEmpty(originalBytes);
        Assert.False(string.IsNullOrWhiteSpace(expectedCheckpoint));
        Assert.True(expectedGen > 0);
        store.Dispose();
        // Delete the snapshot: retained checkpoint now proves absence.
        System.IO.File.Delete(file);
        Assert.False(System.IO.File.Exists(file));
        using var reopened = new OfflineLedgerStore(_dir, expectedGen, expectedCheckpoint);
        var read = reopened.Read();
        Assert.Equal(LedgerReadStatus.Unavailable, read.Status);
        Assert.Null(read.Snapshot);
        // No writes and no replacement file: this is the RED assertion.
        var rejected = reopened.Commit(Synthetic("replacement-body", 100, 100));
        Assert.Equal(LedgerCommitStatus.Rejected, rejected.Status);
        Assert.False(System.IO.File.Exists(file));
        _ = originalBytes;
    }

    // R3 (QA finding 3): existing snapshot without any retained
    // generation/checkpoint must not be promoted to proved state. Uses
    // only the current (pre-fix) API for genuine behavioral RED.
    [Fact]
    public void Read_ExistingSnapshotWithoutExpectation_StopsWrites()
    {
        using var store = OfflineLedgerStore.OpenFresh(_dir);
        var ok = store.Commit(Synthetic("existing-unproved-original"));
        Assert.Equal(LedgerCommitStatus.Committed, ok.Status);
        var file = System.IO.Path.Combine(_dir, "offline-ledger.snapshot");
        Assert.True(System.IO.File.Exists(file));
        var before = System.IO.File.ReadAllBytes(file);
        Assert.NotEmpty(before);
        store.Dispose();
        // Reopen with no proof: must be unavailable, not Found.
        using var reopened = new OfflineLedgerStore(_dir);
        var read = reopened.Read();
        Assert.Equal(LedgerReadStatus.Unavailable, read.Status);
        Assert.Null(read.Snapshot);
        var rejected = reopened.Commit(Synthetic("unproved-replacement", 100, 100));
        Assert.Equal(LedgerCommitStatus.Rejected, rejected.Status);
        var after = System.IO.File.ReadAllBytes(file);
        Assert.Equal(before, after);
    }

    // R3 control (QA finding 3): a genuinely fresh empty directory must
    // still allow its first commit, then prove the original on reopen
    // with the retained generation/checkpoint. Pre-fix this uses the bare
    // open (only fresh API available); implementation migrates it to the
    // explicit fresh declaration without changing these assertions.
    [Fact]
    public void Fresh_NoSnapshot_AllowsFirstCommit_Control()
    {
        var file = System.IO.Path.Combine(_dir, "offline-ledger.snapshot");
        Assert.False(System.IO.File.Exists(file));
        using var store = OfflineLedgerStore.OpenFresh(_dir);
        var beforeRead = store.Read();
        Assert.Equal(LedgerReadStatus.Unavailable, beforeRead.Status);
        Assert.Equal(LedgerContinuity.FreshEmpty, beforeRead.Continuity);
        Assert.Null(beforeRead.Snapshot);
        var ok = store.Commit(Synthetic("fresh-first-body"));
        Assert.Equal(LedgerCommitStatus.Committed, ok.Status);
        var gen = store.Generation;
        var checkpoint = ok.Checkpoint;
        Assert.True(gen > 0);
        Assert.False(string.IsNullOrWhiteSpace(checkpoint));
        Assert.True(System.IO.File.Exists(file));
        store.Dispose();
        using var reopened = new OfflineLedgerStore(_dir, gen, checkpoint);
        var read = reopened.Read();
        Assert.Equal(LedgerReadStatus.Found, read.Status);
        Assert.NotNull(read.Snapshot);
        Assert.Equal("fresh-first-body", read.Snapshot!.BodyOriginalBytes);
        Assert.Equal(checkpoint, read.Checkpoint);
    }

    [Fact]
    public void Fresh_FormerFixtureLostSnapshot_DoesNotRecreate()
    {
        using (var store = OfflineLedgerStore.OpenFresh(_dir))
        {
            var ok = store.Commit(Synthetic("former-fixture-body"));
            Assert.Equal(LedgerCommitStatus.Committed, ok.Status);
        }

        var file = System.IO.Path.Combine(_dir, "offline-ledger.snapshot");
        Assert.True(System.IO.File.Exists(file));
        var header = System.IO.File.ReadAllText(file).Split('|');
        var gen = long.Parse(header[0]);
        var cp = header[1];
        OfflineLedgerStore.ClearSharedGateForTest(_dir);
        System.IO.File.Delete(file);
        Assert.False(System.IO.File.Exists(file));
        using var freshAttempt = OfflineLedgerStore.OpenFresh(_dir);
        var freshRead = freshAttempt.Read();
        Assert.Equal(LedgerReadStatus.Unavailable, freshRead.Status);
        Assert.Equal(LedgerContinuity.UnprovedExisting, freshRead.Continuity);
        var rejected = freshAttempt.Commit(Synthetic("replacement-after-loss", 100, 100));
        Assert.Equal(LedgerCommitStatus.Rejected, rejected.Status);
        Assert.False(System.IO.File.Exists(file));
        using var missing = new OfflineLedgerStore(_dir, gen, cp);
        Assert.Equal(LedgerReadStatus.Unavailable, missing.Read().Status);
        Assert.Equal(LedgerCommitStatus.Rejected, missing.Commit(Synthetic("replacement-after-loss-2", 100, 100)).Status);
        Assert.False(System.IO.File.Exists(file));
    }

    // S4 (QA finding 4): history-marker certainty. Each case is an
    // ordinary defensive invariant: I/O uncertainty never becomes
    // absence, a marker publication failure never acknowledges a
    // snapshot, and genuine fresh/reopen paths still work.

    [Fact]
    public void Fresh_MarkerPublicationFailure_LeavesNoAcknowledgedSnapshot()
    {
        var file = System.IO.Path.Combine(_dir, "offline-ledger.snapshot");
        Assert.False(System.IO.File.Exists(file));
        using var store = OfflineLedgerStore.OpenFreshForTest(_dir, _ => throw new System.IO.IOException("simulated marker publish failure"));
        var read = store.Read();
        Assert.Equal(LedgerReadStatus.Unavailable, read.Status);
        Assert.NotEqual(LedgerContinuity.FreshEmpty, read.Continuity);
        Assert.Null(read.Snapshot);
        var rejected = store.Commit(Synthetic("should-not-commit", 100, 100));
        Assert.Equal(LedgerCommitStatus.Rejected, rejected.Status);
        Assert.False(System.IO.File.Exists(file));
        Assert.Equal(0L, store.Generation);
    }

    [Fact]
    public void Fresh_MarkerFlushFailure_LeavesNoAcknowledgedSnapshot()
    {
        var file = System.IO.Path.Combine(_dir, "offline-ledger.snapshot");
        Assert.False(System.IO.File.Exists(file));
        using var store = OfflineLedgerStore.OpenFreshForTest(_dir, _ => throw new System.UnauthorizedAccessException("simulated marker flush failure"));
        Assert.NotEqual(LedgerContinuity.FreshEmpty, store.Read().Continuity);
        var rejected = store.Commit(Synthetic("flush-must-not-commit", 100, 100));
        Assert.Equal(LedgerCommitStatus.Rejected, rejected.Status);
        Assert.False(System.IO.File.Exists(file));
    }

    [Fact]
    public void Fresh_ContendedMarker_StopsWrites()
    {
        // A preexisting marker (any bytes) is never impersonated as new:
        // atomic CreateNew fails for the second fresh declaration.
        var firstMarker = OfflineLedgerStore.MarkerFileFor(_dir);
        using (var first = OfflineLedgerStore.OpenFresh(_dir))
        {
            var ok = first.Commit(Synthetic("first-marker-body"));
            Assert.Equal(LedgerCommitStatus.Committed, ok.Status);
            first.Dispose();
        }
        Assert.True(System.IO.File.Exists(firstMarker));
        var file = System.IO.Path.Combine(_dir, "offline-ledger.snapshot");
        Assert.True(System.IO.File.Exists(file));
        System.IO.File.Delete(file);
        Assert.False(System.IO.File.Exists(file));
        OfflineLedgerStore.ClearSharedGateForTest(_dir);
        using var secondFresh = OfflineLedgerStore.OpenFresh(_dir);
        var read = secondFresh.Read();
        Assert.Equal(LedgerReadStatus.Unavailable, read.Status);
        Assert.Equal(LedgerContinuity.UnprovedExisting, read.Continuity);
        var rejected = secondFresh.Commit(Synthetic("contended-replacement", 100, 100));
        Assert.Equal(LedgerCommitStatus.Rejected, rejected.Status);
        Assert.False(System.IO.File.Exists(file));
    }

    [Fact]
    public void Fresh_EmptyOrUnknownMarker_NeverImpersonatesNew()
    {
        var marker = OfflineLedgerStore.MarkerFileFor(_dir);
        System.IO.File.WriteAllBytes(marker, System.Text.Encoding.UTF8.GetBytes("unknown-future-marker\n"));
        var file = System.IO.Path.Combine(_dir, "offline-ledger.snapshot");
        Assert.False(System.IO.File.Exists(file));
        using var store = OfflineLedgerStore.OpenFresh(_dir);
        var read = store.Read();
        Assert.Equal(LedgerReadStatus.Unavailable, read.Status);
        Assert.NotEqual(LedgerContinuity.FreshEmpty, read.Continuity);
        Assert.Equal(LedgerCommitStatus.Rejected, store.Commit(Synthetic("unknown-marker", 100, 100)).Status);
        Assert.False(System.IO.File.Exists(file));
        // Empty marker file is also not a fresh proof.
        var dir2 = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ohpp-ledger-empty-marker-" + System.Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(dir2);
        try
        {
            var marker2 = OfflineLedgerStore.MarkerFileFor(dir2);
            System.IO.File.WriteAllBytes(marker2, Array.Empty<byte>());
            using var store2 = OfflineLedgerStore.OpenFresh(dir2);
            Assert.NotEqual(LedgerContinuity.FreshEmpty, store2.Read().Continuity);
            Assert.Equal(LedgerCommitStatus.Rejected, store2.Commit(Synthetic("empty-marker", 100, 100)).Status);
            Assert.False(System.IO.File.Exists(System.IO.Path.Combine(dir2, "offline-ledger.snapshot")));
        }
        finally
        {
            try { OfflineLedgerStore.ClearSharedGateForTest(dir2); } catch { }
            try { System.IO.Directory.Delete(dir2, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Reopen_MalformedMarker_StopsWrites()
    {
        using (var store = OfflineLedgerStore.OpenFresh(_dir))
        {
            var ok = store.Commit(Synthetic("marker-reopen-body"));
            Assert.Equal(LedgerCommitStatus.Committed, ok.Status);
            store.Dispose();
        }
        var file = System.IO.Path.Combine(_dir, "offline-ledger.snapshot");
        Assert.True(System.IO.File.Exists(file));
        var header = System.IO.File.ReadAllText(file).Split('|');
        var gen = long.Parse(header[0]);
        var cp = header[1];
        var marker = OfflineLedgerStore.MarkerFileFor(_dir);
        Assert.True(System.IO.File.Exists(marker));
        System.IO.File.WriteAllBytes(marker, System.Text.Encoding.UTF8.GetBytes("not-the-history-marker"));
        OfflineLedgerStore.ClearSharedGateForTest(_dir);
        using var reopened = new OfflineLedgerStore(_dir, gen, cp);
        var read = reopened.Read();
        Assert.Equal(LedgerReadStatus.Unavailable, read.Status);
        Assert.Null(read.Snapshot);
        Assert.Equal(LedgerCommitStatus.Rejected, reopened.Commit(Synthetic("marker-replacement", 100, 100)).Status);
    }

    [Fact]
    public void Undeclared_NeverCreatesMarker()
    {
        var marker = OfflineLedgerStore.MarkerFileFor(_dir);
        Assert.False(System.IO.File.Exists(marker));
        using var store = new OfflineLedgerStore(_dir);
        var read = store.Read();
        Assert.Equal(LedgerReadStatus.Unavailable, read.Status);
        Assert.Equal(LedgerContinuity.UncertainMissing, read.Continuity);
        Assert.Equal(LedgerCommitStatus.Rejected, store.Commit(Synthetic("undeclared", 100, 100)).Status);
        Assert.False(System.IO.File.Exists(marker));
    }

    // T1 (QA finding 4, commit-time) / Q1: an ordinary injected
    // marker-read IOException at the irreversible install boundary must
    // leave the retained snapshot bytes, generation and checkpoint
    // untouched, refuse the commit with no successful acknowledgement,
    // latch this instance unavailable/unproved with no cached original
    // and no same-instance retry, and still allow a new proof-bearing
    // reopen by independently retained generation/checkpoint to verify
    // the retained original and accept a later valid commit. The seam
    // is the existing injected marker-read fault only; it does not
    // reproduce corruption. Baseline ignores the proof and installs, so
    // this is behavioral RED until commit proves the marker before
    // File.Move and latches on proof failure.
    [Fact]
    public void Commit_ContinuityProofUnavailableAtInstall_LeavesSnapshotUnchanged()
    {
        var file = System.IO.Path.Combine(_dir, "offline-ledger.snapshot");
        var marker = OfflineLedgerStore.MarkerFileFor(_dir);
        var store = OfflineLedgerStore.OpenFresh(_dir);
        var ok = store.Commit(Synthetic("t1-retained-body"));
        Assert.Equal(LedgerCommitStatus.Committed, ok.Status);
        var genBefore = store.Generation;
        var checkpointBefore = ok.Checkpoint;
        var bytesBefore = System.IO.File.ReadAllBytes(file);
        Assert.NotEmpty(bytesBefore);
        Assert.True(System.IO.File.Exists(marker));
        Assert.True(genBefore > 0);
        Assert.False(string.IsNullOrWhiteSpace(checkpointBefore));

        // Ordinary injected marker-read fault only; no marker disk
        // substitution. Fault fires only at the install boundary.
        LedgerCommitResult refused;
        using (var fault = store.EnableMarkerInstallFaultForTest())
        {
            refused = store.Commit(Synthetic("t1-fault-body", 5000, 9999));
        }

        // No successful acknowledgement and no installed replacement.
        Assert.Equal(LedgerCommitStatus.Rejected, refused.Status);
        Assert.Equal(genBefore, store.Generation);
        Assert.Equal(bytesBefore, System.IO.File.ReadAllBytes(file));

        // Same instance latches unavailable/unproved with no cached
        // original and no optimistic expectation match.
        var readAfterFault = store.Read();
        Assert.Equal(LedgerReadStatus.Unavailable, readAfterFault.Status);
        Assert.Equal(LedgerContinuity.UnprovedExisting, readAfterFault.Continuity);
        Assert.Null(readAfterFault.Snapshot);
        Assert.False(store.MatchesExpectation(genBefore, checkpointBefore));

        // Ordinary retry on the same instance rejects unchanged.
        var retry = store.Commit(Synthetic("t1-retry-body", 5000, 9999));
        Assert.Equal(LedgerCommitStatus.Rejected, retry.Status);
        Assert.Equal(genBefore, store.Generation);
        Assert.Equal(bytesBefore, System.IO.File.ReadAllBytes(file));
        var readAfterRetry = store.Read();
        Assert.Equal(LedgerReadStatus.Unavailable, readAfterRetry.Status);
        Assert.Equal(LedgerContinuity.UnprovedExisting, readAfterRetry.Continuity);
        Assert.Null(readAfterRetry.Snapshot);
        Assert.False(store.MatchesExpectation(genBefore, checkpointBefore));

        store.Dispose();

        // New proof-bearing reopen by independently retained original
        // generation/checkpoint verifies the retained original, then a
        // valid write commits.
        using var reopened = new OfflineLedgerStore(_dir, genBefore, checkpointBefore);
        var read = reopened.Read();
        Assert.Equal(LedgerContinuity.ProvedExisting, read.Continuity);
        Assert.Equal(LedgerReadStatus.Found, read.Status);
        Assert.NotNull(read.Snapshot);
        Assert.Equal("t1-retained-body", read.Snapshot!.BodyOriginalBytes);
        Assert.Equal(checkpointBefore, read.Checkpoint);
        Assert.True(reopened.MatchesExpectation(genBefore, checkpointBefore));

        var ok2 = reopened.Commit(Synthetic("t1-second-body", 8766, 1234));
        Assert.Equal(LedgerCommitStatus.Committed, ok2.Status);
        var gen2 = reopened.Generation;
        var checkpoint2 = ok2.Checkpoint;
        Assert.Equal(genBefore + 1, gen2);
        reopened.Dispose();
        using var reopened2 = new OfflineLedgerStore(_dir, gen2, checkpoint2);
        var read2 = reopened2.Read();
        Assert.Equal(LedgerContinuity.ProvedExisting, read2.Continuity);
        Assert.Equal(LedgerReadStatus.Found, read2.Status);
        Assert.NotNull(read2.Snapshot);
        Assert.Equal("t1-second-body", read2.Snapshot!.BodyOriginalBytes);
        Assert.Equal(checkpoint2, read2.Checkpoint);
    }

    [Fact]
    public void Fresh_GenuinePath_CommitsAndReopens_Control()
    {
        var file = System.IO.Path.Combine(_dir, "offline-ledger.snapshot");
        Assert.False(System.IO.File.Exists(file));
        using (var store = OfflineLedgerStore.OpenFresh(_dir))
        {
            Assert.Equal(LedgerContinuity.FreshEmpty, store.Read().Continuity);
            var ok = store.Commit(Synthetic("genuine-fresh-body"));
            Assert.Equal(LedgerCommitStatus.Committed, ok.Status);
            var gen = store.Generation;
            var cp = ok.Checkpoint;
            Assert.True(gen > 0);
            Assert.True(System.IO.File.Exists(OfflineLedgerStore.MarkerFileFor(_dir)));
            store.Dispose();
            using var reopened = new OfflineLedgerStore(_dir, gen, cp);
            Assert.Equal(LedgerContinuity.ProvedExisting, reopened.Read().Continuity);
        }
        Assert.True(System.IO.File.Exists(file));
    }

}
