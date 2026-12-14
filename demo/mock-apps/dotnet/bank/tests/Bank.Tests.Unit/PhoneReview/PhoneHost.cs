using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Bank.Domain.PhoneReview;
using Bank.Services.PhoneReview;
using OHPP.Protocol.Strict;
using Xunit;

namespace Bank.Tests.Unit.PhoneReview;

// Ephemeral test peers. Only this test assembly supplies clock, status,
// enrollment verifier and signing doubles. No vendor certificates or CBOR.
public sealed class PhoneHost : IPhoneTransaction, IPhoneReviewGate, IPhoneEvidenceVerifier, IPhoneOutcomeSource, IDisposable
{
    public const string Origin = "https://bank.example.test";
    public const string Prefix = Origin + "/ohpp-strict/payment/v1";
    private const long Epoch = 1900000000;
    private readonly ECDsa[] keys = Enumerable.Range(0, 7).Select(_ => ECDsa.Create(ECCurve.NamedCurves.nistP256)).ToArray();
    private readonly PhoneWindow validity = new(0, 2100000000000);
    private readonly string session = Fresh(), call = Fresh();
    private readonly object selection;
    private readonly string floor;
    private long order = 10;
    public PhoneReviewService Service => new(this, Fault == "no-verifier" ? null : this);
    public PhoneProfile Profile { get; private set; }
    public PhoneChannel Channel { get; set; } = null!;
    public PhoneState State { get; private set; } = new(PhoneStage.Mandated, null, null, null, null);
    public PhoneAttempt? Attempt { get; private set; }
    public PhoneClock Now { get; private set; } = Bank(1);
    public PhoneEvent CommitBound => new(Now, order);
    public IReadOnlyList<PhoneStanding> Status { get; private set; }
    public bool LoseAck { get; set; }
    public bool KeysAvailable { get; set; } = true;
    public string Fault { get; set; } = "";
    public int Writes { get; private set; }
    public int Appraisals { get; private set; }
    public long IntentExpiry => (Epoch + 310) * 1000;
    private static PhoneClock Bank(long sec) => new("bank-time", (Epoch + sec)*1000, (Epoch + sec)*1000);
    private static PhoneClock Resolver(long sec) => Bank(sec) with { SourceId = "resolver-time" };
    public void At(long sec, long width = 0) => Now = Bank(sec) with { Hi = Bank(sec).Hi + width };
    private static string Fresh() => B64(RandomNumberGenerator.GetBytes(32));
    private static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+','-').Replace('/','_');
    private static byte[] Decode(string text) => Convert.FromBase64String(text.Replace('-', '+').Replace('_','/') + new string('=', (4 - text.Length % 4) % 4));
    public static JsonElement Claims(string token) => JsonSerializer.Deserialize<JsonElement>(Decode(token.Split('.')[1]));
    private static string Digest(string kind, byte[] b) => StrictSigningBase.Commitment("ohpp.pc1." + kind, b);
    public static string Digest(string kind, string s) => Digest(kind, Encoding.ASCII.GetBytes(s));

    private static byte[] Json(object value)
    {
        static object Sort(JsonElement node) => node.ValueKind switch
        {
            JsonValueKind.Object => node.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal)
                .ToDictionary(p => p.Name, p => Sort(p.Value)),
            JsonValueKind.Array => node.EnumerateArray().Select(Sort).ToArray(),
            _ => node
        };
        return JsonSerializer.SerializeToUtf8Bytes(Sort(JsonSerializer.SerializeToElement(value,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })));
    }
    private byte[] Point(int i)
    {
        var q = keys[i].ExportParameters(false).Q;
        return [4, ..q.X!, ..q.Y!];
    }
    private string Token(int i, string kid, string kind, object body)
    {
        var input = B64(Json(new { alg = "ES256", kid, typ = "ohpp.pc1." + kind })) + "." + B64(Json(body));
        return input + "." + B64(keys[i].SignData(Encoding.ASCII.GetBytes(input), HashAlgorithmName.SHA256));
    }

    public PhoneHost()
    {
        var scope = new PhoneScope("demo-isolated", "bank", "resolver", "tenant", "subject", "registration",
            Origin, "https://resolver.example.test");
        var mandate = new PhoneMandate("officer", "attester", "command", "enroll", "payment", 2, "record", "apple", validity);
        var tuple = "test-only private tuple bytes"u8.ToArray();
        var qualification = Json(new { v = 1, id = "qualification", scope, tupleDigest = Digest("qualification-tuple", tuple),
            appleAppId = "TEST.example", appleEnvironment = "production", launchCategory = 2, bundleVersion = "123", trustSetId = "trust" });
        selection = new { profile = "payment-confirmation", evidenceClass = "app-reviewed-phone", suite = "jcs-es256-1",
            decisionBinding = "common-jws-1", method = "ohpp.apple.app-attest", profileVersion = 1, termsVersion = 1,
            templateVersion = 1, methodVersion = 1, options = new { qualificationId = "qualification", appleEnvironment = "production",
                launchCategory = 2, bundleVersion = "123" } };
        floor = Digest("floor", Json(new { scope, policyId = "policy", limitsId = "limits", trustSetId = "trust",
            qualificationId = "qualification", policyVersion = 1, allowed = new[] { selection },
            requiredClaims = new[] { "app-binding", "app-origin", "exact-action-signature", "qualified-local-control" } }));
        var q = new PhoneQualification("qualification", "TEST.example", "123", tuple, "trust", "policy", 1, "limits",
            new("qualification", Digest("record.qualification", qualification)), floor);
        PhoneKey Key(int i, string purpose) => new("key" + i, B64(Point(i)), purpose, i == 1 ? "resolver" : "bank", scope, validity);
        Profile = new(scope, mandate, q, "bank-time", "resolver-time", Key(0,"enrollment"), Key(1,"capabilities"),
            Key(2,"intent"), Key(3,"review-admission"));
        PhoneStanding Live(string kind, string id) => new(scope, kind, id, "active", validity, new(Bank(0), 1), new(kind, Fresh()));
        Status = [Live("policy","policy"), Live("qualification","qualification"), Live("vendor-trust","trust"),
            Live("bank-registration","registration"), Live("resolver-principal","resolver"), Live("provider-import","registration"),
            Live("enrollment-mandate","enroll"), Live("enrollment","record"), Live("review","request")];
    }

    public PhoneChannel Bind(PhoneExchange request)
    {
        order++;
        var purpose = request.Target.Split('/').Last();
        if (purpose == "enrollments") purpose = "open";
        var resource = purpose is "open" or "start" or "finish" ? "enroll" : "request";
        return Channel = new(request with { Body = request.Body.ToArray() }, Profile.Scope,
            purpose == "open" ? "officer" : Fault == "changed-caller" ? "stranger" : "attester", purpose, resource, validity, Now);
    }
    public Task<PhoneReply> Send(PhoneExchange request)
    {
        Bind(request);
        return Service.HandleAsync(request);
    }
    public ValueTask<IPhoneTransaction?> AcquireAsync(string exchangeId, CancellationToken ct) => ValueTask.FromResult<IPhoneTransaction?>(this);
    public byte[] Sign(PhoneKey key, ReadOnlySpan<byte> input)
    {
        if (!KeysAvailable) throw new InvalidOperationException();
        return keys[key == Profile.Enrollment ? 0 : 3].SignData(input, HashAlgorithmName.SHA256);
    }
    public ValueTask<bool> KeysUnusedAsync(string appKeyId, string appPoint, string paymentPoint, CancellationToken ct)
        => ValueTask.FromResult(Fault != "reused-key");
    public ValueTask<bool> CompleteAsync(PhoneState? next, CancellationToken ct)
    {
        if (next != null) { State = next; Writes++; }
        var result = !LoseAck;
        LoseAck = false;
        return ValueTask.FromResult(result);
    }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    public void Dispose() { foreach (var key in keys) key.Dispose(); }

    public async Task Open()
    {
        var reply = await Send(new(Fresh(), "POST", Prefix + "/enrollments",
            Json(new { v = 1, Profile.Scope, attesterId = "attester", commandId = "command" })));
        Assert.Null(reply.Error);
        At(2);
    }
    public PhoneExchange GetStart => new(Fresh(), "GET", Prefix + "/enrollments/enroll/start", []);
    public async Task<string> Start()
    {
        await Open();
        var start = await Send(GetStart);
        Assert.Null(start.Error);
        At(3);
        return start.Original!;
    }

    private byte[] preKey = [], enrollHash = [];
    public PhoneExchange Finish(string original, string change = "")
    {
        var startDigest = Digest("enroll-start", original);
        var attestation = new byte[change == "oversize" ? 32769 : 20];
        var assertion = change == "alternate" ? "other"u8.ToArray() : "assertion"u8.ToArray();
        var proof = Token(change == "wrong-signer" ? 1 : 4, "payment", "enroll-proof",
            new { v = 1, full = new { startDigest = change == "wrong-start" ? Fresh() : startDigest,
                paymentPoint = change == "bad-point" ? B64(new byte[65]) : B64(Point(4)),
                appKeyId = B64(SHA256.HashData(Point(5))), attestationDigest = change == "wrong-attestation" ? Fresh() : Digest("apple.attestation", attestation) } });
        preKey = Decode(Digest("apple.pre-key", Json(new { startDigest })));
        enrollHash = Decode(Digest("apple.enroll", Json(new { startDigest, proofDigest = Digest("enroll-proof", proof) })));
        var body = Json(new { v = change == "unknown-version" ? 2 : 1, proof, attestation = B64(attestation), assertion = B64(assertion) });
        if (change == "version-type") body = Encoding.ASCII.GetBytes(Encoding.ASCII.GetString(body).Replace("\"v\":1", "\"v\":\"1\""));
        if (change == "proof-type") body = Json(new { assertion = "AA", attestation = "AA", proof = 1, v = 1 });
        if (change == "duplicate") body = [..body[..^1], ..",\"v\":1}"u8];
        if (change == "extra") body = [..body[..^1], ..",\"x\":1}"u8];
        return new(Fresh(), "POST", Prefix + "/enrollments/enroll/finish", body);
    }

    public ValueTask<PhoneNativeEvidence?> VerifyAsync(PhoneNativeRequest r, CancellationToken ct)
    {
        Appraisals++;
        byte[] auth = [.. SHA256.HashData("TEST.example"u8), 0, 0, 0, 0, 0];
        BinaryPrimitives.WriteUInt32BigEndian(auth.AsSpan(33), Fault switch { "zero" => 0u, "exhausted" => uint.MaxValue, _ => 3u });
        byte[] message = [..auth, ..enrollHash];
        var signature = keys[5].SignData(message, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        if (Fault == "bad-signature") signature[0] ^= 1;
        return ValueTask.FromResult<PhoneNativeEvidence?>(new(
            Fault == "wrong-scope" ? Profile.Scope with { TenantId = "other" } : Profile.Scope,
            "enroll", Profile.Qualification.Original, "trust", Fault == "wrong-app" ? "other" : "TEST.example",
            "production", 2, "123", B64(Point(5)), Digest("apple.attestation", r.Attestation),
            Fault == "bad-assertion" ? Fresh() : Digest("apple.enroll-assertion", r.Assertion),
            Fault == "wrong-hash" ? new byte[32] : preKey, enrollHash, 0, Fault == "receipt" ? [] : [1,2],
            auth, signature, new("evidence", Fresh())));
    }
    public async Task Admit(string start)
    {
        var response = await Send(Finish(start));
        Assert.Null(response.Error);
    }

    public async Task Pending()
    {
        await Admit(await Start());
        HoldAttempt();
    }
    public void HoldAttempt(string reference = "reference")
    {
        var admission = State.Admission!;
        var enrollment = Claims(admission.Grant).GetProperty("enrollment");
        var discoveryNonce = Fresh();
        var caps = Token(1, "key1", "capabilities", new { v = 1, Profile.Scope, discoveryNonce, issuedAt = Epoch + 5,
            expiresAt = Epoch + 65, offers = new[] { new { enrollment, selection } } });
        var terms = new PhoneTerms("Bank", "Store", "source", "destination", reference, 1,
            "transfer", "now-once", "GBP", 1234, 0, 1234);
        var challenge = Fresh();
        var attempt = new { Profile.Scope, enrollment, selection, challenge, operationId = "op", requestId = "request",
            revision = 1, issuedAt = Epoch + 10, expiresAt = Epoch + 310 };
        var intent = Token(2, "key2", "intent", new { v = 1, attempt, terms, floorDigest = floor, capabilitiesDigest = Digest("capabilities", caps) });
        var storage = new PhoneStorage(
            new(Fresh(), "POST", Profile.Scope.ResolverOrigin + "/ohpp-strict/payment/v1/requests",
                Json(new { v = 1, intent, capabilities = caps })),
            Json(new { v = 1, requestId = "request", status = "stored", stored = Resolver(12) }), new("resolver-channel", Fresh()));
        Attempt = new("op", "request", 1, challenge, discoveryNonce, terms, caps, intent, Resolver(5),
            new(Bank(6), ++order), new(Bank(10), ++order), Resolver(12),
            new("record", Digest("record.enrollment", admission.Record)), "pending", storage);
        At(16);
    }

    public PhoneExchange Begin => new(Fresh(), "POST", Prefix + "/attempts/request/review/begin",
        Json(new { v = 1, intentDigest = Digest("intent", Attempt!.Intent), sessionNonce = session }));
    public PhoneExchange OtherSession() => Begin with { Body = Json(new { v = 1, intentDigest = Digest("intent", Attempt!.Intent), sessionNonce = Fresh() }) };
    public PhoneExchange Confirm(string digest, string fault = "")
    {
        var bytes = Json(new { v = 1, intentDigest = Digest("intent", Attempt!.Intent), sessionNonce = fault == "different-session" ? Fresh() : session,
            callNonce = fault == "same-nonce" ? session : call, beginDigest = fault == "begin-digest" ? Fresh() : digest });
        if (fault == "extra") bytes = [..bytes[..^1], ..",\"x\":1}"u8];
        return new(Fresh(), "POST", Prefix + "/attempts/request/review/confirm", bytes);
    }
    public PhoneExchange Abandon => new(Fresh(), "POST", Prefix + "/attempts/request/abandon",
        Json(new { v = 1, sessionNonce = session, cause = "back" }));
    public PhoneExchange Operation => new(Fresh(), "GET", Prefix + "/operations/op", []);
    public PhoneClient Reader => new(new byte[32], Profile.Scope, "reader", "op", PhonePurpose.Reader);
    public PhoneTerminal? Stored { get; set; }
    private readonly string initiation = Fresh();
    public void Retain(string outcome, string fault = "")
    {
        var marker = new PhoneTransition(Profile.Scope, "op", 1, initiation, "transition", "receipt", new(Bank(20), 50), outcome,
            outcome == "posted" ? new("request", "posting", Fresh(), Fresh(), Fresh(), Fresh(), 1234) : null);
        var fields = new Dictionary<string,object> { ["v"] = 1, ["scope"] = Profile.Scope, ["operationId"] = "op",
            ["revision"] = fault == "revision" ? 2 : 1, ["initiationDigest"] = initiation, ["transitionId"] = "transition",
            ["receiptId"] = "receipt", ["effective"] = Bank(20), ["effectiveAt"] = Epoch + 20, ["order"] = 50, ["outcome"] = outcome };
        if (marker.Posting is { } posted)
        {
            fields.Add("requestId", "request");
            fields.Add("postingId", "posting");
            fields.Add("currency", "GBP");
            fields.Add("total", 1234);
            fields.Add("intentDigest", posted.IntentDigest);
            fields.Add("decisionDigest", posted.DecisionDigest);
            fields.Add("receiptDigest", posted.ReceiptDigest);
            fields.Add("evidenceRecordDigest", fault == "links" ? Fresh() : posted.EvidenceRecordDigest);
        }
        else fields.Add("reason", outcome == "cancelled" ? "authorized-cancel" : "reconciled-no-effect");
        var token = Token(fault == "signer" ? 3 : 6, "key6", "bank-outcome", fields);
        var key = new PhoneKey("key6", B64(Point(6)), fault == "role" ? "intent" : "bank-outcome", "bank", Profile.Scope,
            new(0, Bank(fault == "expired" ? 20 : 21).Lo));
        var tombstone = new PhoneTombstone(Profile.Scope, "op", 1, initiation, "transition", "receipt", 50,
            fault == "digest" ? Fresh() : Digest("bank-outcome", token));
        Stored = new(marker, tombstone, key, fault is "loss" or "purged" ? null : token,
            fault == "purged" ? new("purge", Fresh()) : null);
        Fault = fault;
        At(22);
    }
    public ValueTask<PhoneOperation?> ReadAsync(PhoneClient client, PhoneExchange exchange, CancellationToken ct)
    {
        var channel = new PhoneChannel(exchange, Profile.Scope, Fault == "reader" ? "another" : "reader", "outcome", "op",
            Fault == "revoked" ? new(0, Now.Hi) : validity, Now);
        return ValueTask.FromResult<PhoneOperation?>(new(channel, Profile.BankClockId, new(Now, 60), Profile.Scope,
            "op", 1, Fault == "substitution" ? Fresh() : initiation, Stored == null || Fault == "rollback" ? "open" : "terminal", Stored));
    }
    public void Disturb(string fault)
    {
        Fault = fault;
        var a = Attempt!;
        switch (fault)
        {
            case "lost-notice": State = State with { Notice = null }; break;
            case "storage-response": Attempt = a with { Storage = a.Storage with { Response = "{}"u8.ToArray() } }; break;
            case "storage-request": Attempt = a with { Storage = a.Storage with { Request = GetStart } }; break;
            case "finish-arrival": State = State with { Admission = State.Admission! with { Received = Bank(4) } }; break;
            case "officer": Profile = Profile with { Mandate = Profile.Mandate with { Officer = "new" } }; break;
            case "missing-command": State = State with { Start = State.Start! with { Exchange = GetStart } }; break;
            case "missing-qualification": Profile = Profile with { Qualification = Profile.Qualification with { ApprovedTuple = [] } }; break;
            case "stale-vendor": Status = Status.Where(x => x.Kind != "vendor-trust").ToArray(); break;
            case "lab-clock": Profile = Profile with { BankClockId = "lab-clock-bank" }; break;
            case "unknown-order": order = -1; break;
            case "lost-custody": State = State with { Admission = null }; break;
            case "not-current": Status = Status.Where(x => x.Kind != "enrollment").ToArray(); break;
            case "registration": Status = Status.Where(x => x.Kind != "provider-import").ToArray(); break;
            case "intent": Profile = Profile with { Intent = Profile.Intent with { Point = B64(Point(6)) } }; break;
            case "changed-intent": Attempt = a with { Intent = a.Intent + "x" }; break;
            case "capabilities": Profile = Profile with { Capability = Profile.Capability with { Point = B64(Point(6)) } }; break;
            case "terms": Attempt = a with { Instruction = a.Instruction with { Reference = "other" } }; break;
            case "floor": Profile = Profile with { Qualification = Profile.Qualification with { FloorDigest = Fresh() } }; break;
            case "wrong-epoch": Profile = Profile with { Mandate = Profile.Mandate with { Epoch = 3 } }; break;
            case "alias": Attempt = a with { RequestId = "alias" }; break;
            case "retired": Attempt = a with { State = "retired" }; break;
            case "lost-begin": State = State with { Begin = null }; break;
            case "reversed": At(15); break;
        }
    }
}
