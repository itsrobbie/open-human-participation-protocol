using System.Text.Json;
using Bank.Domain.StrictLab;
using OHPP.Protocol.Strict;
using OHPP.Protocol.StrictCrypto;
using static Bank.Services.StrictLab.StrictLabCodec;

namespace Bank.Services.StrictLab;

internal sealed partial class Payment
{
    private const string Profile = "ohpp.lab-scripted-choice", Method = "ohpp.lab-staged-choice";
    private static readonly object Descriptor = new { id = Method, version = 1 };
    private object Reference => new { requester = held.Scope.BankId, resolver = held.Scope.ResolverId,
        origin = held.Scope.ResolverOrigin, scope = held.Scope.TenantId, target = held.Scope.BankId,
        generation = 1, operation = run.Operation, attempt = run.Attempt };
    private string commit = "", binding = "";
    private byte[] bindingBytes = [];
    private string AttemptDigest => Commitment("ohpp.lab.1.attempt", Json(attempt));

    private StrictLabGrant Need(string purpose, string principal, bool resolver = false, long? original = null)
        => Grant(held, purpose, principal, Request, fence.TickMs, resolver, original)
            ?? throw new InvalidDataException();

    private static void Event(StrictLabStamp? stamp, string source, long second, long predecessor)
    {
        Require(stamp != null && stamp.At == new StrictLabClock(source, Ms(second), Ms(second))
            && stamp.Order > predecessor && stamp.Bytes.Length > 0);
    }

    private byte[] Authenticate(StrictLabExchange exchange, string route, int sent, int signed, int received)
    {
        var req = exchange.Request;
        var res = exchange.Response;
        Require(req.Created == T + sent && req.Expires == req.Created + 30 && res.Created == T + signed
            && res.Status == 200 && res.Expires == req.Expires && exchange.Received == new StrictLabClock(Bank, Ms(received), Ms(received))
            && exchange.Received.HiMs <= fence.TickMs);
        var local = Need("request-signature", run.RequestKid, false, Ms(sent));
        var remote = Need("response-signature", run.ResponseKid, true, Ms(signed));
        Require(Ms(received) < remote.OriginalHiMs);
        var original = StrictTransportAuth.RecordLocallySentRequest(req, new(run.RequestKid, run.RequestPublic,
            local.OriginalLoMs / 1000, local.OriginalHiMs / 1000), held.Scope.ResolverOrigin + "/ohpp/strict/1/" + route);
        var reply = StrictTransportAuth.VerifyResponseForRequest(original, res, new(run.ResponseKid, run.ResponsePublic,
            "response-signature", T + received, remote.OriginalLoMs / 1000, remote.OriginalHiMs / 1000, WriteIntents.Response));
        Require(reply.Status == StrictAuthStatus.Verified && StrictCanonicalJson.TryIntake(reply.VerifiedBody, out _));
        Require(StrictCanonicalJson.TryIntake(original.VerifiedBody, out var message));
        Require(route switch
        {
            "offer" => StrictInboundParser.ParseOffer(message!).Ok,
            "open" => StrictInboundParser.ParseOpen(message!).Ok,
            "read" => StrictInboundParser.ParseRead(message!).Ok,
            _ => false
        });
        return reply.DetachedBodyCopy();
    }

    private void BindOpen()
    {
        Need("offer-open", run.Requester, true, Ms(11));
        Need("offer-open", run.Requester, true, Ms(13));
        Require(IsNonce(held.ExpectedDiscoveryNonce) &&
            new[] { run.Operation, run.Attempt, held.ExpectedChallenge, held.ExpectedDiscoveryNonce }.Distinct().Count() == 4);
        if (Find("begin") is { } saved)
        {
            var archive = Parse(saved.Archive);
            var original = archive.GetProperty("history");
            Require(archive.GetProperty("run").GetRawText() == JsonSerializer.Serialize(run)
                && original.GetProperty("Offer").GetRawText() == JsonSerializer.Serialize(history.Offer)
                && original.GetProperty("Open").GetRawText() == JsonSerializer.Serialize(history.Open)
                && original.GetProperty("Begin").GetRawText() == JsonSerializer.Serialize(history.Begin));
        }
        Event(history.Stored, Resolver, 10, intent.Order);
        Require(history.Stored.Bytes.AsSpan().SequenceEqual(Bytes(intent.IntentToken)) && history.Stored.Order < fence.Order
            && run.Operation != run.Attempt && history.Offer.Request.ExchangeId != history.Open.Request.ExchangeId);
        var offer = Authenticate(history.Offer, "offer", 11, 11, 11);
        var open = Authenticate(history.Open, "open", 13, 13, 13);
        var operation = new { id = run.Operation, requester = held.Scope.BankId, resolver = held.Scope.ResolverId,
            origin = held.Scope.ResolverOrigin, scope = held.Scope.TenantId, target = held.Scope.BankId, generation = 1,
            created = T + 8, deadline = T + 78, actionType = new { id = "ohpp.lab-bank-intent", version = 1 },
            action = Digest("ohpp.strict.1.action", intent.IntentToken), policy = new { id = held.Floor.PolicyId, version = 1 },
            profile = new { id = Profile, version = 1 }, methods = new[] { Descriptor }, claims = new[] { "decision-bound" } };
        Same(history.Offer.Request.Body, new { v = 1, operation, attempt = run.Attempt });
        commit = Commitment("ohpp.strict.1.operation", Json(operation));
        Same(offer, new { v = 1, @ref = Reference, commit, issued = T + 11, until = T + 71, methods = new[] { Descriptor } });
        var offerDigest = Commitment("ohpp.strict.1.offer", offer);
        Same(history.Open.Request.Body, new { v = 1, operation, attempt = run.Attempt, offer = offerDigest,
            method = Descriptor, action = B64(Bytes(intent.IntentToken)) });
        bindingBytes = Json(new { v = 1, @ref = Reference, commit, offer = offerDigest,
            open = Commitment("ohpp.strict.1.open", history.Open.Request.Body), method = Descriptor, opened = T + 13, until = T + 78 });
        binding = Commitment("ohpp.strict.1.binding", bindingBytes);
        Same(open, new { v = 1, @ref = Reference, commit, binding, method = Descriptor, opened = T + 13, until = T + 78, state = "pending" });
    }

    private byte[] ReviewPayload(string phase, byte[] body)
    {
        var begin = phase == "begin";
        var anchor = (begin ? history.Begin : history.Confirm) ?? throw new InvalidDataException();
        Event(anchor, Choice, begin ? 14 : 19, begin ? history.Stored.Order : history.Choice!.Order);
        Require(anchor.Bytes.AsSpan().SequenceEqual(body) && anchor.Order < fence.Order && body.Length <= 4096);
        var sessionNonce = String(Parse(history.Begin!.Bytes), "sessionNonce");
        Require(IsNonce(sessionNonce) && sessionNonce != held.ExpectedChallenge && sessionNonce != held.ExpectedDiscoveryNonce);
        var fields = new Dictionary<string,object>
        {
            ["v"] = 1, ["phase"] = phase, ["attempt"] = attempt, ["intentDigest"] = intent.IntentDigest,
            ["floorDigest"] = init.FloorDigest, ["enrollmentRecord"] = Enrollment,
            ["qualification"] = held.EnrollmentRecord.Qualification, ["attesterId"] = run.Producer,
            ["sessionNonce"] = sessionNonce, ["callNonce"] = sessionNonce,
            ["issued"] = Clock(Ms(begin ? 15 : 20)), ["expiresAt"] = Ms(begin ? 308 : 50)
        };
        if (begin) Same(body, new { v = 1, intentDigest = intent.IntentDigest, sessionNonce });
        else
        {
            var callNonce = String(Parse(body), "callNonce");
            Require(IsNonce(callNonce) && callNonce != sessionNonce && callNonce != held.ExpectedChallenge && callNonce != held.ExpectedDiscoveryNonce);
            var beginDigest = Digest(ReviewType, OriginalReview("begin"));
            Same(body, new { v = 1, intentDigest = intent.IntentDigest, sessionNonce, callNonce, beginDigest });
            fields["callNonce"] = callNonce;
            fields["beginDigest"] = beginDigest;
        }
        return Json(fields);
    }

    private string OriginalReview(string phase)
    {
        var entry = Get(phase);
        var row = Parse(entry.Record);
        var token = String(row, "token");
        var anchor = phase == "begin" ? history.Begin! : history.Confirm!;
        Require(entry.Tick == Ms(phase == "begin" ? 15 : 20) && entry.Order > anchor.Order && entry.Order <= fence.Order
            && String(row, "binding") == binding && String(row, "body") == B64(anchor.Bytes));
        Need(ReviewType, run.Review.Kid, false, entry.Tick);
        Require(Json(SignedPayload(token, run.Review, ReviewType)).AsSpan().SequenceEqual(ReviewPayload(phase, anchor.Bytes)));
        return token;
    }

    private StrictLabResult IssueReview(string phase, byte[] body, IStrictLabSigner? signer)
    {
        var begin = phase == "begin";
        Require(history.State == "pending" && history.SessionActive && fence.TickMs < Ms(begin ? 78 : 50));
        if (begin)
            Require(fence.TickMs < Ms(65) && StrictLabCeremony.HasScopedGrant(held, "ohpp.pc1.capabilities",
                held.CapabilityKid, "capabilities", Now, Ms(5)));
        else CheckChoice("approve");
        if (Find(phase) != null)
        {
            if (B64(body) != String(Record(phase), "body")) return new(StrictLabOutcome.Conflict);
            return new(StrictLabOutcome.RecoveredOriginal, OriginalReview(phase));
        }
        Require(fence.TickMs == Ms(begin ? 15 : 20));
        Need(ReviewType, run.Review.Kid, false, fence.TickMs);
        var token = Sign(signer, run.Review, ReviewType, ReviewPayload(phase, body));
        Save(phase, new { binding, body = B64(body), token });
        return new(StrictLabOutcome.Committed, token);
    }

    private string CheckChoice(string decision)
    {
        var begin = OriginalReview("begin");
        Event(history.ReviewEnabled, Choice, 16, Get("begin").Order);
        Require(history.ReviewEnabled!.Bytes.AsSpan().SequenceEqual(Bytes(begin)));
        Event(history.Choice, Choice, 18, history.ReviewEnabled.Order);
        Need("assignment", run.Producer, true, Ms(18));
        Require(history.Choice!.Order < fence.Order);
        Need("choice", run.Choice.Kid, false, Ms(18));
        var grant = Need("producer-proof", run.Proof.Kid, true, Ms(18));
        var token = Text(history.Choice.Bytes);
        var payload = SignedPayload(token, run.Choice, "ohpp.lab.choice.v1");
        Same(Json(payload), new { v = 1, @ref = Reference, binding, attemptDigest = AttemptDigest,
            intentDigest = intent.IntentDigest, beginDigest = Digest(ReviewType, begin), decision,
            at = Clock(Ms(18), Choice), order = history.Choice.Order, grantRevision = grant.Order, counter = 1, aud = held.Scope.BankId });
        return token;
    }

    private StrictLabResult Projection()
    {
        Require(history.State is "pending" or "recorded" && fence.TickMs < Ms(78));
        CheckChoice("approve");
        return new(StrictLabOutcome.RecoveredOriginal, Body: Json(new { v = 1, requestId = Request, intent = intent.IntentToken,
            capabilities = Text(selection.CapabilitiesOriginalBytes), floor = Parse(init.FloorCanonicalBytes),
            enrollment = Parse(StrictLabShapes.EnrollmentRecordJcs(held.EnrollmentRecord)),
            qualification = Parse(StrictLabShapes.QualificationJcs(held.Qualification)), begin = OriginalReview("begin"),
            confirm = OriginalReview("confirm"), intentIssued = Clock(intent.TickMs), status = ledger.Counter == 1 ? "accepted" : "pending" }));
    }
}
