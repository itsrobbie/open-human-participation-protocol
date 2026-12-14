using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Bank.Domain.StrictLab;
using Bank.Infrastructure.StrictLab;
using Bank.Services.StrictLab;
using OHPP.Protocol.Strict;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;
using Xunit;
using static Bank.Tests.Unit.StrictLab.StrictLabInventory;
using static Bank.Domain.StrictLab.StrictLabEncoding;

namespace Bank.Tests.Unit.StrictLab;

internal interface IPaymentPeer
{
    Task PrepareAsync(StrictLabHeldSnapshotJson snapshot, string capabilities, string intent);
    Task<StrictLabExchange> ExchangeAsync(CapturedSignedRequest request, int offset);
    Task<byte[]> StageAsync(byte[] stage, string begin, string confirm);
    Task SubmitAsync(byte[] submission, string proof, string begin);
}

// Independent synthetic lab peers. All private keys are generated per scenario.
internal sealed class PaymentScenario : IStrictLabAuthority, IDisposable
{
    private readonly StrictLabTestKeys keys;
    private readonly Func<long, long?, IStrictLabTransactionFactory> at;
    private readonly Func<StrictLabHeldSnapshotJson, Task> seed;
    private readonly IStrictLabJournal journal;
    private readonly ECDsa[] signers = Enumerable.Range(0, 6).Select(_ => ECDsa.Create(ECCurve.NamedCurves.nistP256)).ToArray();
    private readonly Ed25519PrivateKeyParameters http = new(new SecureRandom());
    private readonly Ed25519PrivateKeyParameters resolver = new(new SecureRandom());
    public StrictLabRun Run { get; }
    public StrictLabHistory History { get; set; } = null!;
    public TestIntentSigner Review { get; }
    public TestIntentSigner Outcome { get; }
    public StrictLabCaller Producer => new(Scope, "script", RequestId);
    public StrictLabCaller Relay => new(Scope, "relay", RequestId);
    public StrictLabCaller Reader => new(Scope, "reader", RequestId);
    public StrictLabCaller Writer => new(Scope, "writer", OperationId);
    public StrictLabCaller Owner => new(Scope, "owner", OperationId);
    public StrictLabCaller Officer => new(Scope, "officer", OperationId);
    public byte[] Command => Json(new { v = 1, commandId = "cmd" });
    private static string Fresh() => B64(RandomNumberGenerator.GetBytes(32));
    private readonly string sessionNonce = Fresh(), callNonce = Fresh();
    private readonly object method = new { id = "ohpp.lab-staged-choice", version = 1 };
    private object reference = null!;
    private string binding = "", commit = "", intent = "", intentDigest = "", attemptDigest = "", choice = "";
    private JsonElement attempt;
    public byte[] ConfirmBytes { get; private set; } = [];
    public PaymentScenario(StrictLabTestKeys keys, Func<long,long?,IStrictLabTransactionFactory> at,
        Func<StrictLabHeldSnapshotJson,Task> seed, IStrictLabJournal journal)
    {
        this.keys = keys;
        this.at = at;
        this.seed = seed;
        this.journal = journal;
        StrictLabKey Key(string kid, int index) => new(kid, keys.PointOf(signers[index]));
        Run = new(OriginatorNamespace, Producer.Principal, Relay.Principal, Writer.Principal, Reader.Principal,
            "appraisal", Fresh(), Fresh(), "bank-http", http.GeneratePublicKey().GetEncoded(),
            "resolver-http", resolver.GeneratePublicKey().GetEncoded(),
            Key("review",0), Key(ClockKeyId,1), Key("receipt",2), Key("proof",3), Key("outcome",4));
        Review = new(signers[0], Run.Review.Kid);
        Outcome = new(signers[4], Run.Outcome.Kid);
    }
    public void Dispose() { foreach (var key in signers) key.Dispose(); }
    public Task<StrictLabHistory?> ReadAsync(IStrictLabTransaction tx, CancellationToken ct) => Task.FromResult<StrictLabHistory?>(History);
    public StrictLabPayments Service(long second, bool enabled = false)
        => new(at(second, second * 10), journal, this, Review, Outcome, enabled);

    private static byte[] Json(object value) => StrictLabCodec.Canonicalize(JsonSerializer.SerializeToUtf8Bytes(value))!;
    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);
    private static object Time(long offset, string source = "lab-clock-resolver") => new { sourceId = source, lo = Ms(offset), hi = Ms(offset) };
    private static StrictLabStamp Stamp(long second, byte[] bytes, string source = "lab-clock-resolver")
        => new(new(source, Ms(second), Ms(second)), second * 10, bytes);
    private static string Digest(string domain, string value) => Commitment(domain, Bytes(value));
    private static string HttpSign(Ed25519PrivateKeyParameters key, byte[] input)
    {
        var signer = new Ed25519Signer();
        signer.Init(true, key);
        signer.BlockUpdate(input, 0, input.Length);
        return "ohpp=:" + Convert.ToBase64String(signer.GenerateSignature()) + ":";
    }

    public IPaymentPeer? Peer { get; init; }
    public byte[] SignResponse(ReadOnlySpan<byte> input) =>
        Convert.FromBase64String(HttpSign(resolver, input.ToArray())[6..^1]);
    public byte[] SignReceipt(ReadOnlySpan<byte> input) => signers[2].SignData(input, HashAlgorithmName.SHA256);

    private async Task<StrictLabExchange> Exchange(string path, int offset, object request, object reply, bool other = false)
    {
        var sent = T + offset;
        var expires = sent + 30;
        var req = Json(request);

        CapturedSignedRequest Send()
        {
            var message = new CapturedSignedRequest("POST", ResolverOrigin + "/ohpp/strict/1/" + path,
                req, "application/json", StrictSigningBase.ContentDigest(req), Fresh(), Run.RequestKid, sent, expires,
                StrictSigningBase.RequestSignatureInput(sent, expires, Run.RequestKid), "");
            Assert.True(StrictSigningBase.TryBuildInboundRequestBase(message, out var input));
            return message with { Signature = HttpSign(http, input) };
        }
        var original = Send();
        if (Peer != null) return await Peer.ExchangeAsync(original, offset);
        var res = Json(reply);
        long signed = path == "read" ? sent + 1 : sent;
        var response = new CapturedSignedResponse(200, res, "application/json", StrictSigningBase.ContentDigest(res),
            "no-store", Run.ResponseKid, signed, expires, StrictSigningBase.ResponseSignatureInput(signed, expires, Run.ResponseKid));
        Assert.True(StrictSigningBase.TryBuildInboundResponseBase(original, response, out var input));
        return new(other ? Send() : original, response with { Signature = HttpSign(resolver, input) },
            ProvClock(path == "read" ? 34 : offset));
    }

    public async Task Prepare()
    {
        var config = Snapshot(keys);
        var point = keys.PointOf(signers[5]);
        var enrollment = Enrollment with { KeyRef = StrictLabShapes.KeyRefFromPaymentPoint(point) };
        config.EnrollmentRecord = EnrollmentRecord with { Enrollment = enrollment, PaymentPoint = point };
        config.EnrollmentRecordRefDigest = StrictLabShapes.EnrollmentRecordDigest(config.EnrollmentRecord);
        config.ExpectedChallenge = Fresh();
        config.ExpectedDiscoveryNonce = Fresh();
        void Grant(string purpose, string kid, string resource = RequestId, string issuer = BankId)
            => config.Grants.Add(new(purpose, issuer, kid, Scope, resource, Ms(0), Ms(100), Ms(0), Ms(100), 7));
        Grant("review", Producer.Principal);
        Grant("resolver-context", config.ResolverPrincipalKid);
        Grant("custody-transfer", Reader.Principal, issuer: ResolverId);
        Grant("assignment", Producer.Principal, issuer: ResolverId);
        Grant("offer-open", Reader.Principal, issuer: ResolverId);
        Grant("ohpp.pc1.review-admission", Run.Review.Kid);
        Grant("ohpp.pc1.receipt", Run.Receipt.Kid, issuer: ResolverId);
        Grant("choice", Run.Choice.Kid);
        Grant("producer-proof", Run.Proof.Kid, issuer: ResolverId);
        Grant("submit", Producer.Principal, issuer: ResolverId);
        Grant("stage-write", Producer.Principal, issuer: ResolverId);
        Grant("read", Reader.Principal, issuer: ResolverId);
        Grant("request-signature", Run.RequestKid);
        Grant("response-signature", Run.ResponseKid, issuer: ResolverId);
        Grant("intake", Relay.Principal);
        Grant("post", Writer.Principal, OperationId);
        Grant("outcome-read", Writer.Principal, OperationId);
        Grant("outcome-read", Owner.Principal, OperationId);
        Grant("outcome-read", Officer.Principal, OperationId);
        Grant("cancel", Officer.Principal, OperationId);
        Grant("close-no-effect", Owner.Principal, OperationId);
        Grant("ohpp.pc1.bank-outcome", Run.Outcome.Kid, OperationId);
        await seed(config);
        var originator = new StrictLabOriginator(OriginatorNamespace, OriginatorPrincipal, Scope);
        StrictLabCeremony At(long sec) => new(at(sec, sec * 10), new TestIntentSigner(keys.IntentSigner, IntentKid));
        Assert.Equal(StrictLabOutcome.Committed, (await At(4).RecordInitiationAsync(InitiationBytes(), originator)).Outcome);
        var offer = OfferJson(SelectionJson(), EnrollmentJson().Replace(KeyRefGenerator, enrollment.KeyRef));
        var caps = keys.SignToken(keys.CapabilitySigner, CapabilityKid, StrictLabShapes.CapabilitiesTyp,
            CapabilitiesJcs(CapIssuedAt, CapExpiresAt, config.ExpectedDiscoveryNonce, [offer]));
        Assert.Equal(StrictLabOutcome.Committed, (await At(6).SelectAsync(OperationId, caps, originator)).Outcome);
        var issued = await At(8).IssueIntentAsync(OperationId, originator);
        Assert.Equal(StrictLabOutcome.Committed, issued.Outcome);
        intent = issued.IntentToken!;
        intentDigest = issued.IntentDigest!;
        attempt = JsonSerializer.Deserialize<JsonElement>(DecodeB64(intent.Split('.')[1])!).GetProperty("attempt");
        attemptDigest = Commitment("ohpp.lab.1.attempt", Json(attempt));
        reference = new { requester = BankId, resolver = ResolverId, origin = ResolverOrigin, scope = TenantId,
            target = BankId, generation = 1, operation = Run.Operation, attempt = Run.Attempt };
        var operation = new { id = Run.Operation, requester = BankId, resolver = ResolverId, origin = ResolverOrigin, scope = TenantId,
            target = BankId, generation = 1, created = T + 8, deadline = T + 78, actionType = new { id = "ohpp.lab-bank-intent", version = 1 },
            action = Digest("ohpp.strict.1.action", intent), policy = new { id = PolicyId, version = 1 },
            profile = new { id = "ohpp.lab-scripted-choice", version = 1 }, methods = new[] { method }, claims = new[] { "decision-bound" } };
        commit = Commitment("ohpp.strict.1.operation", Json(operation));
        if (Peer != null) await Peer.PrepareAsync(config, caps, intent);
        var offered = await Exchange("offer", 11, new { v = 1, operation, attempt = Run.Attempt },
            new { v = 1, @ref = reference, commit, issued = T + 11, until = T + 71, methods = new[] { method } });
        var offerDigest = Commitment("ohpp.strict.1.offer", offered.Response.Body);
        var open = new { v = 1, operation, attempt = Run.Attempt, offer = offerDigest, method, action = B64(Bytes(intent)) };
        binding = Commitment("ohpp.strict.1.binding", Json(new { v = 1, @ref = reference, commit, offer = offerDigest,
            open = Commitment("ohpp.strict.1.open", Json(open)), method, opened = T + 13, until = T + 78 }));
        var opened = await Exchange("open", 13, open, new { v = 1, @ref = reference, commit, binding, method, opened = T + 13, until = T + 78, state = "pending" });
        History = new("pending", Stamp(10, Bytes(intent)), offered, opened,
            Stamp(14, Json(new { v = 1, intentDigest, sessionNonce }), "lab-clock-choice"), SessionActive: true);
    }
    public Task<StrictLabResult> Begin() => Service(15).BeginAsync(Producer, Json(new { v = 1, intentDigest, sessionNonce }));
    public Task<StrictLabResult> Confirm() => Service(20).ConfirmAsync(Producer, ConfirmBytes);

    public Task Choose(string begin, string decision = "approve")
    {
        var beginDigest = Digest("ohpp.pc1.review-admission", begin);
        choice = keys.SignToken(signers[1], ClockKeyId, "ohpp.lab.choice.v1", Json(new { v = 1, @ref = reference,
            binding, attemptDigest, intentDigest, beginDigest, decision, at = Time(18, "lab-clock-choice"),
            order = 180, grantRevision = 7, counter = 1, aud = BankId }));
        ConfirmBytes = Json(new { v = 1, intentDigest, sessionNonce, callNonce, beginDigest });
        History = History with { ReviewEnabled = Stamp(16, Bytes(begin), "lab-clock-choice"), Choice = Stamp(18, Bytes(choice), "lab-clock-choice"),
            Confirm = decision == "deny" ? null : Stamp(19, ConfirmBytes, "lab-clock-choice") };
        return Task.CompletedTask;
    }

    public async Task Record(string fault = "")
    {
        await Prepare();
        var begin = await Begin();
        Assert.Equal(StrictLabOutcome.Committed, begin.Outcome);
        var decision = fault == "deny" ? "deny" : "approve";
        await Choose(begin.Token!, decision);
        object payload;
        if (decision == "deny")
            payload = new { v = 1, @ref = reference, binding, method, attemptDigest, decision, decisionTime = T + 18, aud = BankId, choice };
        else
        {
            var confirm = await Confirm();
            Assert.Equal(StrictLabOutcome.Committed, confirm.Outcome);
            string review = confirm.Token!;
            var choiceDigest = Digest("ohpp.lab.1.choice", choice);
            string signedDecision = keys.SignToken(signers[5], CredentialId, "ohpp.lab.decision.v1",
                Json(new { v = 1, attempt, intentDigest, choice = "confirm", reviewDigest = Digest("ohpp.pc1.review-admission", review),
                    choiceDigest = fault == "wrong-choice" ? Fresh() : choiceDigest }));
            var manifest = new { method = "ohpp.lab-staged-choice", methodVersion = 1,
                slots = new[] { new { id = "lab-choice", format = "lab-choice-jws-1", length = choice.Length, digest = choiceDigest } } };
            var proofs = new[] { B64(Bytes(choice)) };
            var stage = Json(new { v = 1, @ref = reference, binding, attemptDigest, decision = signedDecision, review, manifest, proofs });
            History = History with { GrantReceived = fault == "lost-grant" ? null : Stamp(21, Bytes(review), "lab-clock-choice"),
                StageSent = Stamp(24, fault == "stage-send" ? "{}"u8.ToArray() : stage, "lab-clock-choice"),
                Decision = Stamp(23, Bytes(signedDecision), "lab-clock-choice"), Stage = Stamp(25, stage),
                Checked = Stamp(26, stage) };
            var expectedReceipt = Json(new { v = 1, attempt, intentDigest,
                decisionDigest = fault == "wrong-receipt" ? Fresh() : Digest("ohpp.pc1.decision", signedDecision),
                manifestDigest = Commitment("ohpp.pc1.manifest", Json(manifest)), receiptId = "r1", appraisalPolicyId = Run.AppraisalPolicyId,
                received = Time(fault == "late" ? 50 : 25), @checked = Time(26, fault == "wrong-source" ? "lab-clock-bank" : "lab-clock-resolver"), result = "checked" });
            byte[] Frame(string receipt) => Json(new { v = 1, requestId = RequestId, status = "complete",
                evidence = new { v = 1, intent, decision = signedDecision, review, receipt, manifest, proofs } });
            byte[] frame;
            if (Peer != null)
            {
                frame = await Peer.StageAsync(stage, begin.Token!, review);
                var receipt = JsonSerializer.Deserialize<JsonElement>(frame).GetProperty("evidence").GetProperty("receipt").GetString()!;
                Assert.Equal(StrictLabCodec.TokenCheck.Pass, StrictLabCodec.VerifyEs256(receipt, Run.Receipt.Kid,
                    "ohpp.pc1.receipt", Run.Receipt.Point, 24576, 16384));
                Assert.Equal(expectedReceipt, DecodeB64(receipt.Split('.')[1]));
                Assert.Equal(Frame(receipt), frame);
            }
            else frame = Frame(keys.SignToken(signers[2], Run.Receipt.Kid, "ohpp.pc1.receipt", expectedReceipt));
            History = History with { Frame = Stamp(27, frame) };
            payload = new { v = 1, @ref = reference, binding, method, attemptDigest, decision, decisionTime = T + 18, aud = BankId,
                stageCommit = fault == "wrong-stage" ? Fresh() : Commitment("ohpp.lab.1.stage", stage), frame = B64(frame) };
        }
        if (fault == "missing")
        {
            var pending = await Exchange("read", 32, new { v = 1, @ref = reference, commit },
                new { v = 1, @ref = reference, commit, binding, method, opened = T + 13, until = T + 78, state = "pending" });
            History = History with { Read = pending };
            return;
        }
        var proof = keys.SignToken(signers[3], Run.Proof.Kid, "ohpp.lab.staged-choice.v1", Json(payload));
        if (fault == "replaced-open")
            History = History with { Open = await Exchange("open", 13, JsonSerializer.Deserialize<JsonElement>(History.Open.Request.Body),
                JsonSerializer.Deserialize<JsonElement>(History.Open.Response.Body)) };
        var submit = Json(new { v = 1, @ref = reference, method, proof = B64(Bytes(proof)) });
        if (Peer != null) await Peer.SubmitAsync(submit, proof, begin.Token!);
        var read = await Exchange("read", 32, new { v = 1, @ref = reference, commit },
            new { v = 1, @ref = reference, commit, binding, method, opened = T + 13, until = T + 78, state = "recorded",
                closed = T + 31, decision, proof = B64(Bytes(proof)), proofCommit = fault == "wrong-proof" ? Fresh() : Digest("ohpp.strict.1.proof", proof) },
            fault == "other-exchange");
        History = History with { ReviewEnabled = fault == "lost-review-enable" ? null : History.ReviewEnabled,
            Submitted = Stamp(30, fault == "submitted" ? "{}"u8.ToArray() : submit, "lab-clock-choice"),
            Signed = Stamp(29, Bytes(proof), "lab-clock-choice"), Recorded = Stamp(31, Bytes(proof)), Read = read, State = "recorded" };
    }
    public byte[] AlterFrame(byte[] body) => Json(new { v = 1, appraisalDigest = JsonSerializer.Deserialize<JsonElement>(body).GetProperty("appraisalDigest"), frame = B64("{}"u8) });
    public async Task<byte[]> Appraise()
    {
        var result = await Service(35).AppraiseReadAsync(Reader);
        Assert.Equal(StrictLabOutcome.Committed, result.Outcome);
        Assert.NotNull(result.AppraisalDigest);
        return Json(new { v = 1, appraisalDigest = result.AppraisalDigest, frame = B64(History.Frame!.Bytes) });
    }
    public async Task<byte[]> Accept()
    {
        await Record();
        var body = await Appraise();
        Assert.Equal(StrictLabOutcome.Committed, (await Service(36).ArriveAsync(Relay, body)).Outcome);
        Assert.Equal(StrictLabOutcome.Committed, (await Service(37).AcceptAsync(Relay, body)).Outcome);
        return body;
    }
}
