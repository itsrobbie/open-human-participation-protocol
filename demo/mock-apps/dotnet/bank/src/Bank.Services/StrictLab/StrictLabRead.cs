using System.Text.Json;
using Bank.Domain.StrictLab;
using OHPP.Protocol.Models;
using OHPP.Protocol.Strict;
using OHPP.Sdk;
using static Bank.Services.StrictLab.StrictLabCodec;

namespace Bank.Services.StrictLab;

internal sealed partial class Payment
{
    private sealed record CheckedRead(string Decision, byte[] Authorization);
    private CheckedRead VerifyRead()
    {
        var read = history.Read ?? throw new InvalidDataException();
        Require(history.State == "recorded" && fence.TickMs < Ms(78)
            && read.Request.ExchangeId != history.Open.Request.ExchangeId && read.Request.ExchangeId != history.Offer.Request.ExchangeId);
        Need("read", run.Requester, true, Ms(32));
        Need("custody-transfer", run.Requester, true, Ms(34));
        Need("submit", run.Producer, true, Ms(30));
        Need("submit", run.Producer, true, Ms(31));
        Need("assignment", run.Producer, true, Ms(29));
        Need("assignment", run.Producer, true, Ms(31));
        Need("producer-proof", run.Proof.Kid, true, Ms(29));
        Need("producer-proof", run.Proof.Kid, true, Ms(31));
        var req = read.Request;
        var res = read.Response;
        var original = Authenticate(read, "read", 32, 33, 34);
        Same(req.Body, new { v = 1, @ref = Reference, commit });
        var result = Parse(original);
        var decision = String(result, "decision");
        Require(decision is "approve" or "deny");
        var proof = DecodeB64(String(result, "proof"));
        Require(proof is { Length: > 0 and <= 65536 });
        var proofCommit = Commitment("ohpp.strict.1.proof", proof);
        Same(original, new { v = 1, @ref = Reference, commit, binding, method = Descriptor, opened = T + 13,
            until = T + 78, state = "recorded", closed = T + 31, decision, proof = B64(proof), proofCommit });
        var descriptor = new EvidenceMethodDescriptor(new(Profile, 1), new(Method, 1));
        string[] claims = ["decision-bound"];
        var requirement = new EvidenceRequirement(new(held.Floor.PolicyId, 1), descriptor.Profile,
            [new EvidenceId(Method, 1)], claims);
        var registration = new EvidenceMethodRegistration(descriptor, claims, (_, context, bytes, time) =>
        {
            Require(context.SequenceEqual(bindingBytes) && time.ToUnixTimeSeconds() == T + 31);
            VerifyProof(bytes.ToArray(), decision);
            return new(EvidenceMethodReportStatus.Checked,
                [new VerifiedEvidenceClaim("decision-bound", run.Producer, "synthetic scripted choice only")]);
        });
        var selected = ParticipationEvidence.SelectMethod(requirement, bindingBytes, [descriptor], [registration]);
        Require(selected != null && ParticipationEvidence.Verify(selected, new(descriptor, proof),
            DateTimeOffset.FromUnixTimeSeconds(T + 31)).Status == EvidenceVerificationStatus.RequirementsMet);
        Require(StrictSigningBase.TryBuildInboundRequestBase(req, out var requestBase));
        Require(StrictSigningBase.TryBuildInboundResponseBase(req, res, out var responseBase));
        var readDigest = Commitment("ohpp.lab.1.read", Json(new { requestBase = B64(requestBase), requestSigInput = req.SignatureInput,
            requestSignature = req.Signature, requestBody = B64(req.Body), responseBase = B64(responseBase),
            responseSigInput = res.SignatureInput, responseSignature = res.Signature, responseBody = B64(original) }));
        if (decision == "deny") return new(decision, Json(new { decision, readDigest, proofCommit }));
        return new(decision, Json(new { v = 1, @ref = Reference, binding, attemptDigest = AttemptDigest, proofCommit,
            frameDigest = Commitment("ohpp.lab.1.frame", history.Frame!.Bytes), readDigest,
            received = Clock(read.Received.LoMs), relay = run.Relay }));
    }

    private void VerifyProof(byte[] bytes, string decision)
    {
        var proof = SignedPayload(Text(bytes), run.Proof, "ohpp.lab.staged-choice.v1", true);
        var choice = CheckChoice(decision);
        var approved = decision == "approve";
        Event(history.Signed, Choice, 29, approved ? history.Frame!.Order : history.Choice!.Order);
        Event(history.Submitted, Choice, 30, history.Signed!.Order);
        Require(history.Submitted!.Bytes.Length <= 98304);
        Same(history.Submitted.Bytes, new { v = 1, @ref = Reference, method = Descriptor, proof = B64(bytes) });
        Event(history.Recorded, Resolver, 31, history.Submitted.Order);
        Require(history.Recorded!.Order < fence.Order && bytes.AsSpan().SequenceEqual(history.Signed.Bytes)
            && bytes.AsSpan().SequenceEqual(history.Recorded.Bytes));
        if (!approved)
        {
            Require(Find("confirm") == null && history.Confirm == null && history.Stage == null
                && history.Frame == null && history.Decision == null && history.Checked == null
                && history.GrantReceived == null && history.StageSent == null);
            Same(Json(proof), new { v = 1, @ref = Reference, binding, method = Descriptor, attemptDigest = AttemptDigest,
                decision, decisionTime = T + 18, aud = held.Scope.BankId, choice });
            return;
        }
        Need("stage-write", run.Producer, true, Ms(25));
        Need("ohpp.pc1.receipt", run.Receipt.Kid, true, Ms(27));
        Need("assignment", run.Producer, true, Ms(25));
        Need("ohpp.pc1.receipt", run.Receipt.Kid, true, Ms(26));
        Event(history.GrantReceived, Choice, 21, Get("confirm").Order);
        Event(history.Decision, Choice, 23, history.GrantReceived!.Order);
        Event(history.StageSent, Choice, 24, history.Decision!.Order);
        Event(history.Stage, Resolver, 25, history.StageSent!.Order);
        Require(history.StageSent.Bytes.AsSpan().SequenceEqual(history.Stage!.Bytes)
            && checked(Get("confirm").Tick + (history.StageSent.At.HiMs - history.Confirm!.At.LoMs)) < Ms(50));
        Event(history.Checked, Resolver, 26, history.Stage!.Order);
        Event(history.Frame, Resolver, 27, history.Checked!.Order);
        var frame = history.Frame!.Bytes;
        Require(frame.Length <= 32768 && history.Stage.Bytes.Length <= 65536
            && history.Stage.Bytes.AsSpan().SequenceEqual(history.Checked.Bytes));
        Same(Json(proof), new { v = 1, @ref = Reference, binding, method = Descriptor, attemptDigest = AttemptDigest,
            decision, decisionTime = T + 18, aud = held.Scope.BankId,
            stageCommit = Commitment("ohpp.lab.1.stage", history.Stage.Bytes), frame = B64(frame) });

        var review = OriginalReview("confirm");
        Require(history.GrantReceived.Bytes.AsSpan().SequenceEqual(Bytes(review)));
        var enrollment = held.EnrollmentRecord;
        var signed = Text(history.Decision.Bytes);
        var payload = SignedPayload(signed, new(enrollment.Enrollment.CredentialId, enrollment.PaymentPoint), "ohpp.lab.decision.v1");
        var choiceDigest = Digest("ohpp.lab.1.choice", choice);
        Same(Json(payload), new { v = 1, attempt, intentDigest = intent.IntentDigest, choice = "confirm",
            reviewDigest = Digest(ReviewType, review), choiceDigest });
        var manifest = new { method = Method, methodVersion = 1, slots = new[] {
            new { id = "lab-choice", format = "lab-choice-jws-1", length = choice.Length, digest = choiceDigest } } };
        var proofs = new[] { B64(Bytes(choice)) };
        Same(history.Stage.Bytes, new { v = 1, @ref = Reference, binding, attemptDigest = AttemptDigest,
            decision = signed, review, manifest, proofs });
        var receipt = String(Parse(frame).GetProperty("evidence"), "receipt");
        var checkedReceipt = SignedPayload(receipt, run.Receipt, "ohpp.pc1.receipt");
        var receiptId = String(checkedReceipt, "receiptId");
        Require(IsId(receiptId) && IsId(run.AppraisalPolicyId));
        Same(Json(checkedReceipt), new { v = 1, attempt, intentDigest = intent.IntentDigest,
            decisionDigest = Digest("ohpp.pc1.decision", signed), manifestDigest = Commitment("ohpp.pc1.manifest", Json(manifest)),
            receiptId, appraisalPolicyId = run.AppraisalPolicyId, received = Clock(Ms(25), Resolver),
            @checked = Clock(Ms(26), Resolver), result = "checked" });
        Same(frame, new { v = 1, requestId = Request, status = "complete",
            evidence = new { v = 1, intent = intent.IntentToken, decision = signed, review, receipt, manifest, proofs } });
    }

    private StrictLabResult Appraise(CheckedRead read)
    {
        var saved = Find("read");
        if (saved == null)
        {
            Require(fence.TickMs == Ms(35));
            Save("read", Parse(read.Authorization));
        }
        else Require(saved.Record.AsSpan().SequenceEqual(read.Authorization));
        return new(saved == null ? StrictLabOutcome.Committed : StrictLabOutcome.RecoveredOriginal,
            Decision: read.Decision, AppraisalDigest: read.Decision == "approve"
                ? Commitment("ohpp.lab.1.intake-appraisal", read.Authorization) : null);
    }
}
