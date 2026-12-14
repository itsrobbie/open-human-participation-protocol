using System.Text;
using Bank.Domain.StrictLab;

namespace Bank.Services.StrictLab;

/// <summary>
/// First Bank slice commands (corrected contract section 4 timeline):
/// RecordInitiation at T+4, Select at T+6 from the original Capabilities
/// issued at T+5, IssueIntent revision 1 at T+8 expiring T+308.
/// Each command runs in a host-supplied fenced transaction, rechecks
/// Core/enrolled-epoch/grants against held ordered histories, and holds
/// (commits nothing) on unknown, stale, inconsistent or unavailable
/// authority or custody. No caller-provided verdict is ever accepted;
/// no alternate pool, workflow or debit exists in this slice.
/// </summary>
public sealed class StrictLabCeremony(
    IStrictLabTransactionFactory transactions,
    IStrictLabIntentSigner? intentSigner)
{
    // ---------- 1. Initiation + floor at T+4 ----------
    // Rediscovery rule (all commands): a uniqueness conflict rolls back
    // and re-runs the ENTIRE ordinary fenced command under the new
    // snapshot - same authorization, same scoped lookup, same checks.
    // There is no second minimal lookup path.
    public Task<StrictLabInitiationResult> RecordInitiationAsync(
        byte[] initiationBytes, StrictLabOriginator originator, CancellationToken cancellationToken = default)
        => RecordInitiationCoreAsync(initiationBytes, originator, 0, cancellationToken);

    private async Task<StrictLabInitiationResult> RecordInitiationCoreAsync(
        byte[] initiationBytes, StrictLabOriginator originator, int rediscoveryDepth, CancellationToken cancellationToken = default)
    {
        if (initiationBytes is null || initiationBytes.Length == 0)
            return new(StrictLabOutcome.Hold, "", "");
        var canonical = StrictLabCodec.Canonicalize(initiationBytes);
        if (canonical is null || !canonical.AsSpan().SequenceEqual(initiationBytes))
        { return new(StrictLabOutcome.Hold, "", ""); }
        if (!StrictLabShapes.TryParseInitiation(canonical, out var parsed) || parsed is null)
        { return new(StrictLabOutcome.Hold, "", ""); }
        var initiationDigest = StrictLabShapes.InitiationDigest(canonical);

        await using var tx = await transactions.BeginAsync(cancellationToken);
        var held = await tx.ReadHeldSnapshotAsync(cancellationToken);
        if (held is null) { await tx.CompleteAsync(false, cancellationToken); return new(StrictLabOutcome.Hold, "", ""); }
        // Scoped authorization first: scope, namespace, mandate and the
        // current scoped initiation grant. Failures reveal no operation ID.
        // Terms/limits bind only the first-commit path below; an existing
        // row is recovered or conflicted by exact bytes, never re-judged
        // against today's terms.
        if (!StrictLabShapes.ScopeEquals(parsed.Scope, held.Scope)
            || !StrictLabShapes.ScopeEquals(originator.Scope, held.Scope)
            || parsed.MandateId != held.MandateId)
            return new(StrictLabOutcome.Unauthorized, "", "");
        var fenceClock = new StrictLabClock(heldScopeClockSource(held, parsed), tx.Fence.TickMs, tx.Fence.TickMs);
        if (!HasScopedGrant(held, "ohpp.pc1.initiation", originator.Principal, parsed.InitiationId, fenceClock))
        { return new(StrictLabOutcome.Unauthorized, "", ""); }
        if (!CoreActive(held, fenceClock, tx.Fence.Order))
        { return new(StrictLabOutcome.Hold, "", ""); }
        if (!PolicyTrustOriginalsValid(held))
        { return new(StrictLabOutcome.Hold, "", ""); }
        var floorCanonical = StrictLabShapes.FloorJcs(held.Floor);
        var floorDigest = StrictLabCodec.Commitment("ohpp.pc1.floor", floorCanonical);
        var existing = await tx.LoadInitiationAsync(
            held.Environment, held.Scope.BankId, held.Scope.TenantId, held.Scope.SubjectId, held.ExpectedRequestId,
            originator.Namespace, parsed.InitiationId, cancellationToken);
        if (existing is not null)
        {
            if (!existing.CanonicalInitiationBytes.AsSpan().SequenceEqual(canonical)
                || existing.InitiationDigest != initiationDigest
                || existing.FloorDigest != floorDigest
                || existing.MandateId != parsed.MandateId)
                return new(StrictLabOutcome.Conflict, existing.OperationId, initiationDigest);
            if (!await TryCommitAsync(tx, cancellationToken)) return new(StrictLabOutcome.Hold, "", ""); return new(StrictLabOutcome.RecoveredOriginal, existing.OperationId, initiationDigest);
        }

        if (!TermsEqual(parsed.Terms, held.InstructionTerms)
            || parsed.Terms.DestinationRevision != held.CurrentDestinationRevision
            || !SatisfiesLimits(parsed.Terms, held.Limits, held.MandateLimitMinor, held.AvailableMinor))
            return new(StrictLabOutcome.Unauthorized, "", "");

        var record = new StrictLabInitiationRecord(
            held.Environment, held.Scope.BankId, held.Scope.TenantId, held.Scope.SubjectId, held.ExpectedRequestId,
            originator.Namespace, parsed.InitiationId, parsed.MandateId,
            initiationDigest, canonical,
            held.ExpectedOperationId,
            EffectDedupeId(held.Environment, held.Scope.BankId, held.Scope.TenantId, held.Scope.SubjectId, held.ExpectedRequestId, originator.Namespace, parsed.InitiationId),
            1, floorDigest, floorCanonical, held.ExpectedDiscoveryNonce,
            held.Floor.PolicyId, StrictLabCodec.Commitment("ohpp.pc1.record.policy", held.PolicyRecordJcs),
            held.Floor.TrustSetId, StrictLabCodec.Commitment("ohpp.pc1.record.trust", held.TrustRecordJcs),
            held.Qualification.Id, held.QualificationRefDigest,
            StrictLabShapes.TermsJcs(parsed.Terms),
            tx.Fence.TickMs, tx.Fence.Order);
        try { await tx.InsertInitiationAsync(record, cancellationToken); }
        catch (Exception ex) when (IsUniqueViolation(ex))
        {
            // Concurrent duplicate won: roll back and rediscover through
            // the SAME ordinary fenced path under the new snapshot.
            await tx.CompleteAsync(false, cancellationToken);
            if (rediscoveryDepth >= 1) return new(StrictLabOutcome.Hold, "", "");
            return await RecordInitiationCoreAsync(initiationBytes, originator, rediscoveryDepth + 1, cancellationToken);
        }
        if (!await TryCommitAsync(tx, cancellationToken)) return new(StrictLabOutcome.Hold, "", ""); return new(StrictLabOutcome.Committed, record.OperationId, initiationDigest);
    }

    // ---------- 2. Selection at T+6 ----------
    public Task<StrictLabSelectionResult> SelectAsync(
        string operationId, string capabilitiesToken, StrictLabOriginator caller, CancellationToken cancellationToken = default)
        => SelectCoreAsync(operationId, capabilitiesToken, caller, 0, cancellationToken);

    private async Task<StrictLabSelectionResult> SelectCoreAsync(
        string operationId, string capabilitiesToken, StrictLabOriginator caller, int rediscoveryDepth, CancellationToken cancellationToken = default)
    {
        await using var tx = await transactions.BeginAsync(cancellationToken);
        var held = await tx.ReadHeldSnapshotAsync(cancellationToken);
        if (held is null || string.IsNullOrEmpty(operationId))
            return new(StrictLabOutcome.Hold, "", null, null);
        var callerClock = new StrictLabClock(tx.Fence.ClockSourceId, tx.Fence.TickMs, tx.Fence.TickMs);
        if (!CallerAuthorized(held, caller, callerClock))
            return new(StrictLabOutcome.Hold, "", null, null);
        var initiation = await LoadInitiationForOperationAsync(tx, held, caller, operationId, cancellationToken);
        if (initiation is not null && initiation.OriginatorNamespace != caller.Namespace)
            return new(StrictLabOutcome.Hold, "", null, null);
        if (initiation is null) return new(StrictLabOutcome.Hold, "", null, null);
        var tickClock = new StrictLabClock(tx.Fence.ClockSourceId, tx.Fence.TickMs, tx.Fence.TickMs);
        if (!CoreActive(held, tickClock, tx.Fence.Order) || !EnrollmentActive(held, tickClock, tx.Fence.Order))
            return new(StrictLabOutcome.Hold, "", null, null);
        if (!PinnedInitiationMatchesHeld(initiation, held, tickClock))
            return new(StrictLabOutcome.Hold, "", null, null);

        // Verify the externally supplied, independently signed Capabilities
        // under the expected Resolver capability key/purpose/grant.
        var capCheck = StrictLabCodec.VerifyEs256(
            capabilitiesToken ?? string.Empty, held.CapabilityKid, StrictLabShapes.CapabilitiesTyp,
            held.CapabilityPointB64Url, StrictLabCodec.MaxLabTokenAsciiBytes, StrictLabCodec.MaxLabPayloadDecodedBytes);
        if (capCheck == StrictLabCodec.TokenCheck.Invalid)
            return new(StrictLabOutcome.Hold, "", null, null);
        if (capCheck == StrictLabCodec.TokenCheck.Indeterminate)
            return new(StrictLabOutcome.Hold, "", null, null);
        var payloadBytes = StrictLabCodec.DecodeB64(capabilitiesToken!.Split('.')[1]);
        if (payloadBytes is null || !StrictLabShapes.TryParseCapabilitiesPayload(payloadBytes, out var caps) || caps is null)
            return new(StrictLabOutcome.Hold, "", null, null);
        var capabilitiesDigest = StrictLabCodec.Commitment(
            "ohpp.pc1.capabilities", Encoding.UTF8.GetBytes(capabilitiesToken));
        if (!StrictLabShapes.ScopeEquals(caps.Scope, held.Scope)
            || caps.DiscoveryNonce != initiation.ExpectedDiscoveryNonce
            || !InHalfOpen(caps.IssuedAt, caps.ExpiresAt, tx.Fence.TickMs / 1000L)
            || caps.IssuedAt != LabEpochSeconds + 5
            || caps.ExpiresAt != LabEpochSeconds + 65
            || !tx.Fence.TickMs.Equals((LabEpochSeconds + 6) * 1000L))
            return new(StrictLabOutcome.Hold, "", null, null);
        if (!HasScopedGrant(held, "ohpp.pc1.capabilities", held.CapabilityKid, "capabilities", tickClock, originalTickMs: (LabEpochSeconds + 5) * 1000L))
            return new(StrictLabOutcome.Hold, "", null, null);
        if (!StrictLabShapes.IsCanonicalOfferOrder(caps.Offers))
            return new(StrictLabOutcome.Hold, "", null, null);
        var eligible = caps.Offers.Where(o => OfferMatchesPinned(o, initiation, held)).ToList();
        if (eligible.Count != 1)
            return new(StrictLabOutcome.Hold, "", null, null);
        var selected = eligible[0];
        if (!ProviderFirstImportSelected(held, tickClock, tx.Fence.Order, out var selectedImport) || selectedImport is null)
            return new(StrictLabOutcome.Hold, "", null, null);

        var existingSelection = await tx.LoadSelectionAsync(operationId, cancellationToken);
        if (existingSelection is not null)
        {
            if (existingSelection.CapabilitiesDigest != capabilitiesDigest)
                return new(StrictLabOutcome.Conflict, capabilitiesDigest, existingSelection.SelectedSelection, existingSelection.SelectedEnrollment);
            if (!existingSelection.CapabilitiesOriginalBytes.AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(capabilitiesToken)))
                return new(StrictLabOutcome.Conflict, capabilitiesDigest, existingSelection.SelectedSelection, existingSelection.SelectedEnrollment);
            if (!await TryCommitAsync(tx, cancellationToken)) return new(StrictLabOutcome.Hold, "", null, null); return new(StrictLabOutcome.RecoveredOriginal, capabilitiesDigest, existingSelection.SelectedSelection, existingSelection.SelectedEnrollment);
        }

        var record = new StrictLabSelectionRecord(
            operationId, capabilitiesDigest, Encoding.UTF8.GetBytes(capabilitiesToken),
            SelectionRef(selected.Selection), EnrollmentRef(selected.Enrollment),
            ImportProvenanceRef(held, selectedImport),
            tx.Fence.ClockSourceId, tx.Fence.Order, tx.Fence.TickMs, tx.Fence.Order);
        try
        {
            await tx.InsertSelectionAsync(record, cancellationToken);
            await tx.InsertExpectedIntentAsync(new StrictLabExpectedIntent(
                operationId, held.ExpectedRequestId, held.ExpectedChallenge, false), cancellationToken);
        }
        catch (Exception ex) when (IsUniqueViolation(ex))
        {
            await tx.CompleteAsync(false, cancellationToken);
            if (rediscoveryDepth >= 1) return new(StrictLabOutcome.Hold, "", null, null);
            return await SelectCoreAsync(operationId, capabilitiesToken, caller, rediscoveryDepth + 1, cancellationToken);
        }
        if (!await TryCommitAsync(tx, cancellationToken)) return new(StrictLabOutcome.Hold, "", null, null); return new(StrictLabOutcome.Committed, capabilitiesDigest, record.SelectedSelection, record.SelectedEnrollment);
    }

    // ---------- 3. Intent at T+8 (expires T+308) ----------
    public Task<StrictLabIntentResult> IssueIntentAsync(
        string operationId, StrictLabOriginator caller, CancellationToken cancellationToken = default)
        => IssueIntentCoreAsync(operationId, caller, 0, cancellationToken);

    private async Task<StrictLabIntentResult> IssueIntentCoreAsync(
        string operationId, StrictLabOriginator caller, int rediscoveryDepth, CancellationToken cancellationToken = default)
    {
        await using var tx = await transactions.BeginAsync(cancellationToken);
        var held = await tx.ReadHeldSnapshotAsync(cancellationToken);
        if (held is null || string.IsNullOrEmpty(operationId))
            return new(StrictLabOutcome.Hold, null, null, null, null);
        var tickClock = new StrictLabClock(tx.Fence.ClockSourceId, tx.Fence.TickMs, tx.Fence.TickMs);
        if (!CallerAuthorized(held, caller, tickClock))
            return new(StrictLabOutcome.Hold, null, null, null, null);
        var initiation = await LoadInitiationForOperationAsync(tx, held, caller, operationId, cancellationToken);
        if (initiation is null || initiation.OriginatorNamespace != caller.Namespace)
            return new(StrictLabOutcome.Hold, null, null, null, null);
        if (!PinnedInitiationMatchesHeld(initiation, held, tickClock))
            return new(StrictLabOutcome.Hold, null, null, null, null);
        if (!IntentCurrentInstructionOk(initiation, held))
            return new(StrictLabOutcome.Hold, null, null, null, null);
        var selection = await tx.LoadSelectionAsync(operationId, cancellationToken);
        if (selection is null) return new(StrictLabOutcome.Hold, null, null, null, null);
        if (selection.TickMs >= tx.Fence.TickMs || selection.Order >= tx.Fence.Order)
            return new(StrictLabOutcome.Hold, null, null, null, null);
        if (!CoreActive(held, tickClock, tx.Fence.Order) || !EnrollmentActive(held, tickClock, tx.Fence.Order))
            return new(StrictLabOutcome.Hold, null, null, null, null);
        // Recheck Capabilities grant: original issuance at T+5, current
        // applicability at the actual issuance tick (T+8).
        if (!HasScopedGrant(held, "ohpp.pc1.capabilities", held.CapabilityKid, "capabilities", tickClock, originalTickMs: (LabEpochSeconds + 5) * 1000L))
            return new(StrictLabOutcome.Hold, null, null, null, null);
        // Pinned Bank Intent grant/key: full issuer/scope/resource/window.
        if (!HasScopedGrant(held, "ohpp.pc1.intent", held.IntentKid, "intent", tickClock)
            || !GrantEquals(held.IntentGrant, held))
            return new(StrictLabOutcome.Hold, null, null, null, null);

        var expectation = await tx.LoadExpectedIntentAsync(operationId, cancellationToken);
        if (expectation is null || expectation.RequestId != initiation.RequestId
            || expectation.Challenge != held.ExpectedChallenge)
            return new(StrictLabOutcome.Hold, null, null, null, null);

        var existing = await tx.LoadIntentAsync(operationId, 1, cancellationToken);
        if (existing is null && tx.Fence.TickMs != (LabEpochSeconds + 8) * 1000L)
            return new(StrictLabOutcome.Hold, null, null, null, null); // fresh issuance only at T+8
        if (existing is not null && !InHalfOpen((LabEpochSeconds + 8) * 1000L, (LabEpochSeconds + 308) * 1000L, tx.Fence.TickMs))
            return new(StrictLabOutcome.Hold, null, null, null, null); // recovery only inside original window
        if (expectation.Minted && existing is null)
            return new(StrictLabOutcome.Hold, null, null, null, null); // committed custody missing: never re-mint
        if (existing is not null)
        {
            var custodyOk = await tx.VerifyIntentCustodyAsync(
                operationId, 1, existing.IntentToken, existing.IntentDigest, cancellationToken);
            if (!custodyOk) return new(StrictLabOutcome.Hold, null, null, null, null);
            if (!expectation.Minted
                || expectation.IntentGrantRef != existing.IntentGrantRef
                || expectation.IssuedIntentDigest != existing.IntentDigest
                || expectation.CapabilitiesDigest != existing.CapabilitiesDigest
                || expectation.FloorDigest != existing.FloorDigest
                || expectation.RequestId != existing.RequestId
                || expectation.Challenge != existing.Challenge)
                return new(StrictLabOutcome.Hold, null, null, null, null);
            if (!await TryCommitAsync(tx, cancellationToken)) return new(StrictLabOutcome.Hold, null, null, null, null); return new(StrictLabOutcome.RecoveredOriginal, existing.IntentToken, existing.IntentDigest, existing.RequestId, existing.Challenge);
        }

        if (intentSigner is null || intentSigner.Kid != held.IntentKid)
            return new(StrictLabOutcome.Hold, null, null, null, null);

        var enrollment = held.EnrollmentRecord.Enrollment;
        var issuedAt = LabEpochSeconds + 8;
        var expiresAt = LabEpochSeconds + 308;
        var pinnedTerms = ParsePinnedTerms(initiation.InstructionTermsJcs);
        if (pinnedTerms is null) return new(StrictLabOutcome.Hold, null, null, null, null);
        var attemptJcs = StrictLabShapes.AttemptJcs(
            held.Scope, held.ExpectedSelection, enrollment,
            initiation.OperationId, initiation.RequestId, 1,
            held.ExpectedChallenge, issuedAt, expiresAt);
        var payloadJcs = StrictLabShapes.IntentPayloadJcs(
            attemptJcs, pinnedTerms, selection.CapabilitiesDigest, initiation.FloorDigest);
        var headerJson = "{\"alg\":\"ES256\",\"kid\":\"" + held.IntentKid + "\",\"typ\":\"ohpp.pc1.intent\"}";
        var signingInput = StrictLabCodec.B64(Encoding.UTF8.GetBytes(headerJson)) + "."
            + StrictLabCodec.B64(payloadJcs);
        byte[] signature;
        try { signature = intentSigner.Sign(signingInput); }
        catch { return new(StrictLabOutcome.Hold, null, null, null, null); }
        if (signature is not { Length: 64 }) return new(StrictLabOutcome.Hold, null, null, null, null);
        string token;
        try { token = StrictLabCodec.SignCompact(headerJson, Encoding.UTF8.GetString(payloadJcs), signature); }
        catch { return new(StrictLabOutcome.Hold, null, null, null, null); }
        // SignCompact re-encodes payload text; verify the payload segment is
        // exactly the JCS bytes, else hold (never release rewritten bytes).
        var payloadSegment = token.Split('.')[1];
        var decodedPayload = StrictLabCodec.DecodeB64(payloadSegment);
        if (decodedPayload is null || !decodedPayload.AsSpan().SequenceEqual(payloadJcs))
            return new(StrictLabOutcome.Hold, null, null, null, null);
        var emittedCheck = string.IsNullOrEmpty(held.IntentPointB64Url)
            ? StrictLabCodec.TokenCheck.Indeterminate
            : StrictLabCodec.VerifyEs256(token, held.IntentKid, StrictLabShapes.IntentTyp,
                held.IntentPointB64Url, StrictLabCodec.MaxLabTokenAsciiBytes, StrictLabCodec.MaxLabPayloadDecodedBytes);
        if (emittedCheck != StrictLabCodec.TokenCheck.Pass)
            return new(StrictLabOutcome.Hold, null, null, null, null);
        var intentDigest = StrictLabCodec.Commitment("ohpp.pc1.intent", Encoding.UTF8.GetBytes(token));
        var record = new StrictLabIntentRecord(
            operationId, 1, initiation.RequestId, held.ExpectedChallenge,
            token, intentDigest, selection.CapabilitiesDigest, initiation.FloorDigest,
            tx.Fence.TickMs, tx.Fence.Order, expiresAt * 1000L, held.IntentKid,
            held.IntentGrant.Issuer + ":" + held.IntentGrant.Kid);
        try
        {
            await tx.InsertIntentAsync(record, cancellationToken);
            await tx.MarkIntentMintedAsync(operationId, intentDigest, selection.CapabilitiesDigest, initiation.FloorDigest, held.IntentGrant.Issuer + ":" + held.IntentGrant.Kid, cancellationToken);
        }
        catch (Exception ex) when (IsUniqueViolation(ex))
        {
            await tx.CompleteAsync(false, cancellationToken);
            if (rediscoveryDepth >= 1) return new(StrictLabOutcome.Hold, null, null, null, null);
            return await IssueIntentCoreAsync(operationId, caller, rediscoveryDepth + 1, cancellationToken);
        }
        if (!await TryCommitAsync(tx, cancellationToken)) return new(StrictLabOutcome.Hold, null, null, null, null); return new(StrictLabOutcome.Committed, token, intentDigest, record.RequestId, record.Challenge);
    }

    /// <summary>Confirm the host transaction before any bytes are
    /// released. False means commit uncertainty/rollback: hold.</summary>
    private static async Task<bool> TryCommitAsync(IStrictLabTransaction tx, CancellationToken ct)
    {
        try
        {
            var outcome = await tx.CompleteAsync(true, ct);
            return outcome == StrictLabCommitOutcome.ConfirmedCommitted;
        }
        catch { return false; }
    }


    // ---------- helpers ----------
    private static bool IsUniqueViolation(Exception ex)
    {
        // PostgreSQL unique_violation (23505), unwrapped by type name to
        // keep Services free of an Npgsql dependency.
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e.GetType().Name.Contains("PostgresException")
                && e.Message.Contains("23505", StringComparison.Ordinal)) return true;
            try
            {
                var sqlState = e.GetType().GetProperty("SqlState")?.GetValue(e) as string;
                if (sqlState == "23505") return true;
            }
            catch { /* keep scanning */ }
        }
        return false;
    }

    private static string heldScopeClockSource(StrictLabHeldSnapshot held, StrictLabShapes.InitiationParsed parsed) =>
        held.EnrollmentRecord.Admitted.SourceId.Length > 0 ? held.EnrollmentRecord.Admitted.SourceId : "lab-clock-bank";

    private static async Task<StrictLabInitiationRecord?> LoadInitiationForOperationAsync(
        IStrictLabTransaction tx, StrictLabHeldSnapshot held, StrictLabOriginator caller, string operationId, CancellationToken ct)
    {
        return await tx.LoadInitiationByOperationAsync(operationId,
            held.Environment, held.Scope.BankId, held.Scope.TenantId, held.Scope.SubjectId,
            held.ExpectedRequestId, caller.Namespace, ct);
    }



    /// <summary>Independently qualified ceremony caller: exact held scope
    /// and a current scoped initiation grant for this principal. Checked
    /// unconditionally before any custody lookup or disclosure.</summary>
    private static bool CallerAuthorized(StrictLabHeldSnapshot held, StrictLabOriginator caller, StrictLabClock at)
    {
        if (caller is null || string.IsNullOrEmpty(caller.Principal) || string.IsNullOrEmpty(caller.Namespace)) return false;
        if (!StrictLabShapes.ScopeEquals(caller.Scope, held.Scope)) return false;
        return HasScopedGrant(held, "ohpp.pc1.initiation", caller.Principal, "lab-initiation", at);
    }

    private static string ExpectedGrantIssuer(string purpose, StrictLabHeldSnapshot held) => purpose switch
    {
        "ohpp.pc1.initiation" => held.Scope.BankId,
        "ohpp.pc1.intent" => held.Scope.BankId,
        "ohpp.pc1.bank-registration" => held.Scope.BankId,
        "ohpp.pc1.resolver-principal" => held.Scope.BankId,
        "ohpp.pc1.capabilities" => held.Scope.ResolverId,
        _ => held.Scope.BankId,
    };

    private static bool GrantEquals(StrictLabGrant grant, StrictLabHeldSnapshot held)
    {
        if (grant.Purpose != "ohpp.pc1.intent" || grant.Kid != held.IntentKid) return false;
        if (!StrictLabShapes.ScopeEquals(grant.Scope, held.Scope)) return false;
        if (grant.ResourceId != "intent") return false;
        if (grant.Issuer != ExpectedGrantIssuer("ohpp.pc1.intent", held)) return false;
        if (grant.CurrentLoMs >= grant.CurrentHiMs) return false;
        return true;
    }

    /// <summary>Pinned initiation vs current held facts: floor bytes/digest,
    /// policy/trust/qualification refs, mandate. Any divergence holds.</summary>
    internal static bool PinnedInitiationMatchesHeld(StrictLabInitiationRecord initiation, StrictLabHeldSnapshot held, StrictLabClock at)
    {
        _ = at;
        var floorCanonical = StrictLabShapes.FloorJcs(held.Floor);
        var expectedFloorDigest = StrictLabCodec.Commitment("ohpp.pc1.floor", floorCanonical);
        if (expectedFloorDigest != initiation.FloorDigest) return false;
        if (!initiation.FloorCanonicalBytes.AsSpan().SequenceEqual(floorCanonical)) return false;
        if (initiation.PolicyRefId != held.Floor.PolicyId) return false;
        if (initiation.PolicyRefDigest != StrictLabCodec.Commitment("ohpp.pc1.record.policy", held.PolicyRecordJcs)) return false;
        if (initiation.TrustRefId != held.Floor.TrustSetId) return false;
        if (initiation.TrustRefDigest != StrictLabCodec.Commitment("ohpp.pc1.record.trust", held.TrustRecordJcs)) return false;
        if (initiation.QualificationRefId != held.Qualification.Id) return false;
        if (initiation.QualificationRefDigest != held.QualificationRefDigest) return false;
        if (initiation.MandateId != held.MandateId) return false;
        if (!StrictLabShapes.ScopeEquals(held.Floor.Scope, held.Scope)) return false;
        if (!PolicyTrustOriginalsValid(held)) return false;
        return true;
    }

    /// <summary>Current instruction recheck at Intent issuance: pinned terms
    /// equal the held instruction and satisfy current mandate, destination
    /// revision, limits and available funds.</summary>
    internal static bool IntentCurrentInstructionOk(StrictLabInitiationRecord initiation, StrictLabHeldSnapshot held)
    {
        var pinned = ParsePinnedTerms(initiation.InstructionTermsJcs);
        if (pinned is null) return false;
        if (!TermsEqual(pinned, held.InstructionTerms)) return false;
        if (pinned.DestinationRevision != held.CurrentDestinationRevision) return false;
        return SatisfiesLimits(pinned, held.Limits, held.MandateLimitMinor, held.AvailableMinor);
    }

    private static StrictLabTerms? ParsePinnedTerms(byte[] jcs)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(jcs);
            return StrictLabShapes.TryReadTerms(doc.RootElement, out var terms) ? terms : null;
        }
        catch { return null; }
    }

    private static bool OfferMatchesPinned(StrictLabOffer offer, StrictLabInitiationRecord initiation, StrictLabHeldSnapshot held)
    {
        if (!StrictLabShapes.TryReadFloor(initiation.FloorCanonicalBytes, out var pinnedFloor) || pinnedFloor is null) return false;
        if (pinnedFloor.Allowed.Count != 1) return false;
        if (offer.Selection != pinnedFloor.Allowed[0]) return false;
        if (offer.Selection != held.ExpectedSelection) return false;
        var enrollment = held.EnrollmentRecord.Enrollment;
        return offer.Enrollment.CredentialId == enrollment.CredentialId
            && offer.Enrollment.Epoch == enrollment.Epoch
            && offer.Enrollment.KeyRef == enrollment.KeyRef;
    }

    /// <summary>True policy/trust records present, canonical-exact, and
    /// bound to the floor ids/version/limits + trust descriptor BEFORE
    /// any pin is written. Empty or divergent bytes hold.</summary>
    private static bool PolicyTrustOriginalsValid(StrictLabHeldSnapshot held)
    {
        if (held.PolicyRecordJcs is not { Length: > 0 } || held.TrustRecordJcs is not { Length: > 0 }) return false;
        var expectedPolicy = StrictLabShapes.PolicyRecordJcs(held.Floor.PolicyId, held.Floor.PolicyVersion, held.Floor.LimitsId);
        if (!held.PolicyRecordJcs.AsSpan().SequenceEqual(expectedPolicy)) return false;
        var expectedTrust = StrictLabShapes.TrustRecordJcs(held.Floor.TrustSetId, held.TrustDescriptor);
        if (!held.TrustRecordJcs.AsSpan().SequenceEqual(expectedTrust)) return false;
        // Canonical re-emission must equal the supplied bytes exactly.
        var canonPolicy = StrictLabCodec.Canonicalize(held.PolicyRecordJcs);
        if (canonPolicy is null || !canonPolicy.AsSpan().SequenceEqual(held.PolicyRecordJcs)) return false;
        var canonTrust = StrictLabCodec.Canonicalize(held.TrustRecordJcs);
        if (canonTrust is null || !canonTrust.AsSpan().SequenceEqual(held.TrustRecordJcs)) return false;
        return true;
    }

    private static bool TermsEqual(StrictLabTerms a, StrictLabTerms b) => a.Equals(b);

    private static bool SatisfiesLimits(StrictLabTerms terms, StrictLabLimits limits, long mandateLimit, long available)
    {
        if (terms.Currency != limits.Currency || terms.Fee != limits.Fee) return false;
        if (terms.Amount < 1 || terms.Amount > limits.MaxAmount) return false;
        if (terms.Total > limits.MaxTotal || terms.Total > mandateLimit || terms.Total > available) return false;
        if (terms.Fee > StrictLabCodec.MaxSafeInteger - terms.Amount) return false;
        return terms.Total == terms.Amount + terms.Fee;
    }

    internal static bool HasScopedGrant(StrictLabHeldSnapshot held, string purpose, string principal, string resourceId, StrictLabClock at, long? originalTickMs = null)
    {
        foreach (var g in held.Grants)
        {
            if (g.Purpose != purpose || g.Kid != principal || g.ResourceId != resourceId) continue;
            if (g.Issuer != ExpectedGrantIssuer(purpose, held)) continue;
            if (!StrictLabShapes.ScopeEquals(g.Scope, held.Scope)) continue;
            if (!InHalfOpen(g.CurrentLoMs, g.CurrentHiMs, at.LoMs) || !InHalfOpen(g.CurrentLoMs, g.CurrentHiMs, at.HiMs)) continue;
            if (originalTickMs is { } t && !InHalfOpen(g.OriginalLoMs, g.OriginalHiMs, t)) continue;
            return true;
        }
        return false;
    }

    private static bool GrantCovers(StrictLabGrant grant, string kid, string purpose, StrictLabClock at)
    {
        if (grant.Kid != kid || grant.Purpose != purpose) return false;
        return InHalfOpen(grant.CurrentLoMs, grant.CurrentHiMs, at.LoMs);
    }

    private static bool InHalfOpen(long loInclusive, long hiExclusive, long value) =>
        value >= loInclusive && value < hiExclusive;

    /// <summary>Core at the fence: Bank policy + lab qualification/trust,
    /// Bank-approved Resolver registration/principal, distinct provider
    /// observation + authenticated first import. Any missing/adverse/stale
    /// member fails (hold).</summary>
    internal static bool CoreActive(StrictLabHeldSnapshot held, StrictLabClock at, long fenceOrder = long.MaxValue)
    {
        // Qualification binds script digest and trust set.
        if (StrictLabShapes.ScriptDigest(held.SealedScriptBytes) != held.Qualification.ScriptDigest) return false;
        if (held.Qualification.TrustSetId != held.TrustSetId || held.Qualification.Id != held.Floor.QualificationId) return false;
        if (!StrictLabShapes.ScopeEquals(held.Qualification.Scope, held.Scope)) return false;
        if (StrictLabShapes.QualificationDigest(held.Qualification) != held.QualificationRefDigest) return false;
        if (held.Floor.QualificationId != held.Qualification.Id) return false;
        // Policy/trust/qualification/registration statuses active for the
        // full interval, observed by the right authority.
        if (!StatusActive(held.BankStatuses, "policy", held.Floor.PolicyId, held, at, fenceOrder)) return false;
        if (!StatusActive(held.BankStatuses, "qualification", held.Qualification.Id, held, at, fenceOrder)) return false;
        if (!StatusActive(held.BankStatuses, "trust", held.TrustSetId, held, at, fenceOrder)) return false;
        if (!StatusActive(held.BankStatuses, "registration", held.Scope.RegistrationId, held, at, fenceOrder)) return false;
        // Resolver registration/principal grants current.
        if (!HasScopedGrant(held, "ohpp.pc1.bank-registration", held.ResolverPrincipalKid, held.Scope.RegistrationId, at)) return false;
        if (!HasScopedGrant(held, "ohpp.pc1.resolver-principal", held.ResolverPrincipalKid, held.Scope.RegistrationId, at)) return false;
        // Provider observation + first import distinct and active.
        if (!ProviderFirstImportOk(held, at, fenceOrder)) return false;
        return true;
    }

    private static bool StatusActive(IReadOnlyList<StrictLabStatusObservation> statuses, string kind, string resourceId, StrictLabHeldSnapshot held, StrictLabClock at, long fenceOrder = long.MaxValue)
    {
        var expectedAuthority = ExpectedStatusAuthority(kind, held);
        StrictLabStatusObservation? best = null;
        foreach (var s in statuses)
        {
            if (s.Kind != kind || s.ResourceId != resourceId) continue;
            if (s.AuthorityId != expectedAuthority) continue;
            if (!StrictLabShapes.ScopeEquals(s.Scope, held.Scope)) continue;
            if (s.SourceOrder <= 0) continue;
            // Known-at-event prefix only: observed strictly ordered before
            // the event in BOTH time and source order vs the fence order.
            if (s.Observed.HiMs > at.LoMs) continue;
            if (s.SourceOrder >= fenceOrder) continue;
            if (best is null || s.Sequence > best.Sequence
                || (s.Sequence == best.Sequence && s.SourceOrder < best.SourceOrder)) best = s;
        }
        if (best is null || best.State != "active") return false;
        if (best.Observed.HiMs > at.HiMs) return false; // observed after the event: not yet known
        if (best.EffectiveAtMs > at.LoMs) return false;
        if (!(at.HiMs < best.ValidUntilMs)) return false;
        return true;
    }

    // Bank-held status rows are Bank observations in every kind (the
    // Resolver provider registration observation is checked separately
    // as the signed provider original + first import).
    private static string ExpectedStatusAuthority(string kind, StrictLabHeldSnapshot held) => held.Scope.BankId;

    internal static bool EnrollmentActive(StrictLabHeldSnapshot held, StrictLabClock at, long fenceOrder = long.MaxValue)
    {
        var record = held.EnrollmentRecord;
        // Immutable enrollment record admitted under Core; current epoch
        // active; keyRef derived from stored payment point; clockKeyId pinned.
        if (!StatusActive(held.BankStatuses, "enrollment", record.Id, held, at, fenceOrder)) return false;
        if (StrictLabShapes.EnrollmentRecordDigest(record) != held.EnrollmentRecordRefDigest) return false;
        if (record.Qualification.Id != held.Qualification.Id
            || record.Qualification.Digest != held.QualificationRefDigest) return false;
        if (!StrictLabShapes.ScopeEquals(record.Scope, held.Scope)) return false;
        if (record.Selection != held.ExpectedSelection) return false;
        var point = StrictLabCodec.DecodeB64(record.PaymentPoint);
        if (!StrictLabCodec.IsPoint(point)) return false;
        if (record.Enrollment.KeyRef != StrictLabCodec.Commitment("ohpp.pc1.payment-point", point!)) return false;
        if (string.IsNullOrEmpty(record.ClockKeyId)) return false;
        // Ordered predecessors: provisioning authorize (EnrollmentStart)
        // <= admission (finish) <= ceremony event, strictly ordered.
        if (held.EnrollmentStartClock.HiMs > record.Admitted.LoMs) return false;
        if (record.Admitted.HiMs > held.EnrollmentFinishClock.LoMs) return false;
        if (held.EnrollmentFinishClock.HiMs > at.LoMs) return false;
        if (record.AdmissionOrder <= 0) return false;
        return true;
    }


    private static bool ProviderFirstImportOk(StrictLabHeldSnapshot held, StrictLabClock at, long fenceOrder = long.MaxValue)
        => ProviderFirstImportOk(held, at, fenceOrder, out _);

    private static bool ProviderFirstImportOk(StrictLabHeldSnapshot held, StrictLabClock at, long fenceOrder, out StrictLabStatusImport? selectedImport)
    {
        selectedImport = null;
        var provider = held.ProviderOriginal;
        if (provider is null) return false;
        var check = StrictLabCodec.VerifyEs256(
            provider.SignedOriginal, held.ProviderStatusKid, StrictLabShapes.ProviderStatusTyp,
            held.ProviderPointB64Url, StrictLabCodec.MaxLabTokenAsciiBytes, StrictLabCodec.MaxLabPayloadDecodedBytes);
        if (check != StrictLabCodec.TokenCheck.Pass) return false;
        var payload = StrictLabCodec.DecodeB64(provider.SignedOriginal.Split('.')[1]);
        if (payload is null || !StrictLabShapes.TryParseProviderStatusPayload(payload, out var parsed) || parsed is null) return false;
        if (!StrictLabShapes.ScopeEquals(parsed.Scope, held.Scope)) return false;
        if (!StrictLabShapes.ScopeEquals(provider.Scope, held.Scope)) return false;
        // Bind every projected field to the signed original payload.
        if (parsed.AuthorityId != provider.AuthorityId || parsed.Kind != provider.Kind
            || parsed.ResourceId != provider.ResourceId || parsed.Sequence != provider.Sequence
            || parsed.State != provider.State
            || parsed.Observed != provider.Observed
            || parsed.EffectiveAt != provider.EffectiveAtMs
            || parsed.ValidUntil != provider.ValidUntilMs) return false;
        var observationDigest = StrictLabCodec.Commitment("ohpp.pc1.provider-status", Encoding.UTF8.GetBytes(provider.SignedOriginal));

        // Applicable prefix: imports known at the event (first-import clock
        // strictly ordered before the event). Ambiguous same-sequence
        // different originals fault; selection is the highest applicable
        // sequence, first import preserved across duplicates.
        var applicable = held.ProviderImports
            .Where(i => i.AuthorityId == provider.AuthorityId && i.ResourceId == provider.ResourceId
                        && StrictLabShapes.ScopeEquals(i.Scope, held.Scope)
                        && i.Clock.HiMs <= at.LoMs
                        && i.Order < fenceOrder)
            .OrderBy(i => i.Order)
            .ToList();
        if (applicable.Count == 0) return false;
        var firstBySequence = new Dictionary<long, StrictLabStatusImport>();
        foreach (var import in applicable)
        {
            if (!firstBySequence.TryGetValue(import.Sequence, out var first))
            {
                firstBySequence[import.Sequence] = import;
            }
            else if (import.ObservationDigest != first.ObservationDigest)
            {
                return false; // different authenticated original at the same key faults
            }
            if (StrictLabShapes.StatusImportDigest(import) != StrictLabCodec.Commitment("ohpp.pc1.record.status-import", StrictLabShapes.StatusImportJcs(import)))
                return false;
        }
        var selectedSequence = firstBySequence.Keys.Max();
        var selected = firstBySequence[selectedSequence];
        // The held provider original must be the selected sequence's
        // original; a higher-sequence original not yet imported (or a
        // lower-sequence original after a higher import) cannot satisfy.
        if (selected.Sequence != provider.Sequence) return false;
        if (selected.ObservationDigest != observationDigest) return false;
        if (parsed.Observed.HiMs > at.LoMs) return false;
        if (selected.Clock.HiMs > at.LoMs) return false;
        if (at.LoMs - selected.Clock.LoMs >= 60000) return false;
        if (at.LoMs - parsed.Observed.LoMs >= 60000) return false;
        if (provider.State != "active") return false;
        if (provider.EffectiveAtMs > at.LoMs) return false;
        if (!(at.HiMs < provider.ValidUntilMs)) return false;
        // Independent complete-prefix expectation: the first import in
        // the applicable prefix must be exactly the expected original.
        var firstApplicable = applicable.OrderBy(i => i.Order).FirstOrDefault();
        if (firstApplicable is null) return false;
        if (firstApplicable.Id != held.ExpectedFirstImportId
            || firstApplicable.Order != held.ExpectedFirstImportOrder
            || firstApplicable.ObservationDigest != held.ExpectedFirstImportDigest) return false;
        selectedImport = selected;
        return true;
    }

    private static bool ProviderFirstImportSelected(StrictLabHeldSnapshot held, StrictLabClock at, long fenceOrder, out StrictLabStatusImport? selected)
        => ProviderFirstImportOk(held, at, fenceOrder, out selected);

    private static string ImportProvenanceRef(StrictLabHeldSnapshot held, StrictLabStatusImport selectedImport)
    {
        return held.Scope.RegistrationId + ":" + held.ResolverPrincipalKid + ":" + selectedImport.Id + ":" + selectedImport.ObservationDigest + ":" + held.CapabilityKid;
    }

    private static TypedRef SelectionRef(StrictLabSelection s) =>
        new(s.QualificationId, StrictLabCodec.Commitment("ohpp.pc1.record.selection", StrictLabShapes.SelectionJcs(s)));

    private static TypedRef EnrollmentRef(StrictLabEnrollmentRef e) =>
        new(e.CredentialId, StrictLabCodec.Commitment("ohpp.pc1.record.enrollment-ref", StrictLabShapes.WriteJson(w => StrictLabShapes.WriteEnrollmentRef(w, e))));

    private static string EffectDedupeId(string environment, string bankId, string tenantId, string subjectId, string requestId, string ns, string initiationId)
    {
        _ = subjectId; _ = requestId; // checked context only; identity is the frozen business key
        var material = string.Join("\n", environment, bankId, tenantId, ns, initiationId);
        return StrictLabCodec.B64(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(material)));
    }

    private const long LabEpochSeconds = StrictLabShapes.LabEpochSeconds;
}
