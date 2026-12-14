using System.Text.Json;
using Bank.Domain.StrictLab;
using static Bank.Services.StrictLab.StrictLabCodec;

namespace Bank.Services.StrictLab;

internal sealed partial class Payment
{
    private static string NewId() => Guid.NewGuid().ToString("N");
    private static TypedRef Link(string tag, JsonElement row)
        => new(String(row, "id"), Commitment("ohpp.pc1.record." + tag, Json(row)));
    private static object Blob(string kind, byte[] bytes)
        => new { id = NewId(), digest = Commitment("ohpp.pc1." + kind, bytes), length = bytes.Length };
    private static JsonElement Wire(object value) => Parse(Json(value));

    private JsonElement Context(string phase)
    {
        var arrival = Get("arrival");
        var provider = held.ProviderOriginal!;
        var first = held.ProviderImports.Where(i => i.Sequence == provider.Sequence && i.Scope == held.Scope
            && i.AuthorityId == provider.AuthorityId && i.ResourceId == provider.ResourceId).MinBy(i => i.Order)!;
        var statuses = held.BankStatuses.Where(s => s.Scope == held.Scope && s.AuthorityId == held.Scope.BankId
            && s.Kind != "registration" && s.SourceOrder < fence.Order && s.Observed.HiMs <= fence.TickMs)
            .GroupBy(s => (s.Kind, s.ResourceId)).Select(g => g.MaxBy(s => s.Sequence)!)
            .Append(new(provider.AuthorityId, provider.Kind, provider.ResourceId, provider.Sequence, provider.State,
                provider.EffectiveAtMs, provider.ValidUntilMs, provider.Scope, provider.Observed, 1))
            .OrderBy(s => s.Kind, StringComparer.Ordinal).ThenBy(s => s.ResourceId, StringComparer.Ordinal)
            .Select(s => new { v = 1, s.Scope, s.AuthorityId, s.Kind, s.ResourceId, s.Sequence, s.State,
                effectiveAt = s.EffectiveAtMs, validUntil = s.ValidUntilMs, observed = new { s.Observed.SourceId, lo = s.Observed.LoMs, hi = s.Observed.HiMs } });
        var bankEvents = new Dictionary<string,object>
        {
            ["start"] = Clock(held.EnrollmentStartClock.LoMs), ["finish"] = Clock(held.EnrollmentFinishClock.LoMs),
            ["selection"] = Clock(selection.TickMs), ["intent"] = Clock(intent.TickMs), ["begin"] = Clock(Get("begin").Tick),
            ["confirm"] = Clock(Get("confirm").Tick), ["intake"] = Clock(arrival.Tick)
        };
        if (phase == "effect") bankEvents.Add("effect", Clock(fence.TickMs));
        var policy = new { floor = Parse(init.FloorCanonicalBytes), held.Limits, qualification = Parse(StrictLabShapes.QualificationJcs(held.Qualification)),
            held.MandateId, held.MandateRevision, mandateLimit = held.MandateLimitMinor, held.Floor.PolicyVersion };
        var trust = new { held.TrustSetId, descriptor = held.TrustDescriptor, held.EnrollmentRecord.ClockKeyId,
            bankAudience = held.Scope.BankOrigin, resolverAudience = held.Scope.ResolverOrigin, attesterId = run.Producer, policyId = run.AppraisalPolicyId };
        var status = new { observations = statuses, registrationImport = new { first.Clock.SourceId, lo = first.Clock.LoMs, hi = first.Clock.HiMs } };
        var time = new { bankEvents, resolverEvents = new { capabilities = Clock(Ms(5), Resolver), submit = Clock(Ms(10), Resolver),
            receipt = Clock(Ms(25), Resolver), check = Clock(Ms(26), Resolver) } };
        var account = new { operationId = Op, requestId = Request, revision = 1, destinationRevision = held.CurrentDestinationRevision,
            held.MandateRevision, available = ledger.Balance, ledger.Currency };
        var context = new { v = 1, id = NewId(), held.Scope, phase, attempt, init.FloorDigest,
            policySnapshot = Blob("context.policy", Json(policy)), trustSnapshot = Blob("context.trust", Json(trust)),
            statusSnapshot = Blob("context.status", Json(status)), timeSnapshot = Blob("context.time", Json(time)),
            ledgerSnapshot = Blob("context.ledger", Json(account)) };
        return Wire(new { context, policy, trust, status, time, ledger = account });
    }

    private void MatchIntake(byte[] body)
    {
        var read = Get("read");
        var auth = Parse(read.Record);
        var frame = DecodeB64(String(Parse(body), "frame"));
        Require(frame is { Length: > 0 and <= 32768 } && String(auth, "relay") == run.Relay
            && String(auth, "frameDigest") == Commitment("ohpp.lab.1.frame", frame));
        Same(body, new { v = 1, appraisalDigest = Commitment("ohpp.lab.1.intake-appraisal", read.Record), frame = B64(frame) });
        var archived = Parse(read.Archive).GetProperty("history").GetProperty("Frame").GetProperty("Bytes").GetBytesFromBase64();
        Require(archived.AsSpan().SequenceEqual(frame));
    }

    private StrictLabResult Intake(string phase, byte[] body)
    {
        MatchIntake(body);
        Require(ledger.Counter == 0 && Get("read").Tick == Ms(35));
        var evidence = Parse(history.Frame!.Bytes).GetProperty("evidence");
        var evidenceDigest = Commitment("ohpp.pc1.evidence", Json(evidence));
        var arrival = Find("arrival");
        if (phase == "arrival")
        {
            if (arrival != null)
            {
                Require(String(Parse(arrival.Record), "body") == B64(body));
                return new(StrictLabOutcome.RecoveredOriginal);
            }
            Require(fence.TickMs == Ms(36) && fence.TickMs - history.Checked!.At.LoMs < 60000);
            var first = new { v = 1, id = NewId(), held.Scope, operationId = Op, requestId = Request, revision = 1,
                evidenceDigest, kind = "first-arrival", clock = Clock(fence.TickMs), fence.Order, relayId = run.Relay };
            Save("arrival", new { first, body = B64(body) });
            return new(StrictLabOutcome.Committed);
        }
        Require(arrival != null && arrival.Tick == Ms(36) && fence.TickMs == Ms(37)
            && String(Parse(arrival.Record), "body") == B64(body));
        Need("intake", run.Relay, false, arrival.Tick);
        var snapshots = Context("intake");
        var replay = Wire(new { v = 1, id = NewId(), held.Scope, enrollment = Enrollment, operationId = Op, requestId = Request,
            revision = 1, assertionDigest = Commitment("ohpp.lab.1.choice", history.Choice!.Bytes), evidenceDigest,
            priorCounter = 0, acceptedCounter = 1, intake = Clock(arrival.Tick), fence.Order,
            context = Link("context", snapshots.GetProperty("context")) });
        var acceptance = new { v = 1, id = NewId(), held.Scope, operationId = Op, requestId = Request, revision = 1, evidenceDigest,
            kind = "acceptance", clock = Clock(fence.TickMs), fence.Order,
            arrival = Link("first-arrival", Parse(arrival.Record).GetProperty("first")), replay = Link("replay", replay) };
        Save("acceptance", new { acceptance, replay, snapshots });
        return new(StrictLabOutcome.Committed, AcceptanceId: acceptance.id, Status: "accepted");
    }

    private JsonElement CheckedReplay()
    {
        var arrival = Get("arrival");
        var accepted = Get("acceptance");
        var row = Parse(accepted.Record);
        var replay = row.GetProperty("replay");
        var evt = row.GetProperty("acceptance");
        Require(ledger.Counter == 1 && arrival.Tick == Ms(36) && accepted.Tick == Ms(37)
            && Get("read").Order < arrival.Order && arrival.Order < accepted.Order && accepted.Order <= fence.Order
            && replay.GetProperty("order").GetInt64() == accepted.Order && replay.GetProperty("acceptedCounter").GetInt64() == 1
            && evt.GetProperty("order").GetInt64() == accepted.Order && String(evt,"operationId") == Op && String(evt,"requestId") == Request);
        Same(Json(evt.GetProperty("arrival")), Link("first-arrival", Parse(arrival.Record).GetProperty("first")));
        Same(Json(evt.GetProperty("replay")), Link("replay", replay));
        Same(Json(replay.GetProperty("context")), Link("context", row.GetProperty("snapshots").GetProperty("context")));
        return replay;
    }

    private StrictLabResult RecoverAcceptance(byte[] body)
    {
        MatchIntake(body);
        Require(String(Record("arrival"), "body") == B64(body));
        CheckedReplay();
        return new(StrictLabOutcome.RecoveredOriginal, Status: "accepted",
            AcceptanceId: String(Record("acceptance").GetProperty("acceptance"), "id"));
    }

    private static void CheckCommand(byte[] body)
    {
        var commandId = String(Parse(body), "commandId");
        Require(IsId(commandId));
        Same(body, new { v = 1, commandId });
    }

    private Dictionary<string,object> OutcomeFields(string status, long tick, long order, string transitionId, string receiptId)
        => new()
        {
            ["v"] = 1, ["scope"] = held.Scope, ["operationId"] = Op, ["revision"] = 1,
            ["initiationDigest"] = init.InitiationDigest, ["transitionId"] = transitionId, ["receiptId"] = receiptId,
            ["order"] = order, ["effectiveAt"] = tick / 1000, ["effective"] = Clock(tick), ["outcome"] = status
        };

    private static void AddPosted(Dictionary<string,object> fields, string request, string posting, JsonElement evidenceRecord)
    {
        fields.Add("requestId", request);
        fields.Add("postingId", posting);
        fields.Add("currency", "GBP");
        fields.Add("total", 1234);
        foreach (var kind in new[] { "intent", "decision", "receipt" })
            fields.Add(kind + "Digest", String(evidenceRecord.GetProperty(kind), "digest"));
        fields.Add("evidenceRecordDigest", Commitment("ohpp.pc1.evidence-record", Json(evidenceRecord)));
    }

    private StrictLabResult Finish(string action, byte[] command, IStrictLabSigner? signer)
    {
        Require(ledger.Balance == 10000 && ledger.PostingId == null && ledger.DedupeId == null && ledger.ChallengeLive
            && Grant(held, OutcomeType, run.Outcome.Kid, Op, fence.TickMs, false, fence.TickMs) != null);
        var status = action switch { "post" => "posted", "cancel" => "cancelled", _ => "closed-no-effect" };
        var transitionId = NewId();
        var fields = OutcomeFields(status, fence.TickMs, fence.Order, transitionId, NewId());
        var row = new Dictionary<string,object> { ["status"] = status, ["dedupeId"] = init.EffectDedupeId };
        if (action != "post")
        {
            fields.Add("reason", action == "cancel" ? "authorized-cancel" : "reconciled-no-effect");
            row.Add("command", B64(command));
        }
        else
        {
            Require(fence.TickMs == Ms(38) && fence.TickMs - Get("arrival").Tick < 60000);
            Need("intake", run.Relay, false, Ms(36));
            var replay = CheckedReplay();
            MatchIntake(DecodeB64(String(Record("arrival"), "body"))!);
            var snapshots = Context("effect");
            var postingId = NewId();
            var intake = Link("replay", replay);
            var authorization = Wire(new { v = 1, id = NewId(), held.Scope, operationId = Op, requestId = Request, transitionId,
                postingId, revision = 1, fence.Order, intake, context = Link("context", snapshots.GetProperty("context")), effective = Clock(fence.TickMs) });
            var evidence = Parse(history.Frame!.Bytes).GetProperty("evidence");
            Require(Commitment("ohpp.pc1.evidence", Json(evidence)) == String(replay, "evidenceDigest"));
            var evidenceRecord = Wire(new { v = 1, id = NewId(), held.Scope, attempt, enrollment = Enrollment, intake,
                authorization = Link("authorization", authorization), intent = Blob("intent", Bytes(intent.IntentToken)),
                decision = Blob("decision", history.Decision!.Bytes), receipt = Blob("receipt", Bytes(String(evidence, "receipt"))),
                manifest = Blob("manifest", Json(evidence.GetProperty("manifest"))), evidence = Blob("evidence", Json(evidence)) });
            AddPosted(fields, Request, postingId, evidenceRecord);
            row.Add("postingId", postingId);
            row.Add("snapshots", snapshots);
            row.Add("authorization", authorization);
            row.Add("evidenceRecord", evidenceRecord);
        }
        var token = Sign(signer, run.Outcome, OutcomeType, Json(fields));
        row.Add("token", token);
        Save("terminal", row);
        return new(StrictLabOutcome.Committed, token, status);
    }

    private StrictLabResult RecoverOutcome()
    {
        var entry = Get("terminal");
        var row = Parse(entry.Record);
        var status = String(row, "status");
        var token = String(row, "token");
        var claims = SignedPayload(token, run.Outcome, OutcomeType);
        Require(!ledger.ChallengeLive && ledger.Terminal == status && ledger.DedupeId == init.EffectDedupeId
            && String(row, "dedupeId") == ledger.DedupeId && ledger.Entries.Last() == entry);
        var fields = OutcomeFields(status, entry.Tick, entry.Order, String(claims, "transitionId"), String(claims, "receiptId"));
        if (status == "posted")
        {
            Require(ledger.Balance == 8766 && ledger.PostingId == String(row, "postingId") && entry.Tick == Ms(38));
            var evidence = row.GetProperty("evidenceRecord");
            Same(Json(evidence.GetProperty("intake")), Link("replay", CheckedReplay()));
            Same(Json(evidence.GetProperty("authorization")), Link("authorization", row.GetProperty("authorization")));
            AddPosted(fields, Request, ledger.PostingId, evidence);
        }
        else
        {
            Require(status is "cancelled" or "closed-no-effect" && ledger.Balance == 10000 && ledger.PostingId == null);
            fields.Add("reason", status == "cancelled" ? "authorized-cancel" : "reconciled-no-effect");
        }
        Same(Json(claims), fields);
        return new(StrictLabOutcome.RecoveredOriginal, token, status);
    }
}
