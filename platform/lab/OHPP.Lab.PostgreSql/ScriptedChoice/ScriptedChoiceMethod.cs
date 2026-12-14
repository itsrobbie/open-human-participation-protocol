using System.Text.Json;
using OHPP.Protocol.Strict;
using static OHPP.Lab.PostgreSql.ScriptedChoice.ChoiceWire;

namespace OHPP.Lab.PostgreSql.ScriptedChoice;

public sealed partial class ScriptedChoiceMethod
{
    private JsonElement Envelope(string original, bool submit)
    {
        var root = Parse(original, submit ? 98304 : 65536, "E03");
        Require(root.TryGetProperty("v", out var v) && v.ValueKind == JsonValueKind.Number && v.GetInt64() > 0, "E03");
        Require(v.GetInt64() == 1, "E04");
        string[] names = submit ? ["method", "proof", "ref", "v"] :
            ["attemptDigest", "binding", "decision", "manifest", "proofs", "ref", "review", "v"];
        Require(root.EnumerateObject().Select(p => p.Name).SequenceEqual(names), "E03");
        Require(root.GetProperty("ref").GetRawText() == Json(Reference));
        if (submit) Require(root.GetProperty("method").GetRawText() == Json(Descriptor), "E11");
        return root;
    }

    /// <summary>Fresh work only. Retain the returned originals atomically before serving a reply.</summary>
    public MethodCheck<CheckedStage> Stage(OpenedAttempt opened, ChoiceHistory history, StageHistory stage,
        ReadOnlyMemory<byte> request, IReceiptSigner signer)
    {
        try
        {
            var original = Original(request.Span, 65536);
            var root = Envelope(original, false);
            Require(Field(root, "binding") == opened.Binding);
            Require(signer != null && stage != null && history != null, "E09");
            return new(Appraise(opened, history, stage, original, signer, null), null);
        }
        catch (Refusal e) { return new(null, e.Code); }
        catch (Exception e) when (Missing(e)) { return new(null, "E09"); }
    }

    /// <summary>Appraise only a live, pending, authorized submission under the recording fence.
    /// The recorded event is the target durable tick, never the producer's signing time.</summary>
    public MethodCheck<RecordedDecision> Submit(OpenedAttempt opened, ChoiceHistory h, CheckedStage? saved,
        SubmissionHistory submission, ReadOnlyMemory<byte> request)
    {
        try
        {
            var original = Original(request.Span, 98304);
            var root = Envelope(original, true);
            Require(h != null && submission != null, "E09");
            var signed = submission.Signed;
            var submitted = submission.Submitted;
            var recorded = submission.Recorded;
            var proof = signed.Original;
            Require(proof is { Length: > 0 and <= 65536 } && proof.All(char.IsAscii) &&
                submitted.Original == original && Field(root, "proof") == Encode(proof));
            var decision = saved == null ? "deny" : "approve";
            object payload;
            var binding = opened.Binding;
            var aud = pins.Reference.Target;
            var decisionTime = Second(h.Choice.Event);
            if (saved == null)
            {
                Require(h.Approval == null);
                var ctx = CheckChoice(opened, h, decision);
                payload = new { attemptDigest = ctx.AttemptDigest, aud, binding, choice = h.Choice.Original,
                    decision, decisionTime, method = Descriptor, @ref = Reference, v = 1 };
            }
            else
            {
                var verified = Appraise(opened, h, saved.History, saved.History.Received.Original, null, saved.Receipt);
                Require(verified == saved);
                var stage = Parse(verified.History.Received.Original, 65536);
                payload = new { attemptDigest = Field(stage, "attemptDigest"), aud, binding, decision, decisionTime,
                    frame = Encode(verified.Frame), method = Descriptor, @ref = Reference, stageCommit = verified.StageCommit, v = 1 };
            }
            Check(signed.Event, Clock, saved?.History.Commit ?? h.Choice.Event);
            Check(submitted.Event, Clock, signed.Event);
            Check(recorded, Resolver, submitted.Event);
            var closed = Second(recorded);
            Require(opened.Opened <= decisionTime && decisionTime <= closed && closed < opened.Until);
            Covers(pins.Proof.Grant, signed.Event, recorded);
            Covers(pins.Assignment, signed.Event, recorded);
            VerifyToken(proof, pins.Proof, "ohpp.lab.staged-choice.v1", payload, final: true);
            return new(new(decision, closed, Encode(proof), Digest("ohpp.strict.1.proof", proof)), null);
        }
        catch (Refusal e) { return new(null, e.Code); }
        catch (Exception e) when (Missing(e)) { return new(null, "E09"); }
    }

    // The existing store delegates return null on refusal. Use Stage/Submit
    // directly when the caller needs to distinguish unavailable from invalid.
    public IssueFrame Issue(ChoiceHistory history, StageHistory stage, IReceiptSigner signer) =>
        (opened, request, received, now) =>
        {
            if (stage?.Received == null || !AtTick(stage.Received.Event, received) || !AtTick(stage.Commit, now)) return null;
            var result = Stage(opened, history, stage, request, signer);
            return result.Value is { } value ? Bytes(value.Frame) : null;
        };

    private static bool AtTick(ChoiceEvent? e, long tick) =>
        e != null && e.Lo / 1000 == tick && e.Hi / 1000 == tick;

    public CheckSubmission Verify(ChoiceHistory history, StageHistory? stage, SubmissionHistory submission, long tick) =>
        (opened, request, stored) =>
        {
            try
            {
                if (!AtTick(submission.Recorded, tick) || (stage == null) != (stored == null)) return null;
                CheckedStage? saved = null;
                if (stored != null && stage != null)
                {
                    Require(AtTick(stage.Received.Event, stored.Received) && AtTick(stage.Commit, stored.Saved));
                    var body = Original(stored.Original, 65536);
                    Require(body == stage.Received.Original);
                    var frame = Original(stored.Frame, 32768);
                    Require(Parse(frame, 32768).TryGetProperty("evidence", out var evidence));
                    saved = new(stage, Digest("ohpp.lab.1.stage", body), frame, Field(evidence, "receipt"));
                }
                var verified = Submit(opened, history, saved, submission, request);
                return verified.Value is { } result ? new(result.Decision, Second(history.Choice.Event),
                    Bytes(submission.Signed.Original)) : null;
            }
            catch (Exception e) when (e is Refusal || Missing(e)) { return null; }
        };
}
