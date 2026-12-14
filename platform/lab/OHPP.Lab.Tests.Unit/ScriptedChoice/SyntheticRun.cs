using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OHPP.Lab.PostgreSql;
using OHPP.Lab.PostgreSql.ScriptedChoice;
using Xunit;

namespace OHPP.Lab.Tests.Unit.ScriptedChoice;

// Independent transient authorities and wire encoder. No runtime serializer or signing helper.
internal sealed class SyntheticRun : IDisposable, IReceiptSigner
{
    public const long T = 2000000000;
    public const string Bank = "lab-clock-bank", Resolver = "lab-clock-resolver", Clock = "lab-clock-choice";
    private const string Review = "ohpp.pc1.review-admission", Receipt = "ohpp.pc1.receipt";
    private readonly ECDsa[] keys = Enumerable.Range(0, 8).Select(_ => ECDsa.Create(ECCurve.NamedCurves.nistP256)).ToArray();
    private readonly string[] ids = ["caps", "intent", "review", "clock", "credential", "receipt", "proof", "other"];
    private readonly string fault;
    private readonly object reference, attempt, manifest;
    private readonly object method = new { id = "ohpp.lab-staged-choice", version = 1 };
    private readonly string intentDigest, attemptDigest, choice, decision, review;
    public string AlternateDecision { get; }
    public ChoicePins Pins { get; }
    public ActionHistory Action { get; }
    public ChoiceHistory History { get; }
    public ApprovalHistory Approval { get; }
    public StageHistory Timing { get; }
    public OpenedAttempt Opened { get; }
    public int Signatures { get; private set; }
    public string Kid => ids[5];
    public byte[] SignReceipt(ReadOnlySpan<byte> input)
    {
        Signatures++;
        return keys[fault == "receipt-key" ? 7 : 5].SignData(input, HashAlgorithmName.SHA256);
    }
    public void Dispose() { foreach (var key in keys) key.Dispose(); }
    public static long Ms(int s) => (T + s) * 1000;
    public static ChoiceEvent At(int s, string source, int width = 0) => new(source, Ms(s), Ms(s) + width, s * 10);
    private static OriginalEvent Stamp(int s, string source, string data) => new(At(s, source), data);
    private static object Time(ChoiceEvent e) => new { sourceId = e.SourceId, lo = e.Lo, hi = e.Hi };
    private static byte[] Bytes(string s) => Encoding.UTF8.GetBytes(s);
    private static string B64(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    public static string B64(string text) => B64(Bytes(text));
    public static string Fresh() => B64(RandomNumberGenerator.GetBytes(32));
    public static string C(string domain, string original) =>
        B64(SHA256.HashData(Bytes(Json(new { domain, data = B64(original) }))));
    private static JsonNode? Sort(JsonNode? node) => node switch
    {
        JsonObject obj => new JsonObject(obj.OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => KeyValuePair.Create(p.Key, Sort(p.Value)))),
        JsonArray array => new JsonArray(array.Select(Sort).ToArray()),
        _ => node?.DeepClone()
    };
    private static string Json(object o) => Sort(JsonSerializer.SerializeToNode(o))!.ToJsonString();

    private string Sign(int index, string typ, object payload, bool wrong = false)
    {
        var header = JsonSerializer.SerializeToNode(new { typ, kid = ids[index], alg = "ES256" })!;
        if (fault == "extra-header" && index == 4) header["jku"] = "other";
        var input = B64(Json(header)) + "." + B64(Json(payload));
        return input + "." + B64(keys[wrong ? 7 : index].SignData(Bytes(input), HashAlgorithmName.SHA256));
    }

    public SyntheticRun(string fault = "")
    {
        this.fault = fault;
        var grant = new ChoiceGrant(7, Ms(0), Ms(100));
        ChoiceKey Key(int index)
        {
            var q = keys[index].ExportParameters(false).Q;
            return new(ids[index], B64([4, ..q.X!, ..q.Y!]), grant);
        }
        var scope = new { bankId = "lab-bank", resolverId = "lab-resolver", environment = "demo-isolated",
            bankOrigin = "https://lab-bank.invalid", resolverOrigin = "https://lab-resolver.invalid",
            tenantId = "lab-tenant", subjectId = "lab-subject", registrationId = "lab-registration" };
        var scriptDigest = C("ohpp.lab.1.script", "disposable synthetic script");
        var operation = Fresh();
        var stAttempt = Fresh();
        var operationId = "op-" + Fresh();
        var requestId = "req-" + Fresh();
        var challenge = Fresh();
        var discoveryNonce = Fresh();
        var sessionNonce = Fresh();
        var callNonce = Fresh();
        Pins = new(new(scope.bankId, scope.resolverId, scope.resolverOrigin, scope.tenantId, scope.bankId,
            1, operation, stAttempt), new("script", 7), grant, Key(0), Key(1), Key(2), Key(3), Key(4), Key(5),
            Key(6), "appraisal", operationId, requestId, challenge, discoveryNonce, "enrollment", 1, scriptDigest);
        var qualification = new { v = 1, id = "lab-script-1", scope, scriptDigest, trustSetId = "lab-trust" };
        var selection = new { profile = "lab-bank-transfer", profileVersion = 1, evidenceClass = "scripted-choice",
            suite = "jcs-es256-1", method = "ohpp.lab-staged-choice", methodVersion = 1, decisionBinding = "lab-jws-1",
            termsVersion = 1, templateVersion = 1, options = new { qualificationId = qualification.id } };
        var floor = new { scope, allowed = new[] { selection }, policyId = "lab-policy", policyVersion = 1,
            limitsId = "lab-limits", trustSetId = qualification.trustSetId, qualificationId = qualification.id,
            requiredClaims = new[] { "exact-action-signature", "synthetic-attempt-binding" } };
        var floorDigest = C("ohpp.pc1.floor", Json(floor));
        var enrollment = new { credentialId = ids[4], epoch = fault == "wrong-epoch" ? 2 : 1,
            keyRef = B64(SHA256.HashData(Bytes(Json(new { data = Key(4).Point, domain = "ohpp.pc1.payment-point" })))) };
        var qr = new { id = qualification.id, digest = C("ohpp.pc1.record.qualification", Json(qualification)) };
        var record = new { v = 1, id = "enrollment", scope, selection, enrollment, paymentPoint = Key(4).Point,
            clockKeyId = ids[3], qualification = qr, admitted = Time(At(3, Bank)), admissionOrder = 30 };
        var er = new { id = record.id, digest = C("ohpp.pc1.record.enrollment", Json(record)) };
        var capabilities = Sign(0, "ohpp.pc1.capabilities", new { v = 1, scope, discoveryNonce, issuedAt = T + 5,
            expiresAt = T + 65, offers = new[] { new { enrollment, selection } } }, fault == "caps-key");
        attempt = new { scope, selection, enrollment, operationId, requestId, challenge, revision = 1,
            issuedAt = T + 8, expiresAt = T + 308 };
        var terms = new { action = "transfer", amount = 1234, beneficiaryLabel = "Lab Supplier", currency = "GBP",
            destinationId = "lab-destination", destinationRevision = 1, execution = "now-once", fee = 0,
            reference = "lab-transfer", requesterLabel = "Lab Bank", sourceId = "lab-source", total = 1234 };
        var intent = Sign(1, "ohpp.pc1.intent", new { v = 1, attempt, terms, floorDigest,
            capabilitiesDigest = C("ohpp.pc1.capabilities", capabilities) }, fault == "intent-key");
        Action = new(At(3, Bank), Stamp(5, Resolver, capabilities), At(6, Bank), Stamp(8, Bank, intent),
            Stamp(10, Resolver, intent), Json(record), Json(qualification), Json(floor));
        intentDigest = C("ohpp.pc1.intent", intent);
        attemptDigest = C("ohpp.lab.1.attempt", Json(attempt));
        reference = new { requester = scope.bankId, resolver = scope.resolverId, origin = scope.resolverOrigin,
            scope = scope.tenantId, target = scope.bankId, generation = 1, operation, attempt = stAttempt };
        var op = new { id = operation, requester = scope.bankId, resolver = scope.resolverId, origin = scope.resolverOrigin,
            scope = scope.tenantId, target = scope.bankId, generation = 1, created = T + 8, deadline = T + 78,
            actionType = new { id = "ohpp.lab-bank-intent", version = 1 }, action = C("ohpp.strict.1.action", intent),
            profile = new { id = "ohpp.lab-scripted-choice", version = 1 }, methods = new[] { method },
            claims = new[] { "decision-bound" }, policy = new { id = "lab-policy", version = 1 } };
        var commit = C("ohpp.strict.1.operation", Json(op));
        var offer = Json(new { v = 1, @ref = reference, commit, issued = T + 11, until = T + 71, methods = new[] { method } });
        var offerDigest = C("ohpp.strict.1.offer", offer);
        var open = Json(new { v = 1, operation = op, attempt = stAttempt, offer = offerDigest, method, action = B64(intent) });
        var binding = C("ohpp.strict.1.binding", Json(new { v = 1, @ref = reference, commit, offer = offerDigest,
            open = C("ohpp.strict.1.open", open), method, opened = T + 13, until = T + 78 }));
        Opened = new(binding, commit, new("ohpp.lab-staged-choice", 1), T + 13, Pins.Reference, T + 78, Pins.Producer);
        var begin = Sign(2, Review, new { v = 1, phase = "begin", attempt, intentDigest, floorDigest, enrollmentRecord = er,
            qualification = qr, attesterId = "script", sessionNonce, callNonce = sessionNonce, issued = Time(At(15, Bank)),
            expiresAt = Ms(308) }, fault == "review-key");
        var beginDigest = fault == "other-begin" ? Fresh() : C(Review, begin);
        var at = At(18, Clock, fault == "straddled-choice" ? 1000 : 0);
        choice = Sign(3, "ohpp.lab.choice.v1", new { v = 1, @ref = reference, binding, attemptDigest, intentDigest,
            beginDigest, decision = fault == "deny" ? "deny" : "approve", at = Time(at), order = at.Order,
            grantRevision = fault == "wrong-revision" ? 8 : 7, counter = fault == "wrong-counter" ? 2 : 1, aud = scope.bankId },
            fault == "clock-key");
        review = Sign(2, Review, new { v = 1, phase = "confirm", attempt, intentDigest, floorDigest, enrollmentRecord = er,
            qualification = qr, attesterId = "script", sessionNonce, callNonce, beginDigest, issued = Time(At(20, Bank)),
            expiresAt = Ms(fault == "wrong-confirm" ? 51 : 50) });
        var digest = C("ohpp.lab.1.choice", choice);
        var payload = new { v = 1, attempt, intentDigest, choice = "confirm", reviewDigest = C(Review, review),
            choiceDigest = fault == "wrong-choice-link" ? Fresh() : digest };
        decision = Sign(4, "ohpp.lab.decision.v1", payload, fault == "decision-key");
        AlternateDecision = Sign(4, "ohpp.lab.decision.v1", payload);
        manifest = new { method = "ohpp.lab-staged-choice", methodVersion = 1, slots = new[] {
            new { id = "lab-choice", format = "lab-choice-jws-1", length = choice.Length + (fault == "wrong-slot" ? 1 : 0), digest } } };
        var stage = Json(new { v = 1, @ref = reference, binding, attemptDigest, decision, review, manifest,
            proofs = new[] { B64(choice) + (fault == "padded-proof" ? "=" : "") } });
        if (fault == "extra-stage") stage = stage.Replace("\"v\":1}", "\"v\":1,\"x\":1}");
        var projection = Json(new { v = 1, requestId, intent, capabilities, floor, enrollment = record,
            qualification, begin, confirm = review, intentIssued = Time(At(8, Bank)), status = "pending" });
        Approval = new(Stamp(19, Clock, Json(new { v = 1, intentDigest, sessionNonce, callNonce, beginDigest })),
            Stamp(20, Bank, review), Stamp(21, Clock, review), Stamp(23, Clock, decision), projection);
        History = new(Stamp(11, Resolver, offer), Stamp(13, Resolver, open),
            Stamp(14, Clock, Json(new { v = 1, intentDigest, sessionNonce })), Stamp(15, Bank, begin),
            Stamp(16, Clock, begin), new(at, choice), fault == "deny" ? null : Approval, true);
        int sent = fault == "late-send" ? 49 : 24;
        var arrival = Stamp(25, Resolver, stage);
        if (fault == "late-send")
            arrival = new(At(49, Resolver) with { Order = 491 }, stage);
        Timing = new(Stamp(sent, Clock, stage), arrival, Stamp(sent + 2, Resolver, stage),
            At(sent + 3, Resolver), "r1");
    }

    private ScriptedChoiceMethod Method(ChoicePins? p, ActionHistory? a = null) => new(p ?? Pins, a ?? Action);
    public OpenDecision Admit(ChoicePins? pins = null, ActionHistory? action = null) =>
        AttemptPolicy.Admit(Bytes(History.Open.Original), Bytes(History.Offer.Original), T + 13, Method(pins, action).ValidateAction);
    public MethodCheck<CheckedStage> Stage(ChoicePins? pins = null, ChoiceHistory? history = null,
        StageHistory? timing = null, byte[]? body = null) =>
        Method(pins).Stage(Opened, history ?? History, timing ?? Timing, body ?? Bytes(Timing.Sent.Original), this);

    private object ReceiptPayload() => new { v = 1, attempt, intentDigest, receiptId = "r1", appraisalPolicyId = "appraisal",
        decisionDigest = C("ohpp.pc1.decision", decision), manifestDigest = C("ohpp.pc1.manifest", Json(manifest)),
        received = Time(At(25, Resolver)), @checked = Time(At(26, Resolver)), result = "checked" };
    private string Frame(string receipt) => Json(new { v = 1, requestId = Pins.RequestId, status = "complete",
        evidence = new { v = 1, intent = Action.Intent.Original, decision, review, manifest, proofs = new[] { B64(choice) }, receipt } });
    public void CheckReceipt(CheckedStage stage)
    {
        var input = B64(Json(new { typ = Receipt, alg = "ES256", kid = Kid })) + "." + B64(Json(ReceiptPayload()));
        Assert.StartsWith(input + ".", stage.Receipt);
        var raw = stage.Receipt.Split('.')[2].Replace('-', '+').Replace('_', '/') + "==";
        Assert.True(keys[5].VerifyData(Bytes(input), Convert.FromBase64String(raw), HashAlgorithmName.SHA256));
        Assert.Equal(Frame(stage.Receipt), stage.Frame);
        Assert.Equal(C("ohpp.lab.1.stage", Timing.Sent.Original), stage.StageCommit);
    }

    public SubmissionHistory Wrap(CheckedStage? stage, string change = "")
    {
        var payload = JsonSerializer.SerializeToNode(new { v = 1, @ref = reference, method, attemptDigest,
            binding = change == "binding" ? Fresh() : Opened.Binding, decision = stage is null ? "deny" : "approve",
            decisionTime = T + (change == "time" ? 29 : 18), aud = change == "audience" ? "other" : "lab-bank" })!;
        if (stage != null)
        {
            payload["stageCommit"] = change == "stage-commit" ? Fresh() : stage.StageCommit;
            payload["frame"] = B64(change switch { "frame" => "{}", "alternate-receipt" => Frame(Sign(5, Receipt, ReceiptPayload())),
                _ => stage.Frame });
        }
        if (stage == null || change == "dual-arm") payload["choice"] = change == "wrong-choice" ? Fresh() : choice;
        var proof = Sign(6, change == "proof-typ" ? Receipt : "ohpp.lab.staged-choice.v1", payload, change == "proof-key");
        var submit = Json(new { v = 1, @ref = reference, method, proof = B64(proof) });
        return new(Stamp(29, Clock, proof), Stamp(30, Clock, submit), At(31, Resolver));
    }

    public MethodCheck<RecordedDecision> Submit(SubmissionHistory f, CheckedStage? saved, ChoicePins? pins = null,
        ChoiceHistory? history = null, byte[]? body = null) =>
        Method(pins).Submit(Opened, history ?? History, saved, f, body ?? Bytes(f.Submitted.Original));
}
