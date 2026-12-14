using static OHPP.Lab.PostgreSql.ScriptedChoice.ChoiceWire;

namespace OHPP.Lab.PostgreSql.ScriptedChoice;

public sealed partial class ScriptedChoiceMethod
{
    private const string ReviewType = "ohpp.pc1.review-admission";
    private const string ChoiceDomain = "ohpp.lab.1.choice";

    private string Nonce(OriginalEvent anchor, string member)
    {
        var value = Field(Parse(anchor.Original, 4096), member);
        Decode(value, 32);
        Require(value != pins.DiscoveryNonce && value != pins.Challenge);
        return value;
    }

    // The logical lab fence bounds elapsed time directly. Measure from the first
    // send, even if the grant took time to arrive or the response was retried.
    private static void Anchor(OriginalEvent first, OriginalEvent issued, ChoiceEvent last, long cutoff)
    {
        var elapsedUpper = checked(last.Hi - first.Event.Lo);
        Require(elapsedUpper >= 0 && checked(issued.Event.Hi + elapsedUpper) < cutoff);
    }

    private Context CheckChoice(OpenedAttempt opened, ChoiceHistory h, string decision)
    {
        Require(h.Active, "E09");
        var ctx = CheckAction();
        CheckOpen(opened, h);
        var first = h.BeginSend;
        var begin = h.Begin;
        var choice = h.Choice;
        Check(first.Event, Clock, h.Open.Event);
        Check(begin.Event, Bank, first.Event);
        Check(h.ReviewEnabled.Event, Clock, begin.Event);
        Check(choice.Event, Clock, h.ReviewEnabled.Event);
        Require(begin.Event.Hi < ctx.CapExpires && choice.Event.Hi < checked(opened.Until * 1000) &&
            h.ReviewEnabled.Original == begin.Original);
        Anchor(first, begin, choice.Event, ctx.Expires);
        Covers(pins.Capabilities.Grant, begin.Event);
        Covers(pins.Intent.Grant, begin.Event);
        Covers(pins.Review.Grant, begin.Event);
        Covers(pins.Decision.Grant, begin.Event, choice.Event);
        Covers(pins.Clock.Grant, choice.Event);
        Covers(pins.Proof.Grant, choice.Event);
        Covers(pins.Assignment, choice.Event);
        var sessionNonce = Nonce(first, "sessionNonce");
        var intentDigest = ctx.IntentDigest;
        Require(first.Original == Json(new { intentDigest, sessionNonce, v = 1 }));
        VerifyToken(begin.Original, pins.Review, ReviewType, new { attempt = ctx.Attempt,
            attesterId = pins.Producer.Principal, callNonce = sessionNonce, enrollmentRecord = ctx.EnrollmentRef,
            expiresAt = ctx.Expires, floorDigest = ctx.FloorDigest, intentDigest, issued = Time(begin.Event),
            phase = "begin", qualification = ctx.QualificationRef, sessionNonce, v = 1 });
        Second(choice.Event);
        VerifyToken(choice.Original, pins.Clock, "ohpp.lab.choice.v1", new { at = Time(choice.Event),
            attemptDigest = ctx.AttemptDigest, aud = pins.Reference.Target, beginDigest = Digest(ReviewType, begin.Original),
            binding = opened.Binding, counter = 1, decision, grantRevision = pins.Proof.Grant.Revision, intentDigest,
            order = choice.Event.Order, @ref = Reference, v = 1 });
        return ctx;
    }

    private void CheckProjection(ChoiceHistory h, ApprovalHistory a)
    {
        var expected = Json(new { begin = h.Begin.Original, capabilities = action.Capabilities.Original,
            confirm = a.Confirm.Original, enrollment = Parse(action.Enrollment, 8192), floor = Parse(action.Floor, 8192),
            intent = action.Intent.Original, intentIssued = Time(action.Intent.Event),
            qualification = Parse(action.Qualification, 8192), requestId = pins.RequestId, status = "pending", v = 1 });
        Require(a.Projection == expected);
    }

    private void CheckApproval(Context ctx, ChoiceHistory h, ApprovalHistory a, StageHistory stage)
    {
        var first = a.ConfirmSend;
        var confirm = a.Confirm;
        Check(first.Event, Clock, h.Choice.Event);
        Check(confirm.Event, Bank, first.Event);
        Check(a.GrantReceived.Event, Clock, confirm.Event);
        Check(a.Decision.Event, Clock, a.GrantReceived.Event);
        Check(stage.Sent.Event, Clock, a.Decision.Event);
        Check(stage.Received.Event, Resolver, stage.Sent.Event);
        Check(stage.Checked.Event, Resolver, stage.Received.Event);
        Check(stage.Commit, Resolver, stage.Checked.Event);
        Covers(pins.Intent.Grant, confirm.Event);
        Covers(pins.Review.Grant, confirm.Event);
        Covers(pins.Decision.Grant, confirm.Event, a.Decision.Event);
        Covers(pins.Assignment, stage.Received.Event, stage.Commit);
        Covers(pins.Receipt.Grant, stage.Checked.Event, stage.Commit);
        var expiresAt = Math.Min(ctx.Expires, checked(confirm.Event.Hi + 30000));
        Require(stage.Received.Event.Hi < expiresAt && stage.Commit.Hi < ctx.Expires);
        Anchor(h.BeginSend, h.Begin, stage.Sent.Event, ctx.Expires);
        Anchor(first, confirm, stage.Sent.Event, expiresAt);
        var sessionNonce = Nonce(h.BeginSend, "sessionNonce");
        var callNonce = Nonce(first, "callNonce");
        var beginDigest = Digest(ReviewType, h.Begin.Original);
        var intentDigest = ctx.IntentDigest;
        Require(callNonce != sessionNonce && first.Original == Json(new { beginDigest, callNonce, intentDigest,
            sessionNonce, v = 1 }) && a.GrantReceived.Original == confirm.Original);
        VerifyToken(confirm.Original, pins.Review, ReviewType, new { attempt = ctx.Attempt, attesterId = pins.Producer.Principal,
            beginDigest, callNonce, enrollmentRecord = ctx.EnrollmentRef, expiresAt, floorDigest = ctx.FloorDigest,
            intentDigest, issued = Time(confirm.Event), phase = "confirm", qualification = ctx.QualificationRef,
            sessionNonce, v = 1 });
        CheckProjection(h, a);
        VerifyToken(a.Decision.Original, pins.Decision, "ohpp.lab.decision.v1", new { attempt = ctx.Attempt,
            choice = "confirm", choiceDigest = Digest(ChoiceDomain, h.Choice.Original), intentDigest,
            reviewDigest = Digest(ReviewType, confirm.Original), v = 1 });
    }

    // Issuance and final verification share one reconstruction. A saved stage
    // must revalidate its existing Receipt and can never request a new signature.
    private CheckedStage Appraise(OpenedAttempt opened, ChoiceHistory h, StageHistory stage,
        string request, IReceiptSigner? signer, string? originalReceipt)
    {
        Require(h.Approval is not null && stage.Sent.Original == request &&
            stage.Received.Original == request && stage.Checked.Original == request);
        var ctx = CheckChoice(opened, h, "approve");
        var a = h.Approval;
        CheckApproval(ctx, h, a, stage);
        Require(stage.Commit.Hi < checked(opened.Until * 1000));
        var choice = h.Choice.Original;
        var manifest = new { method = Method, methodVersion = 1, slots = new[] {
            new { digest = Digest(ChoiceDomain, choice), format = "lab-choice-jws-1", id = "lab-choice", length = choice.Length } } };
        var proofs = new[] { Encode(choice) };
        var decision = a.Decision.Original;
        var review = a.Confirm.Original;
        var expected = Json(new { attemptDigest = ctx.AttemptDigest, binding = opened.Binding, decision,
            manifest, proofs, @ref = Reference, review, v = 1 });
        Require(request == expected && request.Length <= 65536);
        var fields = new { appraisalPolicyId = pins.AppraisalPolicyId, attempt = ctx.Attempt, @checked = Time(stage.Checked.Event),
            decisionDigest = Digest("ohpp.pc1.decision", decision), intentDigest = ctx.IntentDigest,
            manifestDigest = Digest("ohpp.pc1.manifest", Json(manifest)), receiptId = Id(stage.ReceiptId),
            received = Time(stage.Received.Event), result = "checked", v = 1 };
        string receipt;
        if (signer != null)
            receipt = SignReceipt(signer, pins.Receipt, fields);
        else
        {
            Require(originalReceipt != null, "E09");
            VerifyToken(originalReceipt, pins.Receipt, ReceiptType, fields);
            receipt = originalReceipt;
        }
        var evidence = new { decision, intent = action.Intent.Original, manifest, proofs, receipt, review, v = 1 };
        var frame = Json(new { evidence, requestId = pins.RequestId, status = "complete", v = 1 });
        Require(frame.Length <= 32768);
        return new(stage, Digest("ohpp.lab.1.stage", expected), frame, receipt);
    }
}
