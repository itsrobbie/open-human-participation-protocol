using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OHPP.OfflineStrictIntegration;
using OHPP.Protocol.Models;
using OHPP.Sdk;

namespace Bank.Tests.OfflineStrict;

/// <summary>Local fixture binding provisioned before Offer (plan step 4):
/// ties generic marker business identity + exact action to the full generic
/// tuple and to the exact Bank Scope, initiation digest, operation/request/
/// revision and expected complete frame. Controls delivery only; carries
/// zero Bank authority.</summary>
public sealed record FixtureBinding(
    string BusinessId,
    byte[] ActionBytes,
    string Requester, string Resolver, string Origin, string Scope, string Target, long Generation,
    string PolicyId, long PolicyVersion,
    // Bank side (held independently; generic proof never supplies these)
    string BankScopeKey, string InitiationDigestHex, string BankOperationId, string BankRequestId, int BankRevision)
{
    // Full eight-field Bank Scope receiver expectations (QA blocker 3).
    public required FixtureScope BankScope8;
    public required string ExpectedFrameSha256;
    public required string ExpectedTermsKey;
}

/// <summary>ST-15 client discipline: never follow redirects and never
/// forward credentials. A 3xx reply is returned untouched (exactly one
/// send); no nested request is ever issued, so no credential can leak.
/// Also records the exact outstanding request URI actually sent (the
/// absolute admitted URI on the HttpRequestMessage) for correspondence
/// assertions; TestServer dispatch is purely in-process, so no outbound
/// HTTP occurs despite the admitted https origin.</summary>
public sealed class NoRedirectHandler : DelegatingHandler
{
    public NoRedirectHandler(HttpMessageHandler inner) : base(inner) { }
    public string? LastSentUri;
    public int SendCount;
    protected override async System.Threading.Tasks.Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, System.Threading.CancellationToken ct)
    {
        LastSentUri = request.RequestUri?.AbsoluteUri;
        SendCount++;
        return await base.SendAsync(request, ct); // 3xx returned as-is; no follow, no credential forwarding
    }
}

/// <summary>Exact outstanding strict request record captured at SEND time
/// (absolute URI actually used, digest, exchange, signature fields and
/// created/expires, plus the observed local intake second). Response
/// authentication verifies against THIS record, never a reconstruction.</summary>
public sealed record OutstandingRequest(
    string TargetUri, string ReqDigestB64, string Exchange,
    string ReqSigInput, string ReqSig, long ReqC, long ReqX, long IntakeSecond);

public sealed class OfflineResolverBankFlow : IDisposable
{
    public required string Dir;
    public required FrozenFixture Fixture;
    public required FixtureContext BankContext;
    public required StrictResolverState ResolverState;
    public required IHost Host;
    public required HttpClient Client;
    public NoRedirectHandler? NoRedirect;
    public OutstandingRequest? LastOutstanding;
    public int AdaptCount;
    public int TypedProjectionCount;
    public string? LastSentUriWitness;
    public required string Origin;
    public required byte[] RequesterPriv, RequesterPub, ResponsePub, ProducerPriv, ProducerPub, RelayPriv, RelayPub, BankTransportPriv, BankTransportPub;
    public required byte[] PaymentProducerPriv, PaymentProducerPub;
    // QA fix 2b (#2): separate producer CHANNEL transport key (never signs proofs).
    public required byte[] PaymentChannelPriv, PaymentChannelPub;
    public required string PaymentChannelKid;
    public required string RequesterKid, ResponseKid, RelayKid, BankKid;
    public required StrictClock RequesterClock;
    public FixtureBinding? Binding;
    public string? MarkerName;
    public Dictionary<string, string> MarkerWrites = new(StringComparer.Ordinal);
    public int BankIntakeCalls, BankPostCalls;
    // Payment path only: when false, an appraised approve is NOT delivered
    // to the Bank (generic-approval guard). Marker mode ignores this.
    public bool StageV5Frame = true;
    // Unit1: payment-path knobs (producer-side only, never authority).
    public string? PaymentCaseName; // null = positive frame
    public byte[]? PaymentFrameOverride; // producer input only
    public string? PaymentAttemptCommitOverride;
    public bool LoseFirstReadAfterRecord;
    public bool OmitFrameInProof;
    public bool UsePaymentPath = true;
    public bool WithholdV5EffectAuthority;
    public byte[]? RelaySigningPrivOverride;
    // One-shot fixture control: lose the first Bank ack after a committed debit.
    // The debit stays committed; the relay keeps the exact original and retries
    // through the authenticated relay delivery. Clears itself on use.
    public bool LoseFirstRelayAckAfterDebit;
    // QA-round script knobs (producer-side only; never authority).
    public string? ScriptedMarkerValueOverride;
    public bool ScriptReviewedFlag = true;
    // Final QA fix 2 (847d87ed7170 finding 1): test-only seam that maps the
    // primary recorded Read body dictionary before signing. Null in every
    // ordinary flow (bytes pass through untouched). The malformed-state
    // caller test uses it to present a genuinely Resolver-signed 200 whose
    // state member is missing/mistyped/unknown to the REAL caller path.
    public Func<Dictionary<string, object?>, Dictionary<string, object?>>? ScriptSignedReadBodyOverride;
    // Final ST-15 fix: bytes-only seam extensions for the primary Read.
    // StatusOverride changes ONLY the received HTTP status carried in the
    // signed response (default 200); TamperSignature flips one signature
    // byte after signing. Neither classifies; the shared classifier does.
    public int? ScriptSignedReadStatusOverride;
    public bool ScriptSignedReadTamperSignature;
    // One-shot witness: snapshots TypedProjectionCount at the Read decision
    // point (after Offer/Open legacy projections, before Read intake).
    public int? TypedProjectionAtReadDecision;
    // Independently held current policy input (nullable = unavailable). Bound to the
    // exact business id/principals/action/operation/method; evaluated at effect time
    // against the CHECKED decision/claims/proof commitment. Never derived from the
    // data being authorized (no circular compare).
    public sealed record HeldMarkerPolicy(string BusinessId, string Requester, string Resolver, string Scope, string Target, string ActionCommit, string OperationId, string MethodId, long MethodVersion, string DecisionRule);
    public HeldMarkerPolicy? CurrentMarkerPolicy;
    public bool CurrentMarkerPolicyExplicitlySet;
    public bool DenyPolicyRequested;
    public static HeldMarkerPolicy DenyCurrentMarkerPolicyFor(OfflineResolverBankFlow flow, string actionCommit, string opId)
        => new("fixture-payment-1", "test-requester", "test-resolver", "fixture-scope", "test-bank", actionCommit, opId, StrictMarkerMethod.MethodId, 1L, "deny");
    HeldMarkerPolicy DefaultPermitPolicy(string actionCommit, string opId)
        => new("fixture-payment-1", "test-requester", "test-resolver", "fixture-scope", "test-bank", actionCommit, opId, StrictMarkerMethod.MethodId, 1L, "permit-approve-only");
    public HeldMarkerPolicy DefaultPermitPaymentPolicy(string actionCommit, string opId)
        => new("fixture-payment-1", "test-requester", "test-resolver", "fixture-scope", "test-bank", actionCommit, opId, StrictPaymentFrameMethod.MethodId, 1L, "permit-approve-only");
    // Relay-side ack verification: reconstruct expected ack from outstanding call +
    // authenticated result, verify actual Bank signature and exact call binding.
    public bool VerifyRelayAck(byte[] packet, byte[] sig, byte[] expectedPacket)
        => packet.AsSpan().SequenceEqual(expectedPacket) && VerifyBankAck(packet, sig);
    public byte[] ExpectedAckBytes(string callSha, string exchange, string frameSha, string acceptanceId, string outcomeStatus, string outcomeTokenSha)
        => StrictJson.Jcs(new Dictionary<string, object?> {
            ["purpose"] = "ohpp.offline.bank-ack", ["audience"] = "relay-resolver",
            ["callSha256"] = callSha, ["exchange"] = exchange, ["frameSha256"] = frameSha,
            ["acceptanceId"] = acceptanceId, ["outcomeStatus"] = outcomeStatus, ["outcomeTokenSha256"] = outcomeTokenSha,
            ["operation"] = BankContext.OperationId, ["request"] = BankContext.RequestId });
    public (byte[] Packet, byte[] Sig) MakePureBankAckFixture(bool forgedOutcome = false)
    {
        var packet = ExpectedAckBytes("pure-call-sha", "pure-exchange", HexSha256(Fixture.BuildPositiveCompleteFrame()), "pure-acceptance", forgedOutcome ? "invalid" : "posted", "pure-outcome-sha");
        return (packet, StrictEd25519.Sign(BankTransportPriv, packet));
    }
    public byte[] ExpectedAckForPureFixture()
        => ExpectedAckBytes("pure-call-sha", "pure-exchange", HexSha256(Fixture.BuildPositiveCompleteFrame()), "pure-acceptance", "posted", "pure-outcome-sha");
    // Residual 4: persisted IntakeBytes (base64 in GateSnapshot) byte-equal to held frozen frame.
    public bool RetainedIntakeMatchesFrozen() => RetainedIntakeMatchesFrozenViaGate(null);
    public bool RetainedIntakeMatchesFrozen(StrictPaymentGate gate) => RetainedIntakeMatchesFrozenViaGate(gate);
    bool RetainedIntakeMatchesFrozenViaGate(StrictPaymentGate? gate)
    {
        StrictPaymentGate? owned = gate;
        bool owns = false;
        try
        {
            owned ??= new StrictPaymentGate(Dir, BankContext); owns = gate == null;
            var snap = owned.ReadSnapshotGateForTest();
            if (snap == null || string.IsNullOrWhiteSpace(snap.IntakeBytes)) return false;
            byte[] decoded;
            try { decoded = Convert.FromBase64String(snap.IntakeBytes); } catch { return false; }
            return decoded.AsSpan().SequenceEqual(Fixture.BuildPositiveCompleteFrame());
        }
        finally { if (owns) owned?.Dispose(); }
    }
    // Receipt recovery (QA finding 1, slice 2a): a PURE SCOPED READ performed
    // after a fresh authenticated/appraised Read. The exact retry transport
    // packet may be authenticated, but recovery NEVER calls AcceptEvidence,
    // PostAccepted or RelayDeliverToBank: it cannot create a first Bank
    // acceptance, advance the counter/challenge, or mint an outcome. It
    // requires a known committed receipt under the current scoped read grant,
    // then read-only verifies the previously retained acceptance ID, frame
    // equality and custody-link fields through the existing gate snapshot
    // reader under this scoped gate context. Unknown (no committed original)
    // returns (false, null) with zero Bank writes.
    public async System.Threading.Tasks.Task<(bool Ok, GateReadResult? Receipt)> RecoverReceiptViaFreshReadAsync(StrictPaymentGate gate)
    {
        var frame = await RecoverCapturedFrameViaFreshReadAsync();
        if (frame == null) return (false, null);
        var packet = BuildRelayPacket(frame);
        if (!VerifyRelayPacketAsBank(packet, frame)) return (false, null);
        // Scoped read of the committed original under the current read grant.
        var receipt = gate.ReadOutcome(BankContext.OperationId, new AuthenticatedIdentity("ledger-owner", BankContext.Scope));
        if (receipt.Status != "found" || string.IsNullOrWhiteSpace(receipt.OutcomeToken)) return (false, null);
        if (!BankOutcomeSigner.Verify(receipt.OutcomeToken!, receipt.BalanceMinor, BankOutcomeSigner.ExportPublicParameters())) return (false, null);
        // Read-only retained-acceptance check (fixture seam, scoped context):
        // a previously retained acceptance must exist, its frame must equal the
        // appraised carried frame exactly, and its custody/context linkage must
        // be present. No acceptance is created or refreshed here.
        var snap = gate.ReadSnapshotGateForTest();
        if (snap == null || string.IsNullOrWhiteSpace(snap.AcceptanceId)) return (false, null);
        if (string.IsNullOrWhiteSpace(snap.IntakeBytes)) return (false, null);
        byte[] retained;
        try { retained = Convert.FromBase64String(snap.IntakeBytes); } catch { return (false, null); }
        if (!retained.AsSpan().SequenceEqual(frame)) return (false, null);
        if (string.IsNullOrWhiteSpace(snap.CustodyReplayBytes)
            || string.IsNullOrWhiteSpace(snap.CustodyEnrollmentBytes)
            || string.IsNullOrWhiteSpace(snap.ContextIntakeBytes)
            || string.IsNullOrWhiteSpace(snap.SnapshotEnvelopeBytes)) return (false, null);
        LastAcceptanceId = snap.AcceptanceId;
        return (true, receipt);
    }

    // Backward-compatible shim for older retry call sites: receipt recovery
    // expressed as (accepted, acceptanceId). Pure read: NEVER calls
    // AcceptEvidence or PostAccepted and creates no acceptance; the returned
    // ID is the previously retained acceptance read back from the Bank gate.
    public bool RetryRelayDelivery(StrictPaymentGate gate, out GateAcceptResult accept)
    {
        accept = new GateAcceptResult("invalid", "");
        var (ok, receipt) = RecoverReceiptViaFreshReadAsync(gate).GetAwaiter().GetResult();
        if (!ok || receipt == null) return false;
        // A verified cancellation stays distinguishable and never reports a
        // posted success: only a verified posted outcome may reuse the
        // existing retry success result. Recovery above stays read-only.
        if (!IsVerifiedPostedOutcome(receipt.OutcomeToken!, receipt.BalanceMinor)) return false;
        accept = new GateAcceptResult("accepted", LastAcceptanceId ?? "");
        return true;
    }

    // Verified posted-outcome check for the retry success report: the Bank
    // signature must verify and the signed payload outcome must be posted.
    // Cancellation tokens verify as signatures but never satisfy this.
    static bool IsVerifiedPostedOutcome(string token, long balance)
    {
        if (!BankOutcomeSigner.Verify(token, balance, BankOutcomeSigner.ExportPublicParameters())) return false;
        try
        {
            var parts = token.Split('.');
            if (parts.Length != 3) return false;
            var payloadBytes = StrictJson.B64uDecodeStrict(parts[1]);
            using var doc = JsonDocument.Parse(payloadBytes);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("outcome", out var outcome)
                && outcome.ValueKind == JsonValueKind.String
                && outcome.GetString() == "posted";
        }
        catch { return false; }
    }
    public byte[]?[] LastBankAckPacketHolder = new byte[]?[1];
    public byte[]? LastBankAckPacket;
    public byte[]? LastBankAckSignature;
    public string? LastGateSourceOriginals;
    public (long Balance, long Debits, bool Consumed)? LastAcceptanceCheckpoint;
    public bool? LastAcceptanceIntakeMatchedFrozen;
    // Retained ONLY so tests can assert it is never populated/used (Unit 1
    // acceptance: no retained-producer fallback). Delivery bytes come solely
    // from SDK capture after an authenticated strict Read.
    public byte[]? LastExactFrameBytes;
    // Unit1 RED stubs: populated by payment flow after implementation.
    public byte[]? LastProducerFrameBytes;
    public byte[]? LastCapturedFrameBytes;
    // QA fix 2b (#3): requester-held payment pin. Carries an independent
    // immutable copy of the original assignment/proof trust captured at
    // Open (never Resolver custody by reference).
    public sealed class HeldPaymentPinState
    {
        public required Dictionary<string, object?> Operation;
        public required byte[] OfferBody; public required byte[] OpenReqBody; public required byte[] OfferReqBody;
        public required Dictionary<string, object?> Ref; public required string Commit; public required string Binding;
        public required string OfferDigest; public required long Opened; public required long Until;
        public required byte[] IntentBytes; public required Dictionary<string, object?> Attempt;
        public required string AdmissionSnapshot; public required string OriginalFloorDigest; public required long OriginalPolicyVersion;
        public required string DescriptorProfile; public required string DescriptorMethod;
        // QA fix 2b (#2/#3): independent immutable assignment + proof trust
        // copies and original floor claims captured at Open.
        public StrictResolverState.PaymentProducerAssignment? HeldAssignment;
        public byte[]? HeldProofPub;
        public long HeldProofEpoch;
        public string[] OriginalRequiredClaims = Array.Empty<string>();
        public string? OriginalFloorDigestFromClaims;
        // QA fix 3 (#1): independently provisioned trusted producer pin,
        // deep-copied before Offer/Open from held known data (never read
        // from live ResolverState during appraisal). Held bytes are owned
        // copies; appraisal requires them (no fallback to flow keys).
        public StrictResolverState.PaymentProducerAssignment? TrustedAssignment;
        public byte[]? TrustedProofPub;
        public long TrustedProofEpoch;
        public string[]? TrustedCapability;
        public string? InitialProofCommit;
    }
    public HeldPaymentPinState? HeldPaymentPin;

    // Read-boundary closure: independently held context for the ONE
    // contextual Read adapter (payment, marker, loss-retry and recovery).
    // Built from the verified Offer/Open/originals before the Read; the
    // adapter correlates the authenticated reply against it (ST-12/ST-15).
    public sealed record HeldReadContext(
        Dictionary<string, object?> Ref, string Commit, string Binding,
        string MethodId, long MethodVersion, long Opened, long Until,
        long OfferIssued, long OfferUntil, long OperationDeadline,
        byte[]? OfferBody, byte[]? OpenReqBody, Dictionary<string, object?>? Operation,
        string? OfferDigest, Dictionary<string, object?>? HeldRef);
    public HeldReadContext? HeldRead;

    // QA fix 2b (#3): held strict effect policy, provisioned before Offer
    // from the held instruction + fixture rules. Its current revision and
    // strict claim floor are SEPARATE from the Bank v5 snapshot (which the
    // Bank gate checks independently). Replacement takes ResolverState.Gate.
    public sealed record PaymentEffectPolicy(
        string BusinessId, string Requester, string Resolver, string Origin, string Scope, string Target, long Generation,
        string ActionCommit, string OperationId, string Attempt,
        string ProfileId, long ProfileVersion, string MethodId, long MethodVersion,
        string ProducerPrincipal, string ProducerKid, long ProducerEpoch,
        string PinnedPolicyId, long PinnedPolicyVersion,
        long Revision, string DecisionRule, string[] RequiredClaims, bool Active);
    // Final QA fix (finding 3B): the current strict policy is private
    // owned state. Every update/read goes through ResolverState.Gate via
    // SetCurrentPaymentPolicy / ReadCurrentPaymentPolicy, which
    // defensively copy RequiredClaims. No public field lets a caller
    // bypass the lock or forge the committed revision.
    private PaymentEffectPolicy? _currentPaymentPolicy;
    // Test seam: invoked after the real acceptance checkpoint, before the
    // final serialized policy re-check.
    public Action? BeforePaymentPostForTest;
    // QA fix 3 (#3): ONE private immutable authenticated appraisal result.
    // Built ONLY inside successful AppraiseRecordedRead from the verified
    // Read proof bytes, proof commitment, SDK capture frame bytes, verified
    // claims (provenance + limits) and pin/correlation metadata. No public
    // construction or backdoor: the constructor is private and the sole
    // factory is AppraiseRecordedRead. Arrays are defensive copies on
    // construction and on every accessor; dictionaries are deep copies.
    private sealed class AuthenticatedAppraisal
    {
        private readonly byte[] _proofBytes;
        private readonly byte[] _frameBytes;
        private readonly byte[] _intentBytes;
        private readonly Dictionary<string, object?> _bankAttempt;
        private readonly Dictionary<string, object?> _ref;
        private readonly VerifiedEvidenceClaim[] _claims;
        private readonly string[] _originalRequiredClaims;
        // Immutable revision of the current strict policy observed at
        // appraisal. The writer compares the live current revision
        // against this value; it cannot be forged by an outside caller.
        public long AppraisedPolicyRevision { get; }

        internal AuthenticatedAppraisal(
            byte[] proofBytes, string proofCommit, byte[] frameBytes,
            byte[] intentBytes, Dictionary<string, object?> bankAttempt,
            Dictionary<string, object?> refDict, string binding, string decision,
            long closed, long opened, long until,
            string profileId, long profileVersion, string methodId, long methodVersion,
            string producerPrincipal, string producerKid, long producerEpoch,
            string channelKid, long channelRevision,
            string pinnedPolicyId, long pinnedPolicyVersion,
            string originalFloorDigest, long originalPolicyVersion,
            string[] originalRequiredClaims,
            VerifiedEvidenceClaim[] claims,
            string bankScopeKey, string bankOperationId, string bankRequestId, int bankRevision,
            string actionCommit, long appraisedPolicyRevision)
        {
            _proofBytes = proofBytes.ToArray();
            ProofCommit = proofCommit;
            _frameBytes = frameBytes.ToArray();
            _intentBytes = intentBytes.ToArray();
            _bankAttempt = OfflineResolverBankFlow.DeepCopyDict(bankAttempt);
            _ref = OfflineResolverBankFlow.RefCopy(refDict);
            Binding = binding; Decision = decision;
            Closed = closed; Opened = opened; Until = until;
            ProfileId = profileId; ProfileVersion = profileVersion;
            MethodId = methodId; MethodVersion = methodVersion;
            ProducerPrincipal = producerPrincipal; ProducerKid = producerKid; ProducerEpoch = producerEpoch;
            ChannelKid = channelKid; ChannelRevision = channelRevision;
            PinnedPolicyId = pinnedPolicyId; PinnedPolicyVersion = pinnedPolicyVersion;
            OriginalFloorDigest = originalFloorDigest; OriginalPolicyVersion = originalPolicyVersion;
            _originalRequiredClaims = originalRequiredClaims.ToArray();
            _claims = claims.Select(c => new VerifiedEvidenceClaim(c.Id, c.Source, c.Limits)).ToArray();
            BankScopeKey = bankScopeKey; BankOperationId = bankOperationId;
            BankRequestId = bankRequestId; BankRevision = bankRevision;
            ActionCommit = actionCommit;
            AppraisedPolicyRevision = appraisedPolicyRevision;
        }
        public byte[] ProofBytes => _proofBytes.ToArray();
        public string ProofCommit { get; }
        public byte[] FrameBytes => _frameBytes.ToArray();
        public byte[] IntentBytes => _intentBytes.ToArray();
        public Dictionary<string, object?> BankAttempt => OfflineResolverBankFlow.DeepCopyDict(_bankAttempt);
        public Dictionary<string, object?> Ref => OfflineResolverBankFlow.RefCopy(_ref);
        public string Binding { get; } public string Decision { get; }
        public long Closed { get; } public long Opened { get; } public long Until { get; }
        public string ProfileId { get; } public long ProfileVersion;
        public string MethodId { get; } public long MethodVersion;
        public string ProducerPrincipal { get; } public string ProducerKid { get; } public long ProducerEpoch;
        public string ChannelKid { get; } public long ChannelRevision;
        public string PinnedPolicyId { get; } public long PinnedPolicyVersion;
        public string OriginalFloorDigest { get; } public long OriginalPolicyVersion;
        public string[] OriginalRequiredClaims => _originalRequiredClaims.ToArray();
        public VerifiedEvidenceClaim[] Claims => _claims.Select(c => new VerifiedEvidenceClaim(c.Id, c.Source, c.Limits)).ToArray();
        public string BankScopeKey { get; } public string BankOperationId { get; }
        public string BankRequestId { get; } public int BankRevision;
        public string ActionCommit { get; }
    }
    // Narrow writer input: carries ONLY the authenticated appraisal plus the
    // Bank-held correlation needed for relay preimage reconstruction. The
    // appraisal itself cannot be constructed outside AppraiseRecordedRead.
    private sealed record CheckedPayment(AuthenticatedAppraisal Appraisal, string BankScopeKey, string BankOperationId, string BankRequestId, int BankRevision);
    // Test-visible read-only view of the last appraisal (proof commitment
    // only; never proof/frame bytes for delivery). Null until first success.
    public string? LastAppraisedProofCommit;
    public int RecoveryPostCalls;
    // QA finding 4 (slice 2a): witness that the Bank ack was actually built and
    // signed with the Bank transport key before the packet loss seam dropped
    // it. On the dropped path the caller-visible Observed fields stay null.
    public bool DroppedBankAckWasSigned;
    public byte[]? DroppedBankAckPacket;
    public byte[]? DroppedBankAckSignature;
    public bool LostReadDroppedBeforeObservation;
    public int FreshReadRecoveries;
    public byte[]? LastBankAckPacketObserved;
    // QA fix 3 (#4): set when the Bank ack is dropped after commit. The
    // caller-visible result is unknown (no receipt, no ledger); committed
    // state is observed only via a separate scoped Bank view / recovery.
    public bool LastDeliveryUnknown;
    public string? LastAcceptanceId;
    public byte[]? LastOfferReqBody;
    public byte[]? LastOfferBody;
    public byte[]? LastOpenReqBody;
    public byte[]? LastProofBytes;
    public string? LastRelayPacketSha256;

    public static OfflineResolverBankFlow Create(string dir)
    {
        var fixture = FrozenFixture.Load();
        var ctx = fixture.IndependentContext();
        var clock = new StrictClock(1_893_456_000L + 120);
        var (reqPub, reqPriv) = StrictEd25519.Generate();
        var (respPub, respPriv) = StrictEd25519.Generate();
        var (prodPub, prodPriv) = StrictEd25519.Generate();
        var (relayPub, relayPriv) = StrictEd25519.Generate();
        var (bankPub, bankPriv) = StrictEd25519.Generate();
        var (payPub, payPriv) = StrictEd25519.Generate();
        var (chanPub, chanPriv) = StrictEd25519.Generate();
        var origin = "https://resolver.test";
        var st = new StrictResolverState
        {
            Origin = origin, ResolverId = "test-resolver",
            Credentials = new Dictionary<string, StrictCredential>(StringComparer.Ordinal)
            {
                ["req-key-1"] = new("req-key-1", reqPub, "test-requester", new[] { "offer-open", "read", "cancel" }),
            },
            ProducerKeys = new Dictionary<string, byte[]>(StringComparer.Ordinal) { [StrictMarkerMethod.ProducerKid] = prodPub },
            ResponsePriv = respPriv, ResponseKid = "resp-key-1", Clock = clock,
        };
        // QA fix 2b (#2): enroll the fixture-only payment CHANNEL credential
        // (separate transport key/kid/principal/revision/submit limit, kept
        // distinct from the proof signer key in the registration below).
        st.ProducerChannelCredentials[StrictResolverState.PaymentChannelKid] =
            new StrictResolverState.ProducerChannelCredential(
                StrictResolverState.PaymentChannelKid, chanPub,
                StrictResolverState.PaymentChannelPrincipal, StrictResolverState.PaymentChannelRevision, 1L);
        // Enrollment defaults (replaced per-RunPaymentFlow before Offer with
        // independently provisioned exact-Ref values).
        st.PaymentProducer = new StrictResolverState.PaymentProducerAssignment(
            StrictPaymentFrameMethod.ProducerPrincipal, StrictPaymentFrameMethod.ProducerKid, 1L,
            StrictPaymentFrameMethod.ScopedSubmitGrant, "fixture-scope", "test-bank", 1L, "", "",
            origin, StrictResolverState.PaymentChannelKid, StrictResolverState.PaymentChannelRevision,
            1L, clock.Now, clock.Now + 900);
        st.PaymentSubmitGrant = new StrictResolverState.ProducerSubmitGrant(
            StrictResolverState.PaymentChannelKid, StrictResolverState.PaymentChannelPrincipal,
            StrictPaymentFrameMethod.ProfileId, 1L, StrictPaymentFrameMethod.MethodId, 1L,
            StrictPaymentFrameMethod.ProducerKid, 1L, StrictResolverState.PaymentChannelRevision,
            StrictPaymentFrameMethod.ScopedSubmitGrant, clock.Now, clock.Now + 900, 1L, true);
        st.PaymentMethods[StrictPaymentFrameMethod.MethodId] = new StrictResolverState.PaymentRegistration
        {
            Kid = StrictPaymentFrameMethod.ProducerKid,
            ProducerPub = payPub,
            ProducerPrincipal = StrictPaymentFrameMethod.ProducerPrincipal,
            ProducerEpoch = 1L,
            ScopedGrant = StrictPaymentFrameMethod.ScopedSubmitGrant,
            Parse = b => StrictPaymentFrameMethod.ParsePayload(b),
            KidOf = b => StrictPaymentFrameMethod.ProofKidOrNull(b),
            VerifyForStored = (stored, proofBytes, acceptance) =>
            {
                if (stored.HeldIntentBytes == null || stored.HeldAttempt == null || stored.PinnedProofPub == null) return "E06";
                var held = new StrictPaymentFrameMethod.Held
                {
                    ExpectedIntentBytes = stored.HeldIntentBytes,
                    ExpectedAttempt = stored.HeldAttempt,
                    ExpectedOpened = stored.Opened,
                    ExpectedUntil = stored.Until,
                    ExpectedBinding = stored.Binding,
                    ExpectedProducerPub = stored.PinnedProofPub,
                };
                return StrictPaymentFrameMethod.VerifyForResolver(proofBytes, held, stored.Binding!, acceptance);
            },
        };
        var host = new HostBuilder().ConfigureWebHost(wb =>
        {
            wb.UseTestServer();
            wb.ConfigureServices(s => { s.AddRouting(); });
            wb.Configure(app => { app.UseRouting(); app.UseEndpoints(e => StrictResolverEndpoints.MapStrict(e, st)); });
        }).Build();
        host.Start();
        var testServer = host.GetTestServer();
        var noRedirect = new NoRedirectHandler(testServer.CreateHandler());
        var testClient = new HttpClient(noRedirect)
        {
            // Admitted absolute origin: every strict request actually sent
            // carries https://resolver.test<path> as its absolute URI.
            // TestServer dispatch is in-process only (no outbound HTTP).
            BaseAddress = new Uri(origin + "/"),
        };
        return new OfflineResolverBankFlow
        {
            Dir = dir, Fixture = fixture, BankContext = ctx, ResolverState = st, Host = host,
            // ST-15: redirects are never followed and credentials never
            // forwarded (NoRedirectHandler); a 3xx reply reaches the Read
            // adapter untouched and classifies E13 with exactly one send.
            Client = testClient,
            NoRedirect = noRedirect,
            Origin = origin,
            RequesterPriv = reqPriv, RequesterPub = reqPub, ResponsePub = respPub,
            ProducerPriv = prodPriv, ProducerPub = prodPub, RelayPriv = relayPriv, RelayPub = relayPub,
            PaymentProducerPriv = payPriv, PaymentProducerPub = payPub,
            PaymentChannelPriv = chanPriv, PaymentChannelPub = chanPub,
            PaymentChannelKid = StrictResolverState.PaymentChannelKid,
            BankTransportPriv = bankPriv, BankTransportPub = bankPub,
            RequesterKid = "req-key-1", ResponseKid = "resp-key-1", RelayKid = "relay-key-1", BankKid = "bank-transport-1",
            RequesterClock = clock,
            MarkerName = "marker",
        };
    }

    public void Dispose()
    {
        try { Client.Dispose(); } catch { }
        try { Host.Dispose(); } catch { }
        try { OfflineLedgerStore.ClearSharedGateForTest(Dir); } catch { }
        try { StrictPaymentGate.ClearSharedStoreForTest(Dir); } catch { }
        try { Directory.Delete(Dir, recursive: true); } catch { }
    }

    // ----- helpers -----
    public static string HexSha256(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();
    public static string B64u32() => StrictJson.B64uEncode(RandomNumberGenerator.GetBytes(32));

    public byte[] InitiationBytes()
    {
        var initiation = Fixture.Appendix.RootElement.GetProperty("input").GetProperty("initiation");
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            WriteOrdinal(w, initiation);
        }
        return ms.ToArray();
    }

    static void WriteOrdinal(Utf8JsonWriter w, JsonElement el)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.Object:
                w.WriteStartObject();
                var props = el.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal).ToArray();
                foreach (var p in props) { w.WritePropertyName(p.Name); WriteOrdinal(w, p.Value); }
                w.WriteEndObject(); break;
            case JsonValueKind.Array:
                w.WriteStartArray(); foreach (var x in el.EnumerateArray()) WriteOrdinal(w, x); w.WriteEndArray(); break;
            case JsonValueKind.String: w.WriteStringValue(el.GetString()); break;
            case JsonValueKind.Number: if (el.TryGetInt64(out var n)) w.WriteNumberValue(n); else w.WriteRawValue(el.GetRawText()); break;
            case JsonValueKind.True: w.WriteBooleanValue(true); break;
            case JsonValueKind.False: w.WriteBooleanValue(false); break;
            default: w.WriteNullValue(); break;
        }
    }

    public Dictionary<string, object?> PaymentOperationDict(byte[] intentBytes, string opId)
    {
        long now = BankContext.IssuedAt;
        return new Dictionary<string, object?>
        {
            ["id"] = opId, ["requester"] = "test-requester", ["resolver"] = "test-resolver", ["origin"] = Origin,
            ["scope"] = "fixture-scope", ["target"] = "test-bank", ["generation"] = 1L,
            ["created"] = now - 10, ["deadline"] = now + 600,
            ["actionType"] = new Dictionary<string, object?> { ["id"] = StrictPaymentFrameMethod.ActionTypeId, ["version"] = 1L },
            ["action"] = StrictJson.Commitment("ohpp.strict.1.action", intentBytes),
            ["policy"] = new Dictionary<string, object?> { ["id"] = "fixture-policy", ["version"] = 1L },
            ["profile"] = new Dictionary<string, object?> { ["id"] = StrictPaymentFrameMethod.ProfileId, ["version"] = 1L },
            ["methods"] = new object?[] { new Dictionary<string, object?> { ["id"] = StrictPaymentFrameMethod.MethodId, ["version"] = 1L } },
            ["claims"] = new object?[] { "action-reviewed", "decision-bound" },
        };
    }

    public Dictionary<string, object?> OperationDict(byte[] actionBytes, string opId, string attemptPolicyId = "fixture-policy-1")
    {
        long now = RequesterClock.Now;
        return new Dictionary<string, object?>
        {
            ["id"] = opId, ["requester"] = "test-requester", ["resolver"] = "test-resolver", ["origin"] = Origin,
            ["scope"] = "fixture-scope", ["target"] = "test-bank", ["generation"] = 1L,
            ["created"] = now - 10, ["deadline"] = now + 600,
            ["actionType"] = new Dictionary<string, object?> { ["id"] = StrictMarkerMethod.ActionTypeId, ["version"] = 1L },
            ["action"] = StrictJson.Commitment("ohpp.strict.1.action", actionBytes),
            ["policy"] = new Dictionary<string, object?> { ["id"] = "fixture-policy", ["version"] = 1L },
            ["profile"] = new Dictionary<string, object?> { ["id"] = StrictMarkerMethod.ProfileId, ["version"] = 1L },
            ["methods"] = new object?[] { new Dictionary<string, object?> { ["id"] = StrictMarkerMethod.MethodId, ["version"] = 1L } },
            ["claims"] = new object?[] { "action-reviewed", "decision-bound" },
        };
    }

    public sealed record SignedResult(int Status, byte[] Body, Dictionary<string, object?>? Json, string? RespSigInput, string? RespSig, string? RespDigest, string ReqSigInput, string ReqSig, string ReqDigestB64, string Exchange, long ReqC, long ReqX, string TargetUri, string? RespContentType = null, string? RespCacheControl = null, OutstandingRequest? Outstanding = null, long IntakeSecond = long.MinValue);

    public async Task<SignedResult> PostStrictAsync(string path, byte[] body, string contentType = "application/json")
    {
        long c = RequesterClock.Now, x = c + 60;
        var exchange = B64u32();
        var digestB64 = HttpSig.DigestB64(body);
        var targetUri = Origin + path;
        var reqBase = HttpSig.RequestBase("POST", targetUri, "application/json", digestB64, exchange, c, x, RequesterKid);
        var sig = StrictEd25519.Sign(RequesterPriv, Encoding.UTF8.GetBytes(reqBase));
        var sigInputVal = $"ohpp=(\"@method\" \"@target-uri\" \"content-type\" \"content-digest\" \"ohpp-exchange\");created={c};expires={x};keyid=\"{RequesterKid}\";alg=\"ed25519\";tag=\"ohpp-strict-1-request\"";
        var sigHdr = HttpSig.CanonicalSignatureField(sig);
        // Actual send uses the admitted absolute URI (https://resolver.test<path>).
        var sentUri = Origin + path;
        var req = new HttpRequestMessage(HttpMethod.Post, new Uri(sentUri));
        req.Content = new ByteArrayContent(body);
        req.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
        req.Headers.TryAddWithoutValidation("Content-Digest", $"sha-256=:{digestB64}:");
        req.Headers.TryAddWithoutValidation("Signature-Input", sigInputVal);
        req.Headers.TryAddWithoutValidation("Signature", sigHdr);
        req.Headers.TryAddWithoutValidation("Ohpp-Exchange", exchange);
        var resp = await Client.SendAsync(req);
        long intakeSecond = RequesterClock.Now;
        var sentAbsoluteUri = req.RequestUri?.AbsoluteUri ?? sentUri;
        var outstanding = new OutstandingRequest(sentAbsoluteUri, digestB64, exchange, sigInputVal, sigHdr, c, x, intakeSecond);
        LastOutstanding = outstanding;
        LastSentUriWitness = sentAbsoluteUri;
        var bytes = await resp.Content.ReadAsByteArrayAsync();
        // Deferred Read projection: Read intake is byte-only (original
        // buffered bytes + recorded response metadata). No typed Read JSON
        // is created here; the shared validator authenticates and checks
        // the original bytes before any projection. Legacy Offer/Open
        // keep their pre-existing projection (unchanged contract).
        Dictionary<string, object?>? json = null;
        if (path != "/ohpp/strict/1/read" && bytes.Length > 0)
        {
            try { using var d = JsonDocument.Parse(bytes); json = StrictJson.Obj(d.RootElement); TypedProjectionCount++; } catch { }
        }
        return new SignedResult((int)resp.StatusCode, bytes, json,
            resp.Headers.TryGetValues("Signature-Input", out var si) ? string.Join(",", si) : null,
            resp.Headers.TryGetValues("Signature", out var sv) ? string.Join(",", sv) : null,
            resp.Headers.TryGetValues("Content-Digest", out var dv) ? string.Join(",", dv) : null,
            sigInputVal, sigHdr, digestB64, exchange, c, x, sentAbsoluteUri,
            resp.Content.Headers.TryGetValues("Content-Type", out var rct) ? string.Join(",", rct) : null,
            resp.Headers.TryGetValues("Cache-Control", out var rcc) ? string.Join(",", rcc) : null,
            outstanding, intakeSecond);
    }

    // Legacy Boolean wrapper (Offer/Open and other callers unchanged):
    // true only when authentication AND canonical grammar both pass.
    public bool VerifyResponse(SignedResult r, int expectStatus)
        => ClassifyResponse(r, expectStatus) == null;

    // Final QA fix 3 (0acbd95946f6): split at the signature-verification
    // boundary. Authentication failures are E13 (unverifiable response);
    // authenticated canonical/closed-grammar failures are E12 (ST-15
    // step 6). Returns null when both pass, else "E13"/"E12".
    public string? ClassifyResponse(SignedResult r, int expectStatus)
    {
        // --- Authentication (E13): ST-05 headers/template/time/signature.
        // Expected-status compatibility is NOT checked here (final ST-15
        // fix): the RECEIVED status stays in the authenticated signature
        // base below; status/body mismatch is grammar (E12) after auth.
        if (r.RespSigInput == null || r.RespSig == null || r.RespDigest == null) return "E13";
        if (r.RespContentType != "application/json") return "E13";
        if (r.RespCacheControl != "no-store") return "E13";
        long c = 0, x = 0; string kid = "";
        // Exact template: response SigInput must equal the rebuilt template for its (c,x,kid).
        foreach (var part in r.RespSigInput.Split(';'))
        {
            var tt = part.Trim();
            if (tt.StartsWith("created=")) long.TryParse(tt[8..], out c);
            else if (tt.StartsWith("expires=")) long.TryParse(tt[8..], out x);
            else if (tt.StartsWith("keyid=")) kid = tt[6..].Trim('"');
        }
        if (kid != ResponseKid) return "E13";
        if (r.RespSigInput != HttpSig.ResponseSigInput(c, x, ResponseKid)) return "E13";
        if (!(x - c > 0 && x - c <= 60)) return "E13";
        long receipt = RequesterClock.Now;
        if (!(r.ReqC <= c && c < r.ReqX && x <= r.ReqX)) return "E13";
        if (!(c <= receipt && receipt < x)) return "E13";
        var respDigest = r.RespDigest.Replace("sha-256=:", "").TrimEnd(':');
        if (!string.Equals(r.RespDigest, $"sha-256=:{HttpSig.DigestB64(r.Body)}:", StringComparison.Ordinal)) return "E13";
        if (respDigest != HttpSig.DigestB64(r.Body)) return "E13";
        if (!HttpSig.TryParseCanonicalSignatureField(r.RespSig, out var sig)) return "E13";
        var respBase = HttpSig.ResponseBase(r.Status, "POST", r.TargetUri, r.ReqDigestB64, respDigest, r.ReqSigInput, r.ReqSig, r.Exchange, c, x, ResponseKid);
        if (!StrictEd25519.VerifyStrict(ResponsePub, Encoding.UTF8.GetBytes(respBase), sig)) return "E13";
        // --- Post-authentication compatibility (E12): unexpected status
        // or status/body pair after a verified signature (ST-15 step 6).
        if (r.Status != expectStatus) return "E12";
        // --- Canonical grammar (E12): authenticated body must be a
        // recognized canonical closed variant before use (ST-15 step 6).
        try { StrictJson.RequireCanonical(r.Body); } catch { return "E12"; }
        try
        {
            using var d = JsonDocument.Parse(r.Body);
            var root = d.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return "E12";
            if (!root.TryGetProperty("v", out var vEl) || vEl.ValueKind != JsonValueKind.Number || vEl.GetInt64() != 1) return "E12";
            if (r.Status == 200)
            {
                var keys = root.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
                var state = keys.Contains("state") ? root.GetProperty("state").GetString() : null;
                if (keys.Contains("code")) return "E12";
                if (state == "pending")
                { if (!keys.SetEquals(new[] { "v", "ref", "commit", "binding", "method", "opened", "until", "state" })) return "E12"; }
                else if (state == "expired" || state == "cancelled")
                { if (!keys.SetEquals(new[] { "v", "ref", "commit", "binding", "method", "opened", "until", "state", "closed" })) return "E12"; }
                else if (state == "recorded")
                { if (!keys.SetEquals(new[] { "v", "ref", "commit", "binding", "method", "opened", "until", "state", "closed", "decision", "proof", "proofCommit" })) return "E12"; }
                else if (keys.Contains("issued") && !keys.Contains("state"))
                { if (!keys.SetEquals(new[] { "v", "ref", "commit", "issued", "until", "methods" })) return "E12"; }
                else return "E12"; // unrecognized 200 variant: E12, never dispatch
            }
            else
            {
                var keys = root.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
                if (!keys.SetEquals(new[] { "v", "code" })) return "E12";
            }
        }
        catch { return "E12"; }
        return null;
    }

    // ----- Split relay packet (QA blocker 3): relay produces, Bank receiver verifies
    // against independently reconstructed expectations with a pinned grant. No live transport.
    public sealed record RelayPacket(byte[] Preimage, byte[] Signature, string Exchange, string FrameSha256);

    public RelayPacket BuildRelayPacket(byte[] frameBytes)
    {
        var exchange = B64u32();
        var frameSha = HexSha256(frameBytes);
        var pre = StrictJson.Jcs(new Dictionary<string, object?> {
            ["purpose"] = "ohpp.offline.relay-deliver", ["audience"] = "test-bank",
            ["scope"] = ScopeDict(Binding!.BankScope8), ["request"] = Binding.BankRequestId,
            ["exchange"] = exchange, ["frameSha256"] = frameSha,
            ["operation"] = Binding.BankOperationId, ["revision"] = (long)Binding.BankRevision });
        var sig = StrictEd25519.Sign(RelaySigningPrivOverride ?? RelayPriv, pre);
        LastRelayPacketSha256 = HexSha256(pre);
        return new RelayPacket(pre, sig, exchange, frameSha);
    }

    // Bank-receiver verification: reconstructs the full expected preimage from
    // receiver-held Binding expectations (never packet-supplied scope) and verifies
    // the relay signature under the pinned admitted relay key + pinned grant purpose.
    // Bank-receiver expectations derived from the Bank's OWN frozen-context load
    // (BankContext from FrozenFixture.IndependentContext) + independently built frame.
    // Sender-mutable FixtureBinding is never consulted here.
    public bool VerifyRelayPacketAsBank(RelayPacket packet, byte[] frameBytes)
    {
        var bankScope = BankContext.Scope;
        if (HexSha256(frameBytes) != packet.FrameSha256) return false;
        // Unit1: packet digest must match the checked captured frame (verified by caller
        // via HexSha equality above); Bank-held positive oracle is a test assertion,
        // not a delivery-byte source. Frozen verifier-rejected frames still reach the gate.
        var expectPre = StrictJson.Jcs(new Dictionary<string, object?> {
            ["purpose"] = "ohpp.offline.relay-deliver", ["audience"] = "test-bank",
            ["scope"] = ScopeDict(bankScope), ["request"] = BankContext.RequestId,
            ["exchange"] = packet.Exchange, ["frameSha256"] = packet.FrameSha256,
            ["operation"] = BankContext.OperationId, ["revision"] = (long)BankContext.Revision });
        if (!expectPre.AsSpan().SequenceEqual(packet.Preimage)) return false;
        var hasGrant = BankContext.Grants.Any(g => g.Purpose == "ohpp.pc1.relay-intake" && g.Scope == bankScope);
        if (!hasGrant) return false;
        return StrictEd25519.VerifyStrict(RelayPub, packet.Preimage, packet.Signature);
    }

    // QA fix 2b (#3): ONE predicate over the immutable checked admission
    // and the held PaymentEffectPolicy. Used for the early refusal and
    // again inside the writer after verified acceptance, immediately
    // before PostAccepted, under ResolverState.Gate. A signed policy
    // reference or an appraised proof cannot supply current policy.
    // The admitted policy revision is carried immutably inside the
    // appraisal (see AuthenticatedAppraisal.AppraisedPolicyRevision).
    // The writer rechecks the CURRENT held policy revision/floors/
    // authority against that tuple under the lock through commit; any
    // revision movement requires a fresh appraisal of the same originals.
    private bool PaymentAdmissionAllows(CheckedPayment c, PaymentEffectPolicy? pol)
    {
        if (c?.Appraisal == null || pol == null || !pol.Active) return false;
        var a = c.Appraisal;
        if (a.Decision != "approve") return false;
        if (StrictJson.Commitment("ohpp.strict.1.proof", a.ProofBytes) != a.ProofCommit) return false;
        if (!string.Equals(a.ActionCommit, StrictJson.Commitment("ohpp.strict.1.action", a.IntentBytes), StringComparison.Ordinal)) return false;
        if (a.ProofCommit.Length == 0 || a.FrameBytes.Length < 1) return false;
        // Current strict policy revision must equal the appraised revision.
        if (pol.Revision != a.AppraisedPolicyRevision) return false;
        // Current producer/grant authority rechecked under the lock: the
        // live scoped submit grant must still be active for this exact
        // appraisal (channel/profile/method/proof/revision continuity).
        if (!CurrentProducerAuthorityAllows(a)) return false;
        // Held business/principal/scope/target/origin/generation/action.
        if (pol.BusinessId != "fixture-payment-1") return false;
        var aref = a.Ref;
        if (pol.Requester != (string)aref["requester"]! || pol.Resolver != (string)aref["resolver"]!
            || pol.Scope != (string)aref["scope"]! || pol.Target != (string)aref["target"]!
            || pol.Generation != (long)aref["generation"]!
            || pol.Origin != (string)aref["origin"]!
            || pol.ActionCommit != a.ActionCommit
            || pol.OperationId != (string)aref["operation"]!
            || pol.Attempt != (string)aref["attempt"]!) return false;
        if (pol.ProfileId != a.ProfileId || pol.ProfileVersion != a.ProfileVersion
            || pol.MethodId != a.MethodId || pol.MethodVersion != a.MethodVersion) return false;
        if (pol.ProducerPrincipal != a.ProducerPrincipal || pol.ProducerKid != a.ProducerKid
            || pol.ProducerEpoch != a.ProducerEpoch) return false;
        if (pol.PinnedPolicyId != a.PinnedPolicyId || pol.PinnedPolicyVersion != a.PinnedPolicyVersion) return false;
        // Original floor (pinned at Offer) AND latest current floor must
        // both be met by the checked claims, with provenance (source) and
        // limits carried in the appraisal tuple. Exact claim tuple check:
        // every required claim must be present with producer source.
        var claims = a.Claims;
        var claimIds = claims.Select(cl => cl.Id).ToArray();
        foreach (var req in a.OriginalRequiredClaims)
            if (!claimIds.Contains(req, StringComparer.Ordinal)) return false;
        foreach (var req in pol.RequiredClaims)
        {
            if (!a.OriginalRequiredClaims.Contains(req, StringComparer.Ordinal)) return false;
            if (!claimIds.Contains(req, StringComparer.Ordinal)) return false;
        }
        foreach (var cl in claims)
        {
            if (cl.Id == "action-reviewed" && cl.Source != a.ProducerPrincipal) return false;
            if (string.IsNullOrWhiteSpace(cl.Limits)) return false;
        }
        if (pol.DecisionRule != "permit-approve-only") return false;
        return true;
    }

    // Live authority at the effective commit (final QA fix, finding 3B),
    // under ResolverState.Gate (caller holds it): re-read the ACTUAL
    // current registered method and the separate channel/proof key
    // entries; compare exact key bytes/ids, role, full scoped live
    // grant (purpose/profile/method and revisions) against the
    // Open/appraisal pins; verify the actual recorded operation and its
    // same attempt are still live at the held Bank effect time using
    // held ref/identity and Permit/acceptance facts. Mirrors the submit
    // authority comparison in StrictResolverFixture (without making the
    // effect a submit proof or refreshing any clock). Deny by default.
    private bool CurrentProducerAuthorityAllows(AuthenticatedAppraisal a)
    {
        var pg = ResolverState.PaymentSubmitGrant;
        var ta = HeldPaymentPin?.TrustedAssignment;
        if (pg == null || !pg.Active || ta == null) return false;
        // Held Bank effect instant (never a refreshed clock).
        var effectInterval = BankContext.Time!.BankEvents["effect"];
        long effectSec = effectInterval.LoMs / 1000;
        // Full scoped live grant, including purpose, still qualifies at
        // the held effect instant and matches every appraisal/Open pin.
        if (!(effectSec >= pg.ValidFrom && effectSec < pg.ValidUntil)) return false;
        if (!(effectSec >= ta.ValidFrom && effectSec < ta.ValidUntil)) return false;
        if (pg.Revision != ta.GrantRevision) return false;
        if (pg.Grant != StrictPaymentFrameMethod.ScopedSubmitGrant) return false;
        if (!string.Equals(pg.ChannelKid, a.ChannelKid, StringComparison.Ordinal)) return false;
        if (pg.ChannelRevision != a.ChannelRevision) return false;
        if (!string.Equals(pg.ProfileId, a.ProfileId, StringComparison.Ordinal) || pg.ProfileVersion != a.ProfileVersion) return false;
        if (!string.Equals(pg.MethodId, a.MethodId, StringComparison.Ordinal) || pg.MethodVersion != a.MethodVersion) return false;
        if (!string.Equals(pg.ProofKid, a.ProducerKid, StringComparison.Ordinal) || pg.ProofEpoch != a.ProducerEpoch) return false;
        if (!string.Equals(pg.Principal, StrictResolverState.PaymentChannelPrincipal, StringComparison.Ordinal)) return false;
        if (!string.Equals(ta.ChannelKid, a.ChannelKid, StringComparison.Ordinal) || ta.ChannelRevision != a.ChannelRevision) return false;
        if (!string.Equals(ta.Principal, a.ProducerPrincipal, StringComparison.Ordinal)
            || !string.Equals(ta.Kid, a.ProducerKid, StringComparison.Ordinal) || ta.Epoch != a.ProducerEpoch) return false;
        if (ta.Grant != StrictPaymentFrameMethod.ScopedSubmitGrant || ta.Grant != pg.Grant) return false;
        if (HeldPaymentPin!.TrustedProofEpoch != ta.Epoch) return false;
        var aref = a.Ref;
        if (!string.Equals(ta.OperationId, (string)aref["operation"]!, StringComparison.Ordinal)
            || !string.Equals(ta.Attempt, (string)aref["attempt"]!, StringComparison.Ordinal)
            || !string.Equals(ta.Scope, (string)aref["scope"]!, StringComparison.Ordinal)
            || !string.Equals(ta.Target, (string)aref["target"]!, StringComparison.Ordinal)
            || ta.Generation != (long)aref["generation"]!
            || !string.Equals(ta.Origin, (string)aref["origin"]!, StringComparison.Ordinal)) return false;
        // Live channel credential: exact kid/principal/revision, submit
        // limit, and exact key BYTES against the Open pin + held keys.
        var stored = FindStoredOperationForAppraisal(a);
        if (stored == null) return false;
        if (stored.PinnedChannelPub == null || stored.PinnedChannelPub.Length != 32) return false;
        if (stored.PinnedProofPub == null || stored.PinnedProofPub.Length != 32) return false;
        if (!ResolverState.ProducerChannelCredentials.TryGetValue(pg.ChannelKid, out var cred) || cred == null) return false;
        if (cred.SubmitLimit < 1) return false;
        if (!string.Equals(cred.Kid, pg.ChannelKid, StringComparison.Ordinal)
            || !string.Equals(cred.Principal, pg.Principal, StringComparison.Ordinal)
            || cred.Revision != pg.ChannelRevision) return false;
        if (cred.Pub32 == null || cred.Pub32.Length != 32
            || !cred.Pub32.AsSpan().SequenceEqual(stored.PinnedChannelPub)) return false;
        if (!string.Equals(cred.Kid, a.ChannelKid, StringComparison.Ordinal)) return false;
        // Live registered method: present, exact kid/epoch/principal/
        // grant, and exact proof-key BYTES against the Open pin.
        if (!ResolverState.PaymentMethods.TryGetValue(a.MethodId, out var reg) || reg == null) return false;
        if (!string.Equals(reg.Kid, a.ProducerKid, StringComparison.Ordinal)
            || reg.ProducerEpoch != a.ProducerEpoch
            || !string.Equals(reg.ProducerPrincipal, a.ProducerPrincipal, StringComparison.Ordinal)
            || !string.Equals(reg.ScopedGrant, pg.Grant, StringComparison.Ordinal)) return false;
        if (reg.ProducerPub == null || reg.ProducerPub.Length != 32
            || !reg.ProducerPub.AsSpan().SequenceEqual(stored.PinnedProofPub)) return false;
        if (!string.Equals(reg.ScopedGrant, StrictPaymentFrameMethod.ScopedSubmitGrant, StringComparison.Ordinal)) return false;
        // Open grant-tuple pins vs the live grant (submit comparison).
        // Final QA fix 2 (847d87ed7170 finding 2): BOTH Open pins are
        // required records. Missing or inconsistent custody fails closed;
        // no optional fallthrough.
        if (stored.PinnedGrantChannelKid == null || stored.PinnedGrantPrincipal == null
            || stored.PinnedGrantProfileId == null || stored.PinnedGrantMethodId == null
            || stored.PinnedGrantRevision < 1
            || stored.PinnedGrantProfileVersion < 1 || stored.PinnedGrantMethodVersion < 1) return false;
        if (pg.Revision != stored.PinnedGrantRevision) return false;
        if (pg.ChannelKid != stored.PinnedGrantChannelKid) return false;
        if (pg.Principal != stored.PinnedGrantPrincipal) return false;
        if (pg.ProfileId != stored.PinnedGrantProfileId) return false;
        if (pg.ProfileVersion != stored.PinnedGrantProfileVersion) return false;
        if (pg.MethodId != stored.PinnedGrantMethodId) return false;
        if (pg.MethodVersion != stored.PinnedGrantMethodVersion) return false;
        // Pinned Resolver assignment (finding 2): required, and in exact
        // agreement with the immutable independent Requester assignment
        // and the actual current admission.
        var pinnedAssignment = stored.PinnedAssignment;
        if (pinnedAssignment == null || stored.ProducerAssignment == null) return false;
        if (!pinnedAssignment.Equals(ta)) return false;
        if (!stored.ProducerAssignment.Equals(ta)) return false;
        if (pinnedAssignment.Principal != StrictPaymentFrameMethod.ProducerPrincipal
            || pinnedAssignment.Kid != StrictPaymentFrameMethod.ProducerKid
            || pinnedAssignment.Epoch != a.ProducerEpoch
            || pinnedAssignment.Grant != StrictPaymentFrameMethod.ScopedSubmitGrant
            || pinnedAssignment.ChannelKid != StrictResolverState.PaymentChannelKid
            || pinnedAssignment.ChannelRevision != StrictResolverState.PaymentChannelRevision
            || pinnedAssignment.GrantRevision != pg.Revision
            || !(effectSec >= pinnedAssignment.ValidFrom && effectSec < pinnedAssignment.ValidUntil)
            || pinnedAssignment.Scope != ta.Scope || pinnedAssignment.Target != ta.Target
            || pinnedAssignment.Generation != ta.Generation
            || pinnedAssignment.Origin != ta.Origin
            || pinnedAssignment.OperationId != ta.OperationId
            || pinnedAssignment.Attempt != ta.Attempt) return false;
        // Actual recorded operation + same attempt still live at the held
        // effect time: binding/attempt identity, recorded facts, window.
        if (stored.Binding != a.Binding) return false;
        if (stored.AttemptId == null || !string.Equals(stored.AttemptId, (string)aref["attempt"]!, StringComparison.Ordinal)) return false;
        if (stored.State == "cancelled") return false;
        if (stored.State != "recorded") return false;
        if (stored.Closed != a.Closed) return false;
        if (stored.ProofCommit == null || stored.ProofCommit != a.ProofCommit) return false;
        if (stored.Decision == null || stored.Decision != a.Decision) return false;
        if (stored.Opened != a.Opened || stored.Until != a.Until) return false;
        if (!(effectSec < stored.Until)) return false;
        if (!(effectSec >= stored.Opened)) return false;
        // Permit/acceptance facts: the offered tuple still matches the
        // appraisal descriptor, and the stored operation identity matches.
        if (stored.MethodId != a.MethodId || stored.MethodVersion != (int)a.MethodVersion) return false;
        if (!string.Equals((string)stored.Operation["id"]!, (string)aref["operation"]!, StringComparison.Ordinal)) return false;
        return true;
    }

    // Locates the actual stored operation for this appraisal by its
    // pinned binding (caller holds ResolverState.Gate).
    private StrictResolverState.StoredOperation? FindStoredOperationForAppraisal(AuthenticatedAppraisal a)
    {
        foreach (var sv in ResolverState.Operations.Values)
            if (sv.Binding == a.Binding) return sv;
        return null;
    }

    // All policy replacements take ResolverState.Gate. The stored record
    // owns a defensive copy of RequiredClaims; reads return a fresh copy
    // so mutating a returned array cannot tighten or loosen the live
    // floor, and direct field assignment cannot bypass the lock.
    private static PaymentEffectPolicy CopyPolicy(PaymentEffectPolicy pol)
        => pol with { RequiredClaims = pol.RequiredClaims.ToArray() };
    public void SetCurrentPaymentPolicy(PaymentEffectPolicy? pol)
    {
        lock (ResolverState.Gate) { _currentPaymentPolicy = pol == null ? null : CopyPolicy(pol); }
    }
    public PaymentEffectPolicy? ReadCurrentPaymentPolicy()
    {
        lock (ResolverState.Gate) { return _currentPaymentPolicy == null ? null : CopyPolicy(_currentPaymentPolicy); }
    }

    // QA fix 2b (#3): sole offline writer. Takes ONLY the immutable
    // CheckedPayment captured at appraisal; the relay verifies its signed
    // digest against that capture and the Bank gate re-verifies the v5
    // originals. Under ResolverState.Gate (held from the final read
    // through synchronous PostAccepted, which takes the Bank writer lock
    // inside it) the held policy is re-read and the common predicate
    // re-evaluated immediately before each existing PostAccepted branch.
    private bool RelayDeliverToBank(CheckedPayment checkedPayment, StrictPaymentGate gate, out GateAcceptResult accept, out GatePostResult? post)
    {
        accept = new GateAcceptResult("invalid", ""); post = null;
        if (checkedPayment == null) return false;
        lock (ResolverState.Gate)
        {
            if (!PaymentAdmissionAllows(checkedPayment, _currentPaymentPolicy)) return false;
            var frameBytes = checkedPayment.Appraisal.FrameBytes;
            BankIntakeCalls++;
            var packet = BuildRelayPacket(frameBytes);
            if (!VerifyRelayPacketAsBank(packet, frameBytes)) return false;
            if (!string.Equals(packet.FrameSha256, HexSha256(frameBytes), StringComparison.Ordinal)) return false;
            var relayIdentity = new AuthenticatedIdentity("relay-resolver", BankContext.Scope);
            accept = gate.AcceptEvidence(frameBytes, relayIdentity);
            if (accept.Status != "accepted") return false;
            LastAcceptanceCheckpoint = (gate.ReadLedger().BalanceMinor, gate.ReadLedger().DebitCount, gate.ChallengeConsumed);
            LastAcceptanceIntakeMatchedFrozen = RetainedIntakeMatchesFrozen(gate);
            // Test seam: after the real acceptance checkpoint, before the
            // final serialized lock/re-check.
            var seam = BeforePaymentPostForTest;
            if (seam != null) { BeforePaymentPostForTest = null; seam(); }
            // Re-read held policy under serialization and re-evaluate the
            // SAME predicate over the SAME checked originals. Missing,
            // changed, tighter or denying policy refuses BEFORE any post
            // counter increment; the accepted counter stays checkpointed.
            if (!PaymentAdmissionAllows(checkedPayment, _currentPaymentPolicy))
            {
                // Refused at commit: the acceptance checkpoint stands, the
                // accepted counter stays, and zero posts occur.
                LastAcceptanceId = accept.AcceptanceId;
                return false;
            }
            // Durable intake must be this same checked frame/acceptance.
            var snapNow = gate.ReadSnapshotGateForTest();
            if (snapNow == null || snapNow.AcceptanceId != accept.AcceptanceId || string.IsNullOrWhiteSpace(snapNow.IntakeBytes)) return false;
            byte[] durable;
            try { durable = Convert.FromBase64String(snapNow.IntakeBytes); } catch { return false; }
            if (!durable.AsSpan().SequenceEqual(frameBytes)) return false;
            BankPostCalls++;
            LastAcceptanceId = accept.AcceptanceId;
            string outcomeStatus; string outcomeToken;
            if (WithholdV5EffectAuthority)
            {
                var withheldCtx = BankContext with { Grants = BankContext.Grants.Where(g => g.Purpose != "ohpp.pc1.receipt").ToList() };
                using var withheldGate = new StrictPaymentGate(Dir, withheldCtx);
                post = withheldGate.PostAccepted(BankContext.OperationId, withheldCtx);
                outcomeStatus = post.Status; outcomeToken = post.OutcomeToken;
                LastGateSourceOriginals = withheldGate.ReadSourceOriginalsForTest();
                LastAcceptanceId = accept.AcceptanceId;
                if (post.Status == "posted") return false;
            }
            else
            {
                post = gate.PostAccepted(BankContext.OperationId, BankContext);
                outcomeStatus = post.Status; outcomeToken = post.OutcomeToken;
                if (post.Status != "posted") return false;
                LastGateSourceOriginals = gate.ReadSourceOriginalsForTest();
            }
            var ackPre = ExpectedAckBytes(HexSha256(packet.Preimage), packet.Exchange, packet.FrameSha256, accept.AcceptanceId, outcomeStatus, HexSha256(Encoding.UTF8.GetBytes(outcomeToken)));
            var expectAck = ExpectedAckBytes(HexSha256(packet.Preimage), packet.Exchange, packet.FrameSha256, accept.AcceptanceId, outcomeStatus, HexSha256(Encoding.UTF8.GetBytes(outcomeToken)));
            var ackSignature = StrictEd25519.Sign(BankTransportPriv, ackPre);
            if (LoseFirstRelayAckAfterDebit)
            {
                LoseFirstRelayAckAfterDebit = false;
                DroppedBankAckWasSigned = true;
                DroppedBankAckPacket = ackPre.ToArray();
                DroppedBankAckSignature = ackSignature.ToArray();
                LastBankAckPacket = null; LastBankAckSignature = null; LastBankAckPacketObserved = null;
                LastDeliveryUnknown = true;
                return false;
            }
            LastBankAckPacket = ackPre;
            LastBankAckSignature = ackSignature;
            LastBankAckPacketObserved = ackPre.ToArray();
            var ackVerified = VerifyRelayAck(LastBankAckPacket, LastBankAckSignature, expectAck);
            if (!ackVerified) return false;
            return outcomeStatus == "posted";
        }
    }

    public FixtureBinding ProvisionBinding(byte[] actionBytes, string opId)
    {
        var scopeKey = BankContext.Scope.BankId + "|" + BankContext.Scope.ResolverId + "|" + BankContext.Scope.TenantId;
        var expectedFrame = Fixture.BuildPositiveCompleteFrame();
        var terms = BankContext.Terms;
        var termsKey = terms.SourceId + "|" + terms.DestinationId + "|" + terms.Reference + "|" + terms.Action + "|" + terms.Execution + "|" + terms.Currency + "|" + terms.Amount + "|" + terms.Total + "|" + terms.DestinationRevision;
        Binding = new FixtureBinding(
            BusinessId: "fixture-payment-1",
            ActionBytes: actionBytes,
            Requester: "test-requester", Resolver: "test-resolver", Origin: Origin, Scope: "fixture-scope", Target: "test-bank", Generation: 1,
            PolicyId: "fixture-policy", PolicyVersion: 1,
            BankScopeKey: scopeKey, InitiationDigestHex: HexSha256(InitiationBytes()),
            BankOperationId: BankContext.OperationId, BankRequestId: BankContext.RequestId, BankRevision: BankContext.Revision)
        {
            BankScope8 = BankContext.Scope,
            ExpectedFrameSha256 = HexSha256(expectedFrame),
            ExpectedTermsKey = termsKey,
        };
        return Binding;
    }

    static Dictionary<string, object?> ScopeDict(FixtureScope s) => new()
    {
        ["environment"] = s.Environment, ["bankId"] = s.BankId, ["resolverId"] = s.ResolverId, ["tenantId"] = s.TenantId,
        ["subjectId"] = s.SubjectId, ["registrationId"] = s.RegistrationId, ["bankOrigin"] = s.BankOrigin, ["resolverOrigin"] = s.ResolverOrigin,
    };

    public string HeldTermsKey() => Binding!.ExpectedTermsKey;
    public string LiveTermsKey()
    {
        var terms = BankContext.Terms;
        return terms.SourceId + "|" + terms.DestinationId + "|" + terms.Reference + "|" + terms.Action + "|" + terms.Execution + "|" + terms.Currency + "|" + terms.Amount + "|" + terms.Total + "|" + terms.DestinationRevision;
    }

    // Seeded known-zero: bank-opened authoritative ledger (initiation recorded).
    // Returns the gate's ledger read; never conditional-unavailable as proof.
    public GateReadResult SeedKnownZeroLedger(StrictPaymentGate gate)
    {
        var rec = gate.RecordInitiation(InitiationBytes(), new AuthenticatedIdentity("originator", BankContext.Scope));
        if (rec.Status != "recorded") return new GateReadResult(-1, null, 0, null, null) { Status = "unavailable" };
        return gate.ReadLedger();
    }

    public bool VerifyBankAck(byte[] packet, byte[] sig) => StrictEd25519.VerifyStrict(BankTransportPub, packet, sig);

    static Dictionary<string, object?> RefCopy(Dictionary<string, object?> r)
        => new(StringComparer.Ordinal)
        {
            ["requester"] = (string)r["requester"]!, ["resolver"] = (string)r["resolver"]!,
            ["origin"] = (string)r["origin"]!, ["scope"] = (string)r["scope"]!,
            ["target"] = (string)r["target"]!, ["generation"] = (long)r["generation"]!,
            ["operation"] = (string)r["operation"]!, ["attempt"] = (string)r["attempt"]!,
        };

    static Dictionary<string, object?> DeepCopyDict(Dictionary<string, object?> d)
        => StrictJson.Obj(JsonDocument.Parse(StrictJson.Jcs(d)).RootElement);

    static bool RefEquals(Dictionary<string, object?> a, Dictionary<string, object?> b)
    {
        string[] fields = { "requester", "resolver", "origin", "scope", "target", "operation", "attempt" };
        foreach (var f in fields) if (!string.Equals((string?)a[f], (string?)b[f], StringComparison.Ordinal)) return false;
        return (long)a["generation"]! == (long)b["generation"]!;
    }

    /// <summary>Marker protocol control flow (UsePaymentPath=false) or payment
    /// integration flow (UsePaymentPath=true, default). Marker mode has zero
    /// Bank route; every positive Bank case goes through the payment flow.
    /// Returns (genericDecision, bankPosted, ledgerRead).</summary>
    public async Task<(string Decision, bool Posted, GateReadResult? Ledger)> RunApproveFlowAsync(string decision = "approve", bool submitProof = true, int advanceAfterOpen = 10, string? producerDecision = null)
    {
        if (UsePaymentPath) return await RunPaymentFlowAsync(decision, submitProof, advanceAfterOpen, producerDecision);
        var initBytes = InitiationBytes();
        var markerValue = ScriptedMarkerValueOverride ?? ("intent-" + HexSha256(initBytes));
        var actionBytes = StrictMarkerMethod.MarkerAction("set-marker", "marker", markerValue);
        var opId = B64u32(); var attempt = B64u32();
        ProvisionBinding(actionBytes, opId);
        if (!CurrentMarkerPolicyExplicitlySet)
        {
            var heldAct0 = StrictMarkerMethod.MarkerAction("set-marker", "marker", "intent-" + HexSha256(initBytes));
            var heldCommit0 = StrictJson.Commitment("ohpp.strict.1.action", heldAct0);
            CurrentMarkerPolicy = DenyPolicyRequested
                ? DenyCurrentMarkerPolicyFor(this, heldCommit0, opId)
                : DefaultPermitPolicy(heldCommit0, opId);
        }
        // Held-before-Offer expectations (QA2): operation dict + expected Ref pinned now.
        var heldOpDict = OperationDict(actionBytes, opId);
        var heldCommit = StrictJson.Commitment("ohpp.strict.1.operation", StrictJson.Jcs(heldOpDict));
        var heldRef = new Dictionary<string, object?> {
            ["requester"] = Binding!.Requester, ["resolver"] = Binding.Resolver, ["origin"] = Binding.Origin,
            ["scope"] = Binding.Scope, ["target"] = Binding.Target, ["generation"] = Binding.Generation,
            ["operation"] = opId, ["attempt"] = attempt };
        var opDict = heldOpDict;
        var offerReq = StrictJson.Jcs(new Dictionary<string, object?> { ["v"] = 1L, ["operation"] = opDict, ["attempt"] = attempt });
        var offer = await PostStrictAsync("/ohpp/strict/1/offer", offerReq);
        if (!VerifyResponse(offer, 200)) return ("E13", false, null);
        LastOfferReqBody = offerReq.ToArray(); LastOfferBody = offer.Body.ToArray();
        // Pre-Open selection from checked Offer
        var methods = (object?[])offer.Json!["methods"]!;
        if (methods.Length == 0) return ("E11", false, null);
        var selMethod = (Dictionary<string, object?>)methods[0]!;
        if ((string)selMethod["id"]! != StrictMarkerMethod.MethodId) return ("E11", false, null);
        var offerDigest = StrictJson.Commitment("ohpp.strict.1.offer", offer.Body);
        var commit = (string)offer.Json!["commit"]!;
        var refDict = (Dictionary<string, object?>)offer.Json!["ref"]!;
        // Held checks (QA2): returned reference/commit/times must equal held expectations.
        if (!RefEquals(refDict, heldRef)) return ("Invalid:held-ref-offer", false, null);
        if (commit != heldCommit) return ("Invalid:held-commit-offer", false, null);
        {
            long iss = (long)offer.Json!["issued"]!, unt = (long)offer.Json!["until"]!;
            long created = (long)heldOpDict["created"]!, deadline = (long)heldOpDict["deadline"]!;
            if (!(created <= iss && iss < unt && unt == Math.Min(iss + 60, deadline))) return ("Invalid:held-window-offer", false, null);
        }
        var openReq = StrictJson.Jcs(new Dictionary<string, object?> {
            ["v"] = 1L, ["operation"] = opDict, ["attempt"] = attempt, ["offer"] = offerDigest,
            ["method"] = new Dictionary<string, object?> { ["id"] = StrictMarkerMethod.MethodId, ["version"] = 1L },
            ["action"] = StrictJson.B64uEncode(actionBytes) });
        RequesterClock.Now += advanceAfterOpen;
        var open = await PostStrictAsync("/ohpp/strict/1/open", openReq);
        if (!VerifyResponse(open, 200)) return ("E13", false, null);
        LastOpenReqBody = openReq.ToArray();
        long opened = (long)open.Json!["opened"]!, until = (long)open.Json!["until"]!;
        var binding = (string)open.Json!["binding"]!;
        // Held checks at Open (QA2): recompute binding from held preimage; never trust echo.
        {
            var openRef = (Dictionary<string, object?>)open.Json!["ref"]!;
            if (!RefEquals(openRef, heldRef)) return ("Invalid:held-ref-open", false, null);
            if ((string)open.Json!["commit"]! != heldCommit) return ("Invalid:held-commit-open", false, null);
            var openMethod = (Dictionary<string, object?>)open.Json!["method"]!;
            if ((string)openMethod["id"]! != StrictMarkerMethod.MethodId || (long)openMethod["version"]! != 1L) return ("Invalid:held-method-open", false, null);
            long deadline = (long)heldOpDict["deadline"]!;
            if (!(opened <= until && until == Math.Min(opened + 300, deadline))) return ("Invalid:held-window-open", false, null);
            { long oIssued = (long)offer.Json!["issued"]!, oUntil = (long)offer.Json!["until"]!;
              if (!(oIssued <= opened && opened < oUntil)) return ("Invalid:chronology-offer-open", false, null); }
            var openIdPre = StrictJson.Commitment("ohpp.strict.1.open", openReq);
            var bindPreHeld = StrictJson.Jcs(new Dictionary<string, object?> {
                ["v"] = 1L, ["ref"] = heldRef, ["commit"] = heldCommit, ["offer"] = offerDigest, ["open"] = openIdPre,
                ["method"] = new Dictionary<string, object?> { ["id"] = StrictMarkerMethod.MethodId, ["version"] = 1L },
                ["opened"] = opened, ["until"] = until });
            if (StrictJson.Commitment("ohpp.strict.1.binding", bindPreHeld) != binding) return ("Invalid:held-binding-open", false, null);
            // Initial pending Open: opened <= response.C < until (ST-12).
            long openRespC = 0;
            foreach (var part in (open.RespSigInput ?? "").Split(';')) { var tt2 = part.Trim(); if (tt2.StartsWith("created=")) long.TryParse(tt2[8..], out openRespC); }
            if ((string)open.Json!["state"]! == "pending" && !(opened <= openRespC && openRespC < until)) return ("Invalid:chronology-open-pending", false, null);
        }
        {
            long oIssued = (long)offer.Json!["issued"]!, oUntil = (long)offer.Json!["until"]!;
            long opDeadline = (long)heldOpDict["deadline"]!;
            HeldRead = new HeldReadContext(
                RefCopy(heldRef), heldCommit, binding,
                StrictMarkerMethod.MethodId, 1L, opened, until,
                oIssued, oUntil, opDeadline,
                offer.Body.ToArray(), openReq.ToArray(), DeepCopyDict(heldOpDict),
                offerDigest, RefCopy(heldRef));
        }
        // Producer delivery (in-process authenticated): producer recomputes and signs.
        if (submitProof)
        {
            RequesterClock.Now += 5;
            var proofStr = StrictMarkerMethod.CreateProof(refDict, binding, StrictMarkerMethod.Method, producerDecision ?? decision, RequesterClock.Now, reviewed: ScriptReviewedFlag, StrictMarkerMethod.ProducerKid, ProducerPriv);
            var proofBytes = Encoding.ASCII.GetBytes(proofStr);
            LastProofBytes = proofBytes.ToArray();
            var submitResult = StrictResolverEndpoints.SubmitProof(ResolverState, proofBytes);
            if (submitResult != "recorded") return (submitResult, false, null);
        }
        // Read recorded (or pending if no proof submitted)
        RequesterClock.Now += 5;
        var readReq = StrictJson.Jcs(new Dictionary<string, object?> { ["v"] = 1L, ["ref"] = refDict, ["commit"] = commit });
        var read = await PostStrictAsync("/ohpp/strict/1/read", readReq);
        // Marker Read goes through the ONE contextual adapter (held marker
        // context captured at Open): E13/E12/sanctioned application codes
        // verbatim; accepted unrecorded states Missing.
        var (mProj, mRefusal) = AdaptRead(read, HeldRead!);
        if (mRefusal != null) return (mRefusal, false, null);
        if (mProj!.State != "recorded") return ("Missing:" + mProj.State, false, null);
        var readProofBytes = mProj.ProofBytes!;
        var proofCommit = mProj.ProofCommit!;
        if (proofCommit != StrictJson.Commitment("ohpp.strict.1.proof", readProofBytes)) return ("Invalid:proofcommit", false, null);
        long closed = mProj.Closed!.Value;
        // SDK composition (ST-18): binding preimage as expected context, closed as referenceTime
        var openIdentity = StrictJson.Commitment("ohpp.strict.1.open", openReq);
        var bindingPre = StrictJson.Jcs(new Dictionary<string, object?> {
            ["v"] = 1L, ["ref"] = refDict, ["commit"] = commit, ["offer"] = offerDigest, ["open"] = openIdentity,
            ["method"] = new Dictionary<string, object?> { ["id"] = StrictMarkerMethod.MethodId, ["version"] = 1L },
            ["opened"] = opened, ["until"] = until });
        var requirement = new EvidenceRequirement(
            new EvidenceId("fixture-policy", 1), new EvidenceId(StrictMarkerMethod.ProfileId, 1),
            new[] { new EvidenceId(StrictMarkerMethod.MethodId, 1) },
            new[] { "action-reviewed", "decision-bound" });
        var descriptor = new EvidenceMethodDescriptor(new EvidenceId(StrictMarkerMethod.ProfileId, 1), new EvidenceId(StrictMarkerMethod.MethodId, 1));
        var capture = new StrictMarkerMethod.CheckedCapture();
        var registration = new EvidenceMethodRegistration(descriptor, new[] { "action-reviewed", "decision-bound" },
            (d, ctx, orig, rt) => StrictMarkerMethod.VerifyForSdk(d, ctx, orig, rt, ProducerPub, binding, opened, until, capture));
        var selection = ParticipationEvidence.SelectMethod(requirement, bindingPre, new[] { descriptor }, new[] { registration });
        if (selection == null) return ("Invalid:select", false, null);
        // Signed Read/Open/Offer correlation was performed by the adapter
        // (E12 on mismatch); the original-action commitments below remain
        // evidence-phase checks against held originals.
        var signedDecision = mProj.Decision!;
        // Reconstruct binding from exact preimage and compare (independent oracle).
        var openIdentity2 = StrictJson.Commitment("ohpp.strict.1.open", openReq);
        var bindingPre2 = StrictJson.Jcs(new Dictionary<string, object?> {
            ["v"] = 1L, ["ref"] = refDict, ["commit"] = commit, ["offer"] = offerDigest, ["open"] = openIdentity2,
            ["method"] = new Dictionary<string, object?> { ["id"] = StrictMarkerMethod.MethodId, ["version"] = 1L },
            ["opened"] = opened, ["until"] = until });
        if (StrictJson.Commitment("ohpp.strict.1.binding", bindingPre2) != binding) return ("Invalid:binding-recompute", false, null);
        if (StrictJson.Commitment("ohpp.strict.1.offer", offer.Body) != offerDigest) return ("Invalid:offer-digest", false, null);
        if (StrictJson.Commitment("ohpp.strict.1.operation", StrictJson.Jcs(opDict)) != commit) return ("Invalid:operation-commit", false, null);
        if (StrictJson.Commitment("ohpp.strict.1.action", actionBytes) != (string)opDict["action"]!) return ("Invalid:action-commit", false, null);
        var verifyResult = ParticipationEvidence.Verify(selection, new EvidenceSubmission(descriptor, readProofBytes), DateTimeOffset.FromUnixTimeSeconds(closed));
        if (verifyResult.Status != EvidenceVerificationStatus.RequirementsMet) return ("Invalid:sdk:" + verifyResult.Status, false, null);
        // Checked decision from THIS Verify invocation determines the flow. The scripted
        // `decision` argument is never compared or relied upon.
        var checkedDecision = capture.Decision;
        if (checkedDecision == null || checkedDecision != signedDecision) return ("Invalid:checked-vs-read", false, null);
        if (capture.ProofCommit != null && capture.ProofCommit != proofCommit) return ("Invalid:capture-commit", false, null);
        // Held current policy evaluation (residual 2 / ST-12): independently held input,
        // bound to business id/principals/action-commit/operation/method, applied to
        // CHECKED decision/claims/proof commitment. Expected action bytes come from the
        // held initiation digest (independently rebuilt), never the same scripted bytes
        // flowing into the request without an independent anchor.
        if (CurrentMarkerPolicy == null) return ("E14:current-marker-policy-unavailable", false, null);
        var pol = CurrentMarkerPolicy;
        var heldActionBytes = StrictMarkerMethod.MarkerAction("set-marker", "marker", "intent-" + HexSha256(initBytes));
        var heldActionCommit = StrictJson.Commitment("ohpp.strict.1.action", heldActionBytes);
        if (pol.BusinessId != Binding!.BusinessId || pol.Requester != Binding.Requester || pol.Resolver != Binding.Resolver
            || pol.Scope != Binding.Scope || pol.Target != Binding.Target
            || pol.ActionCommit != heldActionCommit || pol.OperationId != opId
            || pol.MethodId != StrictMarkerMethod.MethodId || pol.MethodVersion != 1L)
            return ("E14:current-marker-policy-denied", false, null);
        // Rule mapping: permit-approve-only allows only checked approve with full floor.
        bool policyAllows = pol.DecisionRule == "permit-approve-only" && checkedDecision == "approve"
            && verifyResult.Status == OHPP.Sdk.EvidenceVerificationStatus.RequirementsMet
            && proofCommit == StrictJson.Commitment("ohpp.strict.1.proof", readProofBytes);
        if (checkedDecision == "approve" && !policyAllows) return ("E14:current-marker-policy-denied", false, null);
        if (checkedDecision == "decline") { /* denial recorded; zero effect below */ }
        {
            try { StrictMarkerMethod.ValidateMarkerAction(heldActionBytes); } catch { return ("Invalid:marker-action-grammar", false, null); }
            if (!heldActionBytes.AsSpan().SequenceEqual(actionBytes)) return ("Invalid:held-action-mismatch", false, null);
            using var adoc = JsonDocument.Parse(heldActionBytes);
            var aval = adoc.RootElement.GetProperty("value").GetString();
            if (aval != "intent-" + Binding.InitiationDigestHex) return ("Invalid:held-action-map", false, null);
            if (LiveTermsKey() != HeldTermsKey()) return ("Invalid:held-terms-map", false, null);
        }
        // Marker write (generic fixture only; deduped by business id + action digest)
        if (checkedDecision == "approve")
        {
            var markerKey = Binding!.BusinessId + ":" + HexSha256(actionBytes);
            MarkerWrites[markerKey] = markerValue;
        }
        // Marker control: ZERO route to Bank intake. Every positive Bank
        // integration case uses RunPaymentFlowAsync (proof-carried frame via
        // authenticated strict Read + SDK appraisal). Marker mode exercises
        // only generic transport/verifier behavior and returns here.
        return (checkedDecision!, false, null);
    }
    // Authenticated producer channel submission: channel identity is separate
    // from the proof signer (kid in header) and from Resolver custody.
    // QA fix 2b (#2): sign the shared channel preimage (submit purpose +
    // channel kid + exact proof commitment) under the SEPARATE channel key.
    // Override knobs exist only so negative tests can present a wrong key;
    // the Resolver resolves the credential from local trust and verifies
    // BEFORE using any proof field. The proof JWS kid is separate.
    public string SubmitPaymentProof(byte[] proofBytes)
        => SubmitPaymentProofAs(proofBytes, PaymentChannelPriv, PaymentChannelKid);
    public string SubmitPaymentProofAs(byte[] proofBytes, byte[] channelPriv, string channelKid)
    {
        var preimage = StrictResolverEndpoints.PaymentChannelPreimage(channelKid, proofBytes);
        var sig = StrictEd25519.Sign(channelPriv, preimage);
        return StrictResolverEndpoints.SubmitPaymentProof(ResolverState, channelKid, sig, proofBytes);
    }

    // QA fix 3 (#3): last successful appraisal (private type; writer-only).
    // Exposed nowhere mutable: callers pass it only to RelayDeliverToBank.
    private AuthenticatedAppraisal? _lastAppraisal;

    // ====== ONE contextual strict Read adapter (read-boundary closure) ======
    // Authenticate -> classify -> project -> correlate, exactly once per
    // observed Read reply, for payment, marker, loss-retry and recovery.
    // Authentication (E13): redirect status, wrong origin, unsigned reply,
    // or failed signature/correlation against the exact sent request.
    // Grammar/context (E12): verified signature followed by wrong body
    // version, closed grammar, unexpected status, mismatched/unknown
    // error code, inconsistent held context/chronology, or a
    // noncanonical outer proof slot. A valid signed application error
    // returns its exact sanctioned code. Only then does evidence dispatch.
    public sealed record ReadProjection(
        Dictionary<string, object?> Ref, string Commit, string Binding,
        string MethodId, long MethodVersion, long Opened, long Until,
        long? Closed, string? Decision, byte[]? ProofBytes, string? ProofCommit,
        string State, string? ErrorCode, int Status, long RespCreated);

    private static readonly Dictionary<string, int> SanctionedErrorStatus = new(StringComparer.Ordinal)
    {
        ["E03"] = 400, ["E04"] = 400, ["E05"] = 404, ["E06"] = 409,
        ["E07"] = 410, ["E08"] = 409, ["E09"] = 503, ["E10"] = 409,
        ["E11"] = 422, ["E15"] = 410,
    };

    // Authenticate a Read reply (E13) and return the verified signing
    // second. No JSON projection happens before this succeeds. Returns
    // null (with respCreated set) on success, else "E13".
    private string? AuthenticateRead(SignedResult r, out long respCreated)
    {
        respCreated = 0;
        if (r.Status >= 300 && r.Status < 400) return "E13"; // redirect: never followed (client redirect disabled)
        // Exact outstanding-request correspondence (ST-15): the reply must
        // belong to the admitted absolute URI actually sent, with the same
        // exchange/digest/signature fields/time and the intake second
        // captured at send. Wrong origin or wrong exchange is E13.
        var o = r.Outstanding;
        if (o == null) return "E13";
        if (!string.Equals(r.TargetUri, o.TargetUri, StringComparison.Ordinal)) return "E13";
        if (!o.TargetUri.StartsWith("https://resolver.test/", StringComparison.Ordinal)) return "E13"; // wrong origin (admitted absolute origin)
        if (!string.Equals(o.TargetUri, "https://resolver.test/ohpp/strict/1/read", StringComparison.Ordinal)) return "E13"; // admitted Read URI exactly
        if (!string.Equals(r.Exchange, o.Exchange, StringComparison.Ordinal)) return "E13"; // wrong exchange
        if (!string.Equals(r.ReqDigestB64, o.ReqDigestB64, StringComparison.Ordinal)) return "E13";
        if (!string.Equals(r.ReqSigInput, o.ReqSigInput, StringComparison.Ordinal)) return "E13";
        if (!string.Equals(r.ReqSig, o.ReqSig, StringComparison.Ordinal)) return "E13";
        if (r.ReqC != o.ReqC || r.ReqX != o.ReqX) return "E13";
        if (r.IntakeSecond != o.IntakeSecond) return "E13";
        // Note: no equality-to-latest-send check here. Direct test inputs
        // are signed for the outstanding record captured at their sign
        // time (which may precede later sends on this flow); the field
        // checks above plus strict signature verification bind each reply
        // to its own outstanding exchange. Real sends always carry the
        // record captured at that send (PostStrictAsync).
        if (r.RespSigInput == null || r.RespSig == null || r.RespDigest == null) return "E13";
        if (r.RespContentType != "application/json") return "E13";
        if (r.RespCacheControl != "no-store") return "E13";
        long c = 0, x = 0; string kid = "";
        foreach (var part in r.RespSigInput.Split(';'))
        {
            var tt = part.Trim();
            if (tt.StartsWith("created=")) long.TryParse(tt[8..], out c);
            else if (tt.StartsWith("expires=")) long.TryParse(tt[8..], out x);
            else if (tt.StartsWith("keyid=")) kid = tt[6..].Trim('"');
        }
        if (kid != ResponseKid) return "E13";
        if (r.RespSigInput != HttpSig.ResponseSigInput(c, x, ResponseKid)) return "E13";
        if (!(x - c > 0 && x - c <= 60)) return "E13";
        // Captured local intake second (at send), never the mutable clock later.
        long receipt = r.IntakeSecond;
        if (!(r.ReqC <= c && c < r.ReqX && x <= r.ReqX)) return "E13";
        if (!(c <= receipt && receipt < x)) return "E13";
        var respDigest = r.RespDigest.Replace("sha-256=:", "").TrimEnd(':');
        if (!string.Equals(r.RespDigest, $"sha-256=:{HttpSig.DigestB64(r.Body)}:", StringComparison.Ordinal)) return "E13";
        if (respDigest != HttpSig.DigestB64(r.Body)) return "E13";
        if (!HttpSig.TryParseCanonicalSignatureField(r.RespSig, out var sig)) return "E13";
        var respBase = HttpSig.ResponseBase(r.Status, "POST", r.TargetUri, r.ReqDigestB64, respDigest, r.ReqSigInput, r.ReqSig, r.Exchange, c, x, ResponseKid);
        if (!StrictEd25519.VerifyStrict(ResponsePub, Encoding.UTF8.GetBytes(respBase), sig)) return "E13";
        respCreated = c;
        return null;
    }

    // Typed closed projection of a verified 200 state reply from the
    // original signed bytes. Returns null (projection set) or "E12".
    private string? TryProjectState(byte[] body, string state, long respCreated, out ReadProjection? proj)
    {
        proj = null;
        Dictionary<string, object?> json;
        try
        {
            StrictJson.RequireCanonical(body);
            using var d = JsonDocument.Parse(body);
            if (d.RootElement.ValueKind != JsonValueKind.Object) return "E12";
            json = StrictJson.Obj(d.RootElement);
            TypedProjectionCount++; // actual typed conversion, after canonical check
        }
        catch { return "E12"; }
        string[] expect = state == "recorded"
            ? new[] { "v", "ref", "commit", "binding", "method", "opened", "until", "state", "closed", "decision", "proof", "proofCommit" }
            : state == "pending"
                ? new[] { "v", "ref", "commit", "binding", "method", "opened", "until", "state" }
                : new[] { "v", "ref", "commit", "binding", "method", "opened", "until", "state", "closed" };
        if (json.Count != expect.Length || expect.Any(k => !json.ContainsKey(k))) return "E12";
        if (json["v"] is not long v || v != 1L) return "E12";
        if (json["state"] is not string st || st != state) return "E12";
        if (json["ref"] is not Dictionary<string, object?> refDict) return "E12";
        string[] refKeys = { "requester", "resolver", "origin", "scope", "target", "generation", "operation", "attempt" };
        if (refDict.Count != refKeys.Length || refKeys.Any(k => !refDict.ContainsKey(k))) return "E12";
        foreach (var f in new[] { "requester", "resolver", "scope", "target" })
            if (refDict[f] is not string fs || !StrictJson.IsId(fs)) return "E12";
        if (refDict["origin"] is not string origin || origin.Length < 1 || origin.Length > 512) return "E12";
        if (refDict["generation"] is not long gen || gen < 1 || gen > 9007199254740991L) return "E12";
        foreach (var f in new[] { "operation", "attempt" })
            if (refDict[f] is not string ds || !IsCanonicalD32(ds)) return "E12";
        if (json["commit"] is not string commit || !IsCanonicalD32(commit)) return "E12";
        if (json["binding"] is not string binding || !IsCanonicalD32(binding)) return "E12";
        if (json["method"] is not Dictionary<string, object?> methodDict) return "E12";
        if (methodDict.Count != 2 || !methodDict.ContainsKey("id") || !methodDict.ContainsKey("version")) return "E12";
        if (methodDict["id"] is not string mid || !StrictJson.IsId(mid)) return "E12";
        if (methodDict["version"] is not long mver || mver < 1 || mver > 2147483647L) return "E12";
        foreach (var f in state == "pending" ? new[] { "opened", "until" } : new[] { "opened", "until", "closed" })
            if (json[f] is not long tv || tv < 0 || tv > 9007199254740991L) return "E12";
        long opened = (long)json["opened"]!, until = (long)json["until"]!;
        long? closed = state == "pending" ? null : (long)json["closed"]!;
        string? decision = null; byte[]? proofBytes = null; string? proofCommit = null;
        if (state == "recorded")
        {
            if (json["decision"] is not string dec || !StrictJson.IsId(dec)) return "E12";
            decision = dec;
            if (TryGetBoundedProofString(json["proof"], out var proofStr) != null) return "E12";
            try { proofBytes = StrictJson.B64uDecodeStrict(proofStr); } catch { return "E12"; }
            if (proofBytes.Length < 1 || proofBytes.Length > 131072) return "E12";
            if (json["proofCommit"] is not string pc || !IsCanonicalD32(pc)) return "E12";
            proofCommit = pc;
        }
        proj = new ReadProjection(RefCopy(refDict), commit, binding, mid, mver, opened, until,
            closed, decision, proofBytes, proofCommit, state, null, 200, respCreated);
        return null;
    }

    // Held-context correlation (ST-12 bounds) over a typed projection.
    // Returns null on pass, else "E12". Runs before any evidence dispatch.
    private static string? CorrelateReadContext(ReadProjection proj, HeldReadContext held)
    {
        if (!RefEquals(proj.Ref, held.Ref)) return "E12";
        if (proj.Commit != held.Commit) return "E12";
        if (proj.Binding != held.Binding) return "E12";
        if (proj.MethodId != held.MethodId || proj.MethodVersion != held.MethodVersion) return "E12";
        if (proj.Opened != held.Opened || proj.Until != held.Until) return "E12";
        if (!(held.OfferIssued <= proj.Opened && proj.Opened < held.OfferUntil)) return "E12";
        if (proj.Until != Math.Min(proj.Opened + 300, held.OperationDeadline)) return "E12";
        if (held.OfferBody != null && held.OpenReqBody != null && held.OfferDigest != null)
        {
            var openIdentity = StrictJson.Commitment("ohpp.strict.1.open", held.OpenReqBody);
            var bindPre = StrictJson.Jcs(new Dictionary<string, object?> {
                ["v"] = 1L, ["ref"] = held.Ref, ["commit"] = held.Commit, ["offer"] = held.OfferDigest, ["open"] = openIdentity,
                ["method"] = new Dictionary<string, object?> { ["id"] = held.MethodId, ["version"] = held.MethodVersion },
                ["opened"] = held.Opened, ["until"] = held.Until });
            if (StrictJson.Commitment("ohpp.strict.1.binding", bindPre) != proj.Binding) return "E12";
            if (StrictJson.Commitment("ohpp.strict.1.offer", held.OfferBody) != held.OfferDigest) return "E12";
        }
        if (held.Operation != null && StrictJson.Commitment("ohpp.strict.1.operation", StrictJson.Jcs(held.Operation)) != held.Commit) return "E12";
        long c = proj.RespCreated;
        if (!(proj.Opened <= c)) return "E12";
        switch (proj.State)
        {
            case "pending": if (!(c < proj.Until)) return "E12"; break;
            case "expired": if (!(proj.Closed == proj.Until && proj.Until <= c)) return "E12"; break;
            case "cancelled":
            case "recorded":
                if (!(proj.Opened <= proj.Closed!.Value && proj.Closed.Value < proj.Until && proj.Closed.Value <= c)) return "E12";
                break;
            default: return "E12";
        }
        return null;
    }

    // The one Read entry point. Returns (projection, refusal): exactly one
    // is non-null. refusal is "E05".."E15" (sanctioned application error),
    // "E12" or "E13". A null-state 200 projection dispatches by State.
    public (ReadProjection? Proj, string? Refusal) AdaptRead(SignedResult r, HeldReadContext held)
    {
        AdaptCount++;
        if (AuthenticateRead(r, out var respCreated) != null) return (null, "E13");
        if (r.Status != 200)
        {
            // Signed application error: canonical v1 {v,code} only, exact mapping.
            Dictionary<string, object?>? ej = null;
            try
            {
                StrictJson.RequireCanonical(r.Body);
                using var d = JsonDocument.Parse(r.Body);
                if (d.RootElement.ValueKind == JsonValueKind.Object) { ej = StrictJson.Obj(d.RootElement); TypedProjectionCount++; }
            }
            catch { return (null, "E12"); }
            if (ej == null || ej.Count != 2 || !ej.ContainsKey("v") || !ej.ContainsKey("code")) return (null, "E12");
            if (ej["v"] is not long ev || ev != 1L) return (null, "E12");
            if (ej["code"] is not string code) return (null, "E12");
            if (!SanctionedErrorStatus.TryGetValue(code, out var mapped) || mapped != r.Status) return (null, "E12");
            return (null, code);
        }
        // Verified 200: state discriminant from the authenticated bytes.
        string? state = null;
        try
        {
            using var d = JsonDocument.Parse(r.Body);
            if (d.RootElement.ValueKind != JsonValueKind.Object) return (null, "E12");
            var root = d.RootElement;
            if (!root.TryGetProperty("v", out var vEl) || vEl.ValueKind != JsonValueKind.Number || vEl.GetInt64() != 1) return (null, "E12");
            if (root.TryGetProperty("code", out _)) return (null, "E12"); // error body on 200
            if (!root.TryGetProperty("state", out var stEl) || stEl.ValueKind != JsonValueKind.String) return (null, "E12");
            state = stEl.GetString();
        }
        catch { return (null, "E12"); }
        if (state != "pending" && state != "expired" && state != "cancelled" && state != "recorded") return (null, "E12");
        var projErr = TryProjectState(r.Body, state, respCreated, out var proj);
        if (projErr != null || proj == null) return (null, "E12");
        var corrErr = CorrelateReadContext(proj, held);
        if (corrErr != null) return (null, corrErr);
        return (proj, null);
    }

    // Held context for a recorded appraisal against an explicit pin.
    public HeldReadContext HeldContextFor(HeldPaymentPinState pin)
    {
        long? deadline = pin.Operation.TryGetValue("deadline", out var dl) && dl is long dlv ? dlv : null;
        long? oIssued = null, oUntil = null;
        try
        {
            using var d = JsonDocument.Parse(pin.OfferBody);
            oIssued = d.RootElement.GetProperty("issued").GetInt64();
            oUntil = d.RootElement.GetProperty("until").GetInt64();
        }
        catch { }
        return new HeldReadContext(
            RefCopy(pin.Ref), pin.Commit, pin.Binding,
            StrictPaymentFrameMethod.MethodId, 1L, pin.Opened, pin.Until,
            oIssued ?? pin.Opened, oUntil ?? pin.Until, deadline ?? pin.Until,
            pin.OfferBody.ToArray(), pin.OpenReqBody.ToArray(), DeepCopyDict(pin.Operation),
            pin.OfferDigest, RefCopy(pin.Ref));
    }

    // Final QA fix 3 (0acbd95946f6): the ONE shared Read classifier used
    // after the actual Read, a fresh Read after loss, and the
    // signed-malformed seam. Authentication failure is E13; an
    // authenticated canonical/closed-grammar failure is E12; the local
    // front-door shape check is grammar (E12). Returns null to dispatch.
    private string? ClassifyReadResponse(SignedResult r)
    {
        // Context-free Read view for the legacy test seam: authentication
        // (E13) and sanctioned-error return, redirect exclusion, and the
        // typed closed-state/outer-slot grammar (E12), WITHOUT held-context
        // correlation (the seam has no held context). Every real caller
        // below uses AdaptRead with held context instead.
        if (AuthenticateRead(r, out var respCreated) != null) return "E13";
        if (r.Status != 200)
        {
            Dictionary<string, object?>? ej = null;
            try
            {
                StrictJson.RequireCanonical(r.Body);
                using var d = JsonDocument.Parse(r.Body);
                if (d.RootElement.ValueKind == JsonValueKind.Object) ej = StrictJson.Obj(d.RootElement);
            }
            catch { return "E12"; }
            if (ej == null || ej.Count != 2 || !ej.ContainsKey("v") || !ej.ContainsKey("code")) return "E12";
            if (ej["v"] is not long ev || ev != 1L) return "E12";
            if (ej["code"] is not string code) return "E12";
            if (!SanctionedErrorStatus.TryGetValue(code, out var mapped) || mapped != r.Status) return "E12";
            return code;
        }
        string? state = null;
        try
        {
            using var d = JsonDocument.Parse(r.Body);
            if (d.RootElement.ValueKind != JsonValueKind.Object) return "E12";
            var root = d.RootElement;
            if (!root.TryGetProperty("v", out var vEl) || vEl.ValueKind != JsonValueKind.Number || vEl.GetInt64() != 1) return "E12";
            if (root.TryGetProperty("code", out _)) return "E12";
            if (!root.TryGetProperty("state", out var stEl) || stEl.ValueKind != JsonValueKind.String) return "E12";
            state = stEl.GetString();
        }
        catch { return "E12"; }
        if (state != "pending" && state != "expired" && state != "cancelled" && state != "recorded") return "E12";
        return TryProjectState(r.Body, state, respCreated, out _) != null ? "E12" : null;
    }
    // Test-visible view of the shared Read classifier (same code path).
    public string? ClassifyReadResponseForTest(SignedResult r) => ClassifyReadResponse(r);

    // Bounded outer-slot string (decoded bound enforced at projection).
    private static string? TryGetBoundedProofString(object? v, out string s)
    {
        s = "";
        if (v is not string str || str.Length < 1 || str.Length > 180000) return "Invalid:proof-encoding";
        s = str;
        return null;
    }

    private static bool IsCanonicalD32(string s)
    {
        if (s.Length != 43) return false;
        try { return StrictJson.B64uDecodeStrict(s).Length == 32; }
        catch { return false; }
    }

    // Checked recorded projection consumed by AppraiseRecordedRead; built
    // from the contextual adapter projection (single decode).
    private sealed record RecordedReadProjection(
        Dictionary<string, object?> Ref, string Commit, string Binding,
        string MethodId, long MethodVersion, long Opened, long Until,
        long Closed, string Decision, byte[] ProofBytes, string ProofCommit,
        long RespCreated);

    // Final QA fix (finding 1A): requester-held historical gate (ST-16).
    // Independently validates the held assignment / capability / signer
    // (including the previously unused proof epoch) against the pinned
    // role, method, key, grant revision and provisioned ranges at BOTH
    // the proof decision instant and the Resolver acceptance (closed)
    // instant. Uses ONLY the requester-held pin copy, never live
    // ResolverState. Returns null when the held trust qualifies at both
    // instants, else a typed Invalid refusal.
    private static string? HeldTrustQualifiesAtBothInstants(
        HeldPaymentPinState pin, long decisionTime, long closed)
    {
        var ta = pin.TrustedAssignment;
        if (ta == null || pin.TrustedProofPub == null || pin.TrustedProofPub.Length != 32
            || pin.TrustedCapability == null || pin.TrustedCapability.Length == 0)
            return "Invalid:trusted-pin-missing";
        if (pin.TrustedProofEpoch != ta.Epoch) return "Invalid:trusted-pin-epoch";
        if (ta.Principal != StrictPaymentFrameMethod.ProducerPrincipal
            || ta.Kid != StrictPaymentFrameMethod.ProducerKid
            || ta.Epoch < 1 || ta.Grant != StrictPaymentFrameMethod.ScopedSubmitGrant
            || ta.ChannelKid != StrictResolverState.PaymentChannelKid
            || ta.ChannelRevision != StrictResolverState.PaymentChannelRevision
            || ta.GrantRevision != 1L)
            return "Invalid:trusted-pin-assignment";
        if (pin.TrustedCapability.Length != 1
            || pin.TrustedCapability[0] != StrictPaymentFrameMethod.ScopedSubmitGrant
            || pin.TrustedCapability[0] != ta.Grant)
            return "Invalid:trusted-pin-capability";
        // Full-Ref correlation of the held assignment.
        var r = pin.Ref;
        if (ta.Scope != (string)r["scope"]! || ta.Target != (string)r["target"]!
            || ta.Generation != (long)r["generation"]!
            || ta.Origin != (string)r["origin"]!
            || ta.OperationId != (string)r["operation"]!
            || ta.Attempt != (string)r["attempt"]!)
            return "Invalid:trusted-pin-ref";
        if (pin.DescriptorProfile != StrictPaymentFrameMethod.ProfileId
            || pin.DescriptorMethod != StrictPaymentFrameMethod.MethodId)
            return "Invalid:trusted-pin-descriptor";
        // Provisioned range must cover both instants.
        foreach (var t in new[] { decisionTime, closed })
            if (!(t >= ta.ValidFrom && t < ta.ValidUntil))
                return "Invalid:trusted-pin-window";
        return null;
    }

    // Shared recorded-Read appraisal. The requester-held pin is REQUIRED:
    // trusted assignment/key/capability come only from the pin copy made
    // before Offer/Open (never a live ResolverState dictionary lookup and
    // never the flow key fallback). Malformed/noncanonical proof encoding
    // returns typed Invalid with zero claims and no exception escape.
    // On success the SOLE AuthenticatedAppraisal is built here from the
    // verified Read proof bytes + commitment, SDK capture frame, verified
    // claims and pin metadata, and kept for the writer. The initial
    // authenticated proof commitment is preserved on the pin and required
    // exactly on every later (recovery) appraisal.
    // Test-helper wrapper: adapts ONE direct test input exactly once, then
    // dispatches the checked projection into the evidence core.
    public (string? Error, string? Decision, byte[]? FrameBytes, string? ProofCommit, OHPP.Protocol.Models.VerifiedEvidenceClaim[] Claims)
        AppraiseRecordedRead(SignedResult read, HeldPaymentPinState pin)
    {
        var (adaptProj, adaptRefusal) = AdaptRead(read, HeldContextFor(pin));
        if (adaptRefusal != null) { _lastAppraisal = null; return (adaptRefusal, null, null, null, Array.Empty<OHPP.Protocol.Models.VerifiedEvidenceClaim>()); }
        if (adaptProj!.State != "recorded") { _lastAppraisal = null; return ("Missing:" + adaptProj.State, null, null, null, Array.Empty<OHPP.Protocol.Models.VerifiedEvidenceClaim>()); }
        return AppraiseRecordedProjection(adaptProj, pin);
    }

    // Evidence core: consumes ONLY the already-validated typed projection.
    // No re-authentication, re-decode, or clock re-read happens here.
    public (string? Error, string? Decision, byte[]? FrameBytes, string? ProofCommit, OHPP.Protocol.Models.VerifiedEvidenceClaim[] Claims)
        AppraiseRecordedProjection(ReadProjection adaptProj, HeldPaymentPinState pin)
    {
        _lastAppraisal = null;
        // Fail-closed guard: no cast on the recorded body may escape.
        try
        {
        if (pin.TrustedAssignment == null || pin.TrustedProofPub == null || pin.TrustedProofPub.Length != 32
            || pin.TrustedCapability == null)
            return ("Invalid:trusted-pin-missing", null, null, null, Array.Empty<OHPP.Protocol.Models.VerifiedEvidenceClaim>());
        var proj = new RecordedReadProjection(adaptProj.Ref, adaptProj.Commit, adaptProj.Binding,
            adaptProj.MethodId, adaptProj.MethodVersion, adaptProj.Opened, adaptProj.Until,
            adaptProj.Closed!.Value, adaptProj.Decision!, adaptProj.ProofBytes!, adaptProj.ProofCommit!,
            adaptProj.RespCreated);
        var readProofBytes = proj.ProofBytes;
        var proofCommit = proj.ProofCommit;
        if (proofCommit != StrictJson.Commitment("ohpp.strict.1.proof", readProofBytes)) return ("Invalid:proofcommit", null, null, null, Array.Empty<OHPP.Protocol.Models.VerifiedEvidenceClaim>());
        // Recovery exactness: once the initial authenticated commitment is
        // preserved, every later appraisal must match it exactly.
        if (!string.IsNullOrEmpty(pin.InitialProofCommit)
            && !string.Equals(pin.InitialProofCommit, proofCommit, StringComparison.Ordinal))
            return ("Invalid:proofcommit-mismatch", null, null, null, Array.Empty<OHPP.Protocol.Models.VerifiedEvidenceClaim>());
        long closed = proj.Closed;
        // Held context/chronology were correlated by the adapter (E12);
        // the checks that follow are evidence-phase only.
        var signedDecision = proj.Decision;
        // Historical held-trust gate BEFORE decoding/appraising the method
        // payload (finding 1A): the decision instant comes from the bounded
        // proof bytes; chronology was projected above. Claims without this
        // gate are never permitted.
        long decisionTime;
        {
            var payload = StrictPaymentFrameMethod.ParsePayload(readProofBytes);
            if (payload == null || !payload.TryGetValue("decisionTime", out var dtObj) || dtObj is not long dtVal)
                return ("Invalid:proof-payload", null, null, null, Array.Empty<OHPP.Protocol.Models.VerifiedEvidenceClaim>());
            decisionTime = dtVal;
        }
        var heldErr = HeldTrustQualifiesAtBothInstants(pin, decisionTime, closed);
        if (heldErr != null) return (heldErr, null, null, null, Array.Empty<OHPP.Protocol.Models.VerifiedEvidenceClaim>());
        var openIdentity = StrictJson.Commitment("ohpp.strict.1.open", pin.OpenReqBody);
        var bindingPre = StrictJson.Jcs(new Dictionary<string, object?> {
            ["v"] = 1L, ["ref"] = pin.Ref, ["commit"] = pin.Commit, ["offer"] = pin.OfferDigest, ["open"] = openIdentity,
            ["method"] = new Dictionary<string, object?> { ["id"] = StrictPaymentFrameMethod.MethodId, ["version"] = 1L },
            ["opened"] = pin.Opened, ["until"] = pin.Until });
        if (StrictJson.Commitment("ohpp.strict.1.binding", bindingPre) != pin.Binding) return ("Invalid:binding-recompute", null, null, null, Array.Empty<OHPP.Protocol.Models.VerifiedEvidenceClaim>());
        if (StrictJson.Commitment("ohpp.strict.1.offer", pin.OfferBody) != pin.OfferDigest) return ("Invalid:offer-digest", null, null, null, Array.Empty<OHPP.Protocol.Models.VerifiedEvidenceClaim>());
        if (StrictJson.Commitment("ohpp.strict.1.operation", StrictJson.Jcs(pin.Operation)) != pin.Commit) return ("Invalid:operation-commit", null, null, null, Array.Empty<OHPP.Protocol.Models.VerifiedEvidenceClaim>());
        if (StrictJson.Commitment("ohpp.strict.1.action", pin.IntentBytes) != (string)pin.Operation["action"]!) return ("Invalid:action-commit", null, null, null, Array.Empty<OHPP.Protocol.Models.VerifiedEvidenceClaim>());
        var requirement = new EvidenceRequirement(
            new EvidenceId("fixture-policy", 1), new EvidenceId(pin.DescriptorProfile, 1),
            new[] { new EvidenceId(pin.DescriptorMethod, 1) },
            new[] { "action-reviewed", "decision-bound" });
        var descriptor = new EvidenceMethodDescriptor(new EvidenceId(pin.DescriptorProfile, 1), new EvidenceId(pin.DescriptorMethod, 1));
        var heldSdk = new StrictPaymentFrameMethod.Held {
            ExpectedIntentBytes = pin.IntentBytes, ExpectedAttempt = pin.Attempt,
            ExpectedOpened = pin.Opened, ExpectedUntil = pin.Until, ExpectedBinding = pin.Binding,
            ExpectedProducerPub = pin.TrustedProofPub.ToArray() };
        var capture = new StrictPaymentFrameMethod.Capture();
        var registration = new EvidenceMethodRegistration(descriptor, new[] { "action-reviewed", "decision-bound" },
            (d, ctx, orig, rt) => StrictPaymentFrameMethod.VerifyForSdk(d, ctx, orig, rt, heldSdk, capture));
        var selection = ParticipationEvidence.SelectMethod(requirement, bindingPre, new[] { descriptor }, new[] { registration });
        if (selection == null) return ("Invalid:select", null, null, null, Array.Empty<OHPP.Protocol.Models.VerifiedEvidenceClaim>());
        var verifyResult = ParticipationEvidence.Verify(selection, new EvidenceSubmission(descriptor, readProofBytes), DateTimeOffset.FromUnixTimeSeconds(closed));
        if (capture.Decision == null || capture.Decision != signedDecision) return ("Invalid:checked-vs-read", null, null, null, Array.Empty<OHPP.Protocol.Models.VerifiedEvidenceClaim>());
        if (capture.ProofCommit != proofCommit) return ("Invalid:capture-commit", null, null, null, Array.Empty<OHPP.Protocol.Models.VerifiedEvidenceClaim>());
        if (signedDecision == "approve" && verifyResult.Status != EvidenceVerificationStatus.RequirementsMet) return ("Invalid:sdk:" + verifyResult.Status, null, null, null, Array.Empty<OHPP.Protocol.Models.VerifiedEvidenceClaim>());
        var claimsArr = verifyResult.VerifiedClaims.ToArray();
        // Preserve the checked outer proof commitment for exact recovery.
        if (string.IsNullOrEmpty(pin.InitialProofCommit)) pin.InitialProofCommit = proofCommit;
        LastAppraisedProofCommit = proofCommit;
        // Build the ONE immutable appraisal from this verified Read only.
        // Frame bytes come solely from the SDK capture of this invocation.
        if (capture.Decision == "approve")
        {
            var ta = pin.TrustedAssignment!;
            var polNow = ReadCurrentPaymentPolicy();
            _lastAppraisal = new AuthenticatedAppraisal(
                proofBytes: readProofBytes.ToArray(), proofCommit: proofCommit,
                frameBytes: capture.FrameBytes ?? Array.Empty<byte>(),
                intentBytes: pin.IntentBytes.ToArray(), bankAttempt: DeepCopyDict(pin.Attempt),
                refDict: RefCopy(pin.Ref), binding: pin.Binding, decision: capture.Decision!,
                closed: closed, opened: pin.Opened, until: pin.Until,
                profileId: pin.DescriptorProfile, profileVersion: 1L,
                methodId: pin.DescriptorMethod, methodVersion: 1L,
                producerPrincipal: ta.Principal, producerKid: ta.Kid, producerEpoch: ta.Epoch,
                channelKid: ta.ChannelKid, channelRevision: ta.ChannelRevision,
                pinnedPolicyId: "fixture-policy", pinnedPolicyVersion: 1L,
                originalFloorDigest: pin.OriginalFloorDigest, originalPolicyVersion: pin.OriginalPolicyVersion,
                originalRequiredClaims: pin.OriginalRequiredClaims.ToArray(),
                claims: claimsArr,
                bankScopeKey: Binding?.BankScopeKey ?? "", bankOperationId: Binding?.BankOperationId ?? BankContext.OperationId,
                bankRequestId: Binding?.BankRequestId ?? BankContext.RequestId, bankRevision: Binding?.BankRevision ?? BankContext.Revision,
                actionCommit: StrictJson.Commitment("ohpp.strict.1.action", pin.IntentBytes),
                appraisedPolicyRevision: polNow?.Revision ?? 0);
        }
        return (null, capture.Decision, capture.FrameBytes, proofCommit, claimsArr);
        }
        catch (Exception)
        {
            // Distinguished typed refusal: malformed typed fields never
            // escape as unhandled cast/canonical exceptions.
            _lastAppraisal = null;
            return ("Invalid:recorded-projection", null, null, null, Array.Empty<OHPP.Protocol.Models.VerifiedEvidenceClaim>());
        }
    }

    // ---- Unit 1 payment flow: sole Bank byte source is SDK capture from signed Read ----
    public async System.Threading.Tasks.Task<(string Decision, bool Posted, GateReadResult? Ledger)> RunPaymentFlowAsync(string decision = "approve", bool submitProof = true, int advanceAfterOpen = 10, string? producerDecision = null)
    {
        var initBytes = InitiationBytes();
        // Held Bank originals (independent of frame/proof claims).
        var heldIntent = Encoding.ASCII.GetBytes(Fixture.Token("Intent"));
        var heldAttempt = StrictPaymentFrameMethod.AttemptFromIntent(heldIntent) ?? throw new InvalidOperationException("held attempt");
        // Independently pin the FULL held instruction against Bank-held context:
        // scope (all 8), operation/request/revision/challenge, expiry window,
        // enrollment, selection and terms incl. destination revision.
        {
            var scopeDict = (Dictionary<string, object?>)heldAttempt["scope"]!;
            var enroll = (Dictionary<string, object?>)heldAttempt["enrollment"]!;
            var sel = (Dictionary<string, object?>)heldAttempt["selection"]!;
            var pinOk = (string)heldAttempt["operationId"]! == BankContext.OperationId
                && (string)heldAttempt["requestId"]! == BankContext.RequestId
                && (long)heldAttempt["revision"]! == BankContext.Revision
                && (string)heldAttempt["challenge"]! == BankContext.Challenge
                && (long)heldAttempt["issuedAt"]! == BankContext.IssuedAt
                && (long)heldAttempt["expiresAt"]! == BankContext.ExpiresAt
                && (string)scopeDict["environment"]! == BankContext.Scope.Environment
                && (string)scopeDict["bankId"]! == BankContext.Scope.BankId
                && (string)scopeDict["resolverId"]! == BankContext.Scope.ResolverId
                && (string)scopeDict["tenantId"]! == BankContext.Scope.TenantId
                && (string)scopeDict["subjectId"]! == BankContext.Scope.SubjectId
                && (string)scopeDict["registrationId"]! == BankContext.Scope.RegistrationId
                && (string)scopeDict["bankOrigin"]! == BankContext.Scope.BankOrigin
                && (string)scopeDict["resolverOrigin"]! == BankContext.Scope.ResolverOrigin
                && (string)enroll["credentialId"]! == BankContext.CredentialId
                && (long)enroll["epoch"]! == BankContext.Epoch
                && (string)enroll["keyRef"]! == BankContext.KeyRef
                && (string)sel["profile"]! == BankContext.Selection.Profile
                && (string)sel["evidenceClass"]! == BankContext.Selection.EvidenceClass
                && (string)sel["suite"]! == BankContext.Selection.Suite
                && (string)sel["decisionBinding"]! == BankContext.Selection.DecisionBinding
                && (string)sel["method"]! == BankContext.Selection.Method
                && (long)sel["profileVersion"]! == BankContext.Selection.ProfileVersion
                && (long)sel["termsVersion"]! == BankContext.Selection.TermsVersion
                && (long)sel["templateVersion"]! == BankContext.Selection.TemplateVersion
                && (long)sel["methodVersion"]! == BankContext.Selection.MethodVersion;
            if (!pinOk) return ("Invalid:held-attempt-context", false, null);
            var intentPayload = StrictPaymentFrameMethod.PayloadOf(Encoding.ASCII.GetString(heldIntent));
            if (intentPayload == null) return ("Invalid:held-intent-payload", false, null);
            var termsEl = intentPayload!.Value.GetProperty("terms");
            var termsOk = termsEl.GetProperty("requesterLabel").GetString() == BankContext.Terms.RequesterLabel
                && termsEl.GetProperty("beneficiaryLabel").GetString() == BankContext.Terms.BeneficiaryLabel
                && termsEl.GetProperty("sourceId").GetString() == BankContext.Terms.SourceId
                && termsEl.GetProperty("destinationId").GetString() == BankContext.Terms.DestinationId
                && termsEl.GetProperty("reference").GetString() == BankContext.Terms.Reference
                && termsEl.GetProperty("destinationRevision").GetInt64() == BankContext.Terms.DestinationRevision
                && termsEl.GetProperty("action").GetString() == BankContext.Terms.Action
                && termsEl.GetProperty("execution").GetString() == BankContext.Terms.Execution
                && termsEl.GetProperty("currency").GetString() == BankContext.Terms.Currency
                && termsEl.GetProperty("amount").GetInt64() == BankContext.Terms.Amount
                && termsEl.GetProperty("fee").GetInt64() == BankContext.Terms.Fee
                && termsEl.GetProperty("total").GetInt64() == BankContext.Terms.Total
                && intentPayload!.Value.GetProperty("capabilitiesDigest").GetString() == StrictJson.Commitment("ohpp.pc1.capabilities", Encoding.UTF8.GetBytes(BankContext.StoredCapabilities ?? ""))
                && intentPayload!.Value.GetProperty("floorDigest").GetString() == (BankContext.Policy?.FloorDigest ?? "");
            if (!termsOk) return ("Invalid:held-terms-context", false, null);
        }
        // Producer-side frame input (oracle): positive by default; knobs select frozen cases.
        byte[] producerFrame = PaymentFrameOverride ?? (PaymentCaseName != null ? Fixture.BuildCompleteFrameForCase(PaymentCaseName) : Fixture.BuildPositiveCompleteFrame());
        LastProducerFrameBytes = producerFrame.ToArray();
        var actionBytes = heldIntent;
        var opId = B64u32(); var attempt = B64u32();
        ProvisionBinding(heldIntent, opId); // ExpectedFrameSha256 = positive oracle (test-only)
        if (!CurrentMarkerPolicyExplicitlySet)
        {
            var heldCommit0 = StrictJson.Commitment("ohpp.strict.1.action", heldIntent);
            CurrentMarkerPolicy = DenyPolicyRequested
                ? new HeldMarkerPolicy("fixture-payment-1", "test-requester", "test-resolver", "fixture-scope", "test-bank", heldCommit0, opId, StrictPaymentFrameMethod.MethodId, 1L, "deny")
                : DefaultPermitPaymentPolicy(heldCommit0, opId);
        }
        // QA fix 2b (#2): independently provisioned fixture values covering
        // the full Ref of this exact operation/attempt, channel credential
        // and scoped grant, active on the fixture clock.
        ResolverState.PaymentProducer = new StrictResolverState.PaymentProducerAssignment(
            StrictPaymentFrameMethod.ProducerPrincipal, StrictPaymentFrameMethod.ProducerKid, 1L,
            StrictPaymentFrameMethod.ScopedSubmitGrant, "fixture-scope", "test-bank", 1L, opId, attempt,
            Origin, StrictResolverState.PaymentChannelKid, StrictResolverState.PaymentChannelRevision,
            1L, BankContext.IssuedAt, BankContext.IssuedAt + 900);
        ResolverState.PaymentSubmitGrant = new StrictResolverState.ProducerSubmitGrant(
            StrictResolverState.PaymentChannelKid, StrictResolverState.PaymentChannelPrincipal,
            StrictPaymentFrameMethod.ProfileId, 1L, StrictPaymentFrameMethod.MethodId, 1L,
            StrictPaymentFrameMethod.ProducerKid, 1L, StrictResolverState.PaymentChannelRevision,
            StrictPaymentFrameMethod.ScopedSubmitGrant, BankContext.IssuedAt, BankContext.IssuedAt + 900, 1L, true);
        // QA fix 2b (#3): held strict effect policy provisioned before Offer
        // from the held instruction + fixture rules (separate revision/floor
        // from the Bank v5 snapshot). Deny knob and the legacy marker-policy
        // controls decide its initial rule/floor.
        {
            var heldActionCommit = StrictJson.Commitment("ohpp.strict.1.action", heldIntent);
            var deny = DenyPolicyRequested
                || (CurrentMarkerPolicy != null && CurrentMarkerPolicy.DecisionRule == "deny");
            var missing = CurrentMarkerPolicyExplicitlySet && CurrentMarkerPolicy == null;
            SetCurrentPaymentPolicy(missing ? null : new PaymentEffectPolicy(
                "fixture-payment-1", "test-requester", "test-resolver", Origin, "fixture-scope", "test-bank", 1L,
                heldActionCommit, opId, attempt,
                StrictPaymentFrameMethod.ProfileId, 1L, StrictPaymentFrameMethod.MethodId, 1L,
                StrictPaymentFrameMethod.ProducerPrincipal, StrictPaymentFrameMethod.ProducerKid, 1L,
                "fixture-policy", 1L,
                1L, deny ? "deny" : "permit-approve-only",
                new[] { "action-reviewed", "decision-bound" }, true));
        }
        var heldOpDict = PaymentOperationDict(heldIntent, opId);
        var heldCommit = StrictJson.Commitment("ohpp.strict.1.operation", StrictJson.Jcs(heldOpDict));
        var heldRef = new Dictionary<string, object?> {
            ["requester"] = Binding!.Requester, ["resolver"] = Binding.Resolver, ["origin"] = Binding.Origin,
            ["scope"] = Binding.Scope, ["target"] = Binding.Target, ["generation"] = Binding.Generation,
            ["operation"] = opId, ["attempt"] = attempt };
        var opDict = heldOpDict;
        // QA fix 3 (#1): derive the requester-side trusted producer pin
        // from independently provisioned held known data BEFORE Offer/Open
        // and deep-copy it. The live Resolver assignment/grant below are
        // provisioned from the same held values; appraisal later uses ONLY
        // this pin copy (never a live ResolverState lookup).
        var trustedAssignment = new StrictResolverState.PaymentProducerAssignment(
            StrictPaymentFrameMethod.ProducerPrincipal, StrictPaymentFrameMethod.ProducerKid, 1L,
            StrictPaymentFrameMethod.ScopedSubmitGrant, "fixture-scope", "test-bank", 1L, opId, attempt,
            Origin, StrictResolverState.PaymentChannelKid, StrictResolverState.PaymentChannelRevision,
            1L, BankContext.IssuedAt, BankContext.IssuedAt + 900);
        var trustedProofPub = PaymentProducerPub.ToArray();
        var trustedCapability = new[] { StrictPaymentFrameMethod.ScopedSubmitGrant };
        // Virtual schedule: Offer at intent issuedAt (:12).
        RequesterClock.Now = BankContext.IssuedAt;
        var offerReq = StrictJson.Jcs(new Dictionary<string, object?> { ["v"] = 1L, ["operation"] = opDict, ["attempt"] = attempt });
        var offer = await PostStrictAsync("/ohpp/strict/1/offer", offerReq);
        if (!VerifyResponse(offer, 200)) return ("E13", false, null);
        LastOfferReqBody = offerReq.ToArray(); LastOfferBody = offer.Body.ToArray();
        var methods = (object?[])offer.Json!["methods"]!;
        if (methods.Length == 0) return ("E11", false, null);
        var selMethod = (Dictionary<string, object?>)methods[0]!;
        if ((string)selMethod["id"]! != StrictPaymentFrameMethod.MethodId) return ("E11", false, null);
        var offerDigest = StrictJson.Commitment("ohpp.strict.1.offer", offer.Body);
        var commit = (string)offer.Json!["commit"]!;
        var refDict = (Dictionary<string, object?>)offer.Json!["ref"]!;
        if (!RefEquals(refDict, heldRef)) return ("Invalid:held-ref-offer", false, null);
        if (commit != heldCommit) return ("Invalid:held-commit-offer", false, null);
        {
            long iss = (long)offer.Json!["issued"]!, unt = (long)offer.Json!["until"]!;
            long created = (long)heldOpDict["created"]!, deadline = (long)heldOpDict["deadline"]!;
            if (!(created <= iss && iss < unt && unt == Math.Min(iss + 60, deadline))) return ("Invalid:held-window-offer", false, null);
        }
        var openReq = StrictJson.Jcs(new Dictionary<string, object?> {
            ["v"] = 1L, ["operation"] = opDict, ["attempt"] = attempt, ["offer"] = offerDigest,
            ["method"] = new Dictionary<string, object?> { ["id"] = StrictPaymentFrameMethod.MethodId, ["version"] = 1L },
            ["action"] = StrictJson.B64uEncode(actionBytes) });
        RequesterClock.Now += advanceAfterOpen;
        var open = await PostStrictAsync("/ohpp/strict/1/open", openReq);
        if (!VerifyResponse(open, 200)) return ("E13", false, null);
        LastOpenReqBody = openReq.ToArray();
        long opened = (long)open.Json!["opened"]!, until = (long)open.Json!["until"]!;
        var binding = (string)open.Json!["binding"]!;
        {
            var openRef = (Dictionary<string, object?>)open.Json!["ref"]!;
            if (!RefEquals(openRef, heldRef)) return ("Invalid:held-ref-open", false, null);
            if ((string)open.Json!["commit"]! != heldCommit) return ("Invalid:held-commit-open", false, null);
            var openMethod = (Dictionary<string, object?>)open.Json!["method"]!;
            if ((string)openMethod["id"]! != StrictPaymentFrameMethod.MethodId || (long)openMethod["version"]! != 1L) return ("Invalid:held-method-open", false, null);
            long deadline = (long)heldOpDict["deadline"]!;
            if (!(opened <= until && until == Math.Min(opened + 300, deadline))) return ("Invalid:held-window-open", false, null);
            long oIssued = (long)offer.Json!["issued"]!, oUntil = (long)offer.Json!["until"]!;
            if (!(oIssued <= opened && opened < oUntil)) return ("Invalid:chronology-offer-open", false, null);
            var openIdPre = StrictJson.Commitment("ohpp.strict.1.open", openReq);
            var bindPreHeld = StrictJson.Jcs(new Dictionary<string, object?> {
                ["v"] = 1L, ["ref"] = heldRef, ["commit"] = heldCommit, ["offer"] = offerDigest, ["open"] = openIdPre,
                ["method"] = new Dictionary<string, object?> { ["id"] = StrictPaymentFrameMethod.MethodId, ["version"] = 1L },
                ["opened"] = opened, ["until"] = until });
            if (StrictJson.Commitment("ohpp.strict.1.binding", bindPreHeld) != binding) return ("Invalid:held-binding-open", false, null);
        }
        // Pin held originals into the stored operation for resolver-side checks.
        foreach (var sv in ResolverState.Operations.Values) if (sv.Binding == binding) { sv.HeldIntentBytes = heldIntent.ToArray(); sv.HeldAttempt = heldAttempt; }
        // Requester-held pin (QA-2): recovery appraises solely against this.
        var admissionSnapshot = HexSha256(Encoding.UTF8.GetBytes(
            opId + "|" + attempt + "|" + binding + "|" + offerDigest + "|" + commit + "|" + opened + "|" + until));
        HeldPaymentPin = new HeldPaymentPinState {
            Operation = DeepCopyDict(opDict), OfferBody = offer.Body.ToArray(), OpenReqBody = openReq.ToArray(), OfferReqBody = offerReq.ToArray(),
            Ref = RefCopy(heldRef), Commit = heldCommit, Binding = binding, OfferDigest = offerDigest,
            Opened = opened, Until = until, IntentBytes = heldIntent.ToArray(), Attempt = DeepCopyDict(heldAttempt),
            AdmissionSnapshot = admissionSnapshot,
            OriginalFloorDigest = BankContext.Policy?.FloorDigest ?? "", OriginalPolicyVersion = BankContext.Policy?.PolicyVersion ?? 0,
            DescriptorProfile = StrictPaymentFrameMethod.ProfileId, DescriptorMethod = StrictPaymentFrameMethod.MethodId,
            HeldAssignment = ResolverState.PaymentProducer == null ? null : ResolverState.PaymentProducer with { },
            HeldProofPub = PaymentProducerPub.ToArray(), HeldProofEpoch = 1L,
            OriginalRequiredClaims = new[] { "action-reviewed", "decision-bound" },
            TrustedAssignment = trustedAssignment with { },
            TrustedProofPub = trustedProofPub.ToArray(), TrustedProofEpoch = 1L,
            TrustedCapability = trustedCapability.ToArray(),
            InitialProofCommit = null,
        };
        {
            long oIssued = (long)offer.Json!["issued"]!, oUntil = (long)offer.Json!["until"]!;
            long opDeadline = (long)heldOpDict["deadline"]!;
            HeldRead = new HeldReadContext(
                RefCopy(heldRef), heldCommit, binding,
                StrictPaymentFrameMethod.MethodId, 1L, opened, until,
                oIssued, oUntil, opDeadline,
                offer.Body.ToArray(), openReq.ToArray(), DeepCopyDict(heldOpDict),
                offerDigest, RefCopy(heldRef));
        }
        LastDeliveryUnknown = false;
        if (submitProof)
        {
            // Producer wrapper at inner receipt+? : use checked resolver time (receipt :30 + close :33 schedule)
            RequesterClock.Now = BankContext.IssuedAt + 21; // :33
            var prodDecision = producerDecision ?? decision;
            byte[]? frameForProof = prodDecision == "approve" ? producerFrame : null;
            if (OmitFrameInProof) frameForProof = null;
            var attemptForProof = heldAttempt;
            if (PaymentAttemptCommitOverride != null)
            {
                // Craft proof with wrong bankAttempt commitment directly (bypasses CreateProof helper).
                var payloadBad = new Dictionary<string, object?> {
                    ["v"] = 1L, ["ref"] = refDict, ["binding"] = binding,
                    ["method"] = new Dictionary<string, object?> { ["id"] = StrictPaymentFrameMethod.MethodId, ["version"] = 1L },
                    ["bankAttempt"] = PaymentAttemptCommitOverride,
                    ["decision"] = prodDecision, ["decisionTime"] = RequesterClock.Now };
                if (prodDecision == "approve" && frameForProof != null) payloadBad["frame"] = StrictJson.B64uEncode(frameForProof);
                var hdrB = StrictJson.B64uEncode(StrictJson.Jcs(new Dictionary<string, object?> { ["alg"] = "Ed25519", ["kid"] = StrictPaymentFrameMethod.ProducerKid, ["typ"] = StrictPaymentFrameMethod.Typ }));
                var plB = StrictJson.B64uEncode(StrictJson.Jcs(payloadBad));
                var siB = hdrB + "." + plB;
                var proofStrB = siB + "." + StrictJson.B64uEncode(StrictEd25519.Sign(PaymentProducerPriv, System.Text.Encoding.ASCII.GetBytes(siB)));
                var proofBytesB = System.Text.Encoding.ASCII.GetBytes(proofStrB);
                LastProofBytes = proofBytesB.ToArray();
                var submitBad = SubmitPaymentProof(proofBytesB);
                if (submitBad != "recorded") return (submitBad, false, null);
            }
            else if (OmitFrameInProof && prodDecision == "approve")
            {
                var payloadOmit = new Dictionary<string, object?> {
                    ["v"] = 1L, ["ref"] = refDict, ["binding"] = binding,
                    ["method"] = new Dictionary<string, object?> { ["id"] = StrictPaymentFrameMethod.MethodId, ["version"] = 1L },
                    ["bankAttempt"] = StrictPaymentFrameMethod.AttemptCommitment(attemptForProof),
                    ["decision"] = prodDecision, ["decisionTime"] = RequesterClock.Now };
                var hdrO = StrictJson.B64uEncode(StrictJson.Jcs(new Dictionary<string, object?> { ["alg"] = "Ed25519", ["kid"] = StrictPaymentFrameMethod.ProducerKid, ["typ"] = StrictPaymentFrameMethod.Typ }));
                var plO = StrictJson.B64uEncode(StrictJson.Jcs(payloadOmit));
                var siO = hdrO + "." + plO;
                var proofStrO = siO + "." + StrictJson.B64uEncode(StrictEd25519.Sign(PaymentProducerPriv, System.Text.Encoding.ASCII.GetBytes(siO)));
                var proofBytesO = System.Text.Encoding.ASCII.GetBytes(proofStrO);
                LastProofBytes = proofBytesO.ToArray();
                var submitOmit = SubmitPaymentProof(proofBytesO);
                if (submitOmit != "recorded") return (submitOmit, false, null);
            }
            else
            {
                var proofStr = StrictPaymentFrameMethod.CreateProof(refDict, binding, prodDecision, RequesterClock.Now, attemptForProof, frameForProof, StrictPaymentFrameMethod.ProducerKid, PaymentProducerPriv);
                var proofBytes = System.Text.Encoding.ASCII.GetBytes(proofStr);
                LastProofBytes = proofBytes.ToArray();
                var submitResult = SubmitPaymentProof(proofBytes);
                if (submitResult != "recorded") return (submitResult, false, null);
            }
        }
        // Signed Read at :33 (closed). Lose-first-read drops the response
        // BEFORE caller observation/verification, then a fresh exchange recovers.
        RequesterClock.Now = BankContext.IssuedAt + 21;
        var readReq = StrictJson.Jcs(new Dictionary<string, object?> { ["v"] = 1L, ["ref"] = refDict, ["commit"] = commit });
        TypedProjectionAtReadDecision = TypedProjectionCount;
        var read = await PostStrictAsync("/ohpp/strict/1/read", readReq);
        ReadProjection? readProj = null; string? readRefusal = null;
        if (LoseFirstReadAfterRecord)
        {
            // First reply is discarded BEFORE observation: no verify/decode
            // of the dropped response. Only the fresh replacement Read is
            // adapted (exactly once) and its projection carried forward.
            LoseFirstReadAfterRecord = false;
            LostReadDroppedBeforeObservation = true;
            var read2 = await PostStrictAsync("/ohpp/strict/1/read", readReq);
            (readProj, readRefusal) = AdaptRead(read2, HeldRead!);
            if (readRefusal != null) return (readRefusal, false, null);
            FreshReadRecoveries++;
            read = read2;
        }
        else if (ScriptSignedReadBodyOverride != null)
        {
            // Test seam: replaces ONLY returned status/body/headers, signed
            // against the SAME outstanding request record captured at send
            // (same URI/digest/exchange/signature fields/time/intake). No
            // new exchange, send, or correlation record is created.
            var outstanding = read.Outstanding!;
            Dictionary<string, object?> fixtureJson;
            { using var jd = JsonDocument.Parse(read.Body); fixtureJson = StrictJson.Obj(jd.RootElement); }
            var scripted = ScriptSignedReadBodyOverride(fixtureJson);
            var scriptedBody = StrictJson.Jcs(scripted);
            int sstatus = ScriptSignedReadStatusOverride ?? 200;
            var srespDigest = HttpSig.DigestB64(scriptedBody);
            var srespBase = HttpSig.ResponseBase(sstatus, "POST", outstanding.TargetUri, outstanding.ReqDigestB64, srespDigest, outstanding.ReqSigInput, outstanding.ReqSig, outstanding.Exchange, outstanding.ReqC, outstanding.ReqX, ResponseKid);
            var srespSigPlain = StrictEd25519.Sign(ResolverState.ResponsePriv, Encoding.UTF8.GetBytes(srespBase));
            var srespSigBytes = ScriptSignedReadTamperSignature
                ? srespSigPlain.Select((byte b, int idx) => idx == 0 ? (byte)(b ^ 0xFF) : b).ToArray()
                : srespSigPlain;
            var srespSig = HttpSig.CanonicalSignatureField(srespSigBytes);
            // No typed conversion of the synthetic replacement body: the
            // response under test stays byte-only (Json null) until the
            // shared validator authenticates and checks the original bytes.
            read = new SignedResult(sstatus, scriptedBody, null, HttpSig.ResponseSigInput(outstanding.ReqC, outstanding.ReqX, ResponseKid), srespSig, $"sha-256=:{srespDigest}:", outstanding.ReqSigInput, outstanding.ReqSig, outstanding.ReqDigestB64, outstanding.Exchange, outstanding.ReqC, outstanding.ReqX, outstanding.TargetUri, "application/json", "no-store", outstanding, outstanding.IntakeSecond);
            (readProj, readRefusal) = AdaptRead(read, HeldRead!);
            if (readRefusal != null) return (readRefusal, false, null);
        }
        else
        {
            (readProj, readRefusal) = AdaptRead(read, HeldRead!);
            if (readRefusal != null) return (readRefusal, false, null);
        }
        if (readProj!.State != "recorded") return ("Missing:" + readProj.State, false, null);
        var (appraiseErr, checkedDecision, capturedFrame, proofCommit, checkedClaims) = AppraiseRecordedProjection(readProj, HeldPaymentPin!);
        if (appraiseErr != null) return (appraiseErr, false, null);
        LastCapturedFrameBytes = capturedFrame != null ? capturedFrame.ToArray() : null;
        if (checkedDecision == "decline") return (checkedDecision!, false, null);
        // QA fix 2b (#3): build the ONE immutable CheckedPayment from the
        // authenticated Read correlation/capture and the independently held
        // originals, then evaluate the common predicate against the held
        // current policy for the early refusal.
        if (capturedFrame == null) return ("Invalid:no-frame-capture", false, null);
        // QA fix 3 (#3): the writer receives ONLY the appraisal built inside
        // successful AppraiseRecordedRead. Proof/frame/claims never come
        // from LastProofBytes or any witness field.
        if (_lastAppraisal == null) return ("Invalid:no-appraisal", false, null);
        var checkedPayment = new CheckedPayment(_lastAppraisal, Binding!.BankScopeKey, Binding.BankOperationId, Binding.BankRequestId, Binding.BankRevision);
        _ = proofCommit; _ = checkedClaims;
        if (!PaymentAdmissionAllows(checkedPayment, ReadCurrentPaymentPolicy()))
        {
            var curPol = ReadCurrentPaymentPolicy();
            return (curPol == null ? "E14:payment-policy-unavailable"
                : curPol.DecisionRule != "permit-approve-only" ? "E14:payment-policy-denied"
                : "E14:payment-policy-unavailable", false, null);
        }
        // Bank delivery SOLELY from SDK capture. StageV5Frame=false therefore
        // means no delivery setup at all in the payment path (GenericApproval guard).
        if (!StageV5Frame) return (checkedDecision!, false, null);
        var frame = capturedFrame;
        // Oracle check (test-only): positive must equal frozen; other cases go to Bank gate.
        bool isPositiveCase = PaymentCaseName == null && PaymentFrameOverride == null;
        if (isPositiveCase && HexSha256(frame) != Binding!.ExpectedFrameSha256) return (checkedDecision!, false, null);
        using var gate = new StrictPaymentGate(Dir, BankContext);
        var rec = gate.RecordInitiation(initBytes, new AuthenticatedIdentity("originator", BankContext.Scope));
        if (rec.Status != "recorded") return (checkedDecision!, false, null);
        var ok = RelayDeliverToBank(checkedPayment, gate, out _, out _);
        // QA fix 3 (#4): unknown delivery (lost ack) returns no receipt and
        // no authoritative caller ledger. Committed state is observed only
        // via a separate scoped Bank view / scoped recovery. Success
        // returns the verified committed ledger read.
        if (LastDeliveryUnknown) return (checkedDecision!, false, null);
        var ledger = gate.ReadLedger();
        return (checkedDecision!, ok, ledger);
    }

    // Fresh authenticated Read recovery (lost-ack retry): re-reads the exact
    // held operation and re-appraises solely from the requester-held pin.
    // Resolver custody is never used as expectation input.
    public async System.Threading.Tasks.Task<byte[]?> RecoverCapturedFrameViaFreshReadAsync()
    {
        if (HeldPaymentPin == null) return null;
        var pin = HeldPaymentPin;
        var readReq = StrictJson.Jcs(new Dictionary<string, object?> { ["v"] = 1L, ["ref"] = pin.Ref, ["commit"] = pin.Commit });
        var read = await PostStrictAsync("/ohpp/strict/1/read", readReq);
        ReadProjection? rProj = null; string? rRefusal = null;
        if (LoseFirstReadAfterRecord)
        {
            // Discarded first reply is never verified/decoded; only the
            // fresh replacement is adapted once and carried to appraisal.
            LoseFirstReadAfterRecord = false;
            LostReadDroppedBeforeObservation = true;
            var read2 = await PostStrictAsync("/ohpp/strict/1/read", readReq);
            (rProj, rRefusal) = AdaptRead(read2, HeldContextFor(pin));
            if (rRefusal != null) return null;
            FreshReadRecoveries++;
            read = read2;
        }
        else
        {
            (rProj, rRefusal) = AdaptRead(read, HeldContextFor(pin));
            if (rRefusal != null) return null;
        }
        if (rProj!.State != "recorded") return null;
        var (err, dec, frame, _, _) = AppraiseRecordedProjection(rProj, pin);
        if (err != null || frame == null) return null;
        LastCapturedFrameBytes = frame.ToArray();
        return frame;
    }


}
