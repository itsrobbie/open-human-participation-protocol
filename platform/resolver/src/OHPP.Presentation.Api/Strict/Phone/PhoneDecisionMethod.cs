using System.Text;
using System.Text.Json;
using static OHPP.Presentation.Api.Strict.Phone.PhoneWire;

namespace OHPP.Presentation.Api.Strict.Phone;

/// <summary>Host-only v5 common appraisal. No Apple chain or counter verdict,
/// outer proof submission, relay, Bank acceptance or payment authority.</summary>
public sealed class PhoneDecisionMethod(PhonePins pins, IPhoneCustody custody, IPhoneVerifier verifier,
    IPhoneClock clock, IPhoneSigner signer)
{
    internal string Origin => pins.Scope.ResolverOrigin;
    private const string Review = "review-admission";
    private const string Method = "ohpp.apple.app-attest";

    internal async Task<byte[]> SubmitAsync(string exchange, string resource, Func<Task<byte[]>> read, CancellationToken ct)
    {
        await using var lease = await custody.AcquireAsync(exchange, ct);
        Require(lease != null && lease.Open.RequestId == resource && verifier.Authorize(lease, pins, exchange, resource), 404);
        var open = lease.Open;
        var bytes = await read();
        try
        {
            var body = Parse(bytes);
            var submission = Encoding.UTF8.GetString(bytes);
            if (lease.Saved is { } saved)
            {
                // This component has no report grant. Never classify a different
                // submission as an authenticated conflict or replace the checkpoint.
                Require(saved.Open == open && saved.Submission == submission, 503);
                Require(await lease.CommitAsync(null, ct), 503);
                return Encoding.UTF8.GetBytes(saved.ResolverState);
            }

            var received = clock.FirstReceipt(lease, submission);
            var bank = verifier.Resolve(lease, pins);
            Require(bank != null, 503);
            Require(bank.State is "pending" or "accepted", 409);
            Require(open.Intent == bank.Intent && open.Capabilities == bank.Capabilities
                && open.IntentDigest == C("intent", open.Intent), 503);
            CheckPins(open, bank);
            var attempt = VerifyBank(open, bank);
            var decision = Field(body, "decision");
            var manifest = body.GetProperty("manifest");
            Require(Field(body, "review") == bank.Confirm);
            var payment = new PhonePoint(bank.CredentialId, bank.PaymentPoint);
            Equal(Verify(decision, payment, "decision"), new { attempt, choice = "confirm",
                intentDigest = open.IntentDigest, reviewDigest = C(Review, bank.Confirm), v = 1 });
            var proof = VerifySlot(body, manifest);
            Equal(body, new { decision, manifest, proofs = new[] { proof }, review = bank.Confirm, v = 1 });

            var check = clock.CheckBound(lease);
            CheckTimes(open, bank, received, check);
            var authorities = verifier.VerifyGrants(lease, pins, bank, received, check);
            Require(authorities != null && authorities.Scope == pins.Scope && authorities.Open == open
                && Id(lease.ReceiptId), 503);
            var sources = new[] { authorities.BankTrust, authorities.ResolverRegistration,
                authorities.ResolverAppraisal, authorities.VendorStatus };
            Require(sources.All(s => Id(s.Id)) && sources.Select(s => s.Id).Distinct().Count() == sources.Length
                && sources.Select(s => s.Digest).Distinct().Count() == sources.Length, 503);
            foreach (var source in sources) Decode(source.Digest, 32, 32);
            ct.ThrowIfCancellationRequested();
            var receipt = Issue(signer, lease, pins.Receipt, new { pins.AppraisalPolicyId, attempt,
                @checked = check, decisionDigest = C("decision", decision), intentDigest = open.IntentDigest,
                manifestDigest = C("manifest", manifest.GetRawText()), lease.ReceiptId, received, result = "checked", v = 1 });
            var evidence = new { decision, intent = open.Intent, manifest, proofs = new[] { proof },
                receipt, review = bank.Confirm, v = 1 };
            var response = Json(new { evidence, open.RequestId, status = "complete", v = 1 });
            var stage = new PhoneStage(open, submission, bank, authorities, received, check, receipt, Encoding.UTF8.GetString(response));
            Require(await lease.CommitAsync(stage, ct), 503);
            return response;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or FormatException or InvalidOperationException
            or IndexOutOfRangeException or OverflowException)
        {
            throw new PhoneFailure(400);
        }
    }

    private static string VerifySlot(JsonElement body, JsonElement manifest)
    {
        var proofs = body.GetProperty("proofs");
        Require(proofs.GetArrayLength() == 1);
        var proof = proofs[0].GetString() ?? throw new PhoneFailure(400);
        var raw = Decode(proof,8192);
        var slot = new { digest = C("apple.pay-assertion", raw), format = "apple-app-attest-assertion-cbor-1",
            id = "app-assertion", length = raw.Length };
        Equal(manifest, new { method = Method, methodVersion = 1, slots = new[] { slot } });
        // Four bounded JWS, a single fixed manifest and <= 8192 native
        // bytes are strictly below the 256 KiB decoded Evidence cap.
        return proof;
    }

    private void CheckPins(PhoneOpen open, PhoneProjection bank)
    {
        var scope = pins.Scope;
        Require(scope.Environment == "demo-isolated" && scope.BankId != scope.ResolverId
            && scope.BankOrigin != scope.ResolverOrigin && pins.BankClock != pins.ResolverClock
            && new[] { scope.BankId, scope.ResolverId, scope.RegistrationId, scope.SubjectId, scope.TenantId,
                pins.AppraisalPolicyId, pins.BankClock, pins.ResolverClock, open.AttesterId, open.OperationId,
                open.OpenId, open.ProducerRevision, bank.EnrollmentRecord.Id, bank.Qualification.Id }.All(Id)
            && open.Revision is > 0 and <= Max && bank.Epoch is > 0 and <= Max, 503);
        var keys = new[] { pins.Intent, pins.Review, pins.Capability, pins.Receipt,
            new PhonePoint(bank.CredentialId,bank.PaymentPoint) };
        Require(keys.All(k => Id(k.Kid)) && keys.Select(k => k.Kid).Distinct().Count() == keys.Length
            && keys.Select(k => k.Point).Append(bank.AppPoint).Distinct().Count() == keys.Length + 1, 503);
        using var app = PublicKey(bank.AppPoint);
        Decode(bank.EnrollmentRecord.Digest,32,32);
        Decode(bank.Qualification.Digest,32,32);
        Decode(bank.FloorDigest,32,32);
    }

    private JsonElement VerifyBank(PhoneOpen open, PhoneProjection bank)
    {
        var scope = pins.Scope;
        var selection = new { profile = "payment-confirmation", profileVersion = 1, termsVersion = 1, templateVersion = 1,
            evidenceClass = "app-reviewed-phone", suite = "jcs-es256-1", decisionBinding = "common-jws-1",
            method = Method, methodVersion = 1, options = new { appleEnvironment = "production", launchCategory = 2,
                bank.BundleVersion, qualificationId = bank.Qualification.Id } };
        var enrollment = new { bank.CredentialId, bank.Epoch, keyRef = C("payment-point", Decode(bank.PaymentPoint,65,65)) };
        var cap = Verify(open.Capabilities, pins.Capability, "capabilities");
        var discoveryNonce = Field(cap, "discoveryNonce");
        Decode(discoveryNonce,32,32);
        var offered = bank.Offered.Lo / 1000;
        Equal(cap, new { discoveryNonce, issuedAt = offered, expiresAt = offered + 60,
            offers = new[] { new { selection, enrollment } }, scope, v = 1 });

        var intent = Verify(open.Intent, pins.Intent, "intent");
        var attempt = intent.GetProperty("attempt");
        var challenge = Field(attempt, "challenge");
        Decode(challenge,32,32);
        Require(challenge != discoveryNonce);
        var issuedAt = bank.Issued.Lo / 1000;
        Equal(attempt, new { challenge, enrollment, expiresAt = issuedAt + 300, issuedAt, open.OperationId,
            open.RequestId, open.Revision, scope, selection });
        Equal(intent, new { attempt, capabilitiesDigest = C("capabilities", open.Capabilities),
            bank.FloorDigest, bank.Terms, v = 1 });

        var begin = Verify(bank.Begin, pins.Review, Review);
        var sessionNonce = Field(begin, "sessionNonce");
        Decode(sessionNonce,32,32);
        var end = checked((issuedAt + 300) * 1000);
        Equal(begin, new { attempt, open.AttesterId, callNonce = sessionNonce, bank.EnrollmentRecord, expiresAt = end,
            bank.FloorDigest, intentDigest = open.IntentDigest, issued = bank.Began, phase = "begin",
            bank.Qualification, sessionNonce, v = 1 });
        var confirm = Verify(bank.Confirm, pins.Review, Review);
        var callNonce = Field(confirm, "callNonce");
        Decode(callNonce,32,32);
        Require(callNonce != sessionNonce);
        Equal(confirm, new { attempt, open.AttesterId, beginDigest = C(Review, bank.Begin), callNonce,
            bank.EnrollmentRecord, expiresAt = Math.Min(end, checked(bank.Confirmed.Hi + 30000)), bank.FloorDigest,
            intentDigest = open.IntentDigest, issued = bank.Confirmed, phase = "confirm", bank.Qualification, sessionNonce, v = 1 });
        return attempt;
    }

    private void CheckTimes(PhoneOpen open, PhoneProjection bank, PhoneTime received, PhoneTime check)
    {
        var events = new[] { bank.Offered, bank.Selected, bank.Issued, open.Stored, bank.Began, bank.Confirmed, received, check };
        for (int i = 0; i < events.Length; i++)
        {
            var at = events[i];
            Require(at.SourceId == (i is 0 or 3 or 6 or 7 ? pins.ResolverClock : pins.BankClock)
                && at.Lo >= 0 && at.Hi >= at.Lo && at.Hi <= Max && at.Hi - at.Lo <= 2000, 503);
            if (i > 0) Require(events[i-1].Hi <= at.Lo, 503);
        }
        var capEnd = bank.Offered.Lo / 1000 * 1000 + 60000;
        var intentEnd = bank.Issued.Lo / 1000 * 1000 + 300000;
        Require(capEnd <= Max && intentEnd <= Max && bank.Confirmed.Hi <= Max - 30000, 503);
        Within(bank.Began, capEnd);
        Within(received, Math.Min(intentEnd, bank.Confirmed.Hi + 30000));
        Within(check, intentEnd);
    }

    private static void Within(PhoneTime at, long end) => Require(at.Hi < end, at.Lo >= end ? 409 : 503);
}
