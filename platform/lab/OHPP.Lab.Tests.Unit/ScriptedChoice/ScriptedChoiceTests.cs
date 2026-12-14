using System.Text;
using System.Text.Json;
using OHPP.Lab.PostgreSql;
using OHPP.Lab.PostgreSql.ScriptedChoice;
using Xunit;
using static OHPP.Lab.Tests.Unit.ScriptedChoice.SyntheticRun;

namespace OHPP.Lab.Tests.Unit.ScriptedChoice;

public sealed class ScriptedChoiceTests
{
    [Fact]
    public void OnlyTheStoredAndIndependentlyAdmittedActionCanOpen()
    {
        using var r = new SyntheticRun();
        Assert.Equal(r.Pins.Producer, r.Admit().Attempt!.Producer);
        Assert.Equal("E03", r.Admit(action: r.Action with { Stored = r.Action.Stored with { Original = "other" } }).Error);
        Assert.Equal("E03", r.Admit(pins: r.Pins with { ScriptDigest = Fresh() }).Error);
        Assert.Equal("E03", r.Admit(pins: r.Pins with { Challenge = Fresh() }).Error);
        Assert.Equal("E03", r.Admit(pins: r.Pins with { Decision = r.Pins.Clock }).Error);
    }

    [Fact]
    public void ReceiptCoversOriginalsAndSnapshotRecordsOnlyTheExactFinalProof()
    {
        using var r = new SyntheticRun();
        var stage = Assert.IsType<CheckedStage>(r.Stage().Value);
        r.CheckReceipt(stage);
        var final = r.Wrap(stage);
        var recorded = r.Submit(final, stage).Value;
        Assert.Equal(new RecordedDecision("approve", T + 31, B64(final.Signed.Original),
            C("ohpp.strict.1.proof", final.Signed.Original)), recorded);
        using var snapshot = JsonDocument.Parse(r.Opened.Snapshot(T + 33, recorded));
        Assert.Equal("recorded", snapshot.RootElement.GetProperty("state").GetString());
        Assert.Equal(1, r.Signatures);
    }

    [Fact]
    public void StoreAdaptersRequireTheFencedTicksAndTheRetainedRequestAndFrame()
    {
        using var r = new SyntheticRun();
        var method = new ScriptedChoiceMethod(r.Pins, r.Action);
        IssueFrame issue = method.Issue(r.History, r.Timing, r);
        var request = Encoding.UTF8.GetBytes(r.Timing.Sent.Original);
        Assert.Null(issue(r.Opened, request, T + 26, T + 27));
        Assert.Null(issue(r.Opened, request, T + 25, T + 28));
        var frame = issue(r.Opened, request, T + 25, T + 27)!;
        var saved = new ProviderStage(T + 25, T + 27, request, frame);
        var submission = r.Wrap(new(r.Timing, C("ohpp.lab.1.stage", r.Timing.Sent.Original),
            Encoding.UTF8.GetString(frame), ""));
        var wire = Encoding.UTF8.GetBytes(submission.Submitted.Original);
        CheckSubmission verify = method.Verify(r.History, r.Timing, submission, T + 31);
        Assert.Equal(T + 18, verify(r.Opened, wire, saved)!.DecisionTime);
        Assert.Null(verify(r.Opened, wire, saved with { Original = "{}"u8.ToArray() }));
        Assert.Null(verify(r.Opened, wire, saved with { Frame = "{}"u8.ToArray() }));
        Assert.Null(method.Verify(r.History, r.Timing, submission, T + 32)(r.Opened, wire, saved));
    }

    [Fact]
    public void DenialNeedsItsOwnClockOriginalAndNoAffirmativeHistory()
    {
        using var r = new SyntheticRun("deny");
        var final = r.Wrap(null);
        Assert.Equal("deny", r.Submit(final, null).Value!.Decision);
        Assert.Null(r.Submit(final, null, history: r.History with { Approval = r.Approval }).Value);
        using var affirmative = new SyntheticRun();
        Assert.Null(r.Submit(final, affirmative.Stage().Value!).Value);
        Assert.Null(r.Submit(r.Wrap(null, "wrong-choice"), null).Value);
    }

    [Theory]
    [InlineData("caps-key")]
    [InlineData("intent-key")]
    [InlineData("review-key")]
    [InlineData("clock-key")]
    [InlineData("decision-key")]
    [InlineData("wrong-confirm")]
    [InlineData("wrong-epoch")]
    [InlineData("wrong-counter")]
    [InlineData("wrong-choice-link")]
    [InlineData("wrong-revision")]
    [InlineData("other-begin")]
    [InlineData("extra-header")]
    [InlineData("extra-stage")]
    [InlineData("wrong-slot")]
    [InlineData("padded-proof")]
    [InlineData("straddled-choice")]
    [InlineData("late-send")]
    public void RejectsEvenConsistentRecommitmentsBeforeSigning(string fault)
    {
        using var r = new SyntheticRun(fault);
        Assert.Null(r.Stage().Value);
        Assert.Equal(0, r.Signatures);
    }

    [Fact]
    public void HistoricalEventsCannotBeReplacedByPayloadTimesOrAnotherOriginal()
    {
        using var r = new SyntheticRun();
        var h = r.History;
        var a = r.Approval;
        var s = r.Timing;
        ChoiceHistory[] bad =
        [
            h with { Active = false },
            h with { Open = h.Open with { Original = h.Offer.Original } },
            h with { BeginSend = h.BeginSend with { Original = a.ConfirmSend.Original } },
            h with { Begin = h.Begin with { Original = a.Confirm.Original } },
            h with { Choice = h.Choice with { Event = At(18, Bank) } },
            h with { Approval = null },
            h with { Approval = a with { Projection = a.Projection.Replace("pending", "accepted") } },
            h with { Approval = a with { ConfirmSend = a.ConfirmSend with { Event = At(17, Clock) } } },
            h with { Approval = a with { ConfirmSend = a.ConfirmSend with { Original = h.BeginSend.Original } } },
            h with { Approval = a with { Decision = a.Decision with { Event = At(20, Clock) } } },
            h with { Approval = a with { Decision = a.Decision with { Original = r.AlternateDecision } } }
        ];
        Assert.All(bad, changed => Assert.Null(r.Stage(history: changed).Value));
        StageHistory[] timing =
        [
            s with { Received = s.Received with { Original = "{}" } },
            s with { Checked = s.Checked with { Original = "{}" } },
            s with { Checked = s.Checked with { Event = At(26, Bank) } },
            s with { Received = s.Received with { Event = At(25, Resolver, 1001) } },
            s with { Checked = s.Checked with { Event = At(26, Resolver, 2001) } },
            s with { Commit = At(26, Resolver) },
            s with { Received = s.Received with { Event = At(50, Resolver) },
                Checked = s.Checked with { Event = At(51, Resolver) }, Commit = At(52, Resolver) }
        ];
        Assert.All(timing, changed => Assert.Null(r.Stage(timing: changed).Value));
        Assert.Equal(0, r.Signatures);
    }

    [Fact]
    public void ConservativeAnchorIsExclusiveButConfirmDoesNotShortenTheRecordingWindow()
    {
        using var r = new SyntheticRun();
        var stage = r.Timing;
        var sent = stage.Sent with { Event = At(48, Clock, 999) };
        var received = stage.Received with { Event = At(49, Resolver, 999) };
        var t = stage with { Sent = sent, Received = received,
            Checked = stage.Checked with { Event = At(50, Resolver) }, Commit = At(51, Resolver) };
        var saved = Assert.IsType<CheckedStage>(r.Stage(timing: t).Value);
        var original = r.Wrap(saved);
        var afterCutoff = original with {
            Signed = original.Signed with { Event = At(52, Clock) },
            Submitted = original.Submitted with { Event = At(53, Clock) }, Recorded = At(77, Resolver, 999) };
        Assert.Equal(T + 77, r.Submit(afterCutoff, saved).Value!.Closed);
        Assert.Null(r.Stage(timing: t with { Received = received with { Event = At(49, Resolver, 1000) } }).Value);
    }

    [Fact]
    public void KeyAndGrantWindowsCoverTheActualEventsIncludingKnownInvalidations()
    {
        using var r = new SyntheticRun();
        var p = r.Pins;
        static ChoiceKey End(ChoiceKey k, int s) => k with { Grant = k.Grant with { UntilMs = Ms(s) } };
        Assert.Null(r.Stage(pins: p with { Decision = End(p.Decision, 23) }).Value);
        Assert.Null(r.Stage(pins: p with { Receipt = End(p.Receipt, 27) }).Value);
        Assert.Null(r.Stage(pins: p with { Review = End(p.Review, 20) }).Value);
        Assert.Null(r.Stage(pins: p with { Proof = End(p.Proof, 18) }).Value);
        Assert.Null(r.Stage(pins: p with { Clock = p.Clock with {
            Grant = p.Clock.Grant with { InvalidFromMs = Ms(18) } } }).Value);
        Assert.Equal(0, r.Signatures);
        var saved = r.Stage().Value!;
        var f = r.Wrap(saved);
        Assert.Null(r.Submit(f, saved, pins: p with { Proof = End(p.Proof, 29) }).Value);
        Assert.Null(r.Submit(f, saved, pins: p with { Proof = End(p.Proof, 31) }).Value);
        Assert.Null(r.Submit(f, saved, pins: p with { Assignment = p.Assignment with { UntilMs = Ms(31) } }).Value);
    }

    [Fact]
    public void WrongReceiptSignerCannotMintACheckedFrame()
    {
        using var r = new SyntheticRun("receipt-key");
        Assert.Equal("E09", r.Stage().Error);
        Assert.Equal(1, r.Signatures);
    }

    [Theory]
    [InlineData("proof-key")]
    [InlineData("proof-typ")]
    [InlineData("stage-commit")]
    [InlineData("frame")]
    [InlineData("time")]
    [InlineData("audience")]
    [InlineData("binding")]
    [InlineData("dual-arm")]
    [InlineData("alternate-receipt")]
    public void FinalProducerSignatureAloneCannotEstablishTheCheckedResult(string fault)
    {
        using var r = new SyntheticRun();
        var saved = r.Stage().Value!;
        var final = r.Wrap(saved, fault);
        Assert.Equal("E06", r.Submit(final, saved).Error);
    }

    [Fact]
    public void FinalNeedsSavedCustodyAndOrderedSigningSubmissionAndDurableClose()
    {
        using var r = new SyntheticRun();
        var saved = r.Stage().Value!;
        var f = r.Wrap(saved);
        Assert.Null(r.Submit(f, null).Value);
        Assert.Null(r.Submit(f, saved with { Receipt = "other" }).Value);
        Assert.Null(r.Submit(f, saved with { StageCommit = Fresh() }).Value);
        Assert.Null(r.Submit(f, saved with { Frame = "{}" }).Value);
        Assert.Null(r.Submit(f, saved with { History = r.Timing with { ReceiptId = "other" } }).Value);
        Assert.Null(r.Submit(f with { Signed = f.Signed with { Event = At(26, Clock) } }, saved).Value);
        Assert.Null(r.Submit(f with { Signed = f.Signed with { Original = r.Wrap(saved).Signed.Original } }, saved).Value);
        Assert.Null(r.Submit(f with { Submitted = f.Submitted with { Event = At(28, Clock) } }, saved).Value);
        Assert.Null(r.Submit(f with { Recorded = At(31, Resolver, 1000) }, saved).Value);
        Assert.Null(r.Submit(f with { Recorded = At(78, Resolver) }, saved).Value);
        Assert.Equal(1, r.Signatures);
    }

    [Fact]
    public void ClosedBoundedEnvelopesAndDescriptorDispatchPrecedeProofWork()
    {
        using var r = new SyntheticRun();
        Assert.Null(r.Stage(body: new byte[65537]).Value);
        Assert.Null(r.Stage(body: Encoding.UTF8.GetBytes(r.Timing.Sent.Original + " ")).Value);
        var saved = r.Stage().Value!;
        var f = r.Wrap(saved);
        string wire = f.Submitted.Original;
        foreach (string bad in new[] { wire + "\n", wire.Replace("\"v\":1", "\"v\":1,\"v\":1"),
                     wire.Replace("\"proof\":\"", "\"proof\":\"="), wire.Replace("\"v\":1", "\"v\":1,\"x\":0") })
            Assert.Null(r.Submit(f, saved, body: Encoding.UTF8.GetBytes(bad)).Value);
        Assert.Null(r.Submit(f, saved, body: new byte[98305]).Value);
        Assert.Equal("E11", r.Submit(f, saved,
            body: Encoding.UTF8.GetBytes(wire.Replace("ohpp.lab-staged-choice", "other"))).Error);
    }
}
