using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Bank.Domain.PhoneReview;
using static Bank.Services.PhoneReview.PhoneWire;

namespace Bank.Services.PhoneReview;

internal sealed partial class PhoneCommand
{
    private object StartPayload(PhoneEvent issued, string challenge)
    {
        var issuedAt = issued.Clock.Lo / 1000;
        return new { v = 1, Scope, selection = Selection, Mandate.CredentialId, Mandate.EnrollId,
            Mandate.Epoch, challenge, issuedAt, expiresAt = checked(issuedAt + 300), Q.FloorDigest,
            purpose = EnrollmentPurpose, qualification = Q.Original };
    }

    private PhoneReply Open()
    {
        Parse(request.Body);
        Equal(request.Body, new { v = 1, Scope, attesterId = Mandate.Attester, Mandate.CommandId });
        Check(Covers(Mandate.Validity, Now), "not-current");
        if (State.Start is { } existing)
        {
            Check(SameRequest(existing.Exchange, request), "conflict");
            Check(State.Admission == null, "not-current");
            CheckStart();
        }
        else
        {
            Core();
            Standing("enrollment-mandate", Mandate.EnrollId);
            Check(Covers(Profile.Enrollment.Validity, Now));
            var challenge = B64(RandomNumberGenerator.GetBytes(32));
            var token = Issue(tx, Profile.Enrollment, "enroll-start", StartPayload(Event, challenge));
            Next = State with { Stage = PhoneStage.Started, Start = new(request, Event, token, challenge, Mandate) };
        }
        return new(null, Json(new { v = 1, Mandate.EnrollId, status = "pending" }), request with { Body = request.Body.ToArray() });
    }

    private PhoneStart CheckStart()
    {
        var start = State.Start ?? throw new PhoneRefusal("not-current");
        Check(start.Mandate == Mandate && start.Exchange.Method == "POST"
            && start.Exchange.Target == Scope.BankOrigin + Root + "/enrollments");
        Equal(start.Exchange.Body, new { v = 1, Scope, attesterId = Mandate.Attester, Mandate.CommandId }, "unavailable");
        Before(start.Issued, Event);
        Check(Covers(Mandate.Validity, start.Issued.Clock) && Covers(Profile.Enrollment.Validity, start.Issued.Clock));
        D32(start.Challenge);
        var key = Profile.Enrollment;
        var signed = Verify(start.Token, key.Kid, key.Point, "enroll-start");
        Equal(Json(signed), StartPayload(start.Issued, start.Challenge), "unavailable");
        return start;
    }

    private void LiveStart(PhoneStart start)
    {
        Core();
        Standing("enrollment-mandate", Mandate.EnrollId);
        Check(Covers(Profile.Enrollment.Validity, Now) && Covers(Mandate.Validity, Now));
        var from = start.Issued.Clock.Lo / 1000 * 1000;
        Check(start.Issued.Clock.Lo <= tx.Channel.Received.Hi);
        Within(tx.Channel.Received, from, checked(from + 300000));
        Within(Now, from, checked(from + 300000));
    }

    private PhoneReply RetrieveStart()
    {
        var start = CheckStart();
        Check(State.Admission == null, "not-current");
        LiveStart(start);
        return Reply("start", start.Token, "enroll-start");
    }

    private sealed record Proof(string PaymentPoint, string AppKeyId, byte[] Attestation, byte[] Assertion,
        byte[] PreKeyHash, byte[] EnrollHash);

    private Proof Possession(PhoneStart start, byte[] body)
    {
        var finish = Parse(body);
        var proof = Field(finish, "proof");
        var attestation = Field(finish, "attestation");
        var assertion = Field(finish, "assertion");
        Equal(body, new { v = 1, proof, attestation, assertion });
        var attestBytes = Decode(attestation, 32768);
        var assertionBytes = Decode(assertion, 8192);
        Check(proof.Length <= 24576, "invalid");
        var parts = proof.Split('.');
        Check(parts.Length == 3, "invalid");
        var full = Parse(Decode(parts[1], 16384)).GetProperty("full");
        var paymentPoint = Field(full, "paymentPoint");
        var appKeyId = Field(full, "appKeyId");
        D32(appKeyId);
        var startDigest = C("enroll-start", start.Token);
        var signed = Verify(proof, Mandate.CredentialId, paymentPoint, "enroll-proof");
        Equal(Json(signed), new { v = 1, full = new { paymentPoint, appKeyId, startDigest,
            attestationDigest = C("apple.attestation", attestBytes) } });
        Check(B64(SHA256.HashData(Decode(paymentPoint, 65, 65))) != appKeyId, "invalid");
        var proofDigest = C("enroll-proof", proof);
        return new(paymentPoint, appKeyId, attestBytes, assertionBytes,
            Decode(C("apple.pre-key", Json(new { startDigest })), 32, 32),
            Decode(C("apple.enroll", Json(new { startDigest, proofDigest })), 32, 32));
    }

    private async ValueTask<PhoneReply> FinishAsync(IPhoneEvidenceVerifier? verifier, CancellationToken ct)
    {
        var start = CheckStart();
        if (State.Admission is { } saved && SameRequest(saved.Exchange, request))
        {
            ValidateAdmission(start, saved);
            return Reply("grant", saved.Grant, "enroll-grant");
        }
        var proof = Possession(start, request.Body);
        if (State.Admission == null) LiveStart(start);
        Check(verifier != null);
        var input = new PhoneNativeRequest(Scope, Mandate.EnrollId, Q.Original, Q.TrustSetId, Q.AppleAppId,
            Q.BundleVersion, proof.AppKeyId, proof.Attestation.ToArray(), proof.Assertion.ToArray(),
            proof.PreKeyHash.ToArray(), proof.EnrollHash.ToArray(), tx.Channel.Received);
        var native = await verifier.VerifyAsync(input, ct);
        Check(native != null);
        var counter = VerifyNative(proof, native);
        Check(State.Admission == null, "conflict");
        Check(await tx.KeysUnusedAsync(proof.AppKeyId, native.AppPoint, proof.PaymentPoint, ct), "conflict");
        var apple = AppleRecord(proof, native.AppPoint, counter, native.VendorReceipt);
        var record = EnrollmentRecord(start, proof, apple, request.Body, Event);
        var grant = Issue(tx, Profile.Enrollment, "enroll-grant", GrantPayload(start, proof.PaymentPoint, record));
        var admission = new PhoneAdmission(request, tx.Channel.Received, Event, grant, record, apple, proof.PaymentPoint, native.AppPoint,
            proof.AppKeyId, counter, native.VendorReceipt.ToArray(), native.ArchivedEvidence);
        Next = State with { Stage = PhoneStage.Enrolled, Admission = admission };
        return Reply("grant", grant, "enroll-grant");
    }

    private uint VerifyNative(Proof proof, PhoneNativeEvidence native)
    {
        Check(native.Scope == Scope && native.EnrollId == Mandate.EnrollId && native.Qualification == Q.Original
            && native.TrustSetId == Q.TrustSetId && native.AppId == Q.AppleAppId && native.Environment == "production"
            && native.LaunchCategory == 2 && native.BundleVersion == Q.BundleVersion && native.AttestedCounter == 0
            && native.VendorReceipt.Length is > 0 and <= 16384 && Id(native.ArchivedEvidence.Id)
            && native.AttestationDigest == C("apple.attestation", proof.Attestation)
            && native.AssertionDigest == C("apple.enroll-assertion", proof.Assertion)
            && native.AttestationClientHash.AsSpan().SequenceEqual(proof.PreKeyHash)
            && native.AssertionClientHash.AsSpan().SequenceEqual(proof.EnrollHash));
        D32(native.ArchivedEvidence.Digest);
        CheckPoints(proof, native.AppPoint);
        var auth = native.AssertionAuthenticatorData;
        Check(auth.Length is >= 37 and <= 8192 && native.AssertionSignature.Length is >= 8 and <= 72
            && auth.AsSpan(0, 32).SequenceEqual(SHA256.HashData(Encoding.ASCII.GetBytes(Q.AppleAppId))), "invalid");
        uint counter = BinaryPrimitives.ReadUInt32BigEndian(auth.AsSpan(33, 4));
        Check(counter is > 0 and < uint.MaxValue, "invalid");
        using var key = Point(native.AppPoint);
        byte[] message = [..auth, ..proof.EnrollHash];
        Check(key.VerifyData(message, native.AssertionSignature, HashAlgorithmName.SHA256,
            DSASignatureFormat.Rfc3279DerSequence), "invalid");
        return counter;
    }

    private void CheckPoints(Proof proof, string appPoint)
    {
        Check(appPoint != proof.PaymentPoint && B64(SHA256.HashData(Decode(appPoint, 65, 65))) == proof.AppKeyId
            && new[] { Profile.Enrollment, Profile.Intent, Profile.Review, Profile.Capability }
                .All(k => k.Point != appPoint && k.Point != proof.PaymentPoint), "invalid");
    }

    private byte[] AppleRecord(Proof proof, string appPoint, uint counter, byte[] receipt) =>
        Json(new { v = 1, id = Mandate.AppleRecordId, Scope, Mandate.EnrollId, appId = Q.AppleAppId,
            environment = "production", proof.AppKeyId, appPoint, attestationDigest = C("apple.attestation", proof.Attestation),
            receiptDigest = C("apple.vendor-receipt", receipt), enrollmentAssertionDigest = C("apple.enroll-assertion", proof.Assertion),
            acceptedCounter = counter, Q.TrustSetId });

    private object Enrollment(string paymentPoint) => new { Mandate.CredentialId, Mandate.Epoch,
        keyRef = C("payment-point", Decode(paymentPoint, 65, 65)) };

    private byte[] EnrollmentRecord(PhoneStart start, Proof proof, byte[] apple, byte[] finish, PhoneEvent at) =>
        Json(new { v = 1, id = Mandate.RecordId, Scope, selection = Selection, enrollment = Enrollment(proof.PaymentPoint),
            Mandate.EnrollId, purpose = EnrollmentPurpose, Q.FloorDigest, qualification = Q.Original, proof.PaymentPoint,
            methodRecord = Reference("apple-enrollment", Mandate.AppleRecordId, apple),
            enrollmentFinishDigest = C("enroll-finish", finish), startDigest = C("enroll-start", start.Token),
            admitted = at.Clock, admissionOrder = at.Order });

    private object GrantPayload(PhoneStart start, string paymentPoint, byte[] record) =>
        new { v = 1, Scope, Mandate.EnrollId, startDigest = C("enroll-start", start.Token),
            enrollment = Enrollment(paymentPoint), record = Reference("enrollment", Mandate.RecordId, record) };

    private void ValidateAdmission(PhoneStart start, PhoneAdmission saved)
    {
        Check(saved.Exchange.Method == "POST" && Covers(Mandate.Validity, saved.Admitted.Clock)
            && saved.Exchange.Target == Scope.BankOrigin + Root + "/enrollments/" + Mandate.EnrollId + "/finish");
        Before(start.Issued, saved.Admitted);
        Before(saved.Admitted, Event);
        var from = start.Issued.Clock.Lo / 1000 * 1000;
        Clock(saved.Received, Profile.BankClockId);
        Check(saved.Received.Lo <= saved.Admitted.Clock.Hi && start.Issued.Clock.Lo <= saved.Received.Hi);
        Within(saved.Received, from, checked(from + 300000));
        Within(saved.Admitted.Clock, from, checked(from + 300000));
        var key = Profile.Enrollment;
        Check(Covers(key.Validity, saved.Admitted.Clock) && saved.Counter is > 0 and < uint.MaxValue
            && saved.VendorReceipt.Length is > 0 and <= 16384 && Id(saved.Evidence.Id));
        D32(saved.Evidence.Digest);
        var proof = Possession(start, saved.Exchange.Body);
        CheckPoints(proof, saved.AppPoint);
        Check(proof.PaymentPoint == saved.PaymentPoint && proof.AppKeyId == saved.AppKeyId
            && AppleRecord(proof, saved.AppPoint, saved.Counter, saved.VendorReceipt).AsSpan().SequenceEqual(saved.AppleRecord)
            && EnrollmentRecord(start, proof, saved.AppleRecord, saved.Exchange.Body, saved.Admitted).AsSpan().SequenceEqual(saved.Record));
        Equal(Json(Verify(saved.Grant, key.Kid, key.Point, "enroll-grant")),
            GrantPayload(start, proof.PaymentPoint, saved.Record), "unavailable");
    }
}
