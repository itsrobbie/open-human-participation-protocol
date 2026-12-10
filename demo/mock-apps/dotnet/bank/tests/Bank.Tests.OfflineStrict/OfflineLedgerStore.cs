using System.Security.Cryptography;
using System.Text;

namespace Bank.Tests.OfflineStrict;

/// <summary>Test-only offline ledger store. Durable local test-specific
/// single self-contained snapshot with generation/checkpoint verified on
/// reopen. Writer capability is a real file lock (<c>FileShare.None</c>)
/// held for the store lifetime; a second/stale writer cannot mutate.
/// Atomic temp-write/flush/replace under the gate. This is a local
/// test fixture only and does not claim production crash or multi-process
/// durability.</summary>
public sealed class OfflineLedgerStore : IDisposable
{
    private readonly string _directory;
    private readonly string _file;
    private readonly string _lockFile;
    private readonly FileStream? _lock;
    private readonly bool _hasLock;
    private long _generation;
    private string _checkpoint = string.Empty;
    private LedgerSnapshot? _snapshot;
    private bool _unavailable;
    private bool _disposed;
    private readonly object _gate;
    // One writer capability per fixture directory, shared by every
    // in-process instance. Request/effect/CAS steps all run through
    // Commit so the same gate serializes check/commit; CAS losers retry
    // against the new version instead of fabricating an outcome.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, object> SharedGates = new();
    internal static object SharedGateFor(string directory) =>
        SharedGates.GetOrAdd(Path.GetFullPath(directory), _ => new object());
    internal object WriterGate => _gate;

    internal static void ClearSharedGateForTest(string directory) =>
        SharedGates.TryRemove(Path.GetFullPath(directory), out _);
    private readonly long? _expectedGeneration;
    private readonly string? _expectedCheckpoint;
    private readonly LedgerOpenMode _openMode;
    // Bounded fixture test seam: invoked on the fresh marker stream after
    // the exact bytes are written and before Flush(flushToDisk:true). A
    // throwing fault (IOException/UnauthorizedAccessException) aborts fresh
    // publication and leaves the store unavailable with no snapshot.
    private readonly Action<FileStream>? _markerFault;
    // T1 test seam (bounded fixture test hook): when armed, signals an
    // ordinary verification/read fault at the install boundary. Commit
    // consumes it as a fail-closed refusal before any install.
    private bool _markerInstallFaultArmed;

    /// <summary>Test-only: arm an ordinary marker verification fault at
    /// the next commit install boundary. Disposing the returned scope
    /// clears the fault so a later valid commit can proceed. Production
    /// callers never use this.</summary>
    internal System.IDisposable EnableMarkerInstallFaultForTest()
    {
        _markerInstallFaultArmed = true;
        return new MarkerInstallFaultScope(this);
    }

    private sealed class MarkerInstallFaultScope : System.IDisposable
    {
        private readonly OfflineLedgerStore _owner;
        private bool _disposed;
        internal MarkerInstallFaultScope(OfflineLedgerStore owner) { _owner = owner; }
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _owner._markerInstallFaultArmed = false;
        }
    }

    public OfflineLedgerStore(string directory)
        : this(directory, LedgerOpenMode.Undeclared, null, null)
    {
    }

    /// <summary>Explicit fresh fixture open: caller declares this directory
    /// is a new, independently known empty store. Only valid when no
    /// snapshot file exists and the writer lock is held; an existing file
    /// fails closed. Distinct from the ambiguous bare open, which stays
    /// conservative (Undeclared).</summary>
    public static OfflineLedgerStore OpenFresh(string directory) =>
        new(directory, LedgerOpenMode.Fresh, null, null);

    /// <summary>Test-only seam: fresh open with an injected marker
    /// write/flush fault. Bounded to this instance; production callers
    /// use <see cref="OpenFresh"/>.</summary>
    internal static OfflineLedgerStore OpenFreshForTest(string directory, Action<FileStream> markerFault) =>
        new(directory, LedgerOpenMode.Fresh, null, null, markerFault);

    /// <summary>Trusted fixture passes the independently retained
    /// generation/checkpoint expectation on reopen. BOTH values must match
    /// the stored header before existing state is opened; partial proof or
    /// a missing file fails closed with no writes and no replacement file.
    /// A self-contained checksum alone is not rollback defense: an older
    /// wholly valid snapshot fails closed against the expectation.</summary>
    public OfflineLedgerStore(string directory, long? expectedGeneration, string? expectedCheckpoint)
        : this(directory, LedgerOpenMode.Reopen, expectedGeneration, expectedCheckpoint)
    {
    }

    /// <summary>Typed open: Fresh requires an absent snapshot; Reopen
    /// requires both expectation values; Undeclared never promotes an
    /// existing file and never treats a missing file as fresh.</summary>
    public OfflineLedgerStore(string directory, LedgerOpenMode openMode, long? expectedGeneration, string? expectedCheckpoint)
        : this(directory, openMode, expectedGeneration, expectedCheckpoint, null)
    {
    }

    internal OfflineLedgerStore(string directory, LedgerOpenMode openMode, long? expectedGeneration, string? expectedCheckpoint, Action<FileStream>? markerFault)
    {
        _openMode = openMode;
        _expectedGeneration = expectedGeneration;
        _expectedCheckpoint = expectedCheckpoint;
        _markerFault = markerFault;
        _directory = directory;
        _gate = SharedGateFor(directory);
        _file = Path.Combine(directory, "offline-ledger.snapshot");
        _lockFile = Path.Combine(directory, "offline-ledger.lock");
        Directory.CreateDirectory(directory);
        try
        {
            // Lock file only: OpenOrCreate here never proves absence and
            // never creates a marker. Marker reservation below uses
            // FileMode.CreateNew (Fresh) / FileMode.Open (Reopen) on the
            // separate history file.
            _lock = new FileStream(_lockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            _hasLock = true;
        }
        catch (IOException)
        {
            _lock = null;
            _hasLock = false;
        }
        catch (UnauthorizedAccessException)
        {
            _lock = null;
            _hasLock = false;
        }

        LoadContinuity();
    }

    public long Generation => _generation;

    /// <summary>R3: pure expectation check against live state. Returns true
    /// only when BOTH supplied values match. Never mutates this instance,
    /// so a shared cached store is not poisoned for its correct holder;
    /// callers that fail this check must fail closed locally.</summary>
    internal bool MatchesExpectation(long? expectedGeneration, string? expectedCheckpoint)
    {
        if (_unavailable)
        {
            return false;
        }

        if (expectedGeneration is null || string.IsNullOrEmpty(expectedCheckpoint))
        {
            return false;
        }

        if (_generation <= 0)
        {
            return false;
        }

        return expectedGeneration == _generation
            && string.Equals(expectedCheckpoint, _checkpoint, StringComparison.Ordinal);
    }

    private LedgerContinuity _continuity = LedgerContinuity.UncertainMissing;

    // History marker: distinct from the writer lock file. Fresh reserves
    // it atomically with FileMode.CreateNew; Reopen opens it with
    // FileMode.Open and requires the exact bytes. No OpenOrCreate or
    // swallowed read ever proves absence: an empty, malformed, unknown
    // or unreadable marker never impersonates a new fixture.
    internal static string MarkerFileFor(string directory) => Path.Combine(directory, "offline-ledger.history");
    internal bool HasUsableOpen => _hasLock && !_disposed && !_unavailable
        && (_continuity == LedgerContinuity.FreshEmpty || _continuity == LedgerContinuity.ProvedExisting);

    // A failed install stays latched on this instance. A caller holding the
    // last acknowledged position can attempt a new open against the disk.
    internal bool CanAttemptReopenAfterInstallFailure(long? expectedGeneration, string? expectedCheckpoint) =>
        _unavailable && _continuity == LedgerContinuity.UnprovedExisting
        && _generation > 0 && expectedGeneration == _generation
        && !string.IsNullOrEmpty(expectedCheckpoint)
        && string.Equals(expectedCheckpoint, _checkpoint, StringComparison.Ordinal);

    private static readonly byte[] MarkerBytes = Encoding.UTF8.GetBytes("ohpp-offline-ledger-history-v1\n");
    private string _markerFile => Path.Combine(_directory, "offline-ledger.history");

    private enum SnapshotAbsence { Absent, Present, Unknown }

    // Positive proof of absence: only FileNotFoundException counts.
    // File.Exists swallows errors, so it is never used here. Any other
    // known I/O or permission failure is Unknown and fails closed.
    private SnapshotAbsence ProbeSnapshotAbsence()
    {
        try
        {
            _ = File.GetAttributes(_file);
            return SnapshotAbsence.Present;
        }
        catch (FileNotFoundException)
        {
            return SnapshotAbsence.Absent;
        }
        catch (IOException)
        {
            return SnapshotAbsence.Unknown;
        }
        catch (UnauthorizedAccessException)
        {
            return SnapshotAbsence.Unknown;
        }
        catch (NotSupportedException)
        {
            return SnapshotAbsence.Unknown;
        }
    }

    /// <summary>S4: positive proof of snapshot absence for the gate's
    /// Fresh-vs-Undeclared choice. Only FileNotFound counts as absent;
    /// any other lookup failure is not proved absent (fail closed).</summary>
    internal static bool SnapshotIsProvedAbsent(string directory)
    {
        var file = Path.Combine(directory, "offline-ledger.snapshot");
        try
        {
            _ = File.GetAttributes(file);
            return false;
        }
        catch (FileNotFoundException)
        {
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }

    // Atomically reserve the closure marker and durably publish the exact
    // bytes under the held exclusive lock. Called only for Fresh, before
    // FreshEmpty can be returned, so a write/flush failure never
    // acknowledges a snapshot. The marker is retained (never removed);
    // a partial or preexisting marker blocks later Fresh via CreateNew.
    private bool PublishFreshMarker()
    {
        try
        {
            using var stream = new FileStream(_markerFile, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.Write(MarkerBytes, 0, MarkerBytes.Length);
            _markerFault?.Invoke(stream);
            stream.Flush(flushToDisk: true);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }

    // Re-establishes marker certainty for an unproved instance by reading
    // the separate history file with FileMode.Open (never OpenOrCreate).
    // Only called once at Reopen construction before ProvedExisting.
    // Missing, empty, malformed, unknown or unreadable markers all return
    // false (fail closed, never treated as absent).
    private static bool MarkerStreamExact(FileStream stream)
    {
        var buffer = new byte[MarkerBytes.Length + 1];
        var total = 0;
        int read;
        while ((read = stream.Read(buffer, total, buffer.Length - total)) > 0)
        {
            total += read;
            if (total >= buffer.Length)
            {
                break;
            }
        }

        if (total != MarkerBytes.Length)
        {
            return false;
        }

        for (var i = 0; i < MarkerBytes.Length; i++)
        {
            if (buffer[i] != MarkerBytes[i])
            {
                return false;
            }
        }

        return true;
    }

    internal static bool VerifyMarkerFileFor(string directory)
    {
        var markerFile = Path.Combine(directory, "offline-ledger.history");
        try
        {
            using var stream = new FileStream(markerFile, FileMode.Open, FileAccess.Read, FileShare.Read);
            return MarkerStreamExact(stream);
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }

    private void LoadContinuity()
    {
        _generation = 0;
        _checkpoint = string.Empty;
        _snapshot = null;
        _unavailable = false;
        _continuity = LedgerContinuity.UncertainMissing;
        // S4: positive proof of absence. Only a proved absence may
        // proceed; Present and Unknown (any non-FileNotFound lookup
        // failure) fail closed. File.Exists is never used here because
        // it swallows I/O failures as "absent".
        var absence = ProbeSnapshotAbsence();
        if (absence == SnapshotAbsence.Present)
        {
            // Snapshot present: Fresh and Undeclared never promote it.
            if (_openMode == LedgerOpenMode.Fresh)
            {
                _unavailable = true;
                _continuity = LedgerContinuity.UnprovedExisting;
                return;
            }

            if (_openMode == LedgerOpenMode.Undeclared)
            {
                _unavailable = true;
                _continuity = LedgerContinuity.UnprovedExisting;
                return;
            }

            // Reopen: fall through to snapshot validation below; the
            // exact history marker is verified there before ProvedExisting.
        }
        else if (absence == SnapshotAbsence.Absent)
        {
            // R3/S4: typed open decides missing-file handling.
            // Fresh: proved absence + held lock + atomic marker
            // reservation published before FreshEmpty. Reopen with any
            // expectation: missing original fails closed, never
            // recreates. Undeclared: uncertain missing, no writes and
            // never creates a marker.
            if (_openMode == LedgerOpenMode.Fresh)
            {
                if (!_hasLock)
                {
                    _unavailable = true;
                    _continuity = LedgerContinuity.UnprovedExisting;
                    return;
                }

                if (!PublishFreshMarker())
                {
                    _unavailable = true;
                    _continuity = LedgerContinuity.UnprovedExisting;
                    return;
                }

                _continuity = LedgerContinuity.FreshEmpty;
                _unavailable = false;
                return;
            }

            _unavailable = true;
            _continuity = _openMode == LedgerOpenMode.Reopen
                ? LedgerContinuity.MissingWithCheckpoint
                : LedgerContinuity.UncertainMissing;
            return;
        }
        else
        {
            // Unknown absence: fail closed for every mode.
            _unavailable = true;
            _continuity = _openMode == LedgerOpenMode.Reopen
                ? LedgerContinuity.MissingWithCheckpoint
                : LedgerContinuity.UncertainMissing;
            return;
        }

        // Reopen: BOTH independent values must match before existing
        // state is opened. Partial proof is no proof.
        if (_expectedGeneration is null || string.IsNullOrEmpty(_expectedCheckpoint))
        {
            _unavailable = true;
            _continuity = LedgerContinuity.UnprovedExisting;
            return;
        }

        try
        {
            var text = File.ReadAllText(_file, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(text))
            {
                _unavailable = true;
                _continuity = LedgerContinuity.Corrupt;
                return;
            }

            // Format: generation|checkpoint|bodyHash:serializedBody.
            // bodyHash covers generation, checkpoint AND exact body bytes.
            var parts = text.Split('|', StringSplitOptions.None);
            if (parts.Length != 3)
            {
                _unavailable = true;
                _continuity = LedgerContinuity.Corrupt;
                return;
            }

            if (!long.TryParse(parts[0], out var gen) || gen <= 0)
            {
                _unavailable = true;
                _continuity = LedgerContinuity.Corrupt;
                return;
            }

            var checkpoint = parts[1];
            var payload = parts[2];
            var colon = payload.IndexOf(':');
            if (colon <= 0)
            {
                _unavailable = true;
                _continuity = LedgerContinuity.Corrupt;
                return;
            }

            var storedHash = payload.Substring(0, colon);
            var body = payload.Substring(colon + 1);
            var bodyHash = HashText(gen.ToString() + "|" + checkpoint + "|" + body);
            if (!string.Equals(storedHash, bodyHash, StringComparison.Ordinal))
            {
                _unavailable = true;
                _continuity = LedgerContinuity.Corrupt;
                return;
            }

            var snap = Deserialize(payload);
            if (snap is null || !string.Equals(snap.LedgerEvent.Checkpoint, checkpoint, StringComparison.Ordinal))
            {
                _unavailable = true;
                _continuity = LedgerContinuity.Corrupt;
                return;
            }

            // Independent expectation: older wholly valid snapshot than
            // the expected generation/checkpoint fails closed (rollback).
            if (_expectedGeneration != gen
                || !string.Equals(_expectedCheckpoint, checkpoint, StringComparison.Ordinal))
            {
                _unavailable = true;
                _continuity = LedgerContinuity.UnprovedExisting;
                return;
            }

            // S4: proved Reopen also requires the exact history marker
            // bytes under the held lock. Missing/malformed/unknown or
            // unreadable markers fail closed; they never count as fresh
            // and never authorize writes.
            // Initial Reopen verification: read the separate history
            // file via FileMode.Open (a contended lock holder cannot
            // open a second handle; the separate file read is the
            // one-shot establishment, the held stream is used after
            // proof). A held lock with a missing/failed probe fails
            // closed; once proved, later checks use the held stream.
            var markerVerified = VerifyMarkerFileFor(_directory);
            if (!markerVerified)
            {
                _unavailable = true;
                _continuity = LedgerContinuity.UnprovedExisting;
                _generation = 0;
                _checkpoint = string.Empty;
                _snapshot = null;
                return;
            }

            _generation = gen;
            _checkpoint = checkpoint;
            _snapshot = snap;
            _continuity = LedgerContinuity.ProvedExisting;
        }
        catch
        {
            _unavailable = true;
            _continuity = LedgerContinuity.Corrupt;
            _generation = 0;
            _checkpoint = string.Empty;
            _snapshot = null;
        }
    }

    public LedgerCommitResult Commit(LedgerSnapshot snapshot, bool forceBoundaryFailure = false)
    {
        return Commit(new LedgerCommitExpectation(_generation, _checkpoint), snapshot, forceBoundaryFailure);
    }

    /// <summary>Compare-and-swap generation: caller supplies the
    /// generation/checkpoint it observed; a stale caller is rejected.
    /// Same-instance lock serializes check/commit for the later gate.</summary>
    public LedgerCommitResult Commit(LedgerCommitExpectation expected, LedgerSnapshot snapshot, bool forceBoundaryFailure = false)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return new LedgerCommitResult(LedgerCommitStatus.Rejected, _generation, _checkpoint);
            }

            if (expected.Generation != _generation
                || !string.Equals(expected.Checkpoint ?? string.Empty, _checkpoint, StringComparison.Ordinal))
            {
                return new LedgerCommitResult(LedgerCommitStatus.Rejected, _generation, _checkpoint);
            }

            return CommitCore(snapshot, forceBoundaryFailure);
        }
    }

    private LedgerCommitResult CommitCore(LedgerSnapshot snapshot, bool forceBoundaryFailure = false)
    {
        if (_disposed)
        {
            return new LedgerCommitResult(LedgerCommitStatus.Rejected, _generation, _checkpoint);
        }

        if (!_hasLock || _unavailable)
        {
            return new LedgerCommitResult(LedgerCommitStatus.Rejected, _generation, _checkpoint);
        }

        if (forceBoundaryFailure)
        {
            // Before any write: boundary failure changes nothing.
            return new LedgerCommitResult(LedgerCommitStatus.Rejected, _generation, _checkpoint);
        }

        var nextGeneration = _generation + 1;
        var checkpoint = "checkpoint-" + nextGeneration + "-" + Guid.NewGuid().ToString("N");
        var stamped = snapshot with
        {
            LedgerEvent = snapshot.LedgerEvent with { Checkpoint = checkpoint },
        };
        var payload = Serialize(stamped);
        var hash = HashText(nextGeneration.ToString() + "|" + checkpoint + "|" + payload);
        var record = nextGeneration + "|" + checkpoint + "|" + hash + ":" + payload;

        var temp = _file + ".tmp-" + Guid.NewGuid().ToString("N");
        // Q1: distinguish the pre-proof marker phase (plus the uncertain
        // install) from an ordinary temp write failure. Only a failure
        // once marker proof starts latches this instance unavailable.
        var inMarkerProofOrInstall = false;
        try
        {
            var bytes = Encoding.UTF8.GetBytes(record);
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }

            // Q1: prove the exact retained marker before the irreversible
            // install. Open .history with exclusive sharing under the
            // held writer lock, verify the exact bytes, and keep the
            // exact validated handle alive through File.Move. Any
            // opening, reading or proving failure in this phase latches
            // this instance unavailable/unproved below: temp is
            // cleaned up, no replacement happens and no successful
            // acknowledgement is returned. The latch is never reset by
            // a later commit or read; only a new proof-bearing reopen
            // through LoadContinuity can prove state again.
            inMarkerProofOrInstall = true;
            using (var marker = new FileStream(_markerFile, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                if (_markerInstallFaultArmed)
                {
                    throw new System.IO.IOException("simulated marker verification fault at install");
                }

                if (!MarkerStreamExact(marker))
                {
                    throw new System.IO.IOException("marker continuity proof unavailable at install");
                }

                File.Move(temp, _file, overwrite: true);
            }
        }
        catch
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            if (inMarkerProofOrInstall)
            {
                // Fail closed and latch: the install outcome cannot be
                // acknowledged or retried on this cached instance. The
                // generation/checkpoint are retained only so callers can
                // see the last proved position; MatchesExpectation stays
                // false while unavailable and no snapshot is cached.
                // Latching is instance-local, so a contended holder's
                // proved state is never poisoned. An uncertain Move
                // takes the same path: no acknowledgement, no retry.
                _unavailable = true;
                _continuity = LedgerContinuity.UnprovedExisting;
                _snapshot = null;
            }
            return new LedgerCommitResult(LedgerCommitStatus.Rejected, _generation, _checkpoint);
        }

        _generation = nextGeneration;
        _checkpoint = checkpoint;
        _snapshot = stamped;
        _continuity = LedgerContinuity.ProvedExisting;
        return new LedgerCommitResult(LedgerCommitStatus.Committed, _generation, _checkpoint);
    }

    public LedgerReadResult Read()
    {
        if (_unavailable)
        {
            return new LedgerReadResult(LedgerReadStatus.Unavailable, null, _generation, _checkpoint, ReasonFor(_continuity), _continuity);
        }

        if (_snapshot is null)
        {
            // Only explicit Fresh reaches here with no snapshot; the
            // typed value (not the string) is authoritative for the gate.
            return new LedgerReadResult(LedgerReadStatus.Unavailable, null, 0, string.Empty, ReasonFor(_continuity), _continuity);
        }

        return new LedgerReadResult(LedgerReadStatus.Found, _snapshot, _generation, _checkpoint, "ok", _continuity);
    }

    private static string ReasonFor(LedgerContinuity continuity) => continuity switch
    {
        LedgerContinuity.FreshEmpty => "no-original",
        LedgerContinuity.ProvedExisting => "ok",
        LedgerContinuity.MissingWithCheckpoint => "missing-with-checkpoint",
        LedgerContinuity.UnprovedExisting => "continuity-unproved",
        LedgerContinuity.Corrupt => "continuity-unproved",
        _ => "continuity-unproved",
    };

    private static string HashText(string input)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string Ser(string s)
    {
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(s ?? string.Empty));
    }

    private static string Des(string s)
    {
        return Encoding.UTF8.GetString(Convert.FromBase64String(s));
    }

    private static string Serialize(LedgerSnapshot snap)
    {
        var fields = new List<string>
        {
            Ser(snap.OperationId), Ser(snap.RequestId), snap.Revision.ToString(),
            Ser(snap.Currency), snap.AvailableMinor.ToString(), Ser(snap.BodyOriginalBytes),
            Ser(snap.LedgerEvent.EventId), Ser(snap.LedgerEvent.Kind),
            snap.LedgerEvent.AmountMinor.ToString(), snap.LedgerEvent.BalanceAfterMinor.ToString(),
            Ser(snap.LedgerEvent.OutcomeBytes), Ser(snap.LedgerEvent.Checkpoint),
        };
        if (snap.Gate is not null)
        {
            fields.Add("GATE-V1");
            fields.Add(Ser(snap.Gate.InitiationBytes));
            fields.Add(Ser(snap.Gate.IntakeBytes));
            fields.Add(Ser(snap.Gate.AcceptanceId));
            fields.Add(snap.Gate.AcceptedCounter.ToString());
            fields.Add(snap.Gate.PriorCounter.ToString());
            fields.Add(snap.Gate.ChallengeConsumed ? "1" : "0");
            fields.Add(snap.Gate.DebitCount.ToString());
            fields.Add(Ser(snap.Gate.TerminalMarker ?? string.Empty));
            fields.Add(Ser(snap.Gate.OutcomeToken ?? string.Empty));
            fields.Add(Ser(snap.Gate.EvidenceRecordBytes));
            fields.Add(Ser(snap.Gate.CustodyReplayBytes));
            fields.Add(Ser(snap.Gate.CustodyAuthorizationBytes));
            fields.Add(Ser(snap.Gate.CustodyEnrollmentBytes));
            fields.Add(snap.Gate.FirstArrivalLoMs.ToString());
            fields.Add(snap.Gate.FirstArrivalHiMs.ToString());
            fields.Add(snap.Gate.AcceptanceLoMs.ToString());
            fields.Add(snap.Gate.AcceptanceHiMs.ToString());
            fields.Add(snap.Gate.FirstArrivalOrder.ToString());
            fields.Add(snap.Gate.AcceptanceOrder.ToString());
            fields.Add(Ser(snap.Gate.ContextIntakeBytes));
            fields.Add(Ser(snap.Gate.ContextEffectBytes));
            fields.Add(Ser(snap.Gate.SnapshotEnvelopeBytes));
            fields.Add(Ser(snap.Gate.SourceOriginalsBytes));
            fields.Add(Ser(snap.Gate.ContextEffectEnvelopeBytes));
        }
        return string.Join(";", fields);
    }

    private static LedgerSnapshot? Deserialize(string payload)
    {
        try
        {
            var colon = payload.IndexOf(':');
            if (colon < 0)
            {
                return null;
            }

            var body = payload.Substring(colon + 1);
            var f = body.Split(';');
            if (f.Length < 12)
            {
                return null;
            }

            var ev = new LedgerEvent(Des(f[6]), Des(f[7]), long.Parse(f[8]), long.Parse(f[9]), Des(f[10]), Des(f[11]));
            GateSnapshot? gate = null;
            if (f.Length >= 23 && string.Equals(f[12], "GATE-V1", StringComparison.Ordinal))
            {
                gate = new GateSnapshot(
                    Des(f[13]), Des(f[14]), Des(f[15]),
                    uint.Parse(f[16]), uint.Parse(f[17]),
                    string.Equals(f[18], "1", StringComparison.Ordinal),
                    long.Parse(f[19]), Des(f[20]), Des(f[21]), Des(f[22]),
                    f.Length >= 24 ? Des(f[23]) : string.Empty,
                    f.Length >= 25 ? Des(f[24]) : string.Empty,
                    f.Length >= 26 ? Des(f[25]) : string.Empty,
                    f.Length >= 27 ? long.Parse(f[26]) : 0,
                    f.Length >= 28 ? long.Parse(f[27]) : 0,
                    f.Length >= 29 ? long.Parse(f[28]) : 0,
                    f.Length >= 30 ? long.Parse(f[29]) : 0,
                    f.Length >= 31 ? long.Parse(f[30]) : 18,
                    f.Length >= 32 ? long.Parse(f[31]) : 19,
                    f.Length >= 33 ? Des(f[32]) : string.Empty,
                    f.Length >= 34 ? Des(f[33]) : string.Empty,
                    f.Length >= 35 ? Des(f[34]) : string.Empty,
                    f.Length >= 36 ? Des(f[35]) : string.Empty,
                    f.Length >= 37 ? Des(f[36]) : string.Empty);
            }
            return new LedgerSnapshot(Des(f[0]), Des(f[1]), int.Parse(f[2]), Des(f[3]), long.Parse(f[4]), Des(f[5]), ev, gate);
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _lock?.Dispose();
        }
    }
}

public sealed record LedgerSnapshot(
    string OperationId,
    string RequestId,
    int Revision,
    string Currency,
    long AvailableMinor,
    string BodyOriginalBytes,
    LedgerEvent LedgerEvent,
    GateSnapshot? Gate = null);

/// <summary>Step 6B gate state persisted in the same single snapshot.
/// Records initiation/intake bytes and the original acceptance id, and
/// the actual verified counter, without fabricating final outcome at
/// acceptance. One snapshot DTO, no second store.</summary>
public sealed record GateSnapshot(
    string InitiationBytes,
    string IntakeBytes,
    string AcceptanceId,
    uint AcceptedCounter,
    uint PriorCounter,
    bool ChallengeConsumed,
    long DebitCount,
    string? TerminalMarker,
    string? OutcomeToken,
    string EvidenceRecordBytes = "",
    string CustodyReplayBytes = "",
    string CustodyAuthorizationBytes = "",
    string CustodyEnrollmentBytes = "",
    // Step 6M: durable original clocks + context custody (never refreshed).
    long FirstArrivalLoMs = 0,
    long FirstArrivalHiMs = 0,
    long AcceptanceLoMs = 0,
    long AcceptanceHiMs = 0,
    long FirstArrivalOrder = 18,
    long AcceptanceOrder = 19,
    string ContextIntakeBytes = "",
    string ContextEffectBytes = "",
    string SnapshotEnvelopeBytes = "",
    string SourceOriginalsBytes = "",
    string ContextEffectEnvelopeBytes = "");

public sealed record LedgerEvent(
    string EventId,
    string Kind,
    long AmountMinor,
    long BalanceAfterMinor,
    string OutcomeBytes,
    string Checkpoint);

public sealed record LedgerCommitExpectation(long Generation, string? Checkpoint);

public enum LedgerCommitStatus { Committed, Rejected }

public sealed record LedgerCommitResult(LedgerCommitStatus Status, long Generation, string Checkpoint);

public enum LedgerReadStatus { Found, Unavailable }

/// <summary>R3 typed open intent: callers declare Fresh, Reopen, or
/// Undeclared (conservative). Never infer fresh from a missing file.</summary>
public enum LedgerOpenMode { Undeclared, Fresh, Reopen }

/// <summary>R3 typed continuity: one typed fresh/no-original indication
/// replacing the ambiguous Reason string. Only FreshEmpty is a fresh
/// no-original read; every other Unavailable is fail-closed.</summary>
public enum LedgerContinuity { Unknown, FreshEmpty, ProvedExisting, UnprovedExisting, MissingWithCheckpoint, UncertainMissing, Corrupt }

public sealed record LedgerReadResult(
    LedgerReadStatus Status,
    LedgerSnapshot? Snapshot,
    long Generation,
    string Checkpoint,
    string Reason,
    LedgerContinuity Continuity = LedgerContinuity.Unknown);
