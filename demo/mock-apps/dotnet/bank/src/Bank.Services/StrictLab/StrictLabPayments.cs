using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using Bank.Domain.StrictLab;
using static Bank.Services.StrictLab.StrictLabCodec;

namespace Bank.Services.StrictLab;

/// <summary>Single scripted lab descriptor. The host owns authentication,
/// the primary fence, checkpoint continuity and final transaction completion.</summary>
public sealed class StrictLabPayments(IStrictLabTransactionFactory transactions, IStrictLabJournal journal,
    IStrictLabAuthority authority, IStrictLabSigner? reviewSigner, IStrictLabSigner? outcomeSigner,
    bool enablePosting = false)
{
    public Task<StrictLabResult> BeginAsync(StrictLabCaller caller, byte[] body, CancellationToken ct = default)
        => Execute("begin", caller, body, ct);
    public Task<StrictLabResult> ConfirmAsync(StrictLabCaller caller, byte[] body, CancellationToken ct = default)
        => Execute("confirm", caller, body, ct);
    public Task<StrictLabResult> ResolverContextAsync(StrictLabCaller caller, CancellationToken ct = default)
        => Execute("resolver-context", caller, [], ct);
    public Task<StrictLabResult> AppraiseReadAsync(StrictLabCaller caller, CancellationToken ct = default)
        => Execute("read", caller, [], ct);
    public Task<StrictLabResult> ArriveAsync(StrictLabCaller caller, byte[] body, CancellationToken ct = default)
        => Execute("arrival", caller, body, ct);
    public Task<StrictLabResult> AcceptAsync(StrictLabCaller caller, byte[] body, CancellationToken ct = default)
        => Execute("acceptance", caller, body, ct);
    public Task<StrictLabResult> PostAsync(StrictLabCaller caller, CancellationToken ct = default)
        => Execute("post", caller, [], ct);
    public Task<StrictLabResult> CancelAsync(StrictLabCaller caller, byte[] body, CancellationToken ct = default)
        => Execute("cancel", caller, body, ct);
    public Task<StrictLabResult> CloseAsync(StrictLabCaller caller, byte[] body, CancellationToken ct = default)
        => Execute("close-no-effect", caller, body, ct);
    public Task<StrictLabResult> ReadOutcomeAsync(StrictLabCaller caller, CancellationToken ct = default)
        => Execute("outcome-read", caller, [], ct);

    private static readonly StrictLabResult Hold = new(StrictLabOutcome.Hold);
    private async Task<StrictLabResult> Execute(string action, StrictLabCaller caller, byte[] body, CancellationToken ct)
    {
        if (body is not { Length: <= 65536 }) return Hold;
        var original = body.ToArray();
        try
        {
            await using var tx = await transactions.BeginAsync(ct);
            var held = await tx.ReadHeldSnapshotAsync(ct);
            if (held is null || tx.Fence is not { Generation: 1, ClockSourceId: "lab-clock-bank", Order: > 0 }) return Hold;
            var run = authority.Run;
            if (!Payment.Authorized(held, run, caller, action, tx.Fence))
                return new(StrictLabOutcome.Unauthorized);
            var init = await tx.LoadInitiationByOperationAsync(held.ExpectedOperationId, held.Environment, held.Scope.BankId,
                held.Scope.TenantId, held.Scope.SubjectId, held.ExpectedRequestId, run.Namespace, ct);
            if (init is null) return Hold;
            var ledger = await journal.LoadAsync(tx, init.OperationId, ct);
            if (ledger is null) return Hold;
            var payment = new Payment(held, run, caller, init, ledger, tx.Fence);
            var result = await payment.Apply(action, original, tx, authority, reviewSigner, outcomeSigner, enablePosting, ct);
            if (result.Outcome is not (StrictLabOutcome.Committed or StrictLabOutcome.RecoveredOriginal)) return result;
            if (payment.Pending is { } entry) await journal.AppendAsync(tx, ledger, entry, ct);
            return await tx.CompleteAsync(true, ct) == StrictLabCommitOutcome.ConfirmedCommitted ? result : Hold;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        // Includes loss of the commit reply. Never release speculative bytes.
        catch (Exception) { return Hold; }
    }
}

internal sealed partial class Payment(StrictLabHeldSnapshot held, StrictLabRun run, StrictLabCaller caller,
    StrictLabInitiationRecord init, StrictLabLedger ledger, StrictLabFence fence)
{
    private const long T = StrictLabShapes.LabEpochSeconds;
    private const string Bank = "lab-clock-bank", Resolver = "lab-clock-resolver", Choice = "lab-clock-choice";
    private const string ReviewType = "ohpp.pc1.review-admission", OutcomeType = "ohpp.pc1.bank-outcome";
    private static readonly JsonSerializerOptions Camel = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static long Ms(long offset) => checked((T + offset) * 1000);
    private static byte[] Json(object value) => Canonicalize(JsonSerializer.SerializeToUtf8Bytes(value, Camel)) ?? throw new InvalidDataException();
    private static JsonElement Parse(byte[] bytes) => JsonSerializer.Deserialize<JsonElement>(bytes);
    private static byte[] Bytes(string s) => Encoding.UTF8.GetBytes(s);
    private static string Text(byte[] bytes) => new UTF8Encoding(false, true).GetString(bytes);
    private static string Digest(string domain, string s) => Commitment(domain, Bytes(s));
    private static object Clock(long tick, string sourceId = Bank) => new { sourceId, lo = tick, hi = tick };
    private static void Require([DoesNotReturnIf(false)] bool condition)
    {
        if (!condition) throw new InvalidDataException("Unproved lab transition");
    }
    private static void Same(byte[] actual, object expected) => Require(actual.AsSpan().SequenceEqual(Json(expected)));
    private static string String(JsonElement o, string field) => o.GetProperty(field).GetString() ?? throw new InvalidDataException();
    private static JsonElement SignedPayload(string token, StrictLabKey key, string typ, bool outer = false)
    {
        Require(VerifyEs256(token, key.Kid, typ, key.Point, outer ? 65536 : 8192, outer ? 49152 : 5120) == TokenCheck.Pass);
        if (outer) Require(DecodeB64(token.Split('.')[0])!.Length <= 256);
        return Parse(DecodeB64(token.Split('.')[1])!);
    }
    private static string Sign(IStrictLabSigner? signer, StrictLabKey key, string typ, byte[] payload)
    {
        Require(signer != null && signer.Kid == key.Kid);
        var input = B64(Json(new { alg = "ES256", kid = key.Kid, typ })) + "." + B64(payload);
        var token = input + "." + B64(signer.Sign(input));
        SignedPayload(token, key, typ);
        return token;
    }
    private static StrictLabGrant? Grant(StrictLabHeldSnapshot h, string purpose, string kid, string resource,
        long now, bool resolver = false, long? original = null)
    {
        var issuer = resolver ? h.Scope.ResolverId : h.Scope.BankId;
        return h.Grants.SingleOrDefault(g => g.Scope == h.Scope && g.Purpose == purpose && g.Issuer == issuer
            && g.Kid == kid && g.ResourceId == resource && g.Order > 0 && g.CurrentLoMs <= now && now < g.CurrentHiMs
            && (!original.HasValue || (g.OriginalLoMs <= original && original < g.OriginalHiMs)));
    }
    internal static bool Authorized(StrictLabHeldSnapshot h, StrictLabRun r, StrictLabCaller c, string action, StrictLabFence f)
    {
        var operation = action is "post" or "cancel" or "close-no-effect" or "outcome-read";
        if (c.Scope != h.Scope || c.ResourceId != (operation ? h.ExpectedOperationId : h.ExpectedRequestId)) return false;
        var (purpose, principal) = action switch
        {
            "begin" or "confirm" => ("review", r.Producer),
            "arrival" or "acceptance" => ("intake", r.Relay),
            "read" => ("read", r.Requester),
            "post" => ("post", r.Writer),
            "resolver-context" => ("resolver-context", h.ResolverPrincipalKid),
            _ => (action, c.Principal)
        };
        return c.Principal == principal && Grant(h, purpose, principal, c.ResourceId, f.TickMs, action == "read") != null
            && (!operation || Grant(h, "outcome-read", principal, c.ResourceId, f.TickMs) != null);
    }

    private StrictLabEntry? Find(string kind) => ledger.Entries.SingleOrDefault(x => x.Kind == kind);
    private StrictLabEntry Get(string kind) => Find(kind) ?? throw new InvalidDataException();
    private JsonElement Record(string kind) => Parse(Get(kind).Record);
    private StrictLabHistory history = null!;
    private StrictLabIntentRecord intent = null!;
    private StrictLabSelectionRecord selection = null!;
    private JsonElement attempt;
    private string Op => init.OperationId;
    private string Request => init.RequestId;
    private object Enrollment => new TypedRef(held.EnrollmentRecord.Id, held.EnrollmentRecordRefDigest);
    private StrictLabClock Now => new(Bank, fence.TickMs, fence.TickMs);
    internal StrictLabEntry? Pending { get; private set; }
    private void Save(string kind, object record)
    {
        Require(Find(kind) == null && ledger.Terminal == null && fence.Order > init.Order && fence.TickMs >= init.TickMs
            && ledger.Entries.All(e => e.Order < fence.Order && e.Tick <= fence.TickMs));
        var archive = JsonSerializer.SerializeToUtf8Bytes(new { held, run, caller, history, fence });
        Pending = new(kind, fence.TickMs, fence.Order, Json(record), archive);
    }

    // This lane has exactly one provisioning and one signed provider
    // observation. A different import cannot replace the archived original.
    private void CheckContinuity()
    {
        var provider = held.ProviderOriginal ?? throw new InvalidDataException();
        var observed = held.ProviderObservations.Single();
        var import = held.ProviderImports.Single();
        Require(provider.AuthorityId == held.Scope.ResolverId && provider.ResourceId == held.Scope.RegistrationId
            && provider.Kind == "registration" && provider.Sequence == 1
            && provider.Observed == new StrictLabClock(Resolver, Ms(1), Ms(1))
            && import.Clock == new StrictLabClock(Bank, Ms(2), Ms(2)) && import.Order > 0
            && observed == new StrictLabStatusObservation(provider.AuthorityId, provider.Kind, provider.ResourceId,
                provider.Sequence, provider.State, provider.EffectiveAtMs, provider.ValidUntilMs,
                provider.Scope, provider.Observed, observed.SourceOrder) && observed.SourceOrder > 0);
        Require(held.EnrollmentStartClock == new StrictLabClock(Bank, Ms(2), Ms(2))
            && held.EnrollmentFinishClock == new StrictLabClock(Bank, Ms(3), Ms(3))
            && held.EnrollmentRecord.Admitted == held.EnrollmentFinishClock
            && held.EnrollmentRecord.AdmissionOrder < init.Order);
        foreach (var stream in held.BankStatuses.GroupBy(x => (x.Kind, x.ResourceId)))
        {
            long sequence = 0, prior = 0;
            foreach (var row in stream.OrderBy(x => x.SourceOrder))
            {
                Require(row.Scope == held.Scope && row.AuthorityId == held.Scope.BankId && row.Sequence == ++sequence
                    && row.SourceOrder > prior && row.SourceOrder < fence.Order && row.Observed.SourceId == Bank
                    && row.Observed.LoMs == row.Observed.HiMs && row.Observed.HiMs <= fence.TickMs);
                prior = row.SourceOrder;
            }
        }
        if (ledger.Entries.LastOrDefault() is not { } previous) return;
        var archived = Parse(previous.Archive).GetProperty("held").Deserialize<StrictLabHeldSnapshot>();
        Require(archived != null && archived.ProviderOriginal == provider
            && archived.ProviderImports.SequenceEqual(held.ProviderImports)
            && archived.ProviderObservations.SequenceEqual(held.ProviderObservations)
            && archived.BankStatuses.All(held.BankStatuses.Contains)
            && archived.EnrollmentRecord == held.EnrollmentRecord && archived.IntentPointB64Url == held.IntentPointB64Url
            && archived.CapabilityPointB64Url == held.CapabilityPointB64Url);
    }

    internal async Task<StrictLabResult> Apply(string action, byte[] body, IStrictLabTransaction tx,
        IStrictLabAuthority authority, IStrictLabSigner? review, IStrictLabSigner? outcome, bool enabled, CancellationToken ct)
    {
        Require(held.Scope == new StrictLabScope("demo-isolated", "lab-bank", "lab-resolver", "lab-tenant", "lab-subject",
            "lab-registration", "https://lab-bank.invalid", "https://lab-resolver.invalid"));
        Require(held.Environment == held.Scope.Environment && init.OriginatorNamespace == run.Namespace
            && init.OperationId == held.ExpectedOperationId && init.RequestId == held.ExpectedRequestId && init.Revision == 1
            && init.InitiationId == "lab-initiation" && init.MandateId == "lab-mandate" && init.TickMs == Ms(4)
            && init.InitiationDigest == StrictLabShapes.InitiationDigest(init.CanonicalInitiationBytes)
            && init.CanonicalInitiationBytes.AsSpan().SequenceEqual(StrictLabShapes.BuildInitiation(held.Scope, init.MandateId,
                init.InitiationId, new("Lab Bank", "Lab Supplier", "lab-source", "lab-destination", "lab-transfer", 1, "transfer", "now-once", "GBP", 1234, 0, 1234))));
        Require(ledger.OperationId == Op && ledger.SourceId == "lab-source" && ledger.Currency == "GBP"
            && ledger.Entries.All(e => e.Order <= fence.Order && e.Tick <= fence.TickMs)
            && (ledger.Terminal != null) == (Find("terminal") != null)
            && ledger.Counter == (Find("acceptance") == null ? 0 : 1));
        if (action is "cancel" or "close-no-effect") CheckCommand(body);
        if (action is "post" or "cancel" or "close-no-effect" or "outcome-read" && ledger.Terminal != null)
            return RecoverOutcome();
        Require(ledger.Terminal == null || action is "arrival" or "acceptance");
        if (action == "outcome-read") return new(StrictLabOutcome.RecoveredOriginal, Status: "open");
        if (action is "cancel" or "close-no-effect") return Finish(action, body, outcome);
        if (action is "arrival" or "acceptance" && Find("acceptance") != null)
            return RecoverAcceptance(body);
        Require(ledger.Balance == 10000 && ledger.ChallengeLive && ledger.PostingId == null && ledger.DedupeId == null);
        Require(action != "post" || enabled);
        CheckContinuity();
        Require(StrictLabCeremony.PinnedInitiationMatchesHeld(init, held, Now)
            && StrictLabCeremony.IntentCurrentInstructionOk(init, held) && StrictLabCeremony.CoreActive(held, Now, fence.Order)
            && StrictLabCeremony.EnrollmentActive(held, Now, fence.Order));
        Require(held.ExpectedSelection == new StrictLabSelection("lab-bank-transfer","scripted-choice","jcs-es256-1",
            "lab-jws-1","ohpp.lab-staged-choice",1,1,1,1,"lab-script-1")
            && held.Floor is { PolicyId: "lab-policy", PolicyVersion: 1, TrustSetId: "lab-trust", LimitsId: "lab-limits" }
            && held.Floor.RequiredClaims.SequenceEqual(new[] { "exact-action-signature", "synthetic-attempt-binding" })
            && held.Floor.Allowed.Single() == held.ExpectedSelection && held.EnrollmentRecord.ClockKeyId == run.Choice.Kid
            && new[] { run.Producer, run.Relay, run.Writer, run.Requester }.Distinct().Count() == 4
            && new[] { run.Choice.Point, run.Review.Point, run.Outcome.Point, run.Receipt.Point, run.Proof.Point,
                held.EnrollmentRecord.PaymentPoint, held.IntentPointB64Url, held.CapabilityPointB64Url, held.ProviderPointB64Url }.Distinct().Count() == 9);
        intent = await tx.LoadIntentAsync(Op, 1, ct) ?? throw new InvalidDataException();
        selection = await tx.LoadSelectionAsync(Op, ct) ?? throw new InvalidDataException();
        var marker = await tx.LoadExpectedIntentAsync(Op, ct);
        Require(marker == new StrictLabExpectedIntent(Op, Request, held.ExpectedChallenge, true, intent.IntentDigest,
            selection.CapabilitiesDigest, init.FloorDigest, intent.IntentGrantRef) && IsNonce(held.ExpectedChallenge)
            && init.Order < selection.Order && selection.Order < intent.Order && intent.Order < fence.Order
            && selection.TickMs == Ms(6) && intent.TickMs == Ms(8) && intent.IntentExpiresAtMs == Ms(308)
            && await tx.VerifyIntentCustodyAsync(Op, 1, intent.IntentToken, intent.IntentDigest, ct));
        var original = StrictLabShapes.AttemptJcs(held.Scope, held.ExpectedSelection, held.EnrollmentRecord.Enrollment,
            Op, Request, 1, held.ExpectedChallenge, T + 8, T + 308);
        attempt = Parse(original);
        Require(DecodeB64(intent.IntentToken.Split('.')[1])!.AsSpan().SequenceEqual(
            StrictLabShapes.IntentPayloadJcs(original, held.InstructionTerms, selection.CapabilitiesDigest, init.FloorDigest)));
        Require(StrictLabCeremony.HasScopedGrant(held, "ohpp.pc1.intent", held.IntentKid, "intent", Now, Ms(8))
            && Grant(held, ReviewType, run.Review.Kid, Request, fence.TickMs) != null);
        history = await authority.ReadAsync(tx, ct) ?? throw new InvalidDataException();
        BindOpen();
        if (action is "begin" or "confirm") return IssueReview(action, body, review);
        if (action == "resolver-context") return Projection();
        var checkedRead = VerifyRead();
        if (action == "read") return Appraise(checkedRead);
        Require(checkedRead.Decision == "approve" && Get("read").Record.AsSpan().SequenceEqual(checkedRead.Authorization));
        return action == "post" ? Finish(action, body, outcome) : Intake(action, body);
    }
}
