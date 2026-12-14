using Bank.Domain.PhoneReview;
using static Bank.Services.PhoneReview.PhoneWire;

namespace Bank.Services.PhoneReview;

internal sealed partial class PhoneCommand
{
    private object Attempt(PhoneAttempt pending, PhoneAdmission admission)
    {
        var issuedAt = pending.Issued.Clock.Lo / 1000;
        return new { Scope, selection = Selection, enrollment = Enrollment(admission.PaymentPoint),
            pending.OperationId, pending.RequestId, pending.Revision, pending.Challenge,
            issuedAt, expiresAt = checked(issuedAt + 300) };
    }

    private void CheckPending(PhoneAttempt a, PhoneAdmission admission, PhoneClock began)
    {
        Check(a.RequestId == tx.Channel.Resource, "not-found");
        Check(a.State == "pending", "not-current");
        Check(Id(a.OperationId) && Id(a.RequestId) && a.Revision is > 0 and <= Max
            && a.Enrollment == Reference("enrollment", Mandate.RecordId, admission.Record));
        D32(a.DiscoveryNonce);
        D32(a.Challenge);
        Check(a.DiscoveryNonce != a.Challenge && a.Challenge != State.Start!.Challenge
            && a.DiscoveryNonce != State.Start.Challenge);
        var terms = a.Instruction;
        Check(terms is { Action: "transfer", Execution: "now-once", Currency: "GBP", Amount: > 0 and <= 1234,
            Fee: 0, DestinationRevision: > 0 and <= Max } && terms.Amount == terms.Total
            && Text(terms.RequesterLabel) && Text(terms.BeneficiaryLabel)
            && Id(terms.SourceId) && Id(terms.DestinationId) && Id(terms.Reference));
        var storage = a.Storage;
        Check(Id(storage.Authentication.Id) && !string.IsNullOrEmpty(storage.Request.Id)
            && storage.Request.Method == "POST" && storage.Request.Target == Scope.ResolverOrigin + Root + "/requests");
        D32(storage.Authentication.Digest);
        Equal(storage.Request.Body, new { v = 1, a.Intent, a.Capabilities }, "unavailable");
        Equal(storage.Response, new { v = 1, a.RequestId, status = "stored", a.Stored }, "unavailable");
        Clock(a.CapabilitiesIssued, Profile.ResolverClockId);
        Clock(a.Stored, Profile.ResolverClockId);
        Before(admission.Admitted, a.Selected);
        Before(a.Selected, a.Issued);
        Before(a.Issued, Event);
        Check(admission.Admitted.Clock.Hi <= a.CapabilitiesIssued.Lo && a.CapabilitiesIssued.Hi <= a.Selected.Clock.Lo
            && a.Issued.Clock.Hi <= a.Stored.Lo && a.Stored.Hi <= began.Lo);
        var caps = Profile.Capability;
        var capTime = a.CapabilitiesIssued.Lo / 1000;
        var capEnd = checked(capTime + 60);
        foreach (var at in new[] { a.CapabilitiesIssued, a.Selected.Clock, a.Issued.Clock, a.Stored, began })
        {
            Within(at, capTime * 1000, checked(capEnd * 1000));
            Check(Covers(caps.Validity, at));
        }
        var cap = Verify(a.Capabilities, caps.Kid, caps.Point, "capabilities");
        Equal(Json(cap), new { v = 1, Scope, a.DiscoveryNonce, issuedAt = capTime, expiresAt = capEnd,
            offers = new[] { new { selection = Selection, enrollment = Enrollment(admission.PaymentPoint) } } });
        var intent = Profile.Intent;
        var issued = a.Issued.Clock.Lo / 1000 * 1000;
        foreach (var at in new[] { a.Issued.Clock, a.Stored, began, tx.Channel.Received, Now })
        {
            Within(at, issued, checked(issued + 300000));
            Check(Covers(intent.Validity, at));
        }
        var payload = Verify(a.Intent, intent.Kid, intent.Point, "intent");
        Equal(Json(payload), new { v = 1, attempt = Attempt(a, admission), terms,
            capabilitiesDigest = C("capabilities", a.Capabilities), Q.FloorDigest });
    }

    private static long Expires(PhoneAttempt attempt, PhoneEvent issued, bool confirm)
    {
        var deadline = checked(attempt.Issued.Clock.Lo / 1000 * 1000 + 300000);
        return confirm ? Math.Min(deadline, checked(issued.Clock.Hi + 30000)) : deadline;
    }

    private object ReviewPayload(PhoneAttempt a, PhoneAdmission admission, string phase,
        string sessionNonce, string callNonce, PhoneEvent issued)
    {
        var fields = new Dictionary<string,object>
        {
            ["v"] = 1, ["phase"] = phase, ["attempt"] = Attempt(a, admission), ["intentDigest"] = C("intent", a.Intent),
            ["floorDigest"] = Q.FloorDigest, ["enrollmentRecord"] = a.Enrollment, ["qualification"] = Q.Original,
            ["attesterId"] = Mandate.Attester, ["sessionNonce"] = sessionNonce, ["callNonce"] = callNonce,
            ["issued"] = issued.Clock, ["expiresAt"] = Expires(a, issued, phase == "confirm")
        };
        if (phase == "confirm") fields.Add("beginDigest", C(ReviewType, State.Begin!.Token));
        return fields;
    }

    private void ValidateGrant(PhoneGrant grant, PhoneAttempt a, PhoneAdmission admission, string phase, bool notice = false)
    {
        var begin = phase == "begin";
        Before(begin ? a.Issued : State.Begin!.Issued, grant.Issued);
        Before(grant.Issued, Event);
        Check(grant.Intent == a.Intent && grant.Capabilities == a.Capabilities && Covers(Profile.Review.Validity, grant.Issued.Clock));
        D32(grant.SessionNonce);
        D32(grant.CallNonce);
        Check(grant.Exchange.Target == Scope.BankOrigin + Root + "/attempts/" + a.RequestId + "/review/" + phase
            && grant.Exchange.Method == "POST");
        var intentDigest = C("intent", a.Intent);
        if (begin)
        {
            Check(grant.SessionNonce == grant.CallNonce);
            Equal(grant.Exchange.Body, new { v = 1, intentDigest, grant.SessionNonce }, "unavailable");
        }
        else
        {
            Check(grant.SessionNonce == State.Begin!.SessionNonce && grant.CallNonce != grant.SessionNonce);
            Equal(grant.Exchange.Body, new { v = 1, intentDigest, grant.SessionNonce, grant.CallNonce,
                beginDigest = C(ReviewType, State.Begin.Token) }, "unavailable");
        }
        var original = Verify(grant.Token, Profile.Review.Kid, Profile.Review.Point, ReviewType);
        Equal(Json(original), ReviewPayload(a, admission, phase, grant.SessionNonce, grant.CallNonce, grant.Issued), "unavailable");
        if (!notice) Check(Now.Hi < Expires(a, grant.Issued, !begin), "not-current");
    }

    private PhoneReply Abandon()
    {
        var attempt = tx.Attempt;
        Check(attempt != null && attempt.RequestId == tx.Channel.Resource, "not-found");
        var begin = State.Begin;
        Check(begin != null && State.Admission != null && attempt.State == "pending", "not-current");
        ValidateAdmission(CheckStart(), State.Admission);
        Check(attempt.Enrollment == Reference("enrollment", Mandate.RecordId, State.Admission.Record));
        ValidateGrant(begin, attempt, State.Admission, "begin", notice: true);
        var body = Parse(request.Body);
        var cause = Field(body, "cause");
        Check(cause is "declined" or "back" or "prompt-cancel" or "interrupted" or "failed" or "expired", "invalid");
        Equal(request.Body, new { v = 1, cause, begin.SessionNonce });
        if (State.Notice is { } prior)
        {
            Before(begin.Issued, prior.Recorded);
            Before(prior.Recorded, Event);
            Check(SameRequest(prior.Exchange, request), "conflict");
        }
        else Next = State with
        {
            Stage = State.Confirm == null ? PhoneStage.AbandonedAfterBegin : PhoneStage.AbandonedAfterConfirm,
            Notice = new(request, Event)
        };
        return new(null, Json(new { v = 1, attempt.RequestId, status = "notice-recorded" }), request);
    }

    private PhoneReply Review(string phase)
    {
        var a = tx.Attempt ?? throw new PhoneRefusal("not-found");
        Check(a.RequestId == tx.Channel.Resource, "not-found");
        Check(State.Notice == null, "not-current");
        Core();
        Standing("enrollment", Mandate.RecordId);
        Standing("review", a.RequestId);
        Check(Covers(Profile.Review.Validity, Now));
        var admission = State.Admission ?? throw new PhoneRefusal("not-current");
        ValidateAdmission(CheckStart(), admission);
        CheckPending(a, admission, State.Begin?.Issued.Clock ?? Now);
        var begin = phase == "begin";
        var prior = begin ? State.Begin : State.Confirm;
        if (State.Begin != null) ValidateGrant(State.Begin, a, admission, "begin");
        if (!begin) Check(State.Begin != null, "not-current");
        var body = Parse(request.Body);
        var sessionNonce = Field(body, "sessionNonce");
        var callNonce = begin ? sessionNonce : Field(body, "callNonce");
        D32(sessionNonce);
        D32(callNonce);
        Check(new[] { callNonce, sessionNonce }.All(n =>
            n != a.Challenge && n != a.DiscoveryNonce && n != State.Start!.Challenge), "invalid");
        var intentDigest = C("intent", a.Intent);
        if (begin) Equal(request.Body, new { v = 1, intentDigest, sessionNonce });
        else
        {
            Check(sessionNonce == State.Begin!.SessionNonce && callNonce != sessionNonce, "conflict");
            Equal(request.Body, new { v = 1, intentDigest, sessionNonce, callNonce, beginDigest = C(ReviewType, State.Begin.Token) });
        }
        if (prior != null)
        {
            Check(SameRequest(prior.Exchange, request), "conflict");
            if (!begin) ValidateGrant(prior, a, admission, "confirm");
            return Reply("review", prior.Token, ReviewType);
        }
        var payload = ReviewPayload(a, admission, phase, sessionNonce, callNonce, Event);
        var token = Issue(tx, Profile.Review, ReviewType, payload);
        var grant = new PhoneGrant(request, Event, token, sessionNonce, callNonce, a.Intent, a.Capabilities);
        Next = begin ? State with { Stage = PhoneStage.Reviewing, Begin = grant }
                     : State with { Stage = PhoneStage.Confirmed, Confirm = grant };
        return Reply("review", token, ReviewType);
    }
}
