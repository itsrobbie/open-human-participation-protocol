using System.Text.Json;
using Bank.Domain.PhoneReview;
using static Bank.Services.PhoneReview.PhoneWire;

namespace Bank.Services.PhoneReview;

/// <summary>Host-only Bank participant. No transport, fallback, trust defaults
/// or payment writer. The caller supplies an independently authenticated gate.</summary>
public sealed class PhoneReviewService(IPhoneReviewGate gate, IPhoneEvidenceVerifier? verifier)
{
    public async Task<PhoneReply> HandleAsync(PhoneExchange request, CancellationToken ct = default)
    {
        try
        {
            Check(!string.IsNullOrEmpty(request.Id), "unauthenticated");
            Check(request.Body.Length <= 98304, "too-large");
            var owned = request with { Body = request.Body.ToArray() };
            await using var tx = await gate.AcquireAsync(owned.Id, ct);
            Check(tx != null, "not-found");
            var command = new PhoneCommand(tx, owned);
            var reply = await command.ExecuteAsync(verifier, ct);
            Check(await tx.CompleteAsync(command.Next, ct));
            return reply;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (PhoneRefusal refusal) { return Failure(refusal.Error); }
        catch (Exception) { return Failure("unavailable"); }
    }

    internal static PhoneReply Failure(string error) => new(error, Json(new { v = 1, error }));
}

internal sealed partial class PhoneCommand(IPhoneTransaction tx, PhoneExchange request)
{
    internal PhoneState? Next { get; private set; }
    private PhoneProfile Profile => tx.Profile;
    private PhoneScope Scope => Profile.Scope;
    private PhoneQualification Q => Profile.Qualification;
    private PhoneMandate Mandate => Profile.Mandate;
    private PhoneState State => tx.State;
    private PhoneEvent Event => tx.CommitBound;
    private PhoneClock Now => Event.Clock;
    private const string Root = "/ohpp-strict/payment/v1";
    private const string ReviewType = "review-admission";
    private const string EnrollmentPurpose = "enroll-payment-key";

    internal async ValueTask<PhoneReply> ExecuteAsync(IPhoneEvidenceVerifier? verifier, CancellationToken ct)
    {
        var channel = tx.Channel;
        var original = channel.Original;
        Check(channel.Scope == Scope && original.Id == request.Id && original.Method == request.Method
            && original.Target == request.Target && original.Body.AsSpan().SequenceEqual(request.Body), "not-found");
        bool review = channel.Purpose is "begin" or "confirm" or "abandon";
        var resource = review ? channel.Resource : Mandate.EnrollId;
        var route = channel.Purpose switch
        {
            "open" => "/enrollments",
            "start" or "finish" => "/enrollments/" + resource + "/" + channel.Purpose,
            "abandon" => "/attempts/" + resource + "/abandon",
            "begin" or "confirm" => "/attempts/" + resource + "/review/" + channel.Purpose,
            _ => throw new PhoneRefusal("not-found")
        };
        Check(Id(resource) && channel.Resource == resource && request.Target == Scope.BankOrigin + Root + route
            && request.Method == (channel.Purpose == "start" ? "GET" : "POST")
            && channel.Principal == (channel.Purpose == "open" ? Mandate.Officer : Mandate.Attester), "not-found");
        Clock(Now, Profile.BankClockId);
        Clock(channel.Received, Profile.BankClockId);
        Check(Event.Order is > 0 and <= Max && channel.Received.Lo <= Now.Hi);
        Check(Covers(channel.Grant, channel.Received) && Covers(channel.Grant, Now), "not-found");
        CheckProfile();
        CheckCustody();
        if (channel.Purpose == "start") Check(request.Body.Length == 0, "invalid");
        else
        {
            Check(request.Body.Length > 0, "invalid");
            Check(!review || request.Body.Length <= 1024, "too-large");
        }
        try
        {
            return channel.Purpose switch
            {
                "open" => Open(),
                "start" => RetrieveStart(),
                "finish" => await FinishAsync(verifier, ct),
                "abandon" => Abandon(),
                _ => Review(channel.Purpose)
            };
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or FormatException)
        {
            throw new PhoneRefusal("invalid");
        }
    }

    internal static void Clock(PhoneClock at, string expected)
        => Check(at.SourceId == expected && at.Lo >= 0 && at.Hi >= at.Lo && at.Hi <= Max && at.Hi - at.Lo <= 2000);
    internal static bool Covers(PhoneWindow window, PhoneClock at)
        => window.FromMs >= 0 && window.UntilMs <= Max && window.FromMs <= at.Lo && at.Hi < window.UntilMs;
    private static void Within(PhoneClock at, long from, long until)
    {
        Check(from >= 0 && until <= Max && from < until);
        Check(at.Lo < until && at.Hi >= from, "not-current");
        Check(at.Lo >= from && at.Hi < until);
    }
    private void Before(PhoneEvent earlier, PhoneEvent later)
    {
        Clock(earlier.Clock, Profile.BankClockId);
        Clock(later.Clock, Profile.BankClockId);
        Check(earlier.Order > 0 && earlier.Order < later.Order && earlier.Clock.Lo <= later.Clock.Hi);
    }
    private void Standing(string kind, string resource)
    {
        var row = tx.Status.SingleOrDefault(s => s.Scope == Scope && s.Kind == kind && s.Resource == resource);
        Check(row != null && Id(row.Reference.Id));
        D32(row.Reference.Digest);
        Before(row.Observed, Event);
        Check(Covers(row.Validity, Now) && row.State == "active");
    }
    private void Core()
    {
        Standing("policy", Q.PolicyId);
        Standing("qualification", Q.Id);
        Standing("vendor-trust", Q.TrustSetId);
        Standing("bank-registration", Scope.RegistrationId);
        Standing("resolver-principal", Scope.ResolverId);
        Standing("provider-import", Scope.RegistrationId);
    }

    private object Selection => new { profile = "payment-confirmation", evidenceClass = "app-reviewed-phone",
        suite = "jcs-es256-1", decisionBinding = "common-jws-1", method = "ohpp.apple.app-attest",
        profileVersion = 1, termsVersion = 1, templateVersion = 1, methodVersion = 1,
        options = new { appleEnvironment = "production", launchCategory = 2, Q.BundleVersion, qualificationId = Q.Id } };

    private void CheckProfile()
    {
        Check(Scope.Environment == "demo-isolated" && Origin(Scope.BankOrigin) && Origin(Scope.ResolverOrigin)
            && Scope.BankOrigin != Scope.ResolverOrigin && Scope.BankId != Scope.ResolverId
            && new[] { Scope.BankId, Scope.ResolverId, Scope.TenantId, Scope.SubjectId, Scope.RegistrationId,
                Q.Id, Q.PolicyId, Q.TrustSetId, Q.LimitsId, Mandate.Officer, Mandate.Attester, Mandate.CommandId,
                Mandate.CredentialId, Mandate.EnrollId, Mandate.RecordId, Mandate.AppleRecordId,
                Profile.BankClockId, Profile.ResolverClockId }.All(Id)
            && Mandate.Officer != Mandate.Attester && Mandate.Epoch > 0 && Profile.BankClockId != Profile.ResolverClockId
            && !Profile.BankClockId.StartsWith("lab-clock-", StringComparison.Ordinal)
            && !Profile.ResolverClockId.StartsWith("lab-clock-", StringComparison.Ordinal)
            && Q.PolicyVersion is > 0 and <= Max && Q.ApprovedTuple.Length > 0 && Text(Q.AppleAppId) && Text(Q.BundleVersion));
        var qualification = Json(new { v = 1, Q.Id, Scope, tupleDigest = C("qualification-tuple", Q.ApprovedTuple),
            Q.AppleAppId, appleEnvironment = "production", launchCategory = 2, Q.BundleVersion, Q.TrustSetId });
        Check(Q.Original == Reference("qualification", Q.Id, qualification));
        var floor = Json(new { Scope, Q.PolicyId, Q.LimitsId, Q.TrustSetId, qualificationId = Q.Id, Q.PolicyVersion,
            requiredClaims = new[] { "app-binding", "app-origin", "exact-action-signature", "qualified-local-control" },
            allowed = new[] { Selection } });
        Check(Q.FloorDigest == C("floor", floor));
        var keys = new[] { Profile.Enrollment, Profile.Capability, Profile.Intent, Profile.Review };
        Check(keys.All(k => k.Scope == Scope && Id(k.Kid)) && keys.Select(k => k.Kid).Distinct().Count() == 4
            && keys.Select(k => k.Point).Distinct().Count() == 4 && keys.All(k => k.Kid != Mandate.CredentialId)
            && Profile.Enrollment.Purpose == "enrollment" && Profile.Enrollment.Issuer == Scope.BankId
            && Profile.Intent.Purpose == "intent" && Profile.Intent.Issuer == Scope.BankId
            && Profile.Review.Purpose == ReviewType && Profile.Review.Issuer == Scope.BankId
            && Profile.Capability.Purpose == "capabilities" && Profile.Capability.Issuer == Scope.ResolverId);
    }

    private void CheckCustody()
    {
        Check(State.Stage is >= PhoneStage.Mandated and <= PhoneStage.AbandonedAfterConfirm);
        Check((State.Start != null) == (State.Stage >= PhoneStage.Started)
            && (State.Admission != null) == (State.Stage >= PhoneStage.Enrolled)
            && (State.Begin != null) == (State.Stage >= PhoneStage.Reviewing)
            && (State.Confirm != null) == (State.Stage is PhoneStage.Confirmed or PhoneStage.AbandonedAfterConfirm)
            && (State.Notice != null) == (State.Stage is PhoneStage.AbandonedAfterBegin or PhoneStage.AbandonedAfterConfirm));
    }

    private PhoneReply Reply(string field, string token, string purpose) =>
        new(null, Json(new Dictionary<string,object> { ["v"] = 1, [field] = token }),
            request with { Body = request.Body.ToArray() }, token, C(purpose, token));

    private static bool SameRequest(PhoneExchange saved, PhoneExchange incoming)
        => saved.Method == incoming.Method && saved.Target == incoming.Target && saved.Body.AsSpan().SequenceEqual(incoming.Body);
}
