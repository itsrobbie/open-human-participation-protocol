using System.Security.Cryptography;
using System.Text.Json;
using OHPP.Protocol.Strict;
using static OHPP.Lab.PostgreSql.ScriptedChoice.ChoiceWire;

namespace OHPP.Lab.PostgreSql.ScriptedChoice;

/// <summary>One admitted synthetic run. Supply a fresh, authenticated snapshot for each
/// fenced transition. This class has no route, storage or monetary authority.</summary>
public sealed partial class ScriptedChoiceMethod(ChoicePins pins, ActionHistory action)
{
    private const string Bank = "lab-clock-bank", Resolver = "lab-clock-resolver", Clock = "lab-clock-choice";
    private const string Method = "ohpp.lab-staged-choice", Qualification = "lab-script-1";
    private const string IntentType = "ohpp.pc1.intent", CapType = "ohpp.pc1.capabilities";
    private const long Max = StrictCanonicalJson.MaxInteger;

    private static readonly object Scope = new { bankId = "lab-bank", bankOrigin = "https://lab-bank.invalid",
        environment = "demo-isolated", registrationId = "lab-registration", resolverId = "lab-resolver",
        resolverOrigin = "https://lab-resolver.invalid", subjectId = "lab-subject", tenantId = "lab-tenant" };
    private static readonly object Selection = new { decisionBinding = "lab-jws-1", evidenceClass = "scripted-choice",
        method = Method, methodVersion = 1, options = new { qualificationId = Qualification },
        profile = "lab-bank-transfer", profileVersion = 1, suite = "jcs-es256-1", templateVersion = 1, termsVersion = 1 };
    private static readonly object Terms = new { action = "transfer", amount = 1234, beneficiaryLabel = "Lab Supplier",
        currency = "GBP", destinationId = "lab-destination", destinationRevision = 1, execution = "now-once",
        fee = 0, reference = "lab-transfer", requesterLabel = "Lab Bank", sourceId = "lab-source", total = 1234 };
    private static readonly object Descriptor = new { id = Method, version = 1 };
    private object Reference => OpenedAttempt.WireRef(pins.Reference);

    private static object Time(ChoiceEvent e) => new { hi = e.Hi, lo = e.Lo, sourceId = e.SourceId };
    private static long Second(ChoiceEvent e)
    {
        Require(e.Lo / 1000 == e.Hi / 1000);
        return e.Lo / 1000;
    }

    private static void Check(ChoiceEvent e, string source, ChoiceEvent? after = null)
    {
        Require(e.SourceId == source && e.Order is > 0 and <= Max && e.Lo >= 0 && e.Hi >= e.Lo &&
            e.Hi <= Max && e.Hi - e.Lo <= 2000 && (after == null || after.Order < e.Order && after.Hi <= e.Lo));
    }

    private static void Covers(ChoiceGrant grant, params ChoiceEvent[] events)
    {
        Require(grant.Revision is > 0 and <= Max && grant.FromMs >= 0 && grant.UntilMs <= Max &&
            grant.InvalidFromMs is null or (>= 0 and <= Max));
        foreach (var e in events)
            Require(e.Lo >= grant.FromMs && e.Hi < grant.UntilMs && e.Hi < (grant.InvalidFromMs ?? Max));
    }

    private void CheckInventory()
    {
        var r = pins.Reference;
        Require(r is { Requester: "lab-bank", Resolver: "lab-resolver", Scope: "lab-tenant", Target: "lab-bank",
            Origin: "https://lab-resolver.invalid", Generation: 1 } && pins.Producer.Revision == pins.Assignment.Revision);
        Id(pins.Producer.Principal);
        Id(pins.AppraisalPolicyId);
        Id(pins.OperationId);
        Id(pins.RequestId);
        Id(pins.EnrollmentId);
        Require(pins.Epoch is > 0 and <= Max && pins.RequestId != pins.OperationId);
        string[] distinct = [r.Operation, r.Attempt, pins.Challenge, pins.DiscoveryNonce];
        foreach (var value in distinct) Decode(value, 32);
        Require(distinct.Distinct().Count() == distinct.Length);
        Decode(pins.ScriptDigest, 32);
        ChoiceKey[] keys = [pins.Capabilities, pins.Intent, pins.Review, pins.Clock, pins.Decision, pins.Receipt, pins.Proof];
        Require(keys.Select(k => Id(k.Kid)).Distinct().Count() == keys.Length &&
            keys.Select(k => k.Point).Distinct().Count() == keys.Length);
        foreach (var key in keys)
        {
            using var validated = PublicKey(key);
        }
    }

    private sealed record Context(object Attempt, string AttemptDigest, string IntentDigest, string FloorDigest,
        object EnrollmentRef, object QualificationRef, long Expires, long CapExpires);

    private Context CheckAction()
    {
        CheckInventory();
        var admission = action.Admitted;
        var caps = action.Capabilities;
        var intent = action.Intent;
        Check(admission, Bank);
        Check(caps.Event, Resolver, admission);
        Check(action.Selected, Bank, caps.Event);
        Check(intent.Event, Bank, action.Selected);
        Check(action.Stored.Event, Resolver, intent.Event);
        Covers(pins.Capabilities.Grant, caps.Event, action.Selected, intent.Event, action.Stored.Event);
        Covers(pins.Intent.Grant, intent.Event, action.Stored.Event);
        Covers(pins.Decision.Grant, admission, action.Selected, intent.Event);
        var selection = Selection;
        var scope = Scope;
        var enrollment = new { credentialId = pins.Decision.Kid, epoch = pins.Epoch,
            keyRef = StrictSigningBase.Commitment("ohpp.pc1.payment-point", Decode(pins.Decision.Point, 65)) };
        Require(action.Qualification == Json(new { id = Qualification, scope, scriptDigest = pins.ScriptDigest,
            trustSetId = "lab-trust", v = 1 }));
        var qualification = new { digest = Digest("ohpp.pc1.record.qualification", action.Qualification), id = Qualification };
        Require(action.Enrollment == Json(new { admissionOrder = admission.Order, admitted = Time(admission),
            clockKeyId = pins.Clock.Kid, enrollment, id = pins.EnrollmentId, paymentPoint = pins.Decision.Point,
            qualification, scope, selection, v = 1 }));
        var enrollmentRecord = new { digest = Digest("ohpp.pc1.record.enrollment", action.Enrollment), id = pins.EnrollmentId };
        Require(action.Floor == Json(new { allowed = new[] { selection }, limitsId = "lab-limits", policyId = "lab-policy",
            policyVersion = 1, qualificationId = Qualification, requiredClaims = new[] { "exact-action-signature",
                "synthetic-attempt-binding" }, scope, trustSetId = "lab-trust" }));
        var floorDigest = Digest("ohpp.pc1.floor", action.Floor);
        long issued = caps.Event.Lo / 1000, capExpires = checked((issued + 60) * 1000);
        Require(capExpires <= Max && action.Stored.Event.Hi < capExpires);
        VerifyToken(caps.Original, pins.Capabilities, CapType, new { discoveryNonce = pins.DiscoveryNonce,
            expiresAt = issued + 60, issuedAt = issued, offers = new[] { new { enrollment, selection } }, scope, v = 1 });
        long issuedAt = intent.Event.Lo / 1000, expiresAt = checked(issuedAt + 300);
        Require(checked(expiresAt * 1000) <= Max && action.Stored.Event.Hi < expiresAt * 1000);
        var attempt = new { challenge = pins.Challenge, enrollment, expiresAt, issuedAt, operationId = pins.OperationId,
            requestId = pins.RequestId, revision = 1, scope, selection };
        VerifyToken(intent.Original, pins.Intent, IntentType, new { attempt, capabilitiesDigest = Digest(CapType, caps.Original),
            floorDigest, terms = Terms, v = 1 });
        Require(action.Stored.Original == intent.Original);
        return new(attempt, Digest("ohpp.lab.1.attempt", Json(attempt)), Digest(IntentType, intent.Original),
            floorDigest, enrollmentRecord, qualification, expiresAt * 1000, capExpires);
    }

    private object Operation()
    {
        var r = pins.Reference;
        var created = action.Intent.Event.Lo / 1000;
        return new { action = Digest("ohpp.strict.1.action", action.Intent.Original),
            actionType = new { id = "ohpp.lab-bank-intent", version = 1 }, claims = new[] { "decision-bound" },
            created, deadline = created + 70, generation = r.Generation, id = r.Operation, methods = new[] { Descriptor },
            origin = r.Origin, policy = new { id = "lab-policy", version = 1 }, profile = new { id = "ohpp.lab-scripted-choice", version = 1 },
            requester = r.Requester, resolver = r.Resolver, scope = r.Scope, target = r.Target };
    }

    private static bool Missing(Exception e) => e is NullReferenceException or ArgumentException or
        CryptographicException or OverflowException or JsonException or InvalidOperationException;

    // Compatible with AdmitAction. AttemptPolicy checks the authenticated offer,
    // attempt and action commitment before invoking the method grammar.
    public ProducerBinding? ValidateAction(StrictOperation op, StrictVId method, ReadOnlyMemory<byte> original)
    {
        try
        {
            if (method != new StrictVId(Method, 1) || op.ActionType != new StrictVId("ohpp.lab-bank-intent", 1) ||
                op.Profile != new StrictVId("ohpp.lab-scripted-choice", 1) || op.Policy != new StrictVId("lab-policy", 1) ||
                op.Methods is not [var only] || only != method || op.Claims is not ["decision-bound"] ||
                AttemptPolicy.Reference(op, pins.Reference.Attempt) != pins.Reference ||
                original.Length is < 1 or > 8192) return null;
            CheckAction();
            if (op.Created != action.Intent.Event.Lo / 1000 || op.Deadline != op.Created + 70 ||
                op.Action != StrictSigningBase.Commitment("ohpp.strict.1.action", original.Span) ||
                !original.Span.SequenceEqual(Bytes(action.Intent.Original))) return null;
            return pins.Producer;
        }
        catch (Exception e) when (e is Refusal || Missing(e)) { return null; }
    }

    private void CheckOpen(OpenedAttempt opened, ChoiceHistory h)
    {
        Check(h.Offer.Event, Resolver, action.Stored.Event);
        Check(h.Open.Event, Resolver, h.Offer.Event);
        Covers(pins.Assignment, h.Open.Event);
        Covers(pins.Proof.Grant, h.Open.Event);
        long issued = Second(h.Offer.Event), start = Second(h.Open.Event);
        var deadline = action.Intent.Event.Lo / 1000 + 70;
        var operation = Operation();
        var commit = Digest("ohpp.strict.1.operation", Json(operation));
        var until = Math.Min(issued + 60, deadline);
        Require(start < until && h.Offer.Original == Json(new { commit, issued, methods = new[] { Descriptor },
            @ref = Reference, until, v = 1 }));
        var offer = Digest("ohpp.strict.1.offer", h.Offer.Original);
        Require(h.Open.Original == Json(new { action = Encode(action.Intent.Original), attempt = pins.Reference.Attempt,
            method = Descriptor, offer, operation, v = 1 }));
        var binding = Digest("ohpp.strict.1.binding", Json(new { commit, method = Descriptor, offer,
            open = Digest("ohpp.strict.1.open", h.Open.Original), opened = start, @ref = Reference, until = deadline, v = 1 }));
        Require(opened == new OpenedAttempt(binding, commit, new(Method, 1), start, pins.Reference, deadline, pins.Producer));
    }
}
