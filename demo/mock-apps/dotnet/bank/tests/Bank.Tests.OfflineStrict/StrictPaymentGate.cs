using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Bank.Tests.OfflineStrict;

/// <summary>Test-only payment gate (Step 6B).</summary>
public sealed class StrictPaymentGate : IDisposable
{
    private readonly OfflineLedgerStore _store;
    private readonly FixtureContext _context;
    private readonly string _directory;
    private string LastSnapshotEnvelope = string.Empty;
    private readonly TestOutcomeSigner _testSigner = new();
    internal int SignerCallCount => _testSigner.SignCount;
    // One store identity per directory per process so all contenders run
    // their CAS commits through the same shared gate + file lock.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, OfflineLedgerStore> SharedStores = new();

    private readonly BankOutcomeSigner? _signer;
    private readonly ECParameters? _publicPoint;
    private readonly long? _expectedGenerationForReopen;
    private readonly string? _expectedCheckpointForReopen;
    // R3: per-gate (local) continuity failure for a cache-hit mismatched
    // expectation. Never poisons the shared store's correct holder.
    private readonly bool _continuityFailed;
    private bool ContinuityFailed => _continuityFailed;

    public StrictPaymentGate(string directory, FixtureContext context)
        : this(directory, context, signer: new BankOutcomeSigner(), publicPoint: BankOutcomeSigner.ExportPublicParameters(),
              expectedGeneration: null, expectedCheckpoint: null)
    {
    }

    /// <summary>Outage-proof construction: retained public verifier
    /// parameters (never a signer) plus the independently retained
    /// generation/checkpoint expectation for a disposed/reopened fixture.</summary>
    public StrictPaymentGate(
        string directory,
        FixtureContext context,
        BankOutcomeSigner? signer,
        ECParameters? publicPoint,
        long? expectedGeneration,
        string? expectedCheckpoint)
    {
        _directory = directory;
        _context = context;
        _expectedGenerationForReopen = expectedGeneration;
        _expectedCheckpointForReopen = expectedCheckpoint;
        // Signer is never the authority for new commits unless an injected
        // capability is present; retrieval verifies with the held public
        // point only.
        _signer = signer;
        _publicPoint = publicPoint;
        var full = System.IO.Path.GetFullPath(directory);
        // R3 explicit open: default/no-proof (null/null) is a Fresh
        // declaration for a newly held fixture; any supplied expectation
        // is a proved Reopen requiring BOTH values. An already shared
        // live store is reused without promoting it: a no-proof caller
        // keeps the live holder's continuity, a proof caller is checked
        // locally (mismatch fails only this gate, never the shared store).
        // get/open/publish is serialized on the per-directory writer gate
        // so a concurrent loser is never published. A failed open
        // (store unavailable) is never cached: only FreshEmpty or
        // ProvedExisting stores are published.
        bool hasProof = expectedGeneration is not null || !string.IsNullOrEmpty(expectedCheckpoint);
        var openGate = OfflineLedgerStore.SharedGateFor(directory);
        lock (openGate)
        {
            if (SharedStores.TryGetValue(full, out var existing))
            {
                if (existing.CanAttemptReopenAfterInstallFailure(expectedGeneration, expectedCheckpoint))
                {
                    // Release the stopped writer's handle, but keep its known
                    // history cached until a new open proves disk continuity.
                    existing.Dispose();
                    var reopened = new OfflineLedgerStore(directory, expectedGeneration, expectedCheckpoint);
                    if (reopened.HasUsableOpen && SharedStores.TryUpdate(full, reopened, existing))
                    {
                        _store = reopened;
                        _continuityFailed = false;
                        return;
                    }

                    reopened.Dispose();
                }

                // Live shared use still works: reuse without re-opening.
                // A concurrent unproved loser can never be published here.
                _store = existing;
                if (hasProof)
                {
                    _continuityFailed = !existing.MatchesExpectation(expectedGeneration, expectedCheckpoint);
                }
                else
                {
                    _continuityFailed = false;
                }
            }
            else
            {
                // S4: a no-proof gate over a non-empty directory is an
                // Undeclared open (never a Fresh declaration), so an
                // existing fixture is never redeclared fresh and its
                // marker is never disturbed. OpenFresh is only for a
                // proved-absent directory: ProbeSnapshotAbsence proves
                // absence (snapshot absent) before any Fresh publish.
                OfflineLedgerStore attempt;
                if (hasProof)
                {
                    attempt = new OfflineLedgerStore(directory, expectedGeneration, expectedCheckpoint);
                }
                else if (OfflineLedgerStore.SnapshotIsProvedAbsent(directory))
                {
                    attempt = OfflineLedgerStore.OpenFresh(directory);
                }
                else
                {
                    attempt = new OfflineLedgerStore(directory);
                }
                if (!attempt.HasUsableOpen)
                {
                    // Keep a failed or contended open local to this gate.
                    // A proved snapshot can be read when the writer is busy,
                    // but only an open that holds the writer lock can be cached.
                    _store = attempt;
                    _continuityFailed = hasProof ? !(attempt.Read().Status == LedgerReadStatus.Found) : false;
                    attempt.Dispose();
                }
                else
                {
                    OfflineLedgerStore created = attempt;
                    if (SharedStores.TryAdd(full, created))
                    {
                        _store = created;
                        _continuityFailed = false;
                    }
                    else if (SharedStores.TryGetValue(full, out var winner))
                    {
                        created.Dispose();
                        _store = winner;
                        // Re-check proof against the published winner only.
                        _continuityFailed = hasProof && !winner.MatchesExpectation(expectedGeneration, expectedCheckpoint);
                    }
                    else
                    {
                        _store = created;
                        _continuityFailed = false;
                    }
                }
            }
        }
    }

    internal static void ClearSharedStoreForTest(string directory)
    {
        if (SharedStores.TryRemove(System.IO.Path.GetFullPath(directory), out var store))
        {
            store.Dispose();
        }
    }

    private sealed class WriterScope : IDisposable
    {
        private readonly object _gate;
        public WriterScope(object gate) => _gate = gate;
        public void Dispose() { System.Threading.Monitor.Exit(_gate); }
    }

    private WriterScope EnterWriter()
    {
        System.Threading.Monitor.Enter(_store.WriterGate);
        return new WriterScope(_store.WriterGate);
    }

    /// <summary>Step 6Q/6R: explicit originator identity plus exact closed
    /// v1, provisioned initiation grant, initiationId/mandate/terms bound
    /// to the held instruction. Same scope alone records nothing.</summary>
    public GateIntakeResult RecordInitiation(byte[] initiationBytes, AuthenticatedIdentity originator)
    {
        using var writerScope = EnterWriter();
        if (initiationBytes is null || initiationBytes.Length == 0)
        {
            return new GateIntakeResult("invalid", string.Empty);
        }

        // Exact canonical initiation under the fixture scope/key.
        byte[] canonical;
        try
        {
            canonical = CanonicalizeExact(initiationBytes);
        }
        catch
        {
            return new GateIntakeResult("invalid", string.Empty);
        }

        // Scope check against fixture-owned scope only. All pre-grant
        // refusals return an empty ID so a caller who has not yet proved
        // scope or grant learns nothing about the stored operation.
        try
        {
            using var doc = JsonDocument.Parse(canonical);
            var el = doc.RootElement;
            if (!el.TryGetProperty("scope", out var scope) || scope.ValueKind != JsonValueKind.Object)
            {
                return new GateIntakeResult("invalid", string.Empty);
            }

            if (!ScopeEqualsFixture(scope, _context.Scope))
            {
                return new GateIntakeResult("invalid", string.Empty);
            }
        }
        catch
        {
            return new GateIntakeResult("invalid", string.Empty);
        }

        // Exact closed v1: keys exactly v/scope/mandateId/initiationId/terms,
        // v==1, fixed canonical input (identity unknown -> invalid). Empty ID.
        try
        {
            using var doc = JsonDocument.Parse(canonical);
            var el = doc.RootElement;
            string[] keys = el.EnumerateObject().Select(prop => prop.Name).OrderBy(k => k, StringComparer.Ordinal).ToArray();
            if (!keys.SequenceEqual(new[] { "initiationId", "mandateId", "scope", "terms", "v" }, StringComparer.Ordinal))
            {
                return new GateIntakeResult("invalid", string.Empty);
            }

            if (!el.TryGetProperty("v", out var version) || version.ValueKind != JsonValueKind.Number || version.GetInt32() != 1)
            {
                return new GateIntakeResult("invalid", string.Empty);
            }
        }
        catch
        {
            return new GateIntakeResult("invalid", string.Empty);
        }

        // R2 (QA finding 4): bounded canonical parse of the scoped
        // identity fields. This happens BEFORE any store lookup so that
        // unauthenticated, out-of-scope, or differently-identified
        // callers receive an empty ID and never reach the dedup read.
        string initiationIdValue;
        string mandateIdValue;
        JsonElement termsValue;
        try
        {
            using var doc = JsonDocument.Parse(canonical);
            var el = doc.RootElement;
            if (!el.TryGetProperty("initiationId", out var initiationId)
                || initiationId.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(initiationId.GetString()))
            {
                return new GateIntakeResult("invalid", string.Empty);
            }

            if (!el.TryGetProperty("mandateId", out var mandateId)
                || mandateId.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(mandateId.GetString()))
            {
                return new GateIntakeResult("invalid", string.Empty);
            }

            if (!el.TryGetProperty("terms", out termsValue))
            {
                return new GateIntakeResult("invalid", string.Empty);
            }

            initiationIdValue = initiationId.GetString()!;
            mandateIdValue = mandateId.GetString()!;
            termsValue = termsValue.Clone();
        }
        catch
        {
            return new GateIntakeResult("invalid", string.Empty);
        }

        // Scoped identity: initiationId and mandateId must exactly match
        // the held fixture identity. Any other initiation identity (or
        // unrelated mandate) is denied with an empty ID, no lookup, no
        // conflict, and no commit: the caller learns nothing about
        // whether an operation exists.
        if (!string.Equals(initiationIdValue, _context.InitiationId, StringComparison.Ordinal)
            || !string.Equals(mandateIdValue, _context.MandateId, StringComparison.Ordinal))
        {
            return new GateIntakeResult("invalid", string.Empty);
        }

        // Current scoped initiation grant against the trusted
        // initiation-request interval, independently held by _context.
        // Checked BEFORE the dedup lookup so that a caller without a
        // current grant (missing, wrong principal, expired/unproved)
        // never reaches saved bytes and receives an empty ID.
        if (!HasHeldInitiationGrant(_context, originator))
        {
            return new GateIntakeResult("invalid", string.Empty);
        }

        // Post-auth persistence check (single store read): compare saved
        // canonical initiation scope/initiationId/mandateId with the
        // incoming authorized identity. Any failure or unavailable path
        // refuses with empty ID before terms logic, commit, or replay.
        // Terms are validated only on the new-init path below, never on
        // an existing saved record.
        if (ContinuityFailed)
        {
            return new GateIntakeResult("invalid", string.Empty);
        }

        var read = _store.Read();
        // Only explicit FreshEmpty is the legitimate fresh-fixture
        // new-init path (typed, not the ambiguous Reason string).
        // Any other Unavailable fails closed with empty ID.
        bool isFreshNoOriginal = read.Status == LedgerReadStatus.Unavailable
            && read.Continuity == LedgerContinuity.FreshEmpty
            && read.Snapshot is null
            && read.Generation == 0;

        if (!isFreshNoOriginal && read.Status == LedgerReadStatus.Unavailable)
        {
            return new GateIntakeResult("invalid", string.Empty);
        }

        if (!isFreshNoOriginal && read.Status == LedgerReadStatus.Found)
        {
            // Existing snapshot without a known original initiation is
            // not a fresh store: refuse, never treat as new.
            if (read.Snapshot?.Gate is null
                || string.IsNullOrWhiteSpace(read.Snapshot.Gate.InitiationBytes))
            {
                return new GateIntakeResult("invalid", string.Empty);
            }

            string? savedInitiationId;
            string? savedMandateId;
            try
            {
                var savedBytes = Convert.FromBase64String(read.Snapshot.Gate.InitiationBytes);
                using var savedDoc = JsonDocument.Parse(savedBytes);
                var savedEl = savedDoc.RootElement;
                savedInitiationId = savedEl.TryGetProperty("initiationId", out var sid)
                    && sid.ValueKind == JsonValueKind.String ? sid.GetString() : null;
                savedMandateId = savedEl.TryGetProperty("mandateId", out var smid)
                    && smid.ValueKind == JsonValueKind.String ? smid.GetString() : null;
                if (!savedEl.TryGetProperty("scope", out var savedScope)
                    || savedScope.ValueKind != JsonValueKind.Object)
                {
                    return new GateIntakeResult("invalid", string.Empty);
                }

                if (!ScopeEqualsFixture(savedScope, _context.Scope))
                {
                    return new GateIntakeResult("invalid", string.Empty);
                }
            }
            catch
            {
                return new GateIntakeResult("invalid", string.Empty);
            }

            if (!string.Equals(savedInitiationId, initiationIdValue, StringComparison.Ordinal)
                || !string.Equals(savedMandateId, mandateIdValue, StringComparison.Ordinal))
            {
                return new GateIntakeResult("invalid", string.Empty);
            }

            if (BytesEqualBase64(read.Snapshot.Gate.InitiationBytes, canonical))
            {
                return new GateIntakeResult("recorded", read.Snapshot.OperationId);
            }

            return new GateIntakeResult("conflict", read.Snapshot.OperationId);
        }

        // Terms validated only before first commit (no saved record yet).
        if (!TermsEqual(termsValue, _context.Terms))
        {
            return new GateIntakeResult("invalid", string.Empty);
        }

        var initiationBase64 = Convert.ToBase64String(canonical);
        var gate = new GateSnapshot(
            initiationBase64,
            string.Empty,
            string.Empty,
            0,
            _context.PriorPaymentCounter,
            false,
            0,
            null,
            null);
        var expected = new LedgerCommitExpectation(_store.Generation, read.Checkpoint);
        var snap = new LedgerSnapshot(
            _context.OperationId, _context.RequestId, _context.Revision, "GBP", 10000,
            initiationBase64, new LedgerEvent("initiation", "record", 0, 10000, initiationBase64, string.Empty), gate);
        var result = _store.Commit(expected, snap);
        if (result.Status != LedgerCommitStatus.Committed)
        {
            return new GateIntakeResult("invalid", string.Empty);
        }

        return new GateIntakeResult("recorded", _context.OperationId);
    }

    private static bool HasHeldInitiationGrant(FixtureContext held, AuthenticatedIdentity originator)
    {
        foreach (var grant in held.Grants)
        {
            if (!string.Equals(grant.Purpose, "ohpp.pc1.initiation", StringComparison.Ordinal))
            {
                continue;
            }

            if (grant.Scope != held.Scope || grant.Scope != originator.Scope)
            {
                continue;
            }

            if (!string.Equals(grant.ResourceId, held.InitiationId, StringComparison.Ordinal))
            {
                continue;
            }

            if (!string.Equals(originator.Principal, grant.Kid, StringComparison.Ordinal)
                || !string.Equals(originator.Principal, "originator", StringComparison.Ordinal))
            {
                continue;
            }

            if (!string.Equals(grant.Issuer, "test-bank", StringComparison.Ordinal)
                || !string.Equals(grant.Kid, "originator", StringComparison.Ordinal))
            {
                continue;
            }

            if (grant.CurrentLoMs > grant.CurrentHiMs || grant.OriginalLoMs > grant.OriginalHiMs)
            {
                continue;
            }

            // Trusted initiation-request interval: the dedicated
            // independently held BankEvents["start"] interval (the first
            // Bank event; the initiation record precedes Intent issuance).
            // Enforce trusted start clock source and noninverted
            // bounded interval using existing bounded checks.
            if (held.Time is null || !held.Time.BankEvents.TryGetValue("start", out var start))
            {
                continue;
            }

            if (!string.Equals(start.SourceId, "test-bank-clock", StringComparison.Ordinal))
            {
                continue;
            }

            if (start.LoMs > start.HiMs)
            {
                continue;
            }

            if (start.LoMs < grant.CurrentLoMs || start.LoMs > grant.CurrentHiMs
                || start.HiMs < grant.CurrentLoMs || start.HiMs > grant.CurrentHiMs)
            {
                continue;
            }

            if (start.LoMs < grant.OriginalLoMs || start.LoMs > grant.OriginalHiMs
                || start.HiMs < grant.OriginalLoMs || start.HiMs > grant.OriginalHiMs)
            {
                continue;
            }

            return true;
        }

        return false;
    }

    private static bool TermsEqual(JsonElement terms, FixtureTerms expected)
    {
        try
        {
            return terms.ValueKind == JsonValueKind.Object
                && string.Equals(terms.GetProperty("requesterLabel").GetString(), expected.RequesterLabel, StringComparison.Ordinal)
                && string.Equals(terms.GetProperty("beneficiaryLabel").GetString(), expected.BeneficiaryLabel, StringComparison.Ordinal)
                && string.Equals(terms.GetProperty("sourceId").GetString(), expected.SourceId, StringComparison.Ordinal)
                && string.Equals(terms.GetProperty("destinationId").GetString(), expected.DestinationId, StringComparison.Ordinal)
                && string.Equals(terms.GetProperty("reference").GetString(), expected.Reference, StringComparison.Ordinal)
                && terms.GetProperty("destinationRevision").GetInt64() == expected.DestinationRevision
                && string.Equals(terms.GetProperty("action").GetString(), expected.Action, StringComparison.Ordinal)
                && string.Equals(terms.GetProperty("execution").GetString(), expected.Execution, StringComparison.Ordinal)
                && string.Equals(terms.GetProperty("currency").GetString(), expected.Currency, StringComparison.Ordinal)
                && terms.GetProperty("amount").GetInt64() == expected.Amount
                && terms.GetProperty("fee").GetInt64() == expected.Fee
                && terms.GetProperty("total").GetInt64() == expected.Total;
        }
        catch
        {
            return false;
        }
    }


    /// <summary>R4A shared binding: re-read the authoritative original
    /// Initiation and the selected signed accepted Intent/Attempt from the
    /// retained frame, in the retained gate snapshot. Returns the accepted
    /// terms only when saved identity/scope/attempt positively match both
    /// the held context and the current effect facts. Any unresolvable or
    /// mismatched original returns null (fail closed, never a debit).
    /// Current policy/limits/status remain independent current authority
    /// checked by the caller; they are never used as the accepted baseline.</summary>
    private sealed record AcceptedTerms(
        FixtureTerms Terms,
        long OriginalStartMs,
        long OriginalEndMs);

    private static AcceptedTerms? ReadAcceptedTerms(
        GateSnapshot gate,
        FixtureContext held,
        FixtureContext effectContext)
    {
        if (string.IsNullOrWhiteSpace(gate.InitiationBytes)
            || string.IsNullOrWhiteSpace(gate.IntakeBytes)
            || string.IsNullOrWhiteSpace(gate.AcceptanceId))
        {
            return null;
        }
        byte[] initiationBytes;
        byte[] intakeBytes;
        try
        {
            initiationBytes = Convert.FromBase64String(gate.InitiationBytes);
            intakeBytes = Convert.FromBase64String(gate.IntakeBytes);
        }
        catch
        {
            return null;
        }
        if (initiationBytes.Length == 0 || intakeBytes.Length == 0)
        {
            return null;
        }
        string initiationTermsText;
        try
        {
            using var initiationDoc = JsonDocument.Parse(initiationBytes);
            var initiation = initiationDoc.RootElement;
            if (initiation.ValueKind != JsonValueKind.Object
                || !initiation.TryGetProperty("initiationId", out var initiationId)
                || initiationId.ValueKind != JsonValueKind.String
                || !initiation.TryGetProperty("mandateId", out var mandateId)
                || mandateId.ValueKind != JsonValueKind.String
                || !initiation.TryGetProperty("scope", out var initiationScope)
                || initiationScope.ValueKind != JsonValueKind.Object
                || !initiation.TryGetProperty("terms", out var initiationTerms)
                || initiationTerms.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
            if (!string.Equals(initiationId.GetString(), held.InitiationId, StringComparison.Ordinal)
                || !string.Equals(initiationId.GetString(), effectContext.InitiationId, StringComparison.Ordinal)
                || !string.Equals(mandateId.GetString(), held.MandateId, StringComparison.Ordinal)
                || !string.Equals(mandateId.GetString(), effectContext.MandateId, StringComparison.Ordinal)
                || !ScopeEqualsFixture(initiationScope, held.Scope)
                || !ScopeEqualsFixture(initiationScope, effectContext.Scope))
            {
                return null;
            }
            initiationTermsText = CanonicalTermsText(initiationTerms);
        }
        catch (JsonException)
        {
            return null;
        }
        try
        {
            using var frameDoc = JsonDocument.Parse(intakeBytes);
            var frame = frameDoc.RootElement;
            if (!frame.TryGetProperty("evidence", out var evidence)
                || evidence.ValueKind != JsonValueKind.Object
                || !evidence.TryGetProperty("intent", out var intentToken)
                || intentToken.ValueKind != JsonValueKind.String)
            {
                return null;
            }
            using var intentPayload = ParseIntentPayloadForTest(intentToken.GetString()!);
            if (intentPayload is null)
            {
                return null;
            }
            var payload = intentPayload.RootElement;
            if (!payload.TryGetProperty("attempt", out var attempt)
                || attempt.ValueKind != JsonValueKind.Object
                || !payload.TryGetProperty("terms", out var intentTerms)
                || intentTerms.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
            if (!attempt.TryGetProperty("issuedAt", out var signedIssuedAt)
                || signedIssuedAt.ValueKind != JsonValueKind.Number
                || !attempt.TryGetProperty("expiresAt", out var signedExpiresAt)
                || signedExpiresAt.ValueKind != JsonValueKind.Number)
            {
                return null;
            }
            long originalStartMs;
            long originalEndMs;
            try
            {
                originalStartMs = checked(signedIssuedAt.GetInt64() * 1000L);
                originalEndMs = checked(signedExpiresAt.GetInt64() * 1000L);
            }
            catch (OverflowException)
            {
                return null;
            }
            if (originalEndMs <= originalStartMs)
            {
                return null;
            }
            if (!attempt.TryGetProperty("operationId", out var opId)
                || opId.ValueKind != JsonValueKind.String
                || !string.Equals(opId.GetString(), held.OperationId, StringComparison.Ordinal)
                || !string.Equals(opId.GetString(), effectContext.OperationId, StringComparison.Ordinal)
                || !attempt.TryGetProperty("requestId", out var reqId)
                || reqId.ValueKind != JsonValueKind.String
                || !string.Equals(reqId.GetString(), held.RequestId, StringComparison.Ordinal)
                || !string.Equals(reqId.GetString(), effectContext.RequestId, StringComparison.Ordinal)
                || !attempt.TryGetProperty("revision", out var rev)
                || rev.ValueKind != JsonValueKind.Number
                || rev.GetInt32() != held.Revision
                || rev.GetInt32() != effectContext.Revision
                || !attempt.TryGetProperty("scope", out var attemptScope)
                || attemptScope.ValueKind != JsonValueKind.Object
                || !ScopeEqualsFixture(attemptScope, held.Scope)
                || !ScopeEqualsFixture(attemptScope, effectContext.Scope))
            {
                return null;
            }
            long amount, fee, total;
            int destinationRevision;
            string currency;
            try
            {
                amount = intentTerms.GetProperty("amount").GetInt64();
                fee = intentTerms.GetProperty("fee").GetInt64();
                total = intentTerms.GetProperty("total").GetInt64();
                destinationRevision = intentTerms.GetProperty("destinationRevision").GetInt32();
                currency = intentTerms.GetProperty("currency").GetString()!;
            }
            catch
            {
                return null;
            }
            if (!string.Equals(currency, "GBP", StringComparison.Ordinal)
                || amount < 1 || total < 1 || total != checked(amount + fee))
            {
                return null;
            }
            if (!TermsEqual(intentTerms, held.Terms)
                || !TermsEqual(intentTerms, effectContext.Terms))
            {
                return null;
            }
            if (!string.Equals(initiationTermsText, CanonicalTermsText(intentTerms), StringComparison.Ordinal))
            {
                return null;
            }
            return new AcceptedTerms(
                new FixtureTerms(
                    intentTerms.GetProperty("requesterLabel").GetString()!,
                    intentTerms.GetProperty("beneficiaryLabel").GetString()!,
                    intentTerms.GetProperty("sourceId").GetString()!,
                    intentTerms.GetProperty("destinationId").GetString()!,
                    intentTerms.GetProperty("reference").GetString()!,
                    destinationRevision,
                    intentTerms.GetProperty("action").GetString()!,
                    intentTerms.GetProperty("execution").GetString()!,
                    currency,
                    amount,
                    fee,
                    total),
                originalStartMs,
                originalEndMs);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string CanonicalTermsText(JsonElement terms)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            WriteOrdinal(w, terms);
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static JsonDocument? ParseIntentPayloadForTest(string token)
    {
        var parts = token.Split('.');
        if (parts.Length != 3)
        {
            return null;
        }
        var padded = parts[1].Replace('-', '+').Replace('_', '/');
        padded += new string('=', (4 - padded.Length % 4) % 4);
        try
        {
            return JsonDocument.Parse(Convert.FromBase64String(padded));
        }
        catch
        {
            return null;
        }
    }

    private static byte[] CanonicalizeExact(byte[] bytes)
    {
        using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 16 });
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            WriteOrdinal(w, doc.RootElement);
        }

        var canonical = ms.ToArray();
        if (!canonical.AsSpan().SequenceEqual(bytes))
        {
            throw new InvalidOperationException("noncanonical");
        }

        return canonical;
    }

    private static void WriteOrdinal(Utf8JsonWriter w, JsonElement el)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.Object:
                w.WriteStartObject();
                var props = new List<JsonProperty>();
                foreach (var p in el.EnumerateObject()) props.Add(p);
                props.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
                foreach (var p in props)
                {
                    w.WritePropertyName(p.Name);
                    WriteOrdinal(w, p.Value);
                }

                w.WriteEndObject();
                break;
            case JsonValueKind.Array:
                w.WriteStartArray();
                foreach (var item in el.EnumerateArray()) WriteOrdinal(w, item);
                w.WriteEndArray();
                break;
            case JsonValueKind.String:
                w.WriteStringValue(el.GetString());
                break;
            case JsonValueKind.Number:
                if (el.TryGetInt64(out var n)) w.WriteNumberValue(n);
                else w.WriteRawValue(el.GetRawText());
                break;
            case JsonValueKind.True: w.WriteBooleanValue(true); break;
            case JsonValueKind.False: w.WriteBooleanValue(false); break;
            case JsonValueKind.Null: w.WriteNullValue(); break;
            default: throw new InvalidOperationException("unexpected");
        }
    }

    private static bool ScopeEqualsFixture(JsonElement scope, FixtureScope expected)
    {
        try
        {
            return string.Equals(scope.GetProperty("environment").GetString(), expected.Environment, StringComparison.Ordinal)
                && string.Equals(scope.GetProperty("bankId").GetString(), expected.BankId, StringComparison.Ordinal)
                && string.Equals(scope.GetProperty("resolverId").GetString(), expected.ResolverId, StringComparison.Ordinal)
                && string.Equals(scope.GetProperty("tenantId").GetString(), expected.TenantId, StringComparison.Ordinal)
                && string.Equals(scope.GetProperty("subjectId").GetString(), expected.SubjectId, StringComparison.Ordinal)
                && string.Equals(scope.GetProperty("registrationId").GetString(), expected.RegistrationId, StringComparison.Ordinal)
                && string.Equals(scope.GetProperty("bankOrigin").GetString(), expected.BankOrigin, StringComparison.Ordinal)
                && string.Equals(scope.GetProperty("resolverOrigin").GetString(), expected.ResolverOrigin, StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private static bool BytesEqualBase64(string storedBase64, byte[] bytes)
    {
        try
        {
            return Convert.FromBase64String(storedBase64).AsSpan().SequenceEqual(bytes);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Dedicated current relay grant: distinct purpose
    /// ohpp.pc1.relay-intake, provisioned relay principal, exact scoped
    /// request resource, full Scope, and validity covering the trusted
    /// acceptance clock. Receipt signing grant is NOT a relay grant.</summary>
    private static bool HasCurrentRelayGrant(FixtureContext held, AuthenticatedIdentity caller)
    {
        foreach (var grant in held.Grants)
        {
            if (!string.Equals(grant.Purpose, "ohpp.pc1.relay-intake", StringComparison.Ordinal))
            {
                continue;
            }

            if (grant.Scope != held.Scope)
            {
                continue;
            }

            if (!string.Equals(grant.ResourceId, held.RequestId, StringComparison.Ordinal))
            {
                continue;
            }

            if (grant.Scope != caller.Scope)
            {
                continue;
            }

            // Real principal: the caller identity must name the provisioned
            // relay principal and kid. Same-scope unknown principal refuses.
            if (!string.Equals(caller.Principal, grant.Kid, StringComparison.Ordinal)
                || !string.Equals(caller.Principal, "relay-resolver", StringComparison.Ordinal))
            {
                continue;
            }

            if (!string.Equals(grant.Issuer, "test-resolver", StringComparison.Ordinal)
                || !string.Equals(grant.Kid, "relay-resolver", StringComparison.Ordinal))
            {
                continue;
            }

            if (grant.CurrentLoMs > grant.CurrentHiMs || grant.OriginalLoMs > grant.OriginalHiMs)
            {
                continue;
            }

            if (held.Time is null || !held.Time.BankEvents.TryGetValue("acceptance", out var acceptance))
            {
                continue;
            }

            if (acceptance.LoMs < grant.CurrentLoMs || acceptance.HiMs > grant.CurrentHiMs)
            {
                continue;
            }

            return true;
        }

        return false;
    }

    /// <summary>Principal-checked cancel/read grant comparison against
    /// the held authority (issuer/kid/resource/scope/current time).</summary>
    private static bool GrantAuthorizes(FixtureContext held, AuthenticatedIdentity caller, string purpose, string kid, string issuer)
    {
        foreach (var grant in held.Grants)
        {
            if (!string.Equals(grant.Purpose, purpose, StringComparison.Ordinal))
            {
                continue;
            }

            if (grant.Scope != held.Scope || grant.Scope != caller.Scope)
            {
                continue;
            }

            if (!string.Equals(grant.ResourceId, held.OperationId, StringComparison.Ordinal))
            {
                continue;
            }

            if (!string.Equals(caller.Principal, kid, StringComparison.Ordinal)
                || !string.Equals(caller.Principal, grant.Kid, StringComparison.Ordinal))
            {
                continue;
            }

            if (!string.Equals(grant.Issuer, issuer, StringComparison.Ordinal)
                || !string.Equals(grant.Kid, kid, StringComparison.Ordinal))
            {
                continue;
            }

            if (grant.CurrentLoMs > grant.CurrentHiMs || grant.OriginalLoMs > grant.OriginalHiMs)
            {
                continue;
            }

            if (held.Time is null || !held.Time.BankEvents.TryGetValue("effect", out var effect))
            {
                continue;
            }

            if (effect.LoMs < grant.CurrentLoMs || effect.HiMs > grant.CurrentHiMs)
            {
                continue;
            }

            return true;
        }

        return false;
    }

    /// <summary>R2 twin-grant check for cancel: a separately scoped,
    /// independently held outcome-read grant bound to the same canceller
    /// principal. Reuses the same held-grant comparison as ReadOutcome
    /// (scope, operation resource, issuer/kid, current window against the
    /// trusted effect clock) with the canceller instead of the
    /// ledger-owner reader. No global role exception: the outcome-read
    /// purpose must be present and scoped to this operation.</summary>
    private static bool HasScopedOutcomeReadForCanceller(FixtureContext held, AuthenticatedIdentity canceller) =>
        GrantAuthorizes(held, canceller, "ohpp.pc1.outcome-read", "cancel-officer", "test-bank");

    /// <summary>Intake with an explicit preauthenticated relay identity
    /// (6R: FixtureContext overloads removed; no fabricated principal).</summary>
    public GateAcceptResult AcceptEvidence(byte[] intakeBytes, AuthenticatedIdentity relayIdentity)
    {
        return AcceptEvidenceCore(intakeBytes, relayIdentity);
    }

    private GateAcceptResult AcceptEvidenceCore(byte[] intakeBytes, AuthenticatedIdentity caller)
    {
        using var writerScope = EnterWriter();
        if (ContinuityFailed)
        {
            return new GateAcceptResult("invalid", string.Empty);
        }

        if (intakeBytes is null || intakeBytes.Length == 0)
        {
            return new GateAcceptResult("invalid", string.Empty);
        }

        // Route grant BEFORE request existence: current relay-intake grant
        // held independently by _context (never caller-authoritative). The
        // caller may identify the scoped relay principal only.
        if (!HasCurrentRelayGrant(_context, caller))
        {
            return new GateAcceptResult("invalid", string.Empty);
        }

        // First new intake vs exact read: persisted operation must exist
        // and match the independently pinned initiation context.
        var read = _store.Read();
        if (read.Status != LedgerReadStatus.Found || read.Snapshot?.Gate is null)
        {
            return new GateAcceptResult("invalid", string.Empty);
        }

        var gateState = read.Snapshot.Gate;
        if (string.IsNullOrWhiteSpace(gateState.InitiationBytes))
        {
            return new GateAcceptResult("invalid", string.Empty);
        }

        // Verify the new frame only against held authority (_context).
        // Caller input never alters verification facts, counter, or scope.
        _ = caller;
        if (read.Status == LedgerReadStatus.Found && read.Snapshot?.Gate is { AcceptanceId: var savedId } gate0
            && !string.IsNullOrWhiteSpace(savedId))
        {
            if (BytesEqualBase64(gate0.IntakeBytes, intakeBytes))
            {
                return new GateAcceptResult("accepted", savedId);
            }

            // Changed original conflicts only when independently authenticated.
            var appraisal = StrictEvidenceVerifier.Verify(intakeBytes, _context);
            if (appraisal == StrictAppraisal.Affirmative)
            {
                return new GateAcceptResult("conflict", savedId);
            }

            // Invalid changed originals never expose the saved id.
            return new GateAcceptResult("invalid", string.Empty);
        }

        // R1 / R-06 order 3: no saved acceptance and authoritatively
        // terminal. After common framing/dispatch only (with the held
        // selection), a dispatchable first delivery is not-current before
        // any cryptographic or context verdict. Malformed framing stays
        // invalid and well-framed unknown versions stay unsupported;
        // neither is disguised as not-current. No commit, counter,
        // challenge or signer action happens on this path.
        var isTerminal = !string.IsNullOrWhiteSpace(gateState.TerminalMarker)
            && !string.IsNullOrWhiteSpace(gateState.OutcomeToken);
        if (isTerminal)
        {
            var framing = StrictEvidenceVerifier.ClassifyCommonFraming(intakeBytes, _context);
            if (framing == FramingResult.Invalid)
            {
                return new GateAcceptResult("invalid", string.Empty);
            }

            if (framing == FramingResult.Unsupported)
            {
                return new GateAcceptResult("unsupported", string.Empty);
            }

            // Dispatchable is a framing result only, never an appraisal.
            return new GateAcceptResult("not-current", string.Empty);
        }

        // Genuine new intake: only Affirmative persists.
        var verdict = StrictEvidenceVerifier.Verify(intakeBytes, _context);
        if (verdict == StrictAppraisal.Invalid)
        {
            return new GateAcceptResult("invalid", string.Empty);
        }

        if (verdict == StrictAppraisal.Unsupported)
        {
            return new GateAcceptResult("unsupported", string.Empty);
        }

        if (verdict != StrictAppraisal.Affirmative)
        {
            return new GateAcceptResult("indeterminate", string.Empty);
        }

        if (!StrictEvidenceVerifier.ExtractNativeCounterForTest(intakeBytes, out var nativeCounter))
        {
            return new GateAcceptResult("invalid", string.Empty);
        }

        var acceptanceId = "fixture-acceptance-event";
        var intakeBase64 = Convert.ToBase64String(intakeBytes);
        var prior = read.Snapshot?.Gate?.PriorCounter ?? _context.PriorPaymentCounter;
        var initiationBase64 = read.Snapshot?.Gate?.InitiationBytes ?? string.Empty;
        // Original first-arrival/acceptance clocks+orders are captured
        // once from the held clocks and never refreshed on retry.
        if (_context.Time is null
            || !_context.Time.BankEvents.TryGetValue("intake", out var firstArrival)
            || !_context.Time.BankEvents.TryGetValue("acceptance", out var acceptanceClock))
        {
            return new GateAcceptResult("indeterminate", string.Empty);
        }

        var firstArrivalLo = firstArrival.LoMs;
        var firstArrivalHi = firstArrival.HiMs;
        var acceptanceLo = acceptanceClock.LoMs;
        var acceptanceHi = acceptanceClock.HiMs;
        var existingGate = read.Snapshot?.Gate;
        if (existingGate is not null && existingGate.FirstArrivalLoMs != 0)
        {
            firstArrivalLo = existingGate.FirstArrivalLoMs;
            firstArrivalHi = existingGate.FirstArrivalHiMs;
            acceptanceLo = existingGate.AcceptanceLoMs;
            acceptanceHi = existingGate.AcceptanceHiMs;
        }

        var balance = read.Snapshot?.AvailableMinor ?? 10000;
        var gate = new GateSnapshot(
            initiationBase64,
            intakeBase64,
            acceptanceId,
            nativeCounter,
            prior,
            false,
            read.Snapshot?.Gate?.DebitCount ?? 0,
            read.Snapshot?.Gate?.TerminalMarker,
            read.Snapshot?.Gate?.OutcomeToken,
            existingGate?.EvidenceRecordBytes ?? string.Empty,
            existingGate?.CustodyReplayBytes ?? string.Empty,
            existingGate?.CustodyAuthorizationBytes ?? string.Empty,
            existingGate?.CustodyEnrollmentBytes ?? string.Empty,
            firstArrivalLo,
            firstArrivalHi,
            acceptanceLo,
            acceptanceHi,
            existingGate?.FirstArrivalOrder ?? 18,
            existingGate?.AcceptanceOrder ?? 19,
            existingGate?.ContextIntakeBytes ?? string.Empty,
            existingGate?.ContextEffectBytes ?? string.Empty);
        {
            byte[] intakeFrameBytes = intakeBytes;
            using var parsed = JsonDocument.Parse(intakeFrameBytes);
            var frameEl = parsed.RootElement;
            var enrollBytes = _context.StoredEnrollmentRecordCanonical;
            if (enrollBytes is null || enrollBytes.Length == 0)
            {
                return new GateAcceptResult("invalid", string.Empty);
            }

            var enrollDigest = FrozenFixture.Commitment("ohpp.pc1.record.enrollment", enrollBytes);
            // S3A custody boundary: missing/malformed policy originals
            // refuse as invalid, never an escaping exception.
            TypedContextDigest ctx;
            try
            {
                ctx = BuildTypedContextDigest(_context, gate, frameEl, "intake", balance);
            }
            catch (InvalidOperationException)
            {
                return new GateAcceptResult("invalid", string.Empty);
            }
            var replay = BuildIntakeReplay(_context, gate, frameEl.GetProperty("evidence"), ctx.Digest, enrollDigest);
            var evidenceDigest = FrozenFixture.Commitment("ohpp.pc1.evidence", Encoding.UTF8.GetBytes(frameEl.GetProperty("evidence").GetRawText()));
            var replayDigest = FrozenFixture.Commitment("ohpp.pc1.record.replay", Encoding.UTF8.GetBytes(replay));
            Dictionary<string, object>? BuildEvent()
            {
                var evt = new Dictionary<string, object>
                {
                    ["evidenceDigest"] = evidenceDigest,
                    ["id"] = string.Empty,
                    ["kind"] = string.Empty,
                    ["operationId"] = _context.OperationId,
                    ["order"] = 0L,
                    ["requestId"] = _context.RequestId,
                    ["revision"] = _context.Revision,
                    ["scope"] = ScopeDictionary(_context.Scope),
                    ["v"] = 1,
                };
                return evt;
            }

            var firstArrivalClock = new Dictionary<string, object> { ["hi"] = gate.FirstArrivalHiMs, ["lo"] = gate.FirstArrivalLoMs, ["sourceId"] = firstArrival.SourceId };
            var acceptanceClockDict = new Dictionary<string, object> { ["hi"] = gate.AcceptanceHiMs, ["lo"] = gate.AcceptanceLoMs, ["sourceId"] = acceptanceClock.SourceId };
            var firstArrivalEvent = BuildEvent()!;
            firstArrivalEvent["clock"] = firstArrivalClock;
            firstArrivalEvent["id"] = "fixture-first-arrival";
            firstArrivalEvent["kind"] = "first-arrival";
            firstArrivalEvent["order"] = gate.FirstArrivalOrder;
            firstArrivalEvent["relayId"] = caller.Principal;
            var firstArrivalBytes = ToJcsOrdinal(firstArrivalEvent);
            var firstArrivalDigest = FrozenFixture.Commitment("ohpp.pc1.record.first-arrival", Encoding.UTF8.GetBytes(firstArrivalBytes));
            var acceptanceEvent = BuildEvent()!;
            acceptanceEvent["arrival"] = new Dictionary<string, object> { ["digest"] = firstArrivalDigest, ["id"] = "fixture-first-arrival" };
            acceptanceEvent["clock"] = acceptanceClockDict;
            acceptanceEvent["id"] = "fixture-acceptance-event";
            acceptanceEvent["kind"] = "acceptance";
            acceptanceEvent["order"] = gate.AcceptanceOrder;
            acceptanceEvent["replay"] = new Dictionary<string, object> { ["digest"] = replayDigest, ["id"] = "fixture-acceptance" };
            var acceptanceBytes = ToJcsOrdinal(acceptanceEvent);
            gate = gate with
            {
                CustodyEnrollmentBytes = Convert.ToBase64String(enrollBytes),
                CustodyReplayBytes = Convert.ToBase64String(Encoding.UTF8.GetBytes(replay)),
                ContextIntakeBytes = Convert.ToBase64String(ctx.Bytes),
                SnapshotEnvelopeBytes = Convert.ToBase64String(BuildTypedContextDigest(_context, gate, frameEl, "intake", balance, acceptanceBytes, firstArrivalBytes).Snapshots),
            };
        }
        // T2B1: staged intake must pass the same independent historical
        // gate before commit; return invalid when false.
        {
            try
            {
                if (string.IsNullOrWhiteSpace(gate.SnapshotEnvelopeBytes))
                    return new GateAcceptResult("invalid", string.Empty);
                var stagedBytes = DecodeB64Bounded(gate.SnapshotEnvelopeBytes);
                if (!TryParseBounded(stagedBytes, out var stagedDoc) || stagedDoc is null)
                    return new GateAcceptResult("invalid", string.Empty);
                using (stagedDoc)
                {
                    var stagedEnvelope = stagedDoc.RootElement;
                    if (!stagedEnvelope.TryGetProperty("originals", out var stagedOriginals) || stagedOriginals.ValueKind != JsonValueKind.Object)
                        return new GateAcceptResult("invalid", string.Empty);
                    if (!stagedOriginals.TryGetProperty("status", out var stagedStatusProp) || stagedStatusProp.ValueKind != JsonValueKind.String)
                        return new GateAcceptResult("invalid", string.Empty);
                    byte[] stagedStatusBytes;
                    try { stagedStatusBytes = Convert.FromBase64String(stagedStatusProp.GetString()!); }
                    catch { return new GateAcceptResult("invalid", string.Empty); }
                    var stagedExpected = FrozenFixture.Load().IndependentContext();
                    if (stagedExpected.Scope != _context.Scope
                        || !string.Equals(stagedExpected.OperationId, _context.OperationId, StringComparison.Ordinal)
                        || !string.Equals(stagedExpected.RequestId, _context.RequestId, StringComparison.Ordinal)
                        || stagedExpected.Revision != _context.Revision
                        || stagedExpected.AcceptanceOrder != gate.AcceptanceOrder)
                    {
                        return new GateAcceptResult("invalid", string.Empty);
                    }
                    if (!HistoricalStatusMatches(stagedEnvelope, stagedExpected, stagedStatusBytes))
                    {
                        return new GateAcceptResult("invalid", string.Empty);
                    }
                    // Q2: exact accepted source package captured at acceptance
                    // from the held acceptance context (after Affirmative
                    // appraisal), never rebuilt at post time from a later
                    // current context. Build/assignment lives inside this
                    // staged try so a missing source refuses as invalid
                    // (never escapes) before the byte-exact check below.
                    gate = gate with
                    {
                        SourceOriginalsBytes = Convert.ToBase64String(Encoding.UTF8.GetBytes(BuildSourceOriginalsEnvelope(_context))),
                    };

                    // Q2: staged accepted package must be byte-exact to the
                    // independently expected envelope. Builder throw is
                    // caught by the outer catch and blocks acceptance.
                    if (string.IsNullOrWhiteSpace(gate.SourceOriginalsBytes)
                        || !BytesEqualBase64(gate.SourceOriginalsBytes, Encoding.UTF8.GetBytes(BuildSourceOriginalsEnvelope(stagedExpected))))
                    {
                        return new GateAcceptResult("invalid", string.Empty);
                    }
                }
            }
            catch
            {
                return new GateAcceptResult("invalid", string.Empty);
            }
        }
        var expected = new LedgerCommitExpectation(_store.Generation, read.Checkpoint);
        var snap = new LedgerSnapshot(
            _context.OperationId, _context.RequestId, _context.Revision, "GBP", balance,
            intakeBase64, new LedgerEvent("acceptance", "accept", 0, balance, intakeBase64, string.Empty), gate);
        var result = _store.Commit(expected, snap);
        if (result.Status != LedgerCommitStatus.Committed)
        {
            // CAS loser: retry lookup against the new version and return
            // it; never fabricate a new outcome.
            var retry = _store.Read();
            if (retry.Status == LedgerReadStatus.Found && retry.Snapshot?.Gate is { AcceptanceId: var winnerId } winner
                && !string.IsNullOrWhiteSpace(winnerId)
                && BytesEqualBase64(winner.IntakeBytes, intakeBytes))
            {
                return new GateAcceptResult("accepted", winnerId);
            }

            return new GateAcceptResult("rejected", string.Empty);
        }

        return new GateAcceptResult("accepted", acceptanceId);
    }

    /// <summary>Step 6G: separate scoped held cancel under the same
    /// point-of-effect writer gate. Requires the held current cancel grant
    /// (ohpp.pc1.cancel, cancel-officer, exact operation, provable clock).
    /// Persists exact signed terminal negative (v5: reason authorized-cancel,
    /// no posted/evidence fields), one terminal marker, preserves any
    /// acceptance/counter. If post already won, returns the exact posted
    /// token with no reversal or re-sign.</summary>
    public GateCancelResult Cancel(string operationId, AuthenticatedIdentity canceller)
    {
        using var writerScope = EnterWriter();
        if (ContinuityFailed)
        {
            return new GateCancelResult("invalid", string.Empty);
        }
        // R2 (QA finding 4): BOTH independently held, scoped cancel AND
        // outcome-read grants, bound to the same canceller principal,
        // must verify before any existence, token, or write. The prior
        // cancel-only check let a caller with a cancel grant but no
        // separate read grant reveal or commit the terminal outcome.
        if (!GrantAuthorizes(_context, canceller, "ohpp.pc1.cancel", "cancel-officer", "test-bank")
            || !HasScopedOutcomeReadForCanceller(_context, canceller))
        {
            return new GateCancelResult("invalid", string.Empty);
        }

        if (!string.Equals(operationId, _context.OperationId, StringComparison.Ordinal))
        {
            return new GateCancelResult("invalid", string.Empty);
        }

        var read = _store.Read();
        if (read.Status != LedgerReadStatus.Found || read.Snapshot?.Gate is null)
        {
            // Recorded before-attempt revision-1 may still cancel via init.
            if (read.Status != LedgerReadStatus.Found)
            {
                return new GateCancelResult("invalid", string.Empty);
            }
        }

        var gateState = read.Snapshot!.Gate!;
        // Post already won: byte-exact outcome, no reversal/re-sign.
        if (!string.IsNullOrWhiteSpace(gateState.TerminalMarker) && !string.IsNullOrWhiteSpace(gateState.OutcomeToken)
            && gateState.TerminalMarker.IndexOf("posted") >= 0)
        {
            return new GateCancelResult("posted", gateState.OutcomeToken!);
        }

        if (!string.IsNullOrWhiteSpace(gateState.TerminalMarker) && !string.IsNullOrWhiteSpace(gateState.OutcomeToken))
        {
            return new GateCancelResult("cancelled", gateState.OutcomeToken!);
        }

        if (!HasNewTransitionSigningGrant() || _signer is null) return new GateCancelResult("invalid", string.Empty);
        var outcomeToken = SignNegativeBankOutcome(gateState);
        var marker = "cancelled:" + _context.OperationId + ":" + _context.Revision + ":fixture-cancel-terminal";
        var updatedGate = gateState with
        {
            TerminalMarker = marker,
            OutcomeToken = outcomeToken,
            EvidenceRecordBytes = gateState.EvidenceRecordBytes,
        };
        var expected = new LedgerCommitExpectation(_store.Generation, read.Checkpoint);
        var snap = new LedgerSnapshot(
            _context.OperationId, _context.RequestId, _context.Revision, "GBP", read.Snapshot.AvailableMinor,
            gateState.InitiationBytes, new LedgerEvent("cancel", "cancel", 0, read.Snapshot.AvailableMinor, outcomeToken, string.Empty), updatedGate);
        var result = _store.Commit(expected, snap);
        if (result.Status != LedgerCommitStatus.Committed)
        {
            // CAS loser: return the winner's exact terminal token.
            var retry = _store.Read();
            if (retry.Status == LedgerReadStatus.Found && retry.Snapshot?.Gate is { OutcomeToken: var winnerToken } terminal
                && !string.IsNullOrWhiteSpace(winnerToken))
            {
                var wasPosted = terminal.TerminalMarker is not null && terminal.TerminalMarker.IndexOf("posted") >= 0;
                return new GateCancelResult(wasPosted ? "posted" : "cancelled", winnerToken!);
            }

            return new GateCancelResult("rejected", string.Empty);
        }

        return new GateCancelResult("cancelled", outcomeToken);
    }

    private static bool HasHeldCancelGrant(FixtureContext held, FixtureContext caller)
    {
        foreach (var grant in held.Grants)
        {
            if (!string.Equals(grant.Purpose, "ohpp.pc1.cancel", StringComparison.Ordinal))
            {
                continue;
            }

            if (grant.Scope != held.Scope || grant.Scope != caller.Scope)
            {
                continue;
            }

            if (!string.Equals(grant.ResourceId, held.OperationId, StringComparison.Ordinal))
            {
                continue;
            }

            if (!string.Equals(grant.Issuer, "test-bank", StringComparison.Ordinal)
                || !string.Equals(grant.Kid, "cancel-officer", StringComparison.Ordinal))
            {
                continue;
            }

            if (grant.CurrentLoMs > grant.CurrentHiMs || grant.OriginalLoMs > grant.OriginalHiMs)
            {
                continue;
            }

            if (held.Time is null || !held.Time.BankEvents.TryGetValue("effect", out var effect))
            {
                continue;
            }

            if (effect.LoMs < grant.CurrentLoMs || effect.HiMs > grant.CurrentHiMs)
            {
                continue;
            }

            return true;
        }

        return false;
    }

    private string SignNegativeBankOutcome(GateSnapshot gate)
    {
        var initiationDigest = FrozenFixture.Commitment(
            "ohpp.pc1.initiation",
            Convert.FromBase64String(gate.InitiationBytes));
        var effect = GetEffectInterval();
        var effectiveAt = effect.LoMs / 1000;
        var scope = new Dictionary<string, string>
        {
            ["bankId"] = _context.Scope.BankId,
            ["bankOrigin"] = _context.Scope.BankOrigin,
            ["environment"] = _context.Scope.Environment,
            ["registrationId"] = _context.Scope.RegistrationId,
            ["resolverId"] = _context.Scope.ResolverId,
            ["resolverOrigin"] = _context.Scope.ResolverOrigin,
            ["subjectId"] = _context.Scope.SubjectId,
            ["tenantId"] = _context.Scope.TenantId,
        };
        var payload = new Dictionary<string, object>
        {
            ["effective"] = new Dictionary<string, object>
            {
                ["hi"] = effect.HiMs,
                ["lo"] = effect.LoMs,
                ["sourceId"] = effect.SourceId,
            },
            ["effectiveAt"] = effectiveAt,
            ["initiationDigest"] = initiationDigest,
            ["operationId"] = _context.OperationId,
            ["order"] = 21,
            ["outcome"] = "cancelled",
            ["reason"] = "authorized-cancel",
            ["receiptId"] = "fixture-cancelled-receipt",
            ["revision"] = _context.Revision,
            ["scope"] = scope,
            ["transitionId"] = "fixture-cancel-terminal",
            ["v"] = 1,
        };
        var body = ToJcsOrdinal(payload);
        return _signer!.Sign(body, 0);
    }


    private const int MaxCustodyBytes = 262144;

    private static byte[] DecodeB64Bounded(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored)) return Array.Empty<byte>();
        try
        {
            var b = Convert.FromBase64String(stored);
            if (b.Length > MaxCustodyBytes) return Array.Empty<byte>();
            return b;
        }
        catch { return Array.Empty<byte>(); }
    }

    private static bool TryParseBounded(byte[] bytes, out JsonDocument? doc)
    {
        doc = null;
        if (bytes.Length == 0 || bytes.Length > MaxCustodyBytes) return false;
        try
        {
            doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 16 });
            return true;
        }
        catch { return false; }
    }

    private static bool TryGetString(JsonElement el, string name, out string value)
    {
        value = string.Empty;
        if (el.ValueKind != JsonValueKind.Object) return false;
        if (!el.TryGetProperty(name, out var p) || p.ValueKind != JsonValueKind.String) return false;
        value = p.GetString() ?? string.Empty;
        return true;
    }

    private static bool TryGetInt(JsonElement el, string name, out long value)
    {
        value = 0;
        if (el.ValueKind != JsonValueKind.Object) return false;
        if (!el.TryGetProperty(name, out var p)) return false;
        try { value = p.GetInt64(); return true; } catch { return false; }
    }

    private static bool TryGetClock(JsonElement el, string name, out long lo, out long hi, out string source)
    {
        lo = 0; hi = 0; source = string.Empty;
        if (el.ValueKind != JsonValueKind.Object) return false;
        if (!el.TryGetProperty(name, out var c) || c.ValueKind != JsonValueKind.Object) return false;
        if (!TryGetInt(c, "lo", out lo) || !TryGetInt(c, "hi", out hi)) return false;
        if (!TryGetString(c, "sourceId", out source)) return false;
        return true;
    }

    // T2B1 independent historical comparison: compare saved envelope
    // status bytes, canonical readSet, exact originals, and expected
    // sourceInputs keys against independently regenerated expected values
    // built from the frozen appendix context. Uses JsonSerializer
    // round-trip + existing ToJcsString canonicalization; never
    // reserializes actual originals. No claim of complete
    // selection/grant proof.
    private static bool HistoricalStatusMatches(JsonElement envelope, FixtureContext expected, byte[] savedStatusBytes)
    {
        try
        {
            if (envelope.ValueKind != JsonValueKind.Object) return false;
            if (!envelope.TryGetProperty("readSet", out var savedReadSet) || savedReadSet.ValueKind != JsonValueKind.Object) return false;
            if (!envelope.TryGetProperty("readSetOriginals", out var savedOriginals) || savedOriginals.ValueKind != JsonValueKind.Object) return false;
            if (!envelope.TryGetProperty("sourceInputs", out var savedSourceInputs) || savedSourceInputs.ValueKind != JsonValueKind.Object) return false;
            if (!envelope.TryGetProperty("originals", out var savedCtxOriginals) || savedCtxOriginals.ValueKind != JsonValueKind.Object) return false;
            if (!savedCtxOriginals.TryGetProperty("status", out var savedStatusProp) || savedStatusProp.ValueKind != JsonValueKind.String) return false;
            // Exact status bytes: saved envelope status original must equal savedStatusBytes, and expected built status must equal it.
            byte[] envelopeStatusBytes;
            try { envelopeStatusBytes = Convert.FromBase64String(savedStatusProp.GetString()!); } catch { return false; }
            if (!envelopeStatusBytes.AsSpan().SequenceEqual(savedStatusBytes)) return false;
            var statusWithReadSet = BuildStatusCanonical(expected, "intake");
            if (!statusWithReadSet.Bytes.AsSpan().SequenceEqual(savedStatusBytes)) return false;
            // Canonical readSet comparison via serializer round-trip.
            var expectedReadSetEl = JsonSerializer.SerializeToElement(statusWithReadSet.ReadSetEnvelope);
            if (!string.Equals(ToJcsString(savedReadSet), ToJcsString(expectedReadSetEl), StringComparison.Ordinal)) return false;
            // Exact readSetOriginals dictionary: expected originals by id -> base64.
            var expectedOriginalsDict = statusWithReadSet.OriginalsById.ToDictionary(kv => kv.Key, kv => Convert.ToBase64String(kv.Value), StringComparer.Ordinal);
            var expectedOriginalsEl = JsonSerializer.SerializeToElement(expectedOriginalsDict);
            if (!string.Equals(ToJcsString(savedOriginals), ToJcsString(expectedOriginalsEl), StringComparison.Ordinal)) return false;
            // Expected source keys from BuildSourceInputs(expected,"intake",null,status).
            var expectedSourceInputs = BuildSourceInputs(expected, "intake", null, statusWithReadSet);
            string[] keys = { "bankHistoryPrefix", "bankHistoryPrefixOriginals", "providerHistoryPrefix", "providerHistoryPrefixOriginals", "trustedClocks", "eventClock", "eventId", "eventOrder", "scope", "pinnedKeys", "orderedHistoryAuthority", "grantHistory" };
            foreach (var key in keys)
            {
                if (!expectedSourceInputs.TryGetValue(key, out var expectedObj)) return false;
                var expectedEl = JsonSerializer.SerializeToElement(expectedObj);
                if (!savedSourceInputs.TryGetProperty(key, out var savedEl)) return false;
                if (!string.Equals(ToJcsString(savedEl), ToJcsString(expectedEl), StringComparison.Ordinal)) return false;
            }
            return true;
        }
        catch { return false; }
    }

    // S3 readback gap 3: bounded archival validation of the saved
    // intake readSet/sourceInputs. Pure retained-record check, no held
    // comparison of historical authority. Any missing or mismatched
    // retained record fails closed via the caller's outer catch.
    private static bool ArchiveReadSetMatches(JsonElement envelope, FixtureScope expectedScope, string savedEventId, long savedEventOrder, FixtureClockInterval savedClock, byte[] savedStatusBytes)
    {
        if (envelope.ValueKind != JsonValueKind.Object) return false;
        if (!envelope.TryGetProperty("readSet", out var readSet) || readSet.ValueKind != JsonValueKind.Object) return false;
        if (!envelope.TryGetProperty("readSetOriginals", out var originals) || originals.ValueKind != JsonValueKind.Object) return false;
        if (!envelope.TryGetProperty("sourceInputs", out var sourceInputs) || sourceInputs.ValueKind != JsonValueKind.Object) return false;
        // Saved read-set event identity + scope.
        if (!TryGetString(readSet, "eventId", out var rsId) || !string.Equals(rsId, savedEventId, StringComparison.Ordinal)) return false;
        if (!TryGetString(readSet, "eventAuthority", out var rsAuth) || !string.Equals(rsAuth, "test-bank", StringComparison.Ordinal)) return false;
        if (!TryGetInt(readSet, "eventOrder", out var rsOrder) || rsOrder != savedEventOrder) return false;
        if (!readSet.TryGetProperty("scope", out var rsScope) || !ScopeEqualsFixture(rsScope, expectedScope)) return false;
        if (!readSet.TryGetProperty("rows", out var rows) || rows.ValueKind != JsonValueKind.Array) return false;
        if (!readSet.TryGetProperty("prefix", out var prefix) || prefix.ValueKind != JsonValueKind.Array) return false;
        // Six baseline rows: five Bank observations + one provider import.
        var rowList = rows.EnumerateArray().ToArray();
        if (rowList.Length != 6) return false;
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        var bankCount = 0;
        var providerCount = 0;
        foreach (var row in rowList)
        {
            if (row.ValueKind != JsonValueKind.Object) return false;
            if (!TryGetString(row, "source", out var source)) return false;
            if (!TryGetString(row, "authorityId", out var authorityId)) return false;
            if (!TryGetString(row, "kind", out var kind)) return false;
            if (!TryGetString(row, "resourceId", out var resourceId)) return false;
            if (!TryGetInt(row, "sequence", out var sequence) || sequence <= 0) return false;
            if (!TryGetInt(row, "sourceOrder", out var sourceOrder) || sourceOrder < 0 || sourceOrder >= savedEventOrder) return false;
            if (!seenKeys.Add(source + "\n" + authorityId + "\n" + kind + "\n" + resourceId)) return false;
            if (!row.TryGetProperty("originalRef", out var originalRef) || originalRef.ValueKind != JsonValueKind.Object) return false;
            if (!TryGetString(originalRef, "id", out var refId) || string.IsNullOrWhiteSpace(refId)) return false;
            if (!TryGetString(originalRef, "digest", out var refDigest) || string.IsNullOrWhiteSpace(refDigest)) return false;
            if (!originals.TryGetProperty(refId, out var origB64) || origB64.ValueKind != JsonValueKind.String) return false;
            var b64 = origB64.GetString();
            if (string.IsNullOrWhiteSpace(b64)) return false;
            byte[] decoded;
            try { decoded = Convert.FromBase64String(b64); } catch { return false; }
            if (decoded.Length == 0 || decoded.Length > MaxCustodyBytes) return false;
            if (string.Equals(source, "bank-observation", StringComparison.Ordinal))
            {
                bankCount++;
                if (!string.Equals(authorityId, "test-bank", StringComparison.Ordinal)) return false;
                if (!string.Equals(FrozenFixture.Commitment("ohpp.pc1.record.bank-status-observation", decoded), refDigest, StringComparison.Ordinal)) return false;
                if (!TryParseBounded(decoded, out var wrapperDoc) || wrapperDoc is null) return false;
                using (wrapperDoc)
                {
                    var wrapper = wrapperDoc.RootElement;
                    if (!TryGetString(wrapper, "id", out var wrapperId) || !string.Equals(wrapperId, refId, StringComparison.Ordinal)) return false;
                    if (!TryGetInt(wrapper, "order", out var wrapperOrder) || wrapperOrder != sourceOrder) return false;
                    if (!wrapper.TryGetProperty("scope", out var wrapperScope) || !ScopeEqualsFixture(wrapperScope, expectedScope)) return false;
                    if (!wrapper.TryGetProperty("observation", out var observation) || observation.ValueKind != JsonValueKind.Object) return false;
                    if (!TryGetString(observation, "authorityId", out var obsAuth) || !string.Equals(obsAuth, authorityId, StringComparison.Ordinal)) return false;
                    if (!TryGetString(observation, "kind", out var obsKind) || !string.Equals(obsKind, kind, StringComparison.Ordinal)) return false;
                    if (!TryGetString(observation, "resourceId", out var obsRes) || !string.Equals(obsRes, resourceId, StringComparison.Ordinal)) return false;
                    if (!TryGetInt(observation, "sequence", out var obsSeq) || obsSeq != sequence) return false;
                    if (!observation.TryGetProperty("scope", out var obsScope) || !ScopeEqualsFixture(obsScope, expectedScope)) return false;
                }
            }
            else if (string.Equals(source, "provider-import", StringComparison.Ordinal))
            {
                providerCount++;
                if (!string.Equals(kind, "registration", StringComparison.Ordinal)) return false;
                if (!string.Equals(FrozenFixture.Commitment("ohpp.pc1.record.status-import", decoded), refDigest, StringComparison.Ordinal)) return false;
                if (!TryParseBounded(decoded, out var importDoc) || importDoc is null) return false;
                using (importDoc)
                {
                    var import = importDoc.RootElement;
                    if (!TryGetString(import, "id", out var importId) || !string.Equals(importId, refId, StringComparison.Ordinal)) return false;
                    if (!TryGetString(import, "authorityId", out var importAuth) || !string.Equals(importAuth, authorityId, StringComparison.Ordinal)) return false;
                    if (!TryGetString(import, "resourceId", out var importRes) || !string.Equals(importRes, resourceId, StringComparison.Ordinal)) return false;
                    if (!TryGetInt(import, "sequence", out var importSeq) || importSeq != sequence) return false;
                    if (!TryGetInt(import, "order", out var importOrder) || importOrder != sourceOrder) return false;
                    if (!TryGetString(import, "observationDigest", out var importObs) || string.IsNullOrWhiteSpace(importObs)) return false;
                    if (!TryGetClock(import, "clock", out var cLo, out var cHi, out var cSrc) || string.IsNullOrWhiteSpace(cSrc)) return false;
                    if (!import.TryGetProperty("scope", out var importScope) || !ScopeEqualsFixture(importScope, expectedScope)) return false;
                    if (!originals.TryGetProperty("provider-jws", out var jwsB64) || jwsB64.ValueKind != JsonValueKind.String) return false;
                    byte[] jwsBytes;
                    try { jwsBytes = Convert.FromBase64String(jwsB64.GetString()!); } catch { return false; }
                    if (jwsBytes.Length == 0 || jwsBytes.Length > MaxCustodyBytes) return false;
                    if (!string.Equals(FrozenFixture.Commitment("ohpp.pc1.provider-status", jwsBytes), importObs, StringComparison.Ordinal)) return false;
                    using var payloadDoc = ParseIntentPayloadForTest(Encoding.UTF8.GetString(jwsBytes));
                    if (payloadDoc is null) return false;
                    using (payloadDoc)
                    {
                        var payload = payloadDoc.RootElement;
                        if (!TryGetString(payload, "authorityId", out var pAuth) || !string.Equals(pAuth, authorityId, StringComparison.Ordinal)) return false;
                        if (!TryGetString(payload, "kind", out var pKind) || !string.Equals(pKind, kind, StringComparison.Ordinal)) return false;
                        if (!TryGetString(payload, "resourceId", out var pRes) || !string.Equals(pRes, resourceId, StringComparison.Ordinal)) return false;
                        if (!TryGetInt(payload, "sequence", out var pSeq) || pSeq != sequence) return false;
                        if (!payload.TryGetProperty("scope", out var pScope) || !ScopeEqualsFixture(pScope, expectedScope)) return false;
                    }
                }
            }
            else return false;
        }
        if (bankCount != 5 || providerCount != 1) return false;
        // Saved read-set prefix rows resolve to exact stored source bytes.
        foreach (var prefixEntry in prefix.EnumerateArray())
        {
            if (prefixEntry.ValueKind != JsonValueKind.Object) return false;
            if (!prefixEntry.TryGetProperty("originalRef", out var prefixRef) || prefixRef.ValueKind != JsonValueKind.Object) return false;
            if (!TryGetString(prefixRef, "id", out var prefixId) || string.IsNullOrWhiteSpace(prefixId)) return false;
            if (!TryGetString(prefixRef, "digest", out var prefixDigest) || string.IsNullOrWhiteSpace(prefixDigest)) return false;
            if (!TryGetInt(prefixEntry, "sequence", out var prefixSeq) || prefixSeq <= 0) return false;
            if (!TryGetInt(prefixEntry, "sourceOrder", out var prefixOrder) || prefixOrder < 0 || prefixOrder >= savedEventOrder) return false;
            if (!originals.TryGetProperty(prefixId, out var prefixB64) || prefixB64.ValueKind != JsonValueKind.String) return false;
            byte[] prefixBytes;
            try { prefixBytes = Convert.FromBase64String(prefixB64.GetString()!); } catch { return false; }
            if (prefixBytes.Length == 0 || prefixBytes.Length > MaxCustodyBytes) return false;
            if (!string.Equals(FrozenFixture.Commitment("ohpp.pc1.record.status-import", prefixBytes), prefixDigest, StringComparison.Ordinal)) return false;
            if (!TryParseBounded(prefixBytes, out var prefixDoc) || prefixDoc is null) return false;
            using (prefixDoc)
            {
                var prefixImport = prefixDoc.RootElement;
                if (!TryGetString(prefixImport, "id", out var prefixImportId) || !string.Equals(prefixImportId, prefixId, StringComparison.Ordinal)) return false;
                if (!TryGetInt(prefixImport, "order", out var prefixImportOrder) || prefixImportOrder != prefixOrder) return false;
                if (!TryGetInt(prefixImport, "sequence", out var prefixImportSeq) || prefixImportSeq != prefixSeq) return false;
                if (!prefixImport.TryGetProperty("scope", out var prefixScope) || !ScopeEqualsFixture(prefixScope, expectedScope)) return false;
            }
        }
        // Saved source inputs: event identity + clock match saved acceptance.
        if (!TryGetString(sourceInputs, "eventId", out var siId) || !string.Equals(siId, savedEventId, StringComparison.Ordinal)) return false;
        if (!TryGetInt(sourceInputs, "eventOrder", out var siOrder) || siOrder != savedEventOrder) return false;
        if (!TryGetClock(sourceInputs, "eventClock", out var eLo, out var eHi, out var eSrc)) return false;
        if (eLo != savedClock.LoMs || eHi != savedClock.HiMs || !string.Equals(eSrc, savedClock.SourceId, StringComparison.Ordinal)) return false;
        if (!sourceInputs.TryGetProperty("scope", out var siScope) || !ScopeEqualsFixture(siScope, expectedScope)) return false;
        // Original grant records + refs: nonempty, valid scope, digest
        // recomputed from the canonical retained grant object.
        if (!sourceInputs.TryGetProperty("grants", out var grants) || grants.ValueKind != JsonValueKind.Array || grants.GetArrayLength() == 0) return false;
        if (!sourceInputs.TryGetProperty("grantRefs", out var grantRefs) || grantRefs.ValueKind != JsonValueKind.Array || grantRefs.GetArrayLength() != grants.GetArrayLength()) return false;
        var refById = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var grantRef in grantRefs.EnumerateArray())
        {
            if (grantRef.ValueKind != JsonValueKind.Object) return false;
            if (!TryGetString(grantRef, "id", out var grantRefId) || string.IsNullOrWhiteSpace(grantRefId)) return false;
            if (!TryGetString(grantRef, "digest", out var grantRefDigest) || string.IsNullOrWhiteSpace(grantRefDigest)) return false;
            if (!refById.TryAdd(grantRefId, grantRefDigest)) return false;
        }
        foreach (var grant in grants.EnumerateArray())
        {
            if (grant.ValueKind != JsonValueKind.Object) return false;
            if (!TryGetString(grant, "purpose", out var gPurpose) || string.IsNullOrWhiteSpace(gPurpose)) return false;
            if (!TryGetString(grant, "issuer", out var gIssuer) || string.IsNullOrWhiteSpace(gIssuer)) return false;
            if (!TryGetString(grant, "kid", out var gKid) || string.IsNullOrWhiteSpace(gKid)) return false;
            if (!TryGetString(grant, "resourceId", out var gRes) || string.IsNullOrWhiteSpace(gRes)) return false;
            if (!grant.TryGetProperty("scope", out var gScope) || !ScopeEqualsFixture(gScope, expectedScope)) return false;
            if (!TryGetInt(grant, "currentLoMs", out var cLo2) || !TryGetInt(grant, "currentHiMs", out var cHi2) || cLo2 > cHi2) return false;
            if (!TryGetInt(grant, "originalLoMs", out var oLo2) || !TryGetInt(grant, "originalHiMs", out var oHi2) || oLo2 > oHi2) return false;
            var grantId = gPurpose + "/" + gKid + "/" + gRes;
            if (!refById.TryGetValue(grantId, out var expectedDigest)) return false;
            var grantBytes = Encoding.UTF8.GetBytes(ToJcsOrdinal(new Dictionary<string, object>
            {
                ["currentHiMs"] = cHi2,
                ["currentLoMs"] = cLo2,
                ["issuer"] = gIssuer,
                ["kid"] = gKid,
                ["originalHiMs"] = oHi2,
                ["originalLoMs"] = oLo2,
                ["purpose"] = gPurpose,
                ["resourceId"] = gRes,
                ["scope"] = new Dictionary<string, object>
                {
                    ["bankId"] = expectedScope.BankId,
                    ["bankOrigin"] = expectedScope.BankOrigin,
                    ["environment"] = expectedScope.Environment,
                    ["registrationId"] = expectedScope.RegistrationId,
                    ["resolverId"] = expectedScope.ResolverId,
                    ["resolverOrigin"] = expectedScope.ResolverOrigin,
                    ["subjectId"] = expectedScope.SubjectId,
                    ["tenantId"] = expectedScope.TenantId,
                },
            }));
            if (!string.Equals(FrozenFixture.Commitment("ohpp.pc1.record.grant", grantBytes), expectedDigest, StringComparison.Ordinal)) return false;
        }
        // Retained time/provenance/prefix not empty.
        if (!sourceInputs.TryGetProperty("pinnedKeys", out var pinned) || pinned.ValueKind != JsonValueKind.Object) return false;
        var pinnedCount = 0;
        foreach (var ignored in pinned.EnumerateObject()) { pinnedCount++; }
        if (pinnedCount == 0) return false;
        if (!sourceInputs.TryGetProperty("trustedClocks", out var trusted) || trusted.ValueKind != JsonValueKind.Object) return false;
        if (!trusted.TryGetProperty("bankEvents", out var bankEvents) || bankEvents.ValueKind != JsonValueKind.Object) return false;
        if (!trusted.TryGetProperty("resolverEvents", out var resolverEvents) || resolverEvents.ValueKind != JsonValueKind.Object) return false;
        if (bankEvents.EnumerateObject().Count() == 0 || resolverEvents.EnumerateObject().Count() == 0) return false;
        if (!sourceInputs.TryGetProperty("bankHistoryPrefix", out var bankPrefix) || bankPrefix.ValueKind != JsonValueKind.Array || bankPrefix.GetArrayLength() == 0) return false;
        if (!sourceInputs.TryGetProperty("bankHistoryPrefixOriginals", out var bankOriginals) || bankOriginals.ValueKind != JsonValueKind.Object) return false;
        if (!sourceInputs.TryGetProperty("providerHistoryPrefix", out var providerPrefix) || providerPrefix.ValueKind != JsonValueKind.Array || providerPrefix.GetArrayLength() == 0) return false;
        if (!sourceInputs.TryGetProperty("providerHistoryPrefixOriginals", out var providerOriginals) || providerOriginals.ValueKind != JsonValueKind.Object) return false;
        foreach (var bankEntry in bankPrefix.EnumerateArray())
        {
            if (!TryGetString(bankEntry, "id", out var bankId) || string.IsNullOrWhiteSpace(bankId)) return false;
            if (!TryGetString(bankEntry, "refDigest", out var bankDigest) || string.IsNullOrWhiteSpace(bankDigest)) return false;
            if (!bankOriginals.TryGetProperty(bankId, out var bankB64) || bankB64.ValueKind != JsonValueKind.String) return false;
            byte[] bankBytes;
            try { bankBytes = Convert.FromBase64String(bankB64.GetString()!); } catch { return false; }
            if (bankBytes.Length == 0 || bankBytes.Length > MaxCustodyBytes) return false;
            if (!string.Equals(FrozenFixture.Commitment("ohpp.pc1.record.bank-status-observation", bankBytes), bankDigest, StringComparison.Ordinal)) return false;
        }
        foreach (var provEntry in providerPrefix.EnumerateArray())
        {
            if (!TryGetString(provEntry, "id", out var provId) || string.IsNullOrWhiteSpace(provId)) return false;
            if (!TryGetString(provEntry, "refDigest", out var provDigest) || string.IsNullOrWhiteSpace(provDigest)) return false;
            if (!providerOriginals.TryGetProperty(provId, out var provB64) || provB64.ValueKind != JsonValueKind.String) return false;
            byte[] provBytes;
            try { provBytes = Convert.FromBase64String(provB64.GetString()!); } catch { return false; }
            if (provBytes.Length == 0 || provBytes.Length > MaxCustodyBytes) return false;
            if (!string.Equals(FrozenFixture.Commitment("ohpp.pc1.record.status-import", provBytes), provDigest, StringComparison.Ordinal)) return false;
        }
        // S3 final: exact canonical comparison of the 5 retained status
        // projection rows against the resolved read-set originals.
        // Expected observations are stored by (kind, resourceId) with
        // canonical ToJcsString text. Bank registration is archive-only
        // and is not collected here; the provider registration payload
        // from the exact JWS is the fifth entry. RegistrationImport
        // must equal the selected provider import clock. Required
        // kinds/resources come from the fixture read-set inventory;
        // sourceOrder must be positive. Fail closed on any mismatch.
        if (savedStatusBytes.Length == 0 || savedStatusBytes.Length > MaxCustodyBytes) return false;
        var required = new (string Kind, string ResourceId)[]
        {
            ("policy", "fixture-policy"),
            ("qualification", "fixture-qualification"),
            ("vendor-trust", "fixture-trust"),
            ("enrollment", "fixture-enrollment-record"),
            ("registration", "test-registration"),
        };
        var requiredBank = new HashSet<(string, string)>(required.Take(4).Select(x => (x.Kind, x.ResourceId)));
        var expectedByKey = new Dictionary<(string Kind, string ResourceId), string>();
        var selectedImportClock = (Lo: 0L, Hi: 0L, SourceId: string.Empty);
        var selectedImportFound = false;
        foreach (var row in rowList)
        {
            if (!TryGetString(row, "source", out var source) || !TryGetString(row, "kind", out var kind) || !TryGetString(row, "resourceId", out var resourceId)) return false;
            if (!TryGetInt(row, "sourceOrder", out var sourceOrder) || sourceOrder <= 0) return false;
            if (!row.TryGetProperty("originalRef", out var originalRef) || originalRef.ValueKind != JsonValueKind.Object) return false;
            if (!TryGetString(originalRef, "id", out var refId) || string.IsNullOrWhiteSpace(refId)) return false;
            if (!originals.TryGetProperty(refId, out var origB64) || origB64.ValueKind != JsonValueKind.String) return false;
            var b64 = origB64.GetString();
            if (string.IsNullOrWhiteSpace(b64)) return false;
            byte[] decoded;
            try { decoded = Convert.FromBase64String(b64); } catch { return false; }
            if (decoded.Length == 0 || decoded.Length > MaxCustodyBytes) return false;
            var key = (kind, resourceId);
            if (string.Equals(source, "bank-observation", StringComparison.Ordinal))
            {
                if (string.Equals(kind, "registration", StringComparison.Ordinal) && string.Equals(resourceId, "test-registration", StringComparison.Ordinal))
                {
                    continue;
                }
                if (!requiredBank.Contains(key)) return false;
                if (expectedByKey.ContainsKey(key)) return false;
                if (!TryParseBounded(decoded, out var wrapperDoc) || wrapperDoc is null) return false;
                using (wrapperDoc)
                {
                    if (!wrapperDoc.RootElement.TryGetProperty("observation", out var observation) || observation.ValueKind != JsonValueKind.Object) return false;
                    if (!TryGetString(observation, "kind", out var obsKind) || !string.Equals(obsKind, kind, StringComparison.Ordinal)) return false;
                    if (!TryGetString(observation, "resourceId", out var obsRes) || !string.Equals(obsRes, resourceId, StringComparison.Ordinal)) return false;
                    expectedByKey[key] = ToJcsString(observation);
                }
            }
            else if (string.Equals(source, "provider-import", StringComparison.Ordinal))
            {
                if (selectedImportFound) return false;
                if (!string.Equals(kind, "registration", StringComparison.Ordinal) || !string.Equals(resourceId, "test-registration", StringComparison.Ordinal)) return false;
                if (expectedByKey.ContainsKey(key)) return false;
                if (!TryParseBounded(decoded, out var importDoc) || importDoc is null) return false;
                using (importDoc)
                {
                    if (!TryGetClock(importDoc.RootElement, "clock", out var cLo, out var cHi, out var cSrc) || string.IsNullOrWhiteSpace(cSrc)) return false;
                    selectedImportClock = (cLo, cHi, cSrc);
                }
                if (!originals.TryGetProperty("provider-jws", out var jwsB64) || jwsB64.ValueKind != JsonValueKind.String) return false;
                byte[] jwsBytes;
                try { jwsBytes = Convert.FromBase64String(jwsB64.GetString()!); } catch { return false; }
                if (jwsBytes.Length == 0 || jwsBytes.Length > MaxCustodyBytes) return false;
                using var payloadDoc = ParseIntentPayloadForTest(Encoding.UTF8.GetString(jwsBytes));
                if (payloadDoc is null) return false;
                using (payloadDoc)
                {
                    var payload = payloadDoc.RootElement;
                    if (!TryGetString(payload, "kind", out var pKind) || !string.Equals(pKind, kind, StringComparison.Ordinal)) return false;
                    if (!TryGetString(payload, "resourceId", out var pRes) || !string.Equals(pRes, resourceId, StringComparison.Ordinal)) return false;
                    expectedByKey[key] = ToJcsString(payload);
                }
                selectedImportFound = true;
            }
            else return false;
        }
        if (!selectedImportFound) return false;
        if (expectedByKey.Count != required.Length) return false;
        foreach (var req in required)
        {
            if (!expectedByKey.ContainsKey((req.Kind, req.ResourceId))) return false;
        }
        if (!TryParseBounded(savedStatusBytes, out var statusDoc) || statusDoc is null) return false;
        using (statusDoc)
        {
            var statusRoot = statusDoc.RootElement;
            if (statusRoot.ValueKind != JsonValueKind.Object) return false;
            if (!statusRoot.TryGetProperty("observations", out var observations) || observations.ValueKind != JsonValueKind.Array || observations.GetArrayLength() != 5) return false;
            if (!statusRoot.TryGetProperty("registrationImport", out var registrationImport) || registrationImport.ValueKind != JsonValueKind.Object) return false;
            if (!TryGetInt(registrationImport, "lo", out var regLo) || !TryGetInt(registrationImport, "hi", out var regHi) || !TryGetString(registrationImport, "sourceId", out var regSrc)) return false;
            if (regLo != selectedImportClock.Lo || regHi != selectedImportClock.Hi || !string.Equals(regSrc, selectedImportClock.SourceId, StringComparison.Ordinal)) return false;
            var seen = new HashSet<(string, string)>();
            foreach (var obs in observations.EnumerateArray())
            {
                if (obs.ValueKind != JsonValueKind.Object) return false;
                if (!TryGetString(obs, "kind", out var oKind) || !TryGetString(obs, "resourceId", out var oRes)) return false;
                var key = (oKind, oRes);
                if (!seen.Add(key)) return false;
                if (!expectedByKey.TryGetValue(key, out var expectedText)) return false;
                if (!string.Equals(ToJcsString(obs), expectedText, StringComparison.Ordinal)) return false;
            }
            if (seen.Count != 5) return false;
        }
        return true;
    }

    private static FixtureTimeSnapshot ReadSavedIntakeClocks(JsonElement envelope)
    {
        var clocks = envelope.GetProperty("sourceInputs").GetProperty("trustedClocks");
        if (clocks.EnumerateObject().Count() != 2)
        {
            throw new InvalidOperationException("unexpected-intake-clock-set");
        }

        return new FixtureTimeSnapshot(
            ReadClockMap(clocks.GetProperty("bankEvents"), BankSnapshotClockKeys.Append("acceptance"), "test-bank-clock"),
            ReadClockMap(clocks.GetProperty("resolverEvents"), ResolverClockKeys, "test-resolver-clock"));
    }

    private static Dictionary<string, FixtureClockInterval> ReadClockMap(JsonElement map, IEnumerable<string> keys, string expectedSource)
    {
        var intervals = new Dictionary<string, FixtureClockInterval>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            if (!TryGetClock(map, key, out var lo, out var hi, out var source)
                || source != expectedSource || map.GetProperty(key).EnumerateObject().Count() != 3)
            {
                throw new InvalidOperationException("unproved-intake-clock");
            }

            var clock = new FixtureClockInterval(source, lo, hi);
            if (!IsSafeEffectClock(clock))
            {
                throw new InvalidOperationException("unproved-intake-clock");
            }
            intervals.Add(key, clock);
        }

        if (map.EnumerateObject().Count() != intervals.Count)
        {
            throw new InvalidOperationException("unexpected-intake-clock-set");
        }
        return intervals;
    }

    private static bool VerifySavedIntakeCustody(GateSnapshot gateState, FixtureContext held,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out FixtureTimeSnapshot? savedTime)
    {
        savedTime = null;
        FixtureClockInterval savedIntake;
        FixtureClockInterval savedAcceptance;
        try
        {
            if (string.IsNullOrWhiteSpace(gateState.SnapshotEnvelopeBytes)
                || string.IsNullOrWhiteSpace(gateState.ContextIntakeBytes)
                || string.IsNullOrWhiteSpace(gateState.CustodyReplayBytes)
                || string.IsNullOrWhiteSpace(gateState.CustodyEnrollmentBytes)
                || string.IsNullOrWhiteSpace(gateState.IntakeBytes))
            {
                return false;
            }
            var intakeBytes = DecodeB64Bounded(gateState.IntakeBytes);
            var envelopeBytes = DecodeB64Bounded(gateState.SnapshotEnvelopeBytes);
            var contextBytes = DecodeB64Bounded(gateState.ContextIntakeBytes);
            var replayBytes = DecodeB64Bounded(gateState.CustodyReplayBytes);
            var enrollmentBytes = DecodeB64Bounded(gateState.CustodyEnrollmentBytes);
            if (intakeBytes.Length == 0 || envelopeBytes.Length == 0 || contextBytes.Length == 0 || replayBytes.Length == 0 || enrollmentBytes.Length == 0)
            {
                return false;
            }
            if (!TryParseBounded(intakeBytes, out var intakeDoc) || intakeDoc is null) return false;
            if (!TryParseBounded(envelopeBytes, out var envelopeDoc) || envelopeDoc is null) return false;
            if (!TryParseBounded(contextBytes, out var contextDoc) || contextDoc is null) return false;
            if (!TryParseBounded(replayBytes, out var replayDoc) || replayDoc is null) return false;
            using (intakeDoc) using (envelopeDoc) using (contextDoc) using (replayDoc)
            {
                var context = contextDoc.RootElement;
                if (context.ValueKind != JsonValueKind.Object) return false;
                if (!TryGetString(context, "id", out var contextId) || !string.Equals(contextId, "fixture-intake-context", StringComparison.Ordinal)) return false;
                if (!TryGetString(context, "phase", out var phase) || !string.Equals(phase, "intake", StringComparison.Ordinal)) return false;

                var envelope = envelopeDoc.RootElement;
                if (envelope.ValueKind != JsonValueKind.Object) return false;
                if (!envelope.TryGetProperty("originals", out var originals) || originals.ValueKind != JsonValueKind.Object) return false;
                string[] keys = { "ledger", "policy", "status", "time", "trust" };
                string[] domains =
                {
                    "ohpp.pc1.context.ledger", "ohpp.pc1.context.policy", "ohpp.pc1.context.status",
                    "ohpp.pc1.context.time", "ohpp.pc1.context.trust",
                };
                string[] ctxKeys = { "ledgerSnapshot", "policySnapshot", "statusSnapshot", "timeSnapshot", "trustSnapshot" };
                for (var i = 0; i < keys.Length; i++)
                {
                    if (!originals.TryGetProperty(keys[i], out var origProp) || origProp.ValueKind != JsonValueKind.String) return false;
                    var b64 = origProp.GetString();
                    if (string.IsNullOrWhiteSpace(b64)) return false;
                    byte[] decoded;
                    try { decoded = Convert.FromBase64String(b64); } catch { return false; }
                    if (decoded.Length == 0 || decoded.Length > MaxCustodyBytes) return false;
                    if (!context.TryGetProperty(ctxKeys[i], out var blob) || blob.ValueKind != JsonValueKind.Object) return false;
                    if (!TryGetString(blob, "id", out var blobId) || !string.Equals(blobId, keys[i], StringComparison.Ordinal)) return false;
                    if (!TryGetInt(blob, "length", out var blobLen) || blobLen != decoded.Length) return false;
                    if (!TryGetString(blob, "digest", out var blobDigest) || string.IsNullOrWhiteSpace(blobDigest)) return false;
                    if (!string.Equals(FrozenFixture.Commitment(domains[i], decoded), blobDigest, StringComparison.Ordinal)) return false;
                }

                if (!envelope.TryGetProperty("events", out var events) || events.ValueKind != JsonValueKind.Object) return false;
                if (!events.TryGetProperty("first-arrival", out var firstB64El) || firstB64El.ValueKind != JsonValueKind.String) return false;
                if (!events.TryGetProperty("acceptance", out var acceptB64El) || acceptB64El.ValueKind != JsonValueKind.String) return false;
                var firstB64 = firstB64El.GetString();
                var acceptB64 = acceptB64El.GetString();
                if (string.IsNullOrWhiteSpace(firstB64) || string.IsNullOrWhiteSpace(acceptB64)) return false;
                byte[] firstArrivalEventBytes;
                byte[] acceptanceEventBytes;
                try
                {
                    firstArrivalEventBytes = Convert.FromBase64String(firstB64);
                    acceptanceEventBytes = Convert.FromBase64String(acceptB64);
                }
                catch { return false; }
                if (firstArrivalEventBytes.Length == 0 || firstArrivalEventBytes.Length > MaxCustodyBytes) return false;
                if (acceptanceEventBytes.Length == 0 || acceptanceEventBytes.Length > MaxCustodyBytes) return false;
                if (!TryParseBounded(firstArrivalEventBytes, out var firstDoc) || firstDoc is null) return false;
                if (!TryParseBounded(acceptanceEventBytes, out var acceptDoc) || acceptDoc is null) return false;
                string firstEvDigest = string.Empty;
                string acceptEvDigest = string.Empty;
                using (firstDoc) using (acceptDoc)
                {
                    var first = firstDoc.RootElement;
                    var acceptance = acceptDoc.RootElement;
                    if (!TryGetString(first, "id", out var firstId) || !string.Equals(firstId, "fixture-first-arrival", StringComparison.Ordinal)) return false;
                    if (!TryGetString(first, "kind", out var firstKind) || !string.Equals(firstKind, "first-arrival", StringComparison.Ordinal)) return false;
                    if (!TryGetString(acceptance, "id", out var acceptId) || !string.Equals(acceptId, "fixture-acceptance-event", StringComparison.Ordinal)) return false;
                    if (!TryGetString(acceptance, "kind", out var acceptKind) || !string.Equals(acceptKind, "acceptance", StringComparison.Ordinal)) return false;

                    if (!TryGetClock(first, "clock", out var fLo, out var fHi, out var fSrc)) return false;
                    if (!TryGetClock(acceptance, "clock", out var aLo, out var aHi, out var aSrc)) return false;
                    if (fLo != gateState.FirstArrivalLoMs || fHi != gateState.FirstArrivalHiMs) return false;
                    if (aLo != gateState.AcceptanceLoMs || aHi != gateState.AcceptanceHiMs) return false;
                    if (!string.Equals(fSrc, "test-bank-clock", StringComparison.Ordinal)) return false;
                    if (!string.Equals(aSrc, "test-bank-clock", StringComparison.Ordinal)) return false;

                    if (!TryGetInt(first, "order", out var fOrder) || fOrder != gateState.FirstArrivalOrder) return false;
                    if (!TryGetInt(acceptance, "order", out var aOrder) || aOrder != gateState.AcceptanceOrder) return false;
                    if (!(fOrder < aOrder && aOrder < 21)) return false;
                    savedIntake = new FixtureClockInterval(fSrc, fLo, fHi);
                    savedAcceptance = new FixtureClockInterval(aSrc, aLo, aHi);

                    string[] idFields = { "operationId", "requestId", "revision" };
                    foreach (var ev in new[] { first, acceptance })
                    {
                        if (!TryGetString(ev, "operationId", out var op)) return false;
                        if (!string.Equals(op, held.OperationId, StringComparison.Ordinal)) return false;
                        if (!TryGetString(ev, "requestId", out var rq)) return false;
                        if (!string.Equals(rq, held.RequestId, StringComparison.Ordinal)) return false;
                        if (!TryGetInt(ev, "revision", out var rev)) return false;
                        if (rev != held.Revision) return false;
                        if (!TryGetString(ev, "evidenceDigest", out var evDigest) || string.IsNullOrWhiteSpace(evDigest)) return false;
                    }
                    if (!TryGetString(first, "evidenceDigest", out firstEvDigest)) return false;
                    if (!TryGetString(acceptance, "evidenceDigest", out acceptEvDigest)) return false;

                    var firstDigest = FrozenFixture.Commitment("ohpp.pc1.record.first-arrival", firstArrivalEventBytes);
                    var replayDigest = FrozenFixture.Commitment("ohpp.pc1.record.replay", replayBytes);
                    if (!acceptance.TryGetProperty("arrival", out var arrival) || arrival.ValueKind != JsonValueKind.Object) return false;
                    if (!TryGetString(arrival, "id", out var arrivalId) || !string.Equals(arrivalId, "fixture-first-arrival", StringComparison.Ordinal)) return false;
                    if (!TryGetString(arrival, "digest", out var arrivalDigest) || !string.Equals(arrivalDigest, firstDigest, StringComparison.Ordinal)) return false;
                    if (!acceptance.TryGetProperty("replay", out var replayRef) || replayRef.ValueKind != JsonValueKind.Object) return false;
                    if (!TryGetString(replayRef, "id", out var replayRefId) || !string.Equals(replayRefId, "fixture-acceptance", StringComparison.Ordinal)) return false;
                    if (!TryGetString(replayRef, "digest", out var replayRefDigest) || !string.Equals(replayRefDigest, replayDigest, StringComparison.Ordinal)) return false;
                }
                // S3 readback gap 3: validate the saved readSet/sourceInputs
                // archive against the saved acceptance event, the parsed
                // status bytes and the held scope before any new effect.
                if (!envelope.TryGetProperty("originals", out var savedOriginals) || savedOriginals.ValueKind != JsonValueKind.Object) return false;
                if (!savedOriginals.TryGetProperty("status", out var savedStatusProp) || savedStatusProp.ValueKind != JsonValueKind.String) return false;
                byte[] savedStatusBytes;
                try { savedStatusBytes = Convert.FromBase64String(savedStatusProp.GetString()!); } catch { return false; }
                if (!ArchiveReadSetMatches(envelope, held.Scope, "fixture-acceptance-event", gateState.AcceptanceOrder, savedAcceptance, savedStatusBytes)) return false;

                // T2B1 independent comparison: resolve expected from the
                // frozen appendix, compare identity fields, then run the
                // historical status comparison instead of marker-only.
                var expectedContext = FrozenFixture.Load().IndependentContext();
                if (expectedContext.Scope != held.Scope
                    || !string.Equals(expectedContext.OperationId, held.OperationId, StringComparison.Ordinal)
                    || !string.Equals(expectedContext.RequestId, held.RequestId, StringComparison.Ordinal)
                    || expectedContext.Revision != held.Revision
                    || expectedContext.AcceptanceOrder != gateState.AcceptanceOrder)
                {
                    return false;
                }
                // Q2: retained accepted source package must equal the
                // independently expected envelope byte for byte. Absent or
                // mismatched package stops the effect before any debit.
                if (string.IsNullOrWhiteSpace(gateState.SourceOriginalsBytes)
                    || !BytesEqualBase64(gateState.SourceOriginalsBytes, Encoding.UTF8.GetBytes(BuildSourceOriginalsEnvelope(expectedContext))))
                {
                    return false;
                }
                if (!HistoricalStatusMatches(envelope, expectedContext, savedStatusBytes)) return false;

                var historicalTime = ReadSavedIntakeClocks(envelope);
                if (historicalTime.BankEvents["intake"] != savedIntake
                    || historicalTime.BankEvents["acceptance"] != savedAcceptance
                    || !BytesEqualBase64(originals.GetProperty("time").GetString()!, BuildTimeCanonical(held, "intake", historicalTime)))
                {
                    return false;
                }

                // T2B2 independent acceptance replay: compare retained
                // originals against independently pinned expected values
                // and require a full Affirmative re-appraisal with the
                // historical clock set before any new effect. Expected
                // context is re-derived from the frozen appendix only;
                // no agent-generated trust from observed acceptance may
                // substitute for independent input.
                if (expectedContext.StoredEnrollmentRecordCanonical is null
                    || !enrollmentBytes.AsSpan().SequenceEqual(expectedContext.StoredEnrollmentRecordCanonical))
                {
                    return false;
                }
                if (!originals.TryGetProperty("policy", out var savedPolicyProp)
                    || savedPolicyProp.ValueKind != JsonValueKind.String
                    || !BytesEqualBase64(savedPolicyProp.GetString()!, BuildPolicyCanonical(expectedContext)))
                {
                    return false;
                }
                if (!originals.TryGetProperty("trust", out var savedTrustProp)
                    || savedTrustProp.ValueKind != JsonValueKind.String
                    || !BytesEqualBase64(savedTrustProp.GetString()!, BuildTrustCanonical(expectedContext)))
                {
                    return false;
                }
                if (gateState.PriorCounter != expectedContext.PriorPaymentCounter
                    || !StrictEvidenceVerifier.ExtractNativeCounterForTest(intakeBytes, out var retainedNativeCounter)
                    || gateState.AcceptedCounter != retainedNativeCounter)
                {
                    return false;
                }

                var replay = replayDoc.RootElement;
                if (!TryGetString(replay, "id", out var replayId) || !string.Equals(replayId, "fixture-acceptance", StringComparison.Ordinal)) return false;
                if (!TryGetString(replay, "operationId", out var rOp) || !string.Equals(rOp, held.OperationId, StringComparison.Ordinal)) return false;
                if (!TryGetString(replay, "requestId", out var rRq) || !string.Equals(rRq, held.RequestId, StringComparison.Ordinal)) return false;
                if (!TryGetInt(replay, "revision", out var rRev) || rRev != held.Revision) return false;
                if (!TryGetString(replay, "evidenceDigest", out var replayEvDigest) || string.IsNullOrWhiteSpace(replayEvDigest)) return false;
                if (!replay.TryGetProperty("context", out var replayContext) || replayContext.ValueKind != JsonValueKind.Object) return false;
                if (!TryGetString(replayContext, "id", out var rcId) || !string.Equals(rcId, "fixture-intake-context", StringComparison.Ordinal)) return false;
                if (!TryGetString(replayContext, "digest", out var rcDigest) || string.IsNullOrWhiteSpace(rcDigest)) return false;
                var savedContextDigest = FrozenFixture.Commitment("ohpp.pc1.record.context", contextBytes);
                if (!string.Equals(rcDigest, savedContextDigest, StringComparison.Ordinal)) return false;
                if (!replay.TryGetProperty("enrollment", out var replayEnrollment) || replayEnrollment.ValueKind != JsonValueKind.Object) return false;
                if (!TryGetString(replayEnrollment, "id", out var enrId) || !string.Equals(enrId, expectedContext.EnrollmentRecordId, StringComparison.Ordinal)) return false;
                if (!TryGetString(replayEnrollment, "digest", out var enrDigest) || string.IsNullOrWhiteSpace(enrDigest)) return false;
                var expectedEnrollDigest = FrozenFixture.Commitment("ohpp.pc1.record.enrollment", enrollmentBytes);
                if (!string.Equals(enrDigest, expectedEnrollDigest, StringComparison.Ordinal)) return false;

                if (!TryGetInt(replay, "priorCounter", out var replayPriorCounter)
                    || replayPriorCounter < 0
                    || (uint)replayPriorCounter != expectedContext.PriorPaymentCounter)
                {
                    return false;
                }
                if (!TryGetInt(replay, "acceptedCounter", out var replayAcceptedCounter)
                    || replayAcceptedCounter < 0
                    || (uint)replayAcceptedCounter != retainedNativeCounter)
                {
                    return false;
                }
                if (StrictEvidenceVerifier.Verify(intakeBytes, expectedContext with { Time = historicalTime }) != StrictAppraisal.Affirmative)
                {
                    return false;
                }

                var frame = intakeDoc.RootElement;
                if (frame.ValueKind != JsonValueKind.Object) return false;
                if (!frame.TryGetProperty("evidence", out var evidence)) return false;
                var frameEvidenceDigest = FrozenFixture.Commitment("ohpp.pc1.evidence", Encoding.UTF8.GetBytes(evidence.GetRawText()));
                if (!string.Equals(frameEvidenceDigest, firstEvDigest, StringComparison.Ordinal)) return false;
                if (!string.Equals(frameEvidenceDigest, acceptEvDigest, StringComparison.Ordinal)) return false;
                if (!string.Equals(frameEvidenceDigest, replayEvDigest, StringComparison.Ordinal)) return false;
                savedTime = historicalTime;
                return true;
            }
        }
        catch { return false; }
    }

    public GatePostResult PostAccepted(string operationId, FixtureContext effectContext)

    {
        using var writerScope = EnterWriter();
        if (ContinuityFailed)
        {
            return new GatePostResult("invalid", string.Empty);
        }
        if (!string.Equals(operationId, _context.OperationId, StringComparison.Ordinal))
        {
            return new GatePostResult("invalid", string.Empty);
        }

        if (effectContext.Scope != _context.Scope
            || !string.Equals(effectContext.OperationId, _context.OperationId, StringComparison.Ordinal)
            || !string.Equals(effectContext.RequestId, _context.RequestId, StringComparison.Ordinal)
            || effectContext.Revision != _context.Revision
            || effectContext.Terms.DestinationRevision != _context.Terms.DestinationRevision)
        {
            return new GatePostResult("invalid", string.Empty);
        }

        var read = _store.Read();
        if (read.Status != LedgerReadStatus.Found || read.Snapshot?.Gate is null)
        {
            return new GatePostResult("invalid", string.Empty);
        }

        var gateState = read.Snapshot.Gate;
        if (string.IsNullOrWhiteSpace(gateState.AcceptanceId))
        {
            return new GatePostResult("invalid", string.Empty);
        }

        // Terminal retry returns exact stored bytes, no new signer/debit.
        if (!string.IsNullOrWhiteSpace(gateState.TerminalMarker) && !string.IsNullOrWhiteSpace(gateState.OutcomeToken))
        {
            var wasPosted = gateState.TerminalMarker.IndexOf("posted") >= 0;
            return new GatePostResult(wasPosted ? "posted" : "cancelled", gateState.OutcomeToken!);
        }

        // Only a new effect depends on current status, policy and ledger facts.
        if (!CheckHeldEffectFacts(effectContext))
        {
            return new GatePostResult("invalid", string.Empty);
        }

        // R4A (QA finding 1): bind effect to the durable accepted attempt.
        // Re-read the authoritative Initiation and selected signed accepted
        // Intent/Attempt from the retained snapshot; derive the numeric
        // debit ONLY from those saved/accepted terms. Current held/effect
        // terms must positively match them (destination, scope, request,
        // revision, amount/total) or the effect refuses with no mutation.
        var accepted = ReadAcceptedTerms(gateState, _context, effectContext);
        if (accepted is null)
        {
            return new GatePostResult("invalid", string.Empty);
        }
        var acceptedTerms = accepted.Terms;

        // Funds: initial 10000 minus accepted total, checked subtraction.
        long newBalance;
        try
        {
            newBalance = checked(read.Snapshot.AvailableMinor - acceptedTerms.Total);
        }
        catch (OverflowException)
        {
            return new GatePostResult("invalid", string.Empty);
        }

        if (newBalance < 0)
        {
            return new GatePostResult("invalid", string.Empty);
        }

        // R4B2A (QA finding 5) Phase A: minimal custody-resolution gate only.
        // Resolve the saved SnapshotEnvelope/Context/Replay/enrollment
        // originals and verify linkage. Missing or mismatched custody
        // refuses here, before any authorization/sign/write. Do not repair
        // or synthesize absent custody; fail closed. Later phases will
        // consume returned historical clocks and preserve records.
        if (!VerifySavedIntakeCustody(gateState, _context, out var savedTime))
        {
            return new GatePostResult("invalid", string.Empty);
        }

        // Effect window after validated retained intake custody: use saved
        // arrival/acceptance intervals, current effect only, and the
        // retained original Intent window from the signed accepted
        // custody. The held context expiry never governs new effect.
        // Accepted custody is read before any authorization/sign/write
        // below; terminal retrieval above is unchanged.
        if (!CheckEffectWindow(savedTime, accepted.OriginalStartMs, accepted.OriginalEndMs))
        {
            return new GatePostResult("invalid", string.Empty);
        }

        // Q3B: authorize before any custody build/sign, then build custody
        // once from the exact selected set. S2 effect-grant tri-state is
        // unchanged; the passing selection is reused verbatim for the
        // effect grantHistory and the signing grant is the exact matched
        // record, never a second selection later. Current effect window
        // authorizes each use; saved issuance bounds never authorize effect.
        // The selected set is the distinct five held roles (three signing
        // plus Bank registration and Resolver principal) plus BankOutcome;
        // the same records flow to history and BankOutcome, with no
        // separate scan. Terminal retrieval does not require them.
        if (StrictEvidenceVerifier.CheckHeldEffectGrants(_context, out var selectedEffectGrants) != ClockCheck.Pass)
        {
            return new GatePostResult("invalid", string.Empty);
        }

        var signingGrant = FindNewTransitionSigningGrant();
        if (signingGrant is null || _signer is null)
        {
            return new GatePostResult("invalid", string.Empty);
        }

        var selectedGrants = new List<FixtureGrant>(selectedEffectGrants) { signingGrant }.AsReadOnly();
        FixtureClockInterval effectClock;
        try
        {
            effectClock = GetEffectInterval();
        }
        catch (InvalidOperationException)
        {
            return new GatePostResult("invalid", string.Empty);
        }

        // One serialized assembly: validate custody first, sign once.
        // Passes the exact selected set and validated effect clock
        // through BuildCustodyForPost so the stamped effect grantHistory
        // binds the grants that authorized this post. All current
        // predicates above must pass before signing.
        CustodyBundle custody;
        try
        {
            custody = BuildCustodyForPost(gateState, read.Snapshot.AvailableMinor, savedTime, selectedGrants, effectClock);
        }
        catch (InvalidOperationException)
        {
            return new GatePostResult("invalid", string.Empty);
        }

        var outcomeToken = SignBankOutcome(gateState, newBalance, acceptedTerms.Total, custody.RecordBytes);
        var marker = "posted:" + _context.OperationId + ":" + _context.Revision + ":fixture-post-terminal:fixture-posting";
        var updatedGate = gateState with
        {
            ChallengeConsumed = true,
            DebitCount = gateState.DebitCount + 1,
            TerminalMarker = marker,
            OutcomeToken = outcomeToken,
            EvidenceRecordBytes = Convert.ToBase64String(Encoding.UTF8.GetBytes(custody.RecordBytes)),
            CustodyAuthorizationBytes = Convert.ToBase64String(Encoding.UTF8.GetBytes(custody.AuthorizationBytes)),
            ContextEffectBytes = Convert.ToBase64String(custody.EffectContext.Bytes),
            ContextEffectEnvelopeBytes = Convert.ToBase64String(custody.EffectContext.Snapshots),
            // Q2: preserve the exact accepted SourceOriginalsBytes
            // (captured at acceptance; verified in VerifySavedIntakeCustody).
            // Never overwrite with a current-context rebuild.
        };
        var expected = new LedgerCommitExpectation(_store.Generation, read.Checkpoint);
        var snap = new LedgerSnapshot(
            _context.OperationId, _context.RequestId, _context.Revision, "GBP", newBalance,
            gateState.InitiationBytes, new LedgerEvent("effect", "debit", acceptedTerms.Total, newBalance, outcomeToken, string.Empty), updatedGate);
        var result = _store.Commit(expected, snap);
        if (result.Status != LedgerCommitStatus.Committed)
        {
            // CAS loser: retry lookup and return the exact stored token;
            // never sign a second outcome.
            var retry = _store.Read();
            if (retry.Status == LedgerReadStatus.Found && retry.Snapshot?.Gate is { TerminalMarker: var winnerMarker, OutcomeToken: var winnerToken } terminal
                && !string.IsNullOrWhiteSpace(winnerMarker) && !string.IsNullOrWhiteSpace(winnerToken))
            {
                return new GatePostResult(winnerMarker.IndexOf("posted") >= 0 ? "posted" : "cancelled", winnerToken!);
            }

            return new GatePostResult("rejected", string.Empty);
        }

        return new GatePostResult("posted", outcomeToken);
    }

    /// <summary>Separate held current effect facts: exact held
    /// scope/operation/request/revision, destination revision, mandate
    /// policy, current limits/funds, custody links and current ordered
    /// Bank/provider statuses. A missing custody/original link refuses.</summary>
    private bool CheckHeldEffectFacts(FixtureContext effectContext)
    {
        var held = _context;
        if (held.Policy is null || held.Status is null)
        {
            return false;
        }

        // Scope/attempt/record identity from held context only.
        if (effectContext.Scope != held.Scope
            || !string.Equals(effectContext.OperationId, held.OperationId, StringComparison.Ordinal)
            || !string.Equals(effectContext.RequestId, held.RequestId, StringComparison.Ordinal)
            || effectContext.Revision != held.Revision)
        {
            return false;
        }

        // Terms/destination/mandate against held policy (no caller terms).
        if (!string.Equals(held.Terms.Currency, "GBP", StringComparison.Ordinal)
            || held.Terms.Total < 1
            || held.Terms.Total != checked(held.Terms.Amount + held.Terms.Fee))
        {
            return false;
        }

        var policy = held.Policy;
        if (string.IsNullOrWhiteSpace(policy.FloorDigest)
            || !string.Equals(policy.Currency, "GBP", StringComparison.Ordinal)
            || held.Terms.Total > policy.MaxTotal
            || held.Terms.Total > policy.MandateLimit
            || held.Terms.Amount > policy.MaxAmount
            || held.Terms.Amount < 1)
        {
            return false;
        }

        if (!string.Equals(policy.MandateId, held.MandateId, StringComparison.Ordinal))
        {
            return false;
        }

        // Current ordered Bank/provider statuses at effect cutoff 21:
        // actual authenticated typed Bank/provider checks, not projected
        // observations. Missing originals/prefix and expired status refuse.
        var bankEffect = StrictEvidenceVerifier.CheckBankStatusAtEffectForTest(held);
        if (bankEffect != ClockCheck.Pass)
        {
            return false;
        }

        var providerEffect = StrictEvidenceVerifier.CheckProviderBindingAtEffectForTest(held);
        if (providerEffect != ClockCheck.Pass)
        {
            return false;
        }

        // Later effective suspension/revocation refuses. Held observations
        // are secondary here; the typed checks above are the authority.
        // Caller status arguments are never consulted.
        FixtureClockInterval effect;
        try
        {
            effect = GetEffectInterval();
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        if (!held.Status.Observations.Where(o => string.Equals(o.Kind, "enrollment", StringComparison.Ordinal)).Any()
            || !held.Status.Observations.Where(o => string.Equals(o.Kind, "policy", StringComparison.Ordinal)).Any())
        {
            return false;
        }

        foreach (var obs in held.Status.Observations)
        {
            if ((string.Equals(obs.State, "suspended", StringComparison.Ordinal)
                    || string.Equals(obs.State, "revoked", StringComparison.Ordinal))
                && obs.EffectiveAtMs <= effect.HiMs)
            {
                return false;
            }
        }

        // Custody: persisted accepted original must exist.
        var read = _store.Read();
        if (read.Status != LedgerReadStatus.Found || read.Snapshot?.Gate is null)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(read.Snapshot.Gate.AcceptanceId)
            || string.IsNullOrWhiteSpace(read.Snapshot.Gate.IntakeBytes))
        {
            return false;
        }

        return true;
    }

    private bool CheckEffectWindow(
        FixtureTimeSnapshot savedTime,
        long originalStartMs,
        long originalEndMs)
    {
        var intake = savedTime.BankEvents["intake"];
        var acceptance = savedTime.BankEvents["acceptance"];
        var check = savedTime.ResolverEvents["check"];
        if (_context.Time is null || !_context.Time.BankEvents.TryGetValue("effect", out var effect)
            || !IsSafeEffectClock(effect))
        {
            return false;
        }

        // Original Intent window (half-open [start, end)): the whole
        // current effect interval must fit the retained signed window.
        // Missing or inconsistent originals were already rejected when
        // the accepted terms were read; here only the shared pure
        // classifier decides. Indefinite straddle refuses as well.
        if (originalEndMs <= originalStartMs)
        {
            return false;
        }

        if (StrictEvidenceVerifier.EvaluateHalfOpenWindowForTest(effect, originalStartMs, originalEndMs)
            != ClockCheck.Pass)
        {
            return false;
        }

        // Compare the two separate lags using the original check and arrival.
        // There is no aggregate check-to-effect cutoff.
        if (StrictEvidenceVerifier.EvaluateStrictLagForTest(check, intake, 60000) != ClockCheck.Pass
            || StrictEvidenceVerifier.EvaluateEffectLagForTest(intake, effect, 60000) != ClockCheck.Pass)
        {
            return false;
        }

        // Same Bank interval allowance only with acceptance causal
        // predecessor: intake/acceptance/effect share test-bank-clock, and
        // intake causally precedes acceptance (order proof via held log).
        if (!string.Equals(intake.SourceId, acceptance.SourceId, StringComparison.Ordinal)
            || !string.Equals(acceptance.SourceId, effect.SourceId, StringComparison.Ordinal))
        {
            return false;
        }

        // Causal predecessor: intake.Hi <= acceptance.Lo (or same point with
        // ordered acceptance after intake in held order).
        if (intake.HiMs > acceptance.LoMs || acceptance.HiMs > effect.LoMs)
        {
            // Overlapping same-authority intervals still require the
            // ordered predecessor; definitive reversal refuses.
            if (intake.LoMs > acceptance.HiMs || acceptance.LoMs > effect.HiMs)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsSafeEffectClock(FixtureClockInterval interval)
    {
        if (string.IsNullOrWhiteSpace(interval.SourceId) || interval.LoMs < 0 || interval.HiMs < interval.LoMs)
        {
            return false;
        }

        long width;
        try
        {
            width = checked(interval.HiMs - interval.LoMs);
        }
        catch (OverflowException)
        {
            return false;
        }

        return width <= 2000;
    }

    private bool HasNewTransitionSigningGrant() => FindNewTransitionSigningGrant() is not null;

    private FixtureGrant? FindNewTransitionSigningGrant()
    {
        foreach (var grant in _context.Grants)
        {
            if (!string.Equals(grant.Purpose, "ohpp.pc1.bank-outcome", StringComparison.Ordinal))
            {
                continue;
            }

            if (grant.Scope != _context.Scope)
            {
                continue;
            }

            if (!string.Equals(grant.ResourceId, _context.OperationId, StringComparison.Ordinal))
            {
                continue;
            }

            if (!string.Equals(grant.Issuer, "test-bank", StringComparison.Ordinal)
                || !string.Equals(grant.Kid, "ledger-writer", StringComparison.Ordinal))
            {
                continue;
            }

            if (grant.CurrentLoMs > grant.CurrentHiMs || grant.OriginalLoMs > grant.OriginalHiMs)
            {
                continue;
            }

            if (_context.Time is null || !_context.Time.BankEvents.TryGetValue("effect", out var effect))
            {
                continue;
            }

            if (effect.LoMs < grant.CurrentLoMs || effect.HiMs > grant.CurrentHiMs)
            {
                continue;
            }

            return grant;
        }

        return null;
    }

    private string SignBankOutcome(GateSnapshot gate, long newBalance, long acceptedTotal, string evidenceRecordBytes)
    {
        // v5 closed posted BankOutcome shape (R-05). Digests are exact
        // commitments from the original accepted inputs, not labels.
        // Custody EvidenceRecord is the exact single Post-built package.
        var initiationDigest = FrozenFixture.Commitment(
            "ohpp.pc1.initiation",
            Convert.FromBase64String(gate.InitiationBytes));
        var intakeBytes = Convert.FromBase64String(gate.IntakeBytes);
        using var frame = JsonDocument.Parse(intakeBytes);
        var evidence = frame.RootElement.GetProperty("evidence");
        var intentDigest = FrozenFixture.Commitment("ohpp.pc1.intent", Encoding.UTF8.GetBytes(evidence.GetProperty("intent").GetString()!));
        var decisionDigest = FrozenFixture.Commitment("ohpp.pc1.decision", Encoding.UTF8.GetBytes(evidence.GetProperty("decision").GetString()!));
        var receiptDigest = FrozenFixture.Commitment("ohpp.pc1.receipt", Encoding.UTF8.GetBytes(evidence.GetProperty("receipt").GetString()!));
        var evidenceRecordDigest = FrozenFixture.Commitment("ohpp.pc1.evidence-record", Encoding.UTF8.GetBytes(evidenceRecordBytes));

        var effect = GetEffectInterval();
        var effectiveAt = effect.LoMs / 1000;
        var scope = new Dictionary<string, string>
        {
            ["bankId"] = _context.Scope.BankId,
            ["bankOrigin"] = _context.Scope.BankOrigin,
            ["environment"] = _context.Scope.Environment,
            ["registrationId"] = _context.Scope.RegistrationId,
            ["resolverId"] = _context.Scope.ResolverId,
            ["resolverOrigin"] = _context.Scope.ResolverOrigin,
            ["subjectId"] = _context.Scope.SubjectId,
            ["tenantId"] = _context.Scope.TenantId,
        };
        var payload = new Dictionary<string, object>
        {
            ["currency"] = "GBP",
            ["decisionDigest"] = decisionDigest,
            ["effective"] = new Dictionary<string, object>
            {
                ["hi"] = effect.HiMs,
                ["lo"] = effect.LoMs,
                ["sourceId"] = effect.SourceId,
            },
            ["effectiveAt"] = effectiveAt,
            ["evidenceRecordDigest"] = evidenceRecordDigest,
            ["initiationDigest"] = initiationDigest,
            ["intentDigest"] = intentDigest,
            ["operationId"] = _context.OperationId,
            ["order"] = 21,
            ["outcome"] = "posted",
            ["postingId"] = "fixture-posting",
            ["receiptDigest"] = receiptDigest,
            ["receiptId"] = "fixture-posted-receipt",
            ["requestId"] = _context.RequestId,
            ["revision"] = _context.Revision,
            ["scope"] = scope,
            ["total"] = acceptedTotal,
            ["transitionId"] = "fixture-post-terminal",
            ["v"] = 1,
        };
        var body = ToJcsOrdinal(payload);
        return _signer!.Sign(body, newBalance);
    }

    private CustodyBundle BuildCustodyForPost(GateSnapshot gate, long availableMinor, FixtureTimeSnapshot savedTime, IReadOnlyList<FixtureGrant> selectedGrants, FixtureClockInterval effectClock)
    {
        var intakeBytes = Convert.FromBase64String(gate.IntakeBytes);
        using var frame = JsonDocument.Parse(intakeBytes);
        return BuildCustody(_context, gate, frame.RootElement, effectClock, availableMinor, savedTime, selectedGrants);
    }

    private FixtureClockInterval GetEffectInterval()
    {
        if (_context.Time is null || !_context.Time.BankEvents.TryGetValue("effect", out var effect))
        {
            throw new InvalidOperationException("missing-effect-clock");
        }

        return effect;
    }


    private sealed record CustodyBundle(string RecordBytes, string ReplayBytes, string AuthorizationBytes, string EnrollmentBytes, TypedContextDigest EffectContext);

    private string BuildIntakeReplay(FixtureContext held, GateSnapshot gate, JsonElement evidence, string contextDigest, string enrollmentDigest)
    {
        var firstArrival = new FixtureClockInterval("test-bank-clock", gate.FirstArrivalLoMs, gate.FirstArrivalHiMs);
        var replay = new Dictionary<string, object>
        {
            ["acceptedCounter"] = gate.AcceptedCounter,
            ["assertionDigest"] = FrozenFixture.Commitment("ohpp.pc1.apple.pay-assertion", evidence.GetProperty("proofs")[0].GetString()!.Length == 0 ? System.Array.Empty<byte>() : DecodeProofBytes(evidence.GetProperty("proofs")[0].GetString()!)),
            ["context"] = new Dictionary<string, object> { ["digest"] = contextDigest, ["id"] = "fixture-intake-context" },
            ["enrollment"] = new Dictionary<string, object> { ["digest"] = enrollmentDigest, ["id"] = held.EnrollmentRecordId },
            ["evidenceDigest"] = FrozenFixture.Commitment("ohpp.pc1.evidence", Encoding.UTF8.GetBytes(evidence.GetRawText())),
            ["id"] = "fixture-acceptance",
            ["intake"] = new Dictionary<string, object> { ["hi"] = firstArrival.HiMs, ["lo"] = firstArrival.LoMs, ["sourceId"] = firstArrival.SourceId },
            ["operationId"] = held.OperationId,
            ["order"] = 19,
            ["priorCounter"] = gate.PriorCounter,
            ["requestId"] = held.RequestId,
            ["revision"] = held.Revision,
            ["scope"] = ScopeDictionary(held.Scope),
            ["v"] = 1,
        };
        return ToJcsOrdinal(replay);
    }

    private CustodyBundle BuildCustody(FixtureContext held, GateSnapshot gate, JsonElement frame, FixtureClockInterval effect, long availableMinor, FixtureTimeSnapshot savedTime, IReadOnlyList<FixtureGrant> selectedGrants)
    {
        var evidence = frame.GetProperty("evidence");
        // R4B2B exact preservation: use saved exact validated intake bytes.
        // Replay and enrollment are not regenerated from held context.
        if (gate.CustodyReplayBytes is null || gate.CustodyReplayBytes.Length == 0
            || gate.CustodyEnrollmentBytes is null || gate.CustodyEnrollmentBytes.Length == 0)
        {
            throw new InvalidOperationException("missing-enrollment-custody");
        }

        byte[] replayDecoded;
        byte[] enrollmentDecoded;
        try
        {
            replayDecoded = Convert.FromBase64String(gate.CustodyReplayBytes);
            enrollmentDecoded = Convert.FromBase64String(gate.CustodyEnrollmentBytes);
        }
        catch (FormatException)
        {
            throw new InvalidOperationException("missing-enrollment-custody");
        }

        if (replayDecoded.Length == 0 || enrollmentDecoded.Length == 0)
        {
            throw new InvalidOperationException("missing-enrollment-custody");
        }

        var replayBytes = Encoding.UTF8.GetString(replayDecoded);
        var enrollmentBytes = Encoding.UTF8.GetString(enrollmentDecoded);
        // Derive digest from saved exact bytes; verify against held input
        // only where held canonical is available. Do not synthesize.
        var enrollmentDigest = FrozenFixture.Commitment("ohpp.pc1.record.enrollment", Convert.FromBase64String(gate.CustodyEnrollmentBytes));
        // Keep the historical clocks from acceptance. Only effect is new.
        var bankEvents = new Dictionary<string, FixtureClockInterval>(savedTime.BankEvents, StringComparer.Ordinal)
        {
            ["effect"] = effect,
        };
        var effectTime = new FixtureTimeSnapshot(bankEvents, savedTime.ResolverEvents);
        var effectGrantHistory = BuildEffectGrantHistory(selectedGrants, effect);
        var contextEffect = BuildTypedContextDigest(held, gate, frame, "effect", availableMinor, timeOverride: effectTime, effectGrantHistory: effectGrantHistory);
        var authorization = new Dictionary<string, object>
        {
            ["context"] = new Dictionary<string, object> { ["digest"] = contextEffect.Digest, ["id"] = "fixture-effect-context" },
            ["effective"] = new Dictionary<string, object> { ["hi"] = effect.HiMs, ["lo"] = effect.LoMs, ["sourceId"] = effect.SourceId },
            ["id"] = "fixture-auth",
            ["intake"] = new Dictionary<string, object> { ["digest"] = FrozenFixture.Commitment("ohpp.pc1.record.replay", Encoding.UTF8.GetBytes(replayBytes)), ["id"] = "fixture-acceptance" },
            ["operationId"] = held.OperationId,
            ["order"] = 21,
            ["postingId"] = "fixture-posting",
            ["requestId"] = held.RequestId,
            ["revision"] = held.Revision,
            ["scope"] = ScopeDictionary(held.Scope),
            ["transitionId"] = "fixture-post-terminal",
            ["v"] = 1,
        };
        var authorizationBytes = ToJcsOrdinal(authorization);

        var intentDigest = FrozenFixture.Commitment("ohpp.pc1.intent", Encoding.UTF8.GetBytes(evidence.GetProperty("intent").GetString()!));
        var decisionDigest = FrozenFixture.Commitment("ohpp.pc1.decision", Encoding.UTF8.GetBytes(evidence.GetProperty("decision").GetString()!));
        var receiptDigest = FrozenFixture.Commitment("ohpp.pc1.receipt", Encoding.UTF8.GetBytes(evidence.GetProperty("receipt").GetString()!));
        var manifestBytes = Encoding.UTF8.GetBytes(evidence.GetProperty("manifest").GetRawText());
        var canonicalEvidenceBytes = Encoding.UTF8.GetBytes(ToJcsString(evidence));

        var record = new Dictionary<string, object>
        {
            ["attempt"] = AttemptElement(frame),
            ["authorization"] = new Dictionary<string, object> { ["digest"] = FrozenFixture.Commitment("ohpp.pc1.record.authorization", Encoding.UTF8.GetBytes(authorizationBytes)), ["id"] = "fixture-auth" },
            ["decision"] = Blob("decision", decisionDigest, evidence.GetProperty("decision").GetString()!.Length),
            ["enrollment"] = new Dictionary<string, object> { ["digest"] = enrollmentDigest, ["id"] = held.EnrollmentRecordId },
            ["evidence"] = Blob("evidence", FrozenFixture.Commitment("ohpp.pc1.evidence", canonicalEvidenceBytes), canonicalEvidenceBytes.Length),
            ["id"] = "fixture-evidence-record-local",
            ["intake"] = new Dictionary<string, object> { ["digest"] = FrozenFixture.Commitment("ohpp.pc1.record.replay", Encoding.UTF8.GetBytes(replayBytes)), ["id"] = "fixture-acceptance" },
            ["intent"] = Blob("intent", intentDigest, evidence.GetProperty("intent").GetString()!.Length),
            ["manifest"] = Blob("manifest", FrozenFixture.Commitment("ohpp.pc1.manifest", manifestBytes), manifestBytes.Length),
            ["receipt"] = Blob("receipt", receiptDigest, evidence.GetProperty("receipt").GetString()!.Length),
            ["scope"] = ScopeDictionary(held.Scope),
            ["v"] = 1,
        };
        return new CustodyBundle(ToJcsOrdinal(record), replayBytes, authorizationBytes, enrollmentBytes, EffectContext: contextEffect);
    }


    private static byte[] DecodeProofBytes(string base64Url)
    {
        var padded = base64Url.Replace('-', '+').Replace('_', '/');
        padded += new string('=', (4 - padded.Length % 4) % 4);
        return Convert.FromBase64String(padded);
    }

    private sealed record TypedContextDigest(string Digest, byte[] Bytes, byte[] Snapshots, byte[] ReadSet, byte[] SourceInputs);

    private TypedContextDigest BuildTypedContextDigest(FixtureContext held, GateSnapshot gate, JsonElement frame, string phase, long availableMinor, string? acceptanceEventBytes = null, string? firstArrivalEventBytes = null, FixtureTimeSnapshot? timeOverride = null, Dictionary<string, object>? effectGrantHistory = null)
    {
        var evidence = frame.GetProperty("evidence");
        var attempt = AttemptElement(frame);
        var floorDigest = held.Policy?.FloorDigest ?? string.Empty;
        // Actual canonical snapshot bytes for all five, from held inputs.
        byte[] policyBytes;
        byte[] trustBytes;
        byte[] statusBytes;
        byte[] timeBytes;
        byte[] ledgerBytes;
        StatusWithReadSet statusWithReadSet;
        {
            if (held.Policy is null || held.Trust is null || held.Status is null)
            {
                throw new InvalidOperationException("missing-context-inputs");
            }

            policyBytes = BuildPolicyCanonical(held);
            trustBytes = BuildTrustCanonical(held);
            statusWithReadSet = BuildStatusCanonical(held, phase);
            statusBytes = statusWithReadSet.Bytes;
            timeBytes = BuildTimeCanonical(held, phase, timeOverride);
            ledgerBytes = BuildLedgerCanonical(held, gate, phase, availableMinor);
        }

        var sourceInputs = BuildSourceInputs(held, phase, timeOverride, statusWithReadSet, effectGrantHistory);
        var context = new Dictionary<string, object>
        {
            ["attempt"] = attempt,
            ["floorDigest"] = floorDigest,
            ["id"] = phase == "intake" ? "fixture-intake-context" : "fixture-effect-context",
            ["ledgerSnapshot"] = Blob("ledger", FrozenFixture.Commitment("ohpp.pc1.context.ledger", ledgerBytes), ledgerBytes.Length),
            ["phase"] = phase,
            ["policySnapshot"] = Blob("policy", FrozenFixture.Commitment("ohpp.pc1.context.policy", policyBytes), policyBytes.Length),
            ["scope"] = ScopeDictionary(held.Scope),
            ["statusSnapshot"] = Blob("status", FrozenFixture.Commitment("ohpp.pc1.context.status", statusBytes), statusBytes.Length),
            ["timeSnapshot"] = Blob("time", FrozenFixture.Commitment("ohpp.pc1.context.time", timeBytes), timeBytes.Length),
            ["trustSnapshot"] = Blob("trust", FrozenFixture.Commitment("ohpp.pc1.context.trust", trustBytes), trustBytes.Length),
            ["v"] = 1,
        };
        var bytes = Encoding.UTF8.GetBytes(ToJcsOrdinal(context));
        var envelope = new Dictionary<string, object>
        {
            ["context"] = context["id"],
            ["digests"] = new Dictionary<string, object>
            {
                ["ledger"] = FrozenFixture.Commitment("ohpp.pc1.context.ledger", ledgerBytes),
                ["policy"] = FrozenFixture.Commitment("ohpp.pc1.context.policy", policyBytes),
                ["status"] = FrozenFixture.Commitment("ohpp.pc1.context.status", statusBytes),
                ["time"] = FrozenFixture.Commitment("ohpp.pc1.context.time", timeBytes),
                ["trust"] = FrozenFixture.Commitment("ohpp.pc1.context.trust", trustBytes),
            },
            ["lengths"] = new Dictionary<string, object>
            {
                ["ledger"] = ledgerBytes.Length,
                ["policy"] = policyBytes.Length,
                ["status"] = statusBytes.Length,
                ["time"] = timeBytes.Length,
                ["trust"] = trustBytes.Length,
            },
            ["originals"] = new Dictionary<string, object>
            {
                ["ledger"] = Convert.ToBase64String(ledgerBytes),
                ["policy"] = Convert.ToBase64String(policyBytes),
                ["status"] = Convert.ToBase64String(statusBytes),
                ["time"] = Convert.ToBase64String(timeBytes),
                ["trust"] = Convert.ToBase64String(trustBytes),
            },
            // S3C2 archive: canonical environment-free readSet envelope
            // separate from the closed Context/snapshot shape, alongside
            // originals. Includes exact bytes by id for every row ref.
            ["readSet"] = statusWithReadSet.ReadSetEnvelope,
            ["readSetOriginals"] = statusWithReadSet.OriginalsById.ToDictionary(kv => kv.Key, kv => Convert.ToBase64String(kv.Value), StringComparer.Ordinal),
            // S3C3: exact typed source inputs from actual immutable held
            // inputs, separate from frozen Context/snapshots.
            ["sourceInputs"] = sourceInputs,
        };
        if (acceptanceEventBytes is not null && firstArrivalEventBytes is not null)
        {
            envelope["events"] = new Dictionary<string, object>
            {
                ["acceptance"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(acceptanceEventBytes)),
                ["first-arrival"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(firstArrivalEventBytes)),
            };
        }
        var snapshots = Encoding.UTF8.GetBytes(ToJcsOrdinal(envelope));
        var readSetBytes = Encoding.UTF8.GetBytes(ToJcsOrdinal(statusWithReadSet.ReadSetEnvelope));
        var sourceInputsBytes = Encoding.UTF8.GetBytes(ToJcsOrdinal(sourceInputs));
        return new TypedContextDigest(FrozenFixture.Commitment("ohpp.pc1.record.context", bytes), bytes, snapshots, readSetBytes, sourceInputsBytes);
    }

    private static string ToJcsString(JsonElement el)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            WriteJcsElement(w, el);
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static Dictionary<string, object> Blob(string id, string digest, int length) => new()
    {
        ["digest"] = digest,
        ["id"] = id,
        ["length"] = length,
    };

    private string BuildEvidenceRecordBytes(JsonElement frame, GateSnapshot gate, string intentDigest, string decisionDigest, string receiptDigest)
    {
        // v5 closed EvidenceRecord shape (R-05): exact canonical bytes are
        // retained in custody, not just a digest summary.
        var evidence = frame.GetProperty("evidence");
        var record = new Dictionary<string, object>
        {
            ["attempt"] = null!,
            ["authorization"] = new Dictionary<string, object>
            {
                ["id"] = "fixture-auth",
                ["digest"] = FrozenFixture.Commitment("ohpp.pc1.record.authorization", Encoding.UTF8.GetBytes("fixture-auth")),
            },
            ["decision"] = new Dictionary<string, object> { ["digest"] = decisionDigest, ["id"] = "decision", ["length"] = evidence.GetProperty("decision").GetString()!.Length },
            ["enrollment"] = new Dictionary<string, object> { ["digest"] = _context.EnrollmentRecordId, ["id"] = _context.EnrollmentRecordId },
            ["evidence"] = new Dictionary<string, object> { ["digest"] = FrozenFixture.Commitment("ohpp.pc1.evidence", Encoding.UTF8.GetBytes(frame.GetRawText())), ["evidenceDigest"] = FrozenFixture.Commitment("ohpp.pc1.evidence", Encoding.UTF8.GetBytes(frame.GetRawText())) },
            ["id"] = "fixture-evidence-record-local",
            ["intake"] = new Dictionary<string, object> { ["digest"] = gate.AcceptanceId, ["id"] = gate.AcceptanceId },
            ["intent"] = new Dictionary<string, object> { ["digest"] = intentDigest, ["id"] = "intent", ["length"] = evidence.GetProperty("intent").GetString()!.Length },
            ["manifest"] = new Dictionary<string, object> { ["digest"] = FrozenFixture.Commitment("ohpp.pc1.manifest", Encoding.UTF8.GetBytes(evidence.GetProperty("manifest").GetRawText())), ["id"] = "manifest", ["length"] = evidence.GetProperty("manifest").GetRawText().Length },
            ["receipt"] = new Dictionary<string, object> { ["digest"] = receiptDigest, ["id"] = "receipt", ["length"] = evidence.GetProperty("receipt").GetString()!.Length },
            ["scope"] = ScopeDictionary(_context.Scope),
            ["v"] = 1,
        };
        // Attempt is linked to the held attempt bytes (from the intent payload).
        record["attempt"] = AttemptElement(frame);
        return ToJcsOrdinal(record);
    }


    private static string BuildSourceOriginalsEnvelope(FixtureContext held)
    {
        if (held.StoredBegin is null || held.StoredCapabilities is null
            || held.StoredFloorCanonical is null || held.StoredQualificationCanonical is null
            || held.StoredEnrollmentStart is null || held.StoredEnrollmentGrant is null
            || held.StoredMethodCanonical is null)
        {
            throw new InvalidOperationException("missing-source-originals");
        }

        var dict = new Dictionary<string, object>
        {
            ["begin"] = held.StoredBegin,
            ["capabilities"] = held.StoredCapabilities,
            ["enrollmentGrant"] = held.StoredEnrollmentGrant!,
            ["enrollmentStart"] = held.StoredEnrollmentStart!,
            ["floor"] = System.Convert.ToBase64String(held.StoredFloorCanonical),
            ["method"] = System.Convert.ToBase64String(held.StoredMethodCanonical),
            ["qualification"] = System.Convert.ToBase64String(held.StoredQualificationCanonical),
        };
        // Exact byte digests with domain commitments.
        var digests = new Dictionary<string, object>();
        digests["begin"] = FrozenFixture.Commitment("ohpp.pc1.review-admission", Encoding.UTF8.GetBytes(held.StoredBegin));
        digests["capabilities"] = FrozenFixture.Commitment("ohpp.pc1.capabilities", Encoding.UTF8.GetBytes(held.StoredCapabilities));
        digests["enrollmentGrant"] = FrozenFixture.Commitment("ohpp.pc1.enroll-grant", Encoding.UTF8.GetBytes(held.StoredEnrollmentGrant!));
        digests["enrollmentStart"] = FrozenFixture.Commitment("ohpp.pc1.enroll-start", Encoding.UTF8.GetBytes(held.StoredEnrollmentStart!));
        digests["floor"] = FrozenFixture.Commitment("ohpp.pc1.floor", held.StoredFloorCanonical);
        digests["method"] = FrozenFixture.Commitment("ohpp.pc1.record.apple-enrollment", held.StoredMethodCanonical);
        digests["qualification"] = FrozenFixture.Commitment("ohpp.pc1.record.qualification", held.StoredQualificationCanonical);
        var envelope = new Dictionary<string, object> { ["digests"] = digests, ["originals"] = dict, ["v"] = 1 };
        return ToJcsOrdinal(envelope);
    }

    private string BuildEvidenceRecordBytesForPost(GateSnapshot gate, LedgerSnapshot snapshot)
    {
        var intakeBytes = Convert.FromBase64String(gate.IntakeBytes);
        using var frame = JsonDocument.Parse(intakeBytes);
        var evidence = frame.RootElement.GetProperty("evidence");
        var intentDigest = FrozenFixture.Commitment("ohpp.pc1.intent", Encoding.UTF8.GetBytes(evidence.GetProperty("intent").GetString()!));
        var decisionDigest = FrozenFixture.Commitment("ohpp.pc1.decision", Encoding.UTF8.GetBytes(evidence.GetProperty("decision").GetString()!));
        var receiptDigest = FrozenFixture.Commitment("ohpp.pc1.receipt", Encoding.UTF8.GetBytes(evidence.GetProperty("receipt").GetString()!));
        return BuildEvidenceRecordBytes(frame.RootElement, gate, intentDigest, decisionDigest, receiptDigest);
    }

    private static JsonElement AttemptElement(JsonElement frame)
    {
        var intentToken = frame.GetProperty("evidence").GetProperty("intent").GetString()!;
        var payloadSegment = intentToken.Split('.')[1];
        var padded = payloadSegment.Replace('-', '+').Replace('_', '/');
        padded += new string('=', (4 - padded.Length % 4) % 4);
        using var doc = JsonDocument.Parse(Convert.FromBase64String(padded));
        return doc.RootElement.GetProperty("attempt").Clone();
    }

    private static Dictionary<string, object> ScopeDictionary(FixtureScope scope) => new()
    {
        ["bankId"] = scope.BankId,
        ["bankOrigin"] = scope.BankOrigin,
        ["environment"] = scope.Environment,
        ["registrationId"] = scope.RegistrationId,
        ["resolverId"] = scope.ResolverId,
        ["resolverOrigin"] = scope.ResolverOrigin,
        ["subjectId"] = scope.SubjectId,
        ["tenantId"] = scope.TenantId,
    };


    private static void WriteJcsElement(Utf8JsonWriter w, JsonElement el)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.Object:
                w.WriteStartObject();
                var props = new List<JsonProperty>();
                foreach (var prop in el.EnumerateObject()) props.Add(prop);
                props.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
                foreach (var prop in props)
                {
                    w.WritePropertyName(prop.Name);
                    WriteJcsElement(w, prop.Value);
                }

                w.WriteEndObject();
                break;
            case JsonValueKind.Array:
                w.WriteStartArray();
                foreach (var item in el.EnumerateArray()) WriteJcsElement(w, item);
                w.WriteEndArray();
                break;
            case JsonValueKind.String: w.WriteStringValue(el.GetString()); break;
            case JsonValueKind.Number: if (el.TryGetInt64(out var n)) w.WriteNumberValue(n); else w.WriteRawValue(el.GetRawText()); break;
            case JsonValueKind.True: w.WriteBooleanValue(true); break;
            case JsonValueKind.False: w.WriteBooleanValue(false); break;
            case JsonValueKind.Null: w.WriteNullValue(); break;
        }
    }

    private static byte[] BuildPolicyCanonical(FixtureContext held)
    {
        // S3A GREEN: exact v5 closed policy top level from frozen R-05 and
        // current held policy. floor/qualification are the exact canonical
        // JsonElement originals; limits is the exact {id,maxAmount,
        // maxTotal,currency,fee} set. No arbitrary v, no flattened policy
        // fields. Missing/malformed originals refuse via the custody
        // boundary throw consumed by the caller, never substituted.
        var policy = held.Policy;
        if (policy is null || held.StoredFloorCanonical is null || held.StoredFloorCanonical.Length == 0)
        {
            throw new InvalidOperationException("missing-policy-original");
        }

        if (held.StoredQualificationCanonical is null || held.StoredQualificationCanonical.Length == 0)
        {
            throw new InvalidOperationException("missing-policy-original");
        }

        JsonElement floor;
        JsonElement qualification;
        try
        {
            using var floorDoc = JsonDocument.Parse(held.StoredFloorCanonical);
            floor = floorDoc.RootElement.Clone();
            using var qualDoc = JsonDocument.Parse(held.StoredQualificationCanonical);
            qualification = qualDoc.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("missing-policy-original");
        }

        if (policy.PolicyVersion <= 0)
        {
            throw new InvalidOperationException("missing-policy-original");
        }

        var dict = new Dictionary<string, object>
        {
            ["floor"] = floor,
            ["limits"] = new Dictionary<string, object>
            {
                ["currency"] = policy.Currency,
                ["fee"] = policy.Fee,
                ["id"] = policy.LimitsId,
                ["maxAmount"] = policy.MaxAmount,
                ["maxTotal"] = policy.MaxTotal,
            },
            ["mandateId"] = policy.MandateId,
            ["mandateLimit"] = policy.MandateLimit,
            ["mandateRevision"] = policy.MandateRevision,
            ["policyVersion"] = policy.PolicyVersion,
            ["qualification"] = qualification,
        };
        return Encoding.UTF8.GetBytes(ToJcsOrdinal(dict));
    }

    private static byte[] BuildTrustCanonical(FixtureContext held)
    {
        var trust = held.Trust;
        if (trust is null)
        {
            throw new InvalidOperationException("missing-context-inputs");
        }

        // S3B exact trust closed set: no extra v.
        var dict = new Dictionary<string, object>
        {
            ["appId"] = trust.AppId,
            ["attesterId"] = trust.AttesterId,
            ["bankAudience"] = trust.BankAudience,
            ["descriptor"] = trust.Descriptor,
            ["policyId"] = trust.PolicyId,
            ["resolverAudience"] = trust.ResolverAudience,
            ["trustSetId"] = trust.TrustSetId,
        };
        return Encoding.UTF8.GetBytes(ToJcsOrdinal(dict));
    }

    private sealed record StatusWithReadSet(byte[] Bytes, Dictionary<string, object> ReadSetEnvelope, Dictionary<string, byte[]> OriginalsById, BankPrefixRow[] BankPrefix, ProviderPrefixRow[] ProviderPrefix);
    private sealed record BankPrefixRow(string Id, string Kind, string ResourceId, int Sequence, int SourceOrder, string RefDigest, byte[] CanonicalBytes, string PublisherId);
    private sealed record ProviderPrefixRow(string Id, int Sequence, int Order, string ObservationDigest, string RefDigest, byte[] CanonicalBytes, FixtureClockInterval Clock);

    // T2B1: ordered-history authority identity archived in intake
    // sourceInputs. The expected context is always re-derived from the
    // frozen appendix via FrozenFixture.Load().IndependentContext(), never
    // from the caller-held or mutated context. Bank ref is the retained
    // Bank policy wrapper (SourceOrder); provider ref is the retained
    // first provider import (Order). cutoffOrder is the acceptance order.
    // Full ordered-history comparison lives in HistoricalStatusMatches;
    // provider selection is enforced in BuildStatusCanonical.
    private static Dictionary<string, object> OrderedHistoryAuthority(FixtureContext expected)
    {
        if (expected.Status?.BankOriginals is null)
            throw new InvalidOperationException("missing-bank-originals");
        var bankPolicy = expected.Status.BankOriginals
            .Single(o => string.Equals(o.Observation.Kind, "policy", StringComparison.Ordinal));
        var providerImport = expected.ProviderImport
            ?? throw new InvalidOperationException("missing-provider-import");
        // Provider ref must be the first import in the retained prefix.
        if (expected.ProviderImportPrefix is not null && expected.ProviderImportPrefix.Count > 0)
        {
            if (!string.Equals(expected.ProviderImportPrefix[0].Id, providerImport.Id, StringComparison.Ordinal)
                || !string.Equals(expected.ProviderImportPrefix[0].RefDigest, providerImport.RefDigest, StringComparison.Ordinal))
                throw new InvalidOperationException("provider-prefix-mismatch");
        }
        return new Dictionary<string, object>
        {
            ["bankPrefixRef"] = new Dictionary<string, object>
            {
                ["cutoffOrder"] = bankPolicy.SourceOrder,
                ["digest"] = bankPolicy.RefDigest,
                ["id"] = bankPolicy.Id,
            },
            ["cutoffOrder"] = expected.AcceptanceOrder,
            ["providerPrefixRef"] = new Dictionary<string, object>
            {
                ["cutoffOrder"] = providerImport.Order,
                ["digest"] = providerImport.RefDigest,
                ["id"] = providerImport.Id,
            },
        };
    }

    /// <summary>Canonical grant original bytes: identical field set for intake
    /// acceptance-history and post effect-history, so an effect record can
    /// never diverge from the intake shape it is compared against.</summary>
    private static byte[] CanonicalGrantBytes(FixtureGrant grant)
    {
        var grantDict = new Dictionary<string, object>
        {
            ["currentHiMs"] = grant.CurrentHiMs,
            ["currentLoMs"] = grant.CurrentLoMs,
            ["issuer"] = grant.Issuer,
            ["kid"] = grant.Kid,
            ["originalHiMs"] = grant.OriginalHiMs,
            ["originalLoMs"] = grant.OriginalLoMs,
            ["purpose"] = grant.Purpose,
            ["resourceId"] = grant.ResourceId,
            ["scope"] = ScopeDictionary(grant.Scope),
        };
        return Encoding.UTF8.GetBytes(ToJcsOrdinal(grantDict));
    }

    /// <summary>Build a `{records, uses}` grantHistory from exact already-selected
    /// grants bound to one governing event. Records are canonical grant bytes
    /// from the selection itself; uses attach purpose, eventId/order/namespace
    /// and the validated governing clock. Original issuance is never used to
    /// authorize the event (current window + non-inverted check only).</summary>
    private static Dictionary<string, object> BuildEffectGrantHistory(
        IReadOnlyList<FixtureGrant> selected,
        FixtureClockInterval effectClock)
    {
        var records = new Dictionary<string, object>(StringComparer.Ordinal);
        var recordBytesById = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var uses = new List<(FixtureGrant Grant, Dictionary<string, object> Use)>();
        foreach (var grant in selected)
        {
            var grantBytes = CanonicalGrantBytes(grant);
            var digest = FrozenFixture.Commitment("ohpp.pc1.record.grant", grantBytes);
            var id = grant.Purpose + "/" + grant.Kid + "/" + grant.ResourceId;
            if (recordBytesById.TryGetValue(id, out var existingBytes))
            {
                if (!existingBytes.AsSpan().SequenceEqual(grantBytes))
                {
                    throw new InvalidOperationException("missing-grant-history");
                }
            }
            else
            {
                recordBytesById.Add(id, grantBytes);
                records.Add(id, Convert.ToBase64String(grantBytes));
            }

            uses.Add((grant, new Dictionary<string, object>
            {
                ["clock"] = new Dictionary<string, object> { ["hi"] = effectClock.HiMs, ["lo"] = effectClock.LoMs, ["sourceId"] = effectClock.SourceId },
                ["eventId"] = "fixture-post-terminal",
                ["eventOrder"] = 21,
                ["grantRef"] = new Dictionary<string, object> { ["digest"] = digest, ["id"] = id },
                ["namespace"] = "bank",
                ["purpose"] = grant.Purpose,
            }));
        }

        var orderedUses = uses
            .Select(u => u.Use)
            .OrderBy(u => (string)u["namespace"], StringComparer.Ordinal)
            .ThenBy(u => (int)u["eventOrder"])
            .ThenBy(u => (string)u["purpose"], StringComparer.Ordinal)
            .ThenBy(u => (string)u["eventId"], StringComparer.Ordinal)
            .Cast<object>()
            .ToArray();
        return new Dictionary<string, object>
        {
            ["records"] = records,
            ["uses"] = orderedUses,
        };
    }

    private static Dictionary<string, object> BuildGrantHistory(FixtureContext held)
    {
        // T2B2: archive the independently provisioned grant originals
        // actually used for acceptance and the governing event each
        // original binds. Every event order is either the actual ledger
        // order (Bank wrappers 2..6, provider import 1, first arrival
        // 18, acceptance 19) or a namespace-scoped synthetic ordinal
        // carried only in this fixture archive; clocks alone
        // distinguish authorities. A record binds multiple governing
        // events via repeat uses only when the canonical bytes are
        // identical; differing duplicate bytes refuse.
        if (held.Time is null)
        {
            throw new InvalidOperationException("missing-grant-history");
        }

        if (!held.Time.BankEvents.TryGetValue("acceptance", out FixtureClockInterval? acceptanceClock) || acceptanceClock is null)
        {
            throw new InvalidOperationException("missing-grant-history");
        }

        var providerImport = held.ProviderImport
            ?? throw new InvalidOperationException("missing-grant-history");
        var providerOriginal = held.ProviderOriginal
            ?? throw new InvalidOperationException("missing-grant-history");
        var bankOriginals = held.Status?.BankOriginals
            ?? throw new InvalidOperationException("missing-grant-history");
        // Fixed fixture Bank wrapper resources: the branch selects the
        // held typed wrapper by exact known resource only; it never
        // mints a grant from observed contents.
        var fixedBankResources = new[] { "fixture-policy", "fixture-qualification", "fixture-trust", "test-registration", "fixture-enrollment-record" };
        var bankWrappers = fixedBankResources
            .Select(resourceId => bankOriginals.SingleOrDefault(o =>
                string.Equals(o.Observation.ResourceId, resourceId, StringComparison.Ordinal)
                && string.Equals(o.Observation.Kind, resourceId == "fixture-policy" ? "policy" : resourceId == "fixture-qualification" ? "qualification" : resourceId == "fixture-trust" ? "vendor-trust" : resourceId == "test-registration" ? "registration" : "enrollment", StringComparison.Ordinal)
                && o.Observation.Scope == held.Scope)
                ?? throw new InvalidOperationException("missing-grant-history"))
            .ToArray();
        // (Purpose, Issuer, Kid, ResourceId, EventId, EventOrder,
        //  Namespace, RequireCurrent, RequireOriginal). Original window is
        // required by default; current-only uses set RequireOriginal false
        // so a later-current grant is not refused for missing the original.
        var catalog = new List<(string Purpose, string Issuer, string Kid, string ResourceId, string EventId, int EventOrder, string Namespace, bool RequireCurrent, bool RequireOriginal)>();
        void Add(string purpose, string issuer, string kid, string resourceId, string eventId, int order, string ns, bool req, bool reqOrig = true) =>
            catalog.Add((purpose, issuer, kid, resourceId, eventId, order, ns, req, reqOrig));
        // Bank status publish: actual wrapper orders/clocks/identities.
        foreach (var wrapper in bankWrappers)
        {
            Add("ohpp.pc1.bank-status-publish", "test-bank", "test-bank", wrapper.Observation.ResourceId,
                "bank-status-publish/" + wrapper.Id, wrapper.SourceOrder, "bank", true);
        }
        // Bank acceptance topology (actual immutable ledger positions).
        Add("ohpp.pc1.provider-status-import", "test-bank", "intent-bank", "test-registration", providerImport.Id, providerImport.Order, "bank", true);
        Add("ohpp.pc1.relay-intake", "test-resolver", "relay-resolver", "fixture-request", "fixture-first-arrival", 18, "bank", true);
        // Bank historical applications (synthetic ordinals, not positions).
        Add("ohpp.pc1.capabilities", "test-resolver", "cap-resolver", "fixture-capabilities", "capabilities", 0, "resolver-capabilities", false);
        Add("ohpp.pc1.capabilities", "test-resolver", "cap-resolver", "fixture-capabilities", "selection", 0, "resolver-capabilities", true, false);
        Add("ohpp.pc1.capabilities", "test-resolver", "cap-resolver", "fixture-capabilities", "intent", 0, "resolver-capabilities", true, false);
        Add("ohpp.pc1.capabilities", "test-resolver", "cap-resolver", "fixture-capabilities", "begin", 0, "resolver-capabilities", true, false);
        Add("ohpp.pc1.enroll-start", "test-bank", "enroll-bank", "fixture-enroll", "start", 0, "bank-enrollment", false);
        Add("ohpp.pc1.enroll-grant", "test-bank", "enroll-bank", "fixture-enroll", "finish", 0, "bank-enrollment", false);
        Add("ohpp.pc1.intent", "test-bank", "intent-bank", "intent-bank", "begin", 0, "bank-intent", true, false);
        Add("ohpp.pc1.intent", "test-bank", "intent-bank", "intent-bank", "intent", 0, "bank-intent", true);
        Add("ohpp.pc1.intent", "test-bank", "intent-bank", "intent-bank", "confirm", 0, "bank-intent", true, false);
        Add("ohpp.pc1.review-admission", "test-bank", "review-bank", "review-bank", "begin", 0, "bank-review", true);
        Add("ohpp.pc1.review-admission", "test-bank", "review-bank", "review-bank", "confirm", 0, "bank-review", true);
        // Resolver application (separate authority namespace).
        Add("ohpp.pc1.decision", "test-attester", "test-credential", "test-credential", "check", 0, "resolver-application", true);
        Add("ohpp.pc1.receipt", "test-resolver", "receipt-resolver", "receipt-resolver", "check", 0, "resolver-application", true, false);
        Add("ohpp.pc1.receipt", "test-resolver", "receipt-resolver", "receipt-resolver", "receipt", 0, "resolver-application", true);
        Add("ohpp.pc1.provider-status", "test-resolver", "receipt-resolver", "test-registration", "fixture-provider-status-issuance", 0, "resolver-status", true);
        // Acceptance current authorization for the two context roles.
        Add("ohpp.pc1.resolver-principal", "test-bank", "receipt-resolver", "test-registration", "fixture-acceptance-event", held.AcceptanceOrder, "bank", true, false);
        Add("ohpp.pc1.bank-registration", "test-bank", "intent-bank", "test-registration", "fixture-acceptance-event", held.AcceptanceOrder, "bank", true, false);
        Add("ohpp.pc1.intent", "test-bank", "intent-bank", "intent-bank", "fixture-acceptance-event", held.AcceptanceOrder, "bank", true, false);
        Add("ohpp.pc1.review-admission", "test-bank", "review-bank", "review-bank", "fixture-acceptance-event", held.AcceptanceOrder, "bank", true, false);
        Add("ohpp.pc1.receipt", "test-resolver", "receipt-resolver", "receipt-resolver", "fixture-acceptance-event", held.AcceptanceOrder, "bank", true, false);
        var records = new Dictionary<string, object>(StringComparer.Ordinal);
        var recordBytesById = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var uses = new List<object>();
        foreach (var entry in catalog)
        {
            FixtureClockInterval governingClock;
            if (string.Equals(entry.EventId, "fixture-provider-status-issuance", StringComparison.Ordinal))
            {
                governingClock = providerOriginal.Observed;
            }
            else if (string.Equals(entry.EventId, "fixture-acceptance-event", StringComparison.Ordinal))
            {
                governingClock = acceptanceClock;
            }
            else if (string.Equals(entry.EventId, providerImport.Id, StringComparison.Ordinal))
            {
                governingClock = providerImport.Clock;
            }
            else if (string.Equals(entry.EventId, "fixture-first-arrival", StringComparison.Ordinal))
            {
                if (!held.Time.BankEvents.TryGetValue("intake", out FixtureClockInterval? intakeClock) || intakeClock is null)
                {
                    throw new InvalidOperationException("missing-grant-history");
                }
                governingClock = intakeClock;
            }
            else if (entry.EventId.StartsWith("bank-status-publish/", StringComparison.Ordinal))
            {
                var wrapperId = entry.EventId.Substring("bank-status-publish/".Length);
                var wrapper = bankWrappers.SingleOrDefault(w => string.Equals(w.Id, wrapperId, StringComparison.Ordinal))
                    ?? throw new InvalidOperationException("missing-grant-history");
                governingClock = wrapper.Clock;
            }
            else if (held.Time.BankEvents.TryGetValue(entry.EventId, out FixtureClockInterval? bankClock) && bankClock is not null)
            {
                governingClock = bankClock;
            }
            else if (held.Time.ResolverEvents.TryGetValue(entry.EventId, out FixtureClockInterval? resolverClock) && resolverClock is not null)
            {
                governingClock = resolverClock;
            }
            else
            {
                throw new InvalidOperationException("missing-grant-history");
            }

            // Non-inverted windows: an inverted original or current window
            // is never a valid authority window.
            if (governingClock.LoMs > governingClock.HiMs)
            {
                throw new InvalidOperationException("missing-grant-history");
            }

            var candidates = held.Grants
                .Where(g => g.Scope == held.Scope
                    && string.Equals(g.Purpose, entry.Purpose, StringComparison.Ordinal)
                    && string.Equals(g.Issuer, entry.Issuer, StringComparison.Ordinal)
                    && string.Equals(g.Kid, entry.Kid, StringComparison.Ordinal)
                    && string.Equals(g.ResourceId, entry.ResourceId, StringComparison.Ordinal)
                    && g.OriginalLoMs <= g.OriginalHiMs
                    && g.CurrentLoMs <= g.CurrentHiMs
                    && (!entry.RequireOriginal
                        || (g.OriginalLoMs <= governingClock.LoMs
                            && governingClock.HiMs <= g.OriginalHiMs))
                    && (!entry.RequireCurrent
                        || (g.CurrentLoMs <= governingClock.LoMs
                            && governingClock.HiMs <= g.CurrentHiMs)))
                .ToList();
            if (candidates.Count != 1)
            {
                throw new InvalidOperationException("missing-grant-history");
            }

            var grant = candidates[0];
            var grantBytes = CanonicalGrantBytes(grant);
            var digest = FrozenFixture.Commitment("ohpp.pc1.record.grant", grantBytes);
            var id = entry.Purpose + "/" + entry.Kid + "/" + entry.ResourceId;
            if (recordBytesById.TryGetValue(id, out var existingBytes))
            {
                if (!existingBytes.AsSpan().SequenceEqual(grantBytes))
                {
                    throw new InvalidOperationException("missing-grant-history");
                }
            }
            else
            {
                recordBytesById.Add(id, grantBytes);
                records.Add(id, Convert.ToBase64String(grantBytes));
            }

            uses.Add((object)new Dictionary<string, object>
            {
                ["clock"] = new Dictionary<string, object> { ["hi"] = governingClock.HiMs, ["lo"] = governingClock.LoMs, ["sourceId"] = governingClock.SourceId },
                ["eventId"] = entry.EventId,
                ["eventOrder"] = entry.EventOrder,
                ["grantRef"] = new Dictionary<string, object> { ["digest"] = digest, ["id"] = id },
                ["namespace"] = entry.Namespace,
                ["purpose"] = entry.Purpose,
            });
        }

        var orderedUses = uses
            .Select(u => (Dictionary<string, object>)u)
            .OrderBy(u => (string)u["namespace"], StringComparer.Ordinal)
            .ThenBy(u => (int)u["eventOrder"])
            .ThenBy(u => (string)u["purpose"], StringComparer.Ordinal)
            .ThenBy(u => (string)u["eventId"], StringComparer.Ordinal)
            .Cast<object>()
            .ToArray();
        return new Dictionary<string, object>
        {
            ["records"] = records,
            ["uses"] = orderedUses,
        };
    }

    private static Dictionary<string, object> BuildSourceInputs(FixtureContext held, string phase, FixtureTimeSnapshot? timeOverride, StatusWithReadSet statusWithReadSet, Dictionary<string, object>? effectGrantHistory = null)
    {
        int cutoff = string.Equals(phase, "effect", StringComparison.Ordinal) ? 21 : held.AcceptanceOrder;
        var eventId = string.Equals(phase, "effect", StringComparison.Ordinal) ? "fixture-post-terminal" : "fixture-acceptance-event";
        // S3 readback gap 1: archived intake eventClock is the actual
        // acceptance event clock bound to eventId/eventOrder above, not
        // first-arrival "intake". first-arrival remains the separate saved
        // record. Missing acceptance clock refuses; no empty clock
        // substitution. Effect uses the effect clock, same rule.
        var effectiveTime = timeOverride ?? held.Time;
        var eventClockKey = string.Equals(phase, "effect", StringComparison.Ordinal) ? "effect" : "acceptance";
        if (effectiveTime is null || !effectiveTime.BankEvents.TryGetValue(eventClockKey, out var eventClock))
        {
            throw new InvalidOperationException("missing-event-clock");
        }

        var grants = held.Grants
            .Where(g => g.Scope == held.Scope)
            .OrderBy(g => g.Purpose, StringComparer.Ordinal)
            .ThenBy(g => g.Kid, StringComparer.Ordinal)
            .ThenBy(g => g.ResourceId, StringComparer.Ordinal)
            .Select(g => (object)new Dictionary<string, object>
            {
                ["currentHiMs"] = g.CurrentHiMs,
                ["currentLoMs"] = g.CurrentLoMs,
                ["issuer"] = g.Issuer,
                ["kid"] = g.Kid,
                ["originalHiMs"] = g.OriginalHiMs,
                ["originalLoMs"] = g.OriginalLoMs,
                ["purpose"] = g.Purpose,
                ["resourceId"] = g.ResourceId,
                ["scope"] = ScopeDictionary(g.Scope),
            })
            .ToArray();
        // Grant refs are record commitments over the canonical JCS of the
        // typed grant shape, matched against the actual used held grants.
        var grantRefs = held.Grants
            .Where(g => g.Scope == held.Scope)
            .OrderBy(g => g.Purpose, StringComparer.Ordinal)
            .ThenBy(g => g.Kid, StringComparer.Ordinal)
            .ThenBy(g => g.ResourceId, StringComparer.Ordinal)
            .Select(g =>
            {
                var grantDict = new Dictionary<string, object>
                {
                    ["currentHiMs"] = g.CurrentHiMs,
                    ["currentLoMs"] = g.CurrentLoMs,
                    ["issuer"] = g.Issuer,
                    ["kid"] = g.Kid,
                    ["originalHiMs"] = g.OriginalHiMs,
                    ["originalLoMs"] = g.OriginalLoMs,
                    ["purpose"] = g.Purpose,
                    ["resourceId"] = g.ResourceId,
                    ["scope"] = ScopeDictionary(g.Scope),
                };
                var grantBytes = Encoding.UTF8.GetBytes(ToJcsOrdinal(grantDict));
                return (object)new Dictionary<string, object>
                {
                    ["digest"] = FrozenFixture.Commitment("ohpp.pc1.record.grant", grantBytes),
                    ["id"] = g.Purpose + "/" + g.Kid + "/" + g.ResourceId,
                };
            })
            .ToArray();
        var bankClockKeys = BankSnapshotClockKeys.Append("acceptance");
        if (phase == "effect") bankClockKeys = bankClockKeys.Append("effect");

        var bankPrefixEntries = statusWithReadSet.BankPrefix
            .Select(r => (object)new Dictionary<string, object>
            {
                ["id"] = r.Id,
                ["kind"] = r.Kind,
                ["publisherId"] = r.PublisherId,
                ["refDigest"] = r.RefDigest,
                ["resourceId"] = r.ResourceId,
                ["sequence"] = r.Sequence,
                ["sourceOrder"] = r.SourceOrder,
            })
            .ToArray();
        var bankPrefixOriginals = statusWithReadSet.BankPrefix
            .ToDictionary(r => r.Id, r => Convert.ToBase64String(r.CanonicalBytes), StringComparer.Ordinal);
        var providerPrefixEntries = statusWithReadSet.ProviderPrefix
            .Select(r => (object)new Dictionary<string, object>
            {
                ["clock"] = new Dictionary<string, object> { ["hi"] = r.Clock.HiMs, ["lo"] = r.Clock.LoMs, ["sourceId"] = r.Clock.SourceId },
                ["id"] = r.Id,
                ["observationDigest"] = r.ObservationDigest,
                ["order"] = r.Order,
                ["refDigest"] = r.RefDigest,
                ["sequence"] = r.Sequence,
            })
            .ToArray();
        var providerPrefixOriginals = statusWithReadSet.ProviderPrefix
            .ToDictionary(r => r.Id, r => Convert.ToBase64String(r.CanonicalBytes), StringComparer.Ordinal);
        var sourceInputs = new Dictionary<string, object>
        {
            ["bankHistoryPrefix"] = bankPrefixEntries,
            ["bankHistoryPrefixOriginals"] = bankPrefixOriginals,
            ["eventClock"] = new Dictionary<string, object> { ["hi"] = eventClock.HiMs, ["lo"] = eventClock.LoMs, ["sourceId"] = eventClock.SourceId },
            ["eventId"] = eventId,
            ["eventOrder"] = cutoff,
            ["grantRefs"] = grantRefs,
            ["grants"] = grants,
            ["pinnedKeys"] = held.PinnedKeys.OrderBy(kv => kv.Key, StringComparer.Ordinal).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal),
            ["providerHistoryPrefix"] = providerPrefixEntries,
            ["providerHistoryPrefixOriginals"] = providerPrefixOriginals,
            ["scope"] = ScopeDictionary(held.Scope),
            ["trustedClocks"] = new Dictionary<string, object>
            {
                ["bankEvents"] = BuildClockMap(effectiveTime.BankEvents, bankClockKeys),
                ["resolverEvents"] = BuildClockMap(effectiveTime.ResolverEvents, ResolverClockKeys),
            },
        };
        if (string.Equals(phase, "intake", StringComparison.Ordinal))
        {
            var expected = FrozenFixture.Load().IndependentContext();
            sourceInputs["orderedHistoryAuthority"] = OrderedHistoryAuthority(expected);
            sourceInputs["grantHistory"] = BuildGrantHistory(held);
        }
        else if (string.Equals(phase, "effect", StringComparison.Ordinal))
        {
            if (effectGrantHistory is null)
            {
                throw new InvalidOperationException("missing-grant-history");
            }

            sourceInputs["grantHistory"] = effectGrantHistory;
        }
        return sourceInputs;
    }

    private static StatusWithReadSet BuildStatusCanonical(FixtureContext held, string phase)
    {
        var status = held.Status;
        if (status is null)
        {
            throw new InvalidOperationException("missing-context-inputs");
        }

        // S3C1 exact closed projection from selected originals only.
        int cutoff = string.Equals(phase, "effect", StringComparison.Ordinal) ? 21 : held.AcceptanceOrder;
        var bankOriginals = status.BankOriginals;
        if (bankOriginals is null || bankOriginals.Count == 0)
        {
            throw new InvalidOperationException("missing-status-original");
        }

        var requiredBank = new (string Kind, string Resource)[]
        {
            ("policy", "fixture-policy"),
            ("qualification", "fixture-qualification"),
            ("vendor-trust", "fixture-trust"),
            ("enrollment", held.EnrollmentRecordId),
            ("registration", "test-registration"),
        };
        // S3C4 collect once: each exact five typed wrapper is selected a
        // single time here and reused for projection and rows below.
        var selectedWrappers = new List<FixtureBankStatusOriginal>();
        var selectedObservations = new List<JsonElement>();
        foreach (var (kind, resourceId) in requiredBank)
        {
            var best = bankOriginals
                .Where(o => string.Equals(o.Observation.Kind, kind, StringComparison.Ordinal)
                    && string.Equals(o.Observation.ResourceId, resourceId, StringComparison.Ordinal)
                    && o.Observation.Scope == held.Scope
                    && o.SourceOrder < cutoff)
                .OrderByDescending(o => o.Observation.Sequence)
                .FirstOrDefault();
            if (best is null)
            {
                throw new InvalidOperationException("missing-status-original");
            }

            using var doc = JsonDocument.Parse(best.CanonicalBytes);
            if (!doc.RootElement.TryGetProperty("observation", out var observation))
            {
                throw new InvalidOperationException("missing-status-original");
            }

            selectedWrappers.Add(best);
            selectedObservations.Add(observation.Clone());
        }

        // Projection uses the first four Bank observations; the
        // registration Bank observation is a distinct read-set row only.
        var selected = selectedObservations.Take(4).ToList();

        // Provider registration: exact signed payload from verified held
        // ProviderOriginal; agreement with the typed original fields is
        // the custody refusal condition.
        var providerOriginal = held.ProviderOriginal;
        var providerImport = held.ProviderImport;
        if (providerOriginal is null || providerImport is null)
        {
            throw new InvalidOperationException("missing-status-original");
        }

        if (!string.Equals(providerOriginal.Kind, "registration", StringComparison.Ordinal)
            || !string.Equals(providerOriginal.ResourceId, "test-registration", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("missing-status-original");
        }

        var segments = providerOriginal.SignedOriginal.Split('.');
        if (segments.Length != 3)
        {
            throw new InvalidOperationException("missing-status-original");
        }

        var payloadSegment = segments[1].Replace('-', '+').Replace('_', '/');
        payloadSegment += new string('=', (4 - payloadSegment.Length % 4) % 4);
        byte[] payloadBytes;
        try
        {
            payloadBytes = Convert.FromBase64String(payloadSegment);
        }
        catch (FormatException)
        {
            throw new InvalidOperationException("missing-status-original");
        }

        using var providerDoc = JsonDocument.Parse(payloadBytes);
        var providerPayload = providerDoc.RootElement.Clone();
        // Exact signed wrapper agreement: all Status payload fields must
        // match the typed original and held scope; any divergence refuses
        // rather than substituting a projected row.
        try
        {
            if (providerPayload.GetProperty("authorityId").GetString() != providerOriginal.AuthorityId
                || providerPayload.GetProperty("kind").GetString() != providerOriginal.Kind
                || providerPayload.GetProperty("resourceId").GetString() != providerOriginal.ResourceId
                || providerPayload.GetProperty("sequence").GetInt32() != providerOriginal.Sequence
                || providerPayload.GetProperty("state").GetString() != providerOriginal.State
                || providerPayload.GetProperty("effectiveAt").GetInt64() != providerOriginal.EffectiveAtMs
                || providerPayload.GetProperty("validUntil").GetInt64() != providerOriginal.ValidUntilMs
                || providerPayload.GetProperty("observed").GetProperty("sourceId").GetString() != providerOriginal.Observed.SourceId
                || providerPayload.GetProperty("observed").GetProperty("lo").GetInt64() != providerOriginal.Observed.LoMs
                || providerPayload.GetProperty("observed").GetProperty("hi").GetInt64() != providerOriginal.Observed.HiMs)
            {
                throw new InvalidOperationException("missing-status-original");
            }

            var signedScope = providerPayload.GetProperty("scope");
            if (signedScope.GetProperty("environment").GetString() != held.Scope.Environment
                || signedScope.GetProperty("bankId").GetString() != held.Scope.BankId
                || signedScope.GetProperty("resolverId").GetString() != held.Scope.ResolverId
                || signedScope.GetProperty("tenantId").GetString() != held.Scope.TenantId
                || signedScope.GetProperty("subjectId").GetString() != held.Scope.SubjectId
                || signedScope.GetProperty("registrationId").GetString() != held.Scope.RegistrationId
                || signedScope.GetProperty("bankOrigin").GetString() != held.Scope.BankOrigin
                || signedScope.GetProperty("resolverOrigin").GetString() != held.Scope.ResolverOrigin)
            {
                throw new InvalidOperationException("missing-status-original");
            }
        }
        catch (Exception ex) when (ex is KeyNotFoundException || (ex is InvalidOperationException invalidEx && invalidEx.Message != "missing-status-original"))
        {
            throw new InvalidOperationException("missing-status-original");
        }

        if (providerImport.Scope != held.Scope
            || !string.Equals(providerImport.AuthorityId, providerOriginal.AuthorityId, StringComparison.Ordinal)
            || !string.Equals(providerImport.ResourceId, providerOriginal.ResourceId, StringComparison.Ordinal)
            || providerImport.Sequence != providerOriginal.Sequence
            || providerImport.Order >= cutoff)
        {
            throw new InvalidOperationException("missing-status-original");
        }

        // T2B1 final provider selection checkpoint: derive the relevant
        // ordered provider prefix and require the pure selection helper to
        // pick highest proven sequence / first ordered import. Fixed
        // fixture provisions only one signed original (providerOriginal);
        // any before-cutoff relevant entry without a corresponding
        // independently signed original refuses. Exact wrapper bytes are
        // validated by the lower archived-prefix loops.
        var orderedPrefix = held.ProviderImportPrefix
            ?? throw new InvalidOperationException("missing-status-original");
        var relevantPrefix = orderedPrefix
            .Where(x => x.Scope == held.Scope
                && string.Equals(x.AuthorityId, providerOriginal.AuthorityId, StringComparison.Ordinal)
                && string.Equals(x.ResourceId, providerOriginal.ResourceId, StringComparison.Ordinal)
                && x.Order > 0 && x.Order < cutoff)
            .OrderBy(x => x.Order)
            .ToArray();
        if (relevantPrefix.Length == 0)
            throw new InvalidOperationException("missing-status-original");
        if (relevantPrefix.Select(x => x.Order).Distinct().Count() != relevantPrefix.Length
            || relevantPrefix.Select(x => x.Id).Distinct(StringComparer.Ordinal).Count() != relevantPrefix.Length)
            throw new InvalidOperationException("missing-status-original");
        // Every relevant row must be the independently known signed
        // sequence; other not-provisioned sequences refuse.
        foreach (var relevant in relevantPrefix)
        {
            if (relevant.Sequence != providerOriginal.Sequence)
                throw new InvalidOperationException("missing-status-original");
            if (!string.Equals(
                    FrozenFixture.Commitment("ohpp.pc1.provider-status", Encoding.UTF8.GetBytes(providerOriginal.SignedOriginal)),
                    relevant.ObservationDigest, StringComparison.Ordinal))
                throw new InvalidOperationException("missing-status-original");
        }
        var selection = StrictEvidenceVerifier.SelectProviderRegistrationForTest(
            held.Scope,
            new[] { providerOriginal },
            relevantPrefix.ToList(),
            cutoff);
        if (selection.Check != ProviderSelectionCheck.Pass
            || selection.Sequence != providerOriginal.Sequence
            || !string.Equals(selection.RefId, providerImport.Id, StringComparison.Ordinal)
            || !string.Equals(selection.RefDigest, providerImport.RefDigest, StringComparison.Ordinal)
            || selection.SourceOrder != providerImport.Order)
            throw new InvalidOperationException("missing-status-original");
        var selectedFirstImport = relevantPrefix
            .Where(x => x.Sequence == selection.Sequence)
            .OrderBy(x => x.Order)
            .First();
        if (!string.Equals(selectedFirstImport.Id, selection.RefId, StringComparison.Ordinal)
            || !string.Equals(selectedFirstImport.RefDigest, selection.RefDigest, StringComparison.Ordinal)
            || selectedFirstImport.Order != selection.SourceOrder
            || selectedFirstImport.Clock.LoMs != selection.ImportClockLoMs)
            throw new InvalidOperationException("missing-status-original");
        // Scalar must be the selected first record (clock via full record).
        if (!string.Equals(providerImport.Id, selectedFirstImport.Id, StringComparison.Ordinal)
            || !string.Equals(providerImport.RefDigest, selectedFirstImport.RefDigest, StringComparison.Ordinal)
            || providerImport.Order != selectedFirstImport.Order
            || providerImport.Clock != selectedFirstImport.Clock)
            throw new InvalidOperationException("missing-status-original");

        selected.Add(providerPayload);
        // Exact canonical provider StatusImport bytes must agree with
        // the scalar import ref; divergence refuses instead of repairing.
        // S3D1: when independently handed exact bytes are provisioned,
        // they must equal the modeled canonical bytes (never silently
        // substituted); in the normal gate a missing exact original fails.
        var canonicalImport = FrozenFixture.CanonicalStatusImportBytes(providerImport, providerOriginal, providerImport.ObservationDigest);
        if (FrozenFixture.Commitment("ohpp.pc1.record.status-import", canonicalImport) != providerImport.RefDigest)
        {
            throw new InvalidOperationException("missing-status-original");
        }

        if (providerImport.CanonicalOriginal is null)
        {
            throw new InvalidOperationException("missing-status-original");
        }

        if (providerImport.CanonicalOriginal.Length == 0
            || !providerImport.CanonicalOriginal.AsSpan().SequenceEqual(canonicalImport)
            || FrozenFixture.Commitment("ohpp.pc1.record.status-import", providerImport.CanonicalOriginal) != providerImport.RefDigest)
        {
            throw new InvalidOperationException("missing-status-original");
        }

        if (FrozenFixture.Commitment("ohpp.pc1.provider-status", Encoding.UTF8.GetBytes(providerOriginal.SignedOriginal)) != providerImport.ObservationDigest)
        {
            throw new InvalidOperationException("missing-status-original");
        }

        // Sorted kind/resource, unique by kind/resource.
        var sortedElements = selected
            .OrderBy(e => e.GetProperty("kind").GetString()!, StringComparer.Ordinal)
            .ThenBy(e => e.GetProperty("resourceId").GetString()!, StringComparer.Ordinal)
            .ToArray();
        var observations = sortedElements
            .Select(e => (object)e.Clone())
            .ToArray();
        var dict = new Dictionary<string, object>
        {
            ["observations"] = observations,
            ["registrationImport"] = new Dictionary<string, object>
            {
                ["hi"] = providerImport.Clock.HiMs,
                ["lo"] = providerImport.Clock.LoMs,
                ["sourceId"] = providerImport.Clock.SourceId,
            },
        };
        var statusBytes = Encoding.UTF8.GetBytes(ToJcsOrdinal(dict));
        // S3C2 archive: same selections as the projection. One row per
        // pinned (authorityId,kind,resourceId), ASCII order, each row
        // exactly {source,authorityId,kind,resourceId,sequence,sourceOrder,originalRef}.
        // originalRef is Ref(id,digest) with the frozen domains, never a
        // floating latest. Original bytes archived by id alongside the
        // canonical readSet envelope, separate from the closed snapshot.
        var originalsById = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var rows = new List<object>();
        foreach (var best in selectedWrappers)
        {
            originalsById[best.Id] = best.CanonicalBytes;
            rows.Add(new Dictionary<string, object>
            {
                ["authorityId"] = best.Observation.AuthorityId,
                ["kind"] = best.Observation.Kind,
                ["originalRef"] = new Dictionary<string, object>
                {
                    ["digest"] = FrozenFixture.Commitment("ohpp.pc1.record.bank-status-observation", best.CanonicalBytes),
                    ["id"] = best.Id,
                },
                ["resourceId"] = best.Observation.ResourceId,
                ["sequence"] = best.Observation.Sequence,
                ["source"] = "bank-observation",
                ["sourceOrder"] = best.SourceOrder,
            });
        }

        var prefix = held.ProviderImportPrefix ?? new List<FixtureStatusImport>();
        var prefixEntries = new List<object>();
        foreach (var entry in prefix.Where(p => p.Scope == held.Scope && p.Order < cutoff).OrderBy(p => p.Order))
        {
            if (string.Equals(entry.AuthorityId, "test-resolver", StringComparison.Ordinal)
                && string.Equals(entry.ResourceId, "test-registration", StringComparison.Ordinal)
                && entry.Sequence == providerOriginal.Sequence)
            {
                // S3D1: mandatory prefix requires each stored exact wrapper
                // + ref to match the independent modeled canonical byte
                // contract; archive the provided original, never a
                // recanonicalized copy. A missing exact original fails the
                // normal gate. Scenario histories that lack it are left to
                // the pure verifier and never reach this gate path.
                if (entry.CanonicalOriginal is null || entry.CanonicalOriginal.Length == 0)
                {
                    throw new InvalidOperationException("missing-status-original");
                }

                var modeledEntryBytes = FrozenFixture.CanonicalStatusImportBytes(entry, providerOriginal, entry.ObservationDigest);
                if (!entry.CanonicalOriginal.AsSpan().SequenceEqual(modeledEntryBytes)
                    || FrozenFixture.Commitment("ohpp.pc1.record.status-import", entry.CanonicalOriginal) != entry.RefDigest)
                {
                    throw new InvalidOperationException("missing-status-original");
                }

                var entryBytes = entry.CanonicalOriginal;
                prefixEntries.Add(new Dictionary<string, object>
                {
                    ["authorityId"] = entry.AuthorityId,
                    ["kind"] = "registration",
                    ["originalRef"] = new Dictionary<string, object>
                    {
                        ["digest"] = entry.RefDigest,
                        ["id"] = entry.Id,
                    },
                    ["resourceId"] = entry.ResourceId,
                    ["sequence"] = entry.Sequence,
                    ["source"] = "provider-import",
                    ["sourceOrder"] = entry.Order,
                });
            }
        }

        // Selected ProviderImport canonical bytes + exact JWS.
        originalsById[providerImport.Id] = canonicalImport;
        originalsById["provider-jws"] = Encoding.UTF8.GetBytes(providerOriginal.SignedOriginal);
        rows.Add(new Dictionary<string, object>
        {
            ["authorityId"] = providerOriginal.AuthorityId,
            ["kind"] = "registration",
            ["originalRef"] = new Dictionary<string, object>
            {
                ["digest"] = providerImport.RefDigest,
                ["id"] = providerImport.Id,
            },
            ["resourceId"] = providerOriginal.ResourceId,
            ["sequence"] = providerOriginal.Sequence,
            ["source"] = "provider-import",
            ["sourceOrder"] = providerImport.Order,
        });

        // Canonical ordered rows: authorityId, kind, resourceId ASCII.
        var orderedRows = rows
            .OrderBy(r => ((Dictionary<string, object>)r)["authorityId"].ToString(), StringComparer.Ordinal)
            .ThenBy(r => ((Dictionary<string, object>)r)["kind"].ToString(), StringComparer.Ordinal)
            .ThenBy(r => ((Dictionary<string, object>)r)["resourceId"].ToString(), StringComparer.Ordinal)
            .ToArray();
        var eventId = string.Equals(phase, "effect", StringComparison.Ordinal) ? "fixture-post-terminal" : "fixture-acceptance-event";
        var eventOrder = cutoff;
        var readSet = new Dictionary<string, object>
        {
            ["eventAuthority"] = "test-bank",
            ["eventId"] = eventId,
            ["eventOrder"] = eventOrder,
            ["prefix"] = prefixEntries.ToArray(),
            ["rows"] = orderedRows,
            ["scope"] = ScopeDictionary(held.Scope),
        };
        // Archive complete Bank and Provider available history prefixes:
        // every BankOriginal with SourceOrder < cutoff (sorted by order),
        // carrying exact wrapper bytes and metadata, for provenance. The
        // distinct registration Bank wrapper is included there too.
        var bankPrefix = bankOriginals
            .Where(o => o.SourceOrder < cutoff && o.Observation.Scope == held.Scope)
            .OrderBy(o => o.SourceOrder)
            .ThenBy(o => o.Id, StringComparer.Ordinal)
            .Select(o => new BankPrefixRow(o.Id, o.Observation.Kind, o.Observation.ResourceId, o.Observation.Sequence, o.SourceOrder, o.RefDigest, o.CanonicalBytes, o.PublisherId))
            .ToArray();
        // S3 readback gap 2: archive exact held canonical bytes only.
        // Every before-cutoff relevant prefix entry must carry exact held
        // canonical bytes with a verified StatusImport ref; never retain a
        // reconstructed placeholder. The selected provider import above
        // already proved its exact bytes equal the modeled canonical
        // bytes and its ref digest, so this is the same fail-closed rule
        // applied to each archived prefix row. Scenario-model entries
        // without exact bytes never reach this gate archive path.
        var providerPrefixRows = new List<ProviderPrefixRow>();
        foreach (var p in prefix.Where(p => p.Scope == held.Scope && p.Order < cutoff).OrderBy(p => p.Order))
        {
            if (p.CanonicalOriginal is null || p.CanonicalOriginal.Length == 0)
            {
                throw new InvalidOperationException("missing-status-original");
            }
            var modeledBytes = FrozenFixture.CanonicalStatusImportBytes(p, providerOriginal, p.ObservationDigest);
            if (!p.CanonicalOriginal.AsSpan().SequenceEqual(modeledBytes)
                || FrozenFixture.Commitment("ohpp.pc1.record.status-import", p.CanonicalOriginal) != p.RefDigest)
            {
                throw new InvalidOperationException("missing-status-original");
            }
            providerPrefixRows.Add(new ProviderPrefixRow(p.Id, p.Sequence, p.Order, p.ObservationDigest, p.RefDigest, p.CanonicalOriginal, p.Clock));
        }
        return new StatusWithReadSet(statusBytes, readSet, originalsById, bankPrefix, providerPrefixRows.ToArray());
    }

    private static readonly string[] BankSnapshotClockKeys = { "start", "finish", "selection", "intent", "begin", "confirm", "intake" };
    private static readonly string[] ResolverClockKeys = { "capabilities", "submit", "receipt", "check" };

    private static Dictionary<string, object> BuildClockMap(IReadOnlyDictionary<string, FixtureClockInterval> source, IEnumerable<string> keys)
    {
        var map = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            if (!source.TryGetValue(key, out var clock))
            {
                throw new InvalidOperationException("missing-time-original");
            }
            map[key] = new Dictionary<string, object> { ["hi"] = clock.HiMs, ["lo"] = clock.LoMs, ["sourceId"] = clock.SourceId };
        }
        return map;
    }

    private static byte[] BuildTimeCanonical(FixtureContext held, string phase, FixtureTimeSnapshot? timeOverride = null)
    {
        var time = timeOverride ?? held.Time ?? throw new InvalidOperationException("missing-context-inputs");
        // Acceptance has its own record, not a field in the closed time snapshot.
        var bankKeys = phase == "effect" ? BankSnapshotClockKeys.Append("effect") : BankSnapshotClockKeys;
        var dict = new Dictionary<string, object>
        {
            ["bankEvents"] = BuildClockMap(time.BankEvents, bankKeys),
            ["resolverEvents"] = BuildClockMap(time.ResolverEvents, ResolverClockKeys),
        };
        return Encoding.UTF8.GetBytes(ToJcsOrdinal(dict));
    }

    private static byte[] BuildLedgerCanonical(FixtureContext held, GateSnapshot gate, string phase, long availableMinor)
    {
        _ = phase;
        if (held.Policy is null || held.Terms is null)
        {
            throw new InvalidOperationException("missing-context-inputs");
        }

        // S3B exact ledger closed set: no extra v. available is the actual
        // snapshot AvailableMinor passed down, never inferred from
        // DebitCount or a hardcoded balance.
        var dict = new Dictionary<string, object>
        {
            ["available"] = availableMinor,
            ["currency"] = "GBP",
            ["destinationRevision"] = held.Terms.DestinationRevision,
            ["mandateRevision"] = held.Policy.MandateRevision,
            ["operationId"] = held.OperationId,
            ["requestId"] = held.RequestId,
            ["revision"] = held.Revision,
        };
        return Encoding.UTF8.GetBytes(ToJcsOrdinal(dict));
    }

    private static string ToJcsOrdinal(IDictionary<string, object> dict)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            WriteJcsOrdinal(w, dict);
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static void WriteJcsOrdinal(Utf8JsonWriter w, IDictionary<string, object> dict)
    {
        w.WriteStartObject();
        foreach (var key in dict.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            w.WritePropertyName(key);
            WriteJcsValue(w, dict[key]);
        }

        w.WriteEndObject();
    }

    private static void WriteJcsValue(Utf8JsonWriter w, object value)
    {
        switch (value)
        {
            case IDictionary<string, object> nested: WriteJcsOrdinal(w, nested); break;
            case System.Collections.IEnumerable and not string and not System.Collections.IDictionary:
                w.WriteStartArray();
                foreach (var item in (System.Collections.IEnumerable)value) WriteJcsValue(w, item!);
                w.WriteEndArray();
                break;
            case System.Collections.IDictionary dict:
                w.WriteStartObject();
                var keys = new List<string>();
                foreach (System.Collections.DictionaryEntry entry in dict) keys.Add(entry.Key.ToString()!);
                keys.Sort(StringComparer.Ordinal);
                foreach (var key in keys)
                {
                    w.WritePropertyName(key);
                    WriteJcsValue(w, dict[key]!);
                }

                w.WriteEndObject();
                break;
            case string s: w.WriteStringValue(s); break;
            case int i: w.WriteNumberValue(i); break;
            case uint u: w.WriteNumberValue(u); break;
            case long l: w.WriteNumberValue(l); break;
            case JsonElement nested: WriteJcsElement(w, nested); break;
            default: w.WriteStringValue(value?.ToString() ?? string.Empty); break;
        }
    }

    /// <summary>Test-only retrieval of persisted gate custody for reopen
    /// verification. Returns null when unavailable.</summary>
    /// <summary>Test-only: retained typed originals envelope (or null).</summary>
    public string? ReadSourceOriginalsForTest() =>
        ContinuityFailed ? null : _store.Read().Snapshot?.Gate?.SourceOriginalsBytes;

    public GateSnapshot? ReadSnapshotGateForTest()
    {
        if (ContinuityFailed)
        {
            return null;
        }

        var read = _store.Read();
        return read.Status == LedgerReadStatus.Found ? read.Snapshot?.Gate : null;
    }

    public GateReadResult ReadLedger()
    {
        if (ContinuityFailed)
        {
            return new GateReadResult(-1, null, 0, null, null)
            {
                Status = "unavailable",
            };
        }

        var read = _store.Read();
        if (read.Status != LedgerReadStatus.Found || read.Snapshot?.Gate is null)
        {
            // Unknown or unproved continuity is unavailable, never zero.
            return new GateReadResult(-1, null, 0, null, null)
            {
                Status = "unavailable",
            };
        }

        var snap = read.Snapshot;
        var gate = snap.Gate;
        // Independent ledger read, separate from signing: balance/marker/
        // debit come from the stored ledger record, not from a result string.
        var marker = string.IsNullOrWhiteSpace(gate.TerminalMarker) ? null : gate.TerminalMarker;
        var token = string.IsNullOrWhiteSpace(gate.OutcomeToken) ? null : gate.OutcomeToken;
        if (marker is not null && token is not null)
        {
            if (_publicPoint is null || !BankOutcomeSigner.Verify(token, snap.AvailableMinor, _publicPoint.Value))
            {
                return new GateReadResult(snap.AvailableMinor, null, 0, null, gate.AcceptedCounter)
                {
                    Status = "unavailable",
                };
            }
        }

        return new GateReadResult(
            snap.AvailableMinor,
            marker,
            gate.DebitCount,
            token,
            string.IsNullOrWhiteSpace(gate.AcceptanceId) ? null : gate.AcceptedCounter)
        {
            Status = "found",
        };
    }

    /// <summary>Step 6H: exact authorized read with separate scoped
    /// current outcome-read authority and explicit checkpoint/public-key
    /// continuity across close. No signer is needed for retrieval, and
    /// merely knowing the request id grants nothing.</summary>
    public GateReadResult ReadOutcome(string operationId, AuthenticatedIdentity reader)
    {
        if (!GrantAuthorizes(_context, reader, "ohpp.pc1.outcome-read", "ledger-owner", "test-bank"))
        {
            return new GateReadResult(-1, null, 0, null, null)
            {
                Status = "unavailable",
            };
        }

        if (!string.Equals(operationId, _context.OperationId, StringComparison.Ordinal))
        {
            return new GateReadResult(-1, null, 0, null, null)
            {
                Status = "unavailable",
            };
        }

        var ledger = ReadLedger();
        return ledger;
    }

    private static bool HasHeldOutcomeReadGrant(FixtureContext held, FixtureContext caller)
    {
        foreach (var grant in held.Grants)
        {
            if (!string.Equals(grant.Purpose, "ohpp.pc1.outcome-read", StringComparison.Ordinal))
            {
                continue;
            }

            if (grant.Scope != held.Scope || grant.Scope != caller.Scope)
            {
                continue;
            }

            if (!string.Equals(grant.ResourceId, held.OperationId, StringComparison.Ordinal))
            {
                continue;
            }

            if (!string.Equals(grant.Issuer, "test-bank", StringComparison.Ordinal)
                || !string.Equals(grant.Kid, "ledger-owner", StringComparison.Ordinal))
            {
                continue;
            }

            if (grant.CurrentLoMs > grant.CurrentHiMs || grant.OriginalLoMs > grant.OriginalHiMs)
            {
                continue;
            }

            if (held.Time is null || !held.Time.BankEvents.TryGetValue("effect", out var effect))
            {
                continue;
            }

            if (effect.LoMs < grant.CurrentLoMs || effect.HiMs > grant.CurrentHiMs)
            {
                continue;
            }

            return true;
        }

        return false;
    }

    private static bool HasHeldCancelGrantForRead(FixtureContext held, FixtureContext caller) =>
        HasHeldCancelGrant(held, caller);

    public long AvailableMinor =>
        ContinuityFailed
            ? 10000
            : _store.Read() is { Status: LedgerReadStatus.Found, Snapshot: not null } snapshot
            ? snapshot.Snapshot!.AvailableMinor
            : 10000;
    public bool ChallengeConsumed =>
        ContinuityFailed ? false : _store.Read().Snapshot?.Gate?.ChallengeConsumed ?? false;
    public long LedgerDebitCount =>
        ContinuityFailed ? 0 : _store.Read().Snapshot?.Gate?.DebitCount ?? 0;
    public string? TerminalMarker =>
        ContinuityFailed ? null : _store.Read().Snapshot?.Gate?.TerminalMarker;
    public uint? PersistedCounter =>
        ContinuityFailed ? null : _store.Read().Snapshot?.Gate is { AcceptedCounter: var c } and { AcceptanceId: var id } g && !string.IsNullOrWhiteSpace(id) ? c : null;

    public void Dispose() { }
}

/// <summary>Test-only Bank outcome signer, in-memory P-256, platform
/// implementation. The private scalar is ephemeral and never logged or
/// persisted; only the compact JWS reaches the store.</summary>
internal sealed class TestOutcomeSigner
{
    private int _count;

    public int SignCount => Volatile.Read(ref _count);

    public string Sign(string payloadJson)
    {
        Interlocked.Increment(ref _count);
        var header = Encoding.UTF8.GetBytes("{\"alg\":\"ES256\",\"kid\":\"ledger-bank\",\"typ\":\"ohpp.pc1.bank-outcome\"}");
        var headerB64 = Convert.ToBase64String(header).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        var payloadB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(payloadJson)).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        var input = Encoding.ASCII.GetBytes(headerB64 + "." + payloadB64);
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var raw = signer.SignData(input, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return headerB64 + "." + payloadB64 + "." + Convert.ToBase64String(raw).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }
}

public sealed class BankOutcomeSigner
{
    private static int _signCount;
    private static readonly ECDsa Signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    public BankOutcomeSigner() { }

    public static int SignCount => Volatile.Read(ref _signCount);

    public static void ResetSignCount() => Volatile.Write(ref _signCount, 0);

    private static ECParameters? _publicParameters;

    public static ECParameters ExportPublicParameters()
    {
        _publicParameters = Signer.ExportParameters(false);
        return _publicParameters.Value;
    }

    public string Sign(string payloadJson) => Sign(payloadJson, 0);

    public string Sign(string payloadJson, long balanceAfterMinor)
    {
        Interlocked.Increment(ref _signCount);
        var header = Encoding.UTF8.GetBytes("{\"alg\":\"ES256\",\"kid\":\"ledger-bank\",\"typ\":\"ohpp.pc1.bank-outcome\"}");
        var headerB64 = Convert.ToBase64String(header).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        var payloadB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(payloadJson)).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        var input = Encoding.ASCII.GetBytes(headerB64 + "." + payloadB64);
        var raw = Signer.SignData(input, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return headerB64 + "." + payloadB64 + "." + Convert.ToBase64String(raw).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }

    public static bool Verify(string token, long balanceAfterMinor) =>
        _publicParameters is not null && Verify(token, balanceAfterMinor, _publicParameters.Value);

    public static bool Verify(string token, long balanceAfterMinor, ECParameters publicParameters)
    {
        _ = balanceAfterMinor;
        try
        {
            var parts = token.Split('.');
            if (parts.Length != 3)
            {
                return false;
            }

            using var verify = ECDsa.Create();
            verify.ImportParameters(publicParameters);
            var input = Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]);
            var sig = Convert.FromBase64String(parts[2].Replace('-', '+').Replace('_', '/') + new string('=', (4 - parts[2].Length % 4) % 4));
            return verify.VerifyData(input, sig, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch
        {
            return false;
        }
    }
}

public sealed record GateIntakeResult(string Status, string OperationId);
public sealed record GateAcceptResult(string Status, string AcceptanceId);
public sealed record GatePostResult(string Status, string OutcomeToken);
public sealed record GateCancelResult(string Status, string OutcomeToken);
/// <summary>Test-supplied preauthenticated identity (fixture seam).
/// Name/principal and Scope only: no grants, status, or time come from
/// the caller. Actual grant authorization is held independently by the
/// gate's own context.</summary>
public sealed record AuthenticatedIdentity(string Principal, FixtureScope Scope);

public sealed record GateReadResult(long BalanceMinor, string? Marker, long DebitCount, string? OutcomeToken, uint? PersistedCounter)
{
    public string Status { get; init; } = "found";
}
