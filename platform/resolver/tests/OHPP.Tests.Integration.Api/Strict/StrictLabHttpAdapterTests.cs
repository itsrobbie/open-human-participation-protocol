using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Primitives;
using OHPP.Presentation.Api.Strict;
using OHPP.Protocol.Strict;
using OHPP.Protocol.StrictCrypto;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Xunit;

namespace OHPP.Tests.Integration.Api.Strict;

public sealed class StrictLabHttpAdapterTests
{
    private const long Epoch = 1800000000;
    private const long Until = Epoch + 320;
    private const string Host = "resolver.example.invalid";
    private const string Origin = "https://" + Host;
    private const string Prefix = "/ohpp/strict/1/";
    private const string Exchange = "4ODg4ODg4ODg4ODg4ODg4ODg4ODg4ODg4ODg4ODg4OA";

    // Frozen synthetic marker originals, with separate disposable HTTP test credentials.
    private const string Offer = """{"attempt":"gIGCg4SFhoeIiYqLjI2Oj5CRkpOUlZaXmJmam5ydnp8","operation":{"action":"moPsiCSsgrz6cYg-IZIheMTgwqDRqi9zfAQnPBSwicY","actionType":{"id":"ohpp.test-marker","version":1},"claims":["action-reviewed","decision-bound"],"created":1800000000,"deadline":1800000900,"generation":1,"id":"YGFiY2RlZmdoaWprbG1ub3BxcnN0dXZ3eHl6e3x9fn8","methods":[{"id":"ohpp.test-signed-review","version":1},{"id":"ohpp.test-signed-review","version":2},{"id":"ohpp.test-alt-review","version":1}],"origin":"https://resolver.example.invalid","policy":{"id":"fixture-policy","version":1},"profile":{"id":"ohpp.strict-decision","version":1},"requester":"fixture-requester","resolver":"fixture-resolver","scope":"fixture-scope","target":"fixture-target"},"v":1}""";
    private const string Open = """{"action":"eyJraW5kIjoic2V0LW1hcmtlciIsIm5hbWUiOiJzYW1wbGUtbWFya2VyIiwidmFsdWUiOiJibHVlIn0","attempt":"gIGCg4SFhoeIiYqLjI2Oj5CRkpOUlZaXmJmam5ydnp8","method":{"id":"ohpp.test-signed-review","version":1},"offer":"kAYOwmxgvbxaVZlUNUkojaOfps5gh5R8xRBPaKUtbKU","operation":{"action":"moPsiCSsgrz6cYg-IZIheMTgwqDRqi9zfAQnPBSwicY","actionType":{"id":"ohpp.test-marker","version":1},"claims":["action-reviewed","decision-bound"],"created":1800000000,"deadline":1800000900,"generation":1,"id":"YGFiY2RlZmdoaWprbG1ub3BxcnN0dXZ3eHl6e3x9fn8","methods":[{"id":"ohpp.test-signed-review","version":1},{"id":"ohpp.test-signed-review","version":2},{"id":"ohpp.test-alt-review","version":1}],"origin":"https://resolver.example.invalid","policy":{"id":"fixture-policy","version":1},"profile":{"id":"ohpp.strict-decision","version":1},"requester":"fixture-requester","resolver":"fixture-resolver","scope":"fixture-scope","target":"fixture-target"},"v":1}""";
    private const string Read = """{"commit":"9wX8xv_9yy4DPj_Dcj1p4U-0uW6pk423QtUeDKUJ4QE","ref":{"attempt":"gIGCg4SFhoeIiYqLjI2Oj5CRkpOUlZaXmJmam5ydnp8","generation":1,"operation":"YGFiY2RlZmdoaWprbG1ub3BxcnN0dXZ3eHl6e3x9fn8","origin":"https://resolver.example.invalid","requester":"fixture-requester","resolver":"fixture-resolver","scope":"fixture-scope","target":"fixture-target"},"v":1}""";
    private const string Offered = """{"commit":"9wX8xv_9yy4DPj_Dcj1p4U-0uW6pk423QtUeDKUJ4QE","issued":1800000010,"methods":[{"id":"ohpp.test-signed-review","version":1}],"ref":{"attempt":"gIGCg4SFhoeIiYqLjI2Oj5CRkpOUlZaXmJmam5ydnp8","generation":1,"operation":"YGFiY2RlZmdoaWprbG1ub3BxcnN0dXZ3eHl6e3x9fn8","origin":"https://resolver.example.invalid","requester":"fixture-requester","resolver":"fixture-resolver","scope":"fixture-scope","target":"fixture-target"},"until":1800000070,"v":1}""";
    private const string Pending = """{"binding":"IiJGs3jnNIB3pazqpl32G7jMF4p6Z6ODxmb0kJKMGW0","commit":"9wX8xv_9yy4DPj_Dcj1p4U-0uW6pk423QtUeDKUJ4QE","method":{"id":"ohpp.test-signed-review","version":1},"opened":1800000020,"ref":{"attempt":"gIGCg4SFhoeIiYqLjI2Oj5CRkpOUlZaXmJmam5ydnp8","generation":1,"operation":"YGFiY2RlZmdoaWprbG1ub3BxcnN0dXZ3eHl6e3x9fn8","origin":"https://resolver.example.invalid","requester":"fixture-requester","resolver":"fixture-resolver","scope":"fixture-scope","target":"fixture-target"},"state":"pending","until":1800000320,"v":1}""";

    [Theory]
    [InlineData("offer", Offer, Offered, 10)]
    [InlineData("open", Open, Pending, 20)]
    [InlineData("read", Read, Pending, 21)]
    public async Task Dispatches_only_the_inbound_proof_and_binds_reply_to_the_original(
        string route, string body, string snapshot, int offset)
    {
        var lab = new Lab(Epoch + offset);
        var request = lab.Send(route, body);
        using var cancellation = new CancellationTokenSource();
        request.RequestAborted = cancellation.Token;
        lab.Result = new("ok", Bytes(snapshot), route == "offer" ? null : Until);
        lab.OnExecute = proof =>
        {
            lab.Now++;
            // Neither the HTTP feature bag nor a detached backend copy owns the response context.
            request.Request.Headers["Signature"] = "changed";
            proof.Fields.Body[0] ^= 1;
        };

        await lab.Handle(request);

        var call = Assert.Single(lab.Calls);
        Assert.Equal(cancellation.Token, call.Token);
        Assert.Equal(Epoch + offset, call.Request.ReceiptSeconds);
        Assert.Equal(Bytes(body), call.Request.DetachedBodyCopy());
        lab.AssertSigned(request, 200, snapshot);
    }

    [Theory]
    [InlineData("", "E03")]
    [InlineData("{\"v\":1}", "E03")]
    [InlineData("{\"v\":2}", "E04")]
    [InlineData("{\"v\":2} ", "E03")]
    [InlineData(Open, "E03")]
    public async Task Only_authenticated_bytes_receive_route_grammar_errors(string body, string code)
    {
        var lab = new Lab();
        var context = lab.Send("read", body);
        await lab.Handle(context);
        lab.AssertSigned(context, 400, Error(code));
        Assert.Empty(lab.Calls);
    }

    [Theory]
    [InlineData("Signature", "ohpp=:invalid:")]
    [InlineData("Content-Digest", "bad")]
    [InlineData("Signature-Input", "ohpp=();created=1;expires=9")]
    [InlineData("Ohpp-Exchange", "4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uI")]
    public async Task Changed_signed_fields_precede_bad_json(string field, string changed)
    {
        var lab = new Lab();
        var context = lab.Send("read", "{");
        context.Request.Headers[field] = changed;
        await lab.AssertRejected(context, 401);
    }

    [Theory]
    [InlineData("origin", 503)]
    [InlineData("response-purpose", 503)]
    [InlineData("same-key", 503)]
    [InlineData("key-id", 401)]
    [InlineData("request-purpose", 401)]
    [InlineData("signature", 401)]
    public async Task Authority_is_bound_to_the_local_assignment(string change, int status)
    {
        var lab = new Lab();
        var context = lab.Send();
        var held = lab.Admission;
        switch (change)
        {
            case "origin": lab.Admission = held with { Origin = "https://other.invalid" }; break;
            case "response-purpose":
                lab.Admission = held with { Response = held.Response with { Purpose = "request-signature" } };
                break;
            case "same-key":
                lab.Admission = held with { Response = held.Response with { RawPublicKey = held.Request.RawPublicKey } };
                break;
            case "key-id":
                lab.Admission = held with { Request = held.Request with { KeyId = "other" } };
                break;
            case "request-purpose":
                lab.Admission = held with { Request = held.Request with { Intent = WriteIntents.Response } };
                break;
            case "signature":
                var other = new Lab(lab.Now - 1);
                other.Send();
                context.Request.Headers["Signature"] = other.Sent.Signature;
                break;
        }
        await lab.AssertRejected(context, status);
    }

    [Fact]
    public async Task Intake_time_comes_after_the_last_body_byte()
    {
        var lab = new Lab();
        var context = lab.Send();
        context.Request.Body = new ObservedStream(Bytes(Read), () => lab.Now = lab.Sent.Expires);
        await lab.AssertRejected(context, 401);
    }

    [Theory]
    [InlineData("duplicate", 400)]
    [InlineData("combined", 400)]
    [InlineData("framing", 400)]
    [InlineData("trailer", 400)]
    [InlineData("actual-trailer", 400)]
    [InlineData("authorization", 400)]
    [InlineData("cookie", 400)]
    [InlineData("x-http-method-override", 400)]
    [InlineData("wrong-host", 404)]
    [InlineData("wrong-scheme", 404)]
    [InlineData("query", 404)]
    [InlineData("cancel", 404)]
    [InlineData("verb", 405)]
    [InlineData("value", 413)]
    [InlineData("count", 413)]
    [InlineData("total", 413)]
    [InlineData("length", 413)]
    [InlineData("coding", 415)]
    [InlineData("media", 415)]
    public async Task Active_child_enforces_ingress_order(string variation, int status)
    {
        var lab = new Lab();
        var context = lab.Send();
        var feature = context.Features.Get<IHttpRequestFeature>()!;
        var headers = context.Request.Headers;
        switch (variation)
        {
            case "duplicate":
                headers.Append("Signature", "duplicate");
                feature.RawTarget = "/";
                break;
            case "combined": headers["Ohpp-Exchange"] = Exchange + ", " + Exchange; break;
            case "framing":
                context.Request.ContentLength = Bytes(Read).Length;
                headers["Transfer-Encoding"] = "chunked";
                break;
            case "trailer": headers["Trailer"] = "X-Extra"; break;
            case "actual-trailer": context.Features.Set<IHttpRequestTrailersFeature>(new TestTrailers()); break;
            case "wrong-host": headers.Host = Host + ":443"; break;
            case "wrong-scheme": context.Request.Scheme = "http"; break;
            case "query": feature.RawTarget += "?source=alias"; break;
            case "cancel": feature.RawTarget = Prefix + "cancel"; break;
            case "verb": context.Request.Method = "post"; break;
            case "value": headers["X-Limit"] = new string('a', 4097); break;
            case "count": headers["X-Limit"] = new StringValues(Enumerable.Repeat("a", 59).ToArray()); break;
            case "total": headers["X-Limit"] = new StringValues(Enumerable.Repeat(new string('a', 4096), 4).ToArray()); break;
            case "length":
                context.Request.ContentLength = StrictCanonicalJson.MaxBodyBytes + 1;
                headers.ContentType = "text/plain";
                break;
            case "coding": headers["Content-Encoding"] = "identity"; break;
            case "media": headers.ContentType = "application/json; charset=utf-8"; break;
            default: headers[variation] = "forbidden"; break;
        }
        await lab.AssertRejected(context, status);
        if (status == 405) Assert.Equal("POST", context.Response.Headers.Allow.ToString());
    }

    [Fact]
    public async Task Inclusive_intake_caps_still_reach_authentication_and_schema()
    {
        // A signed, noncanonical body distinguishes the inclusive cap from 413 or 401.
        var lab = new Lab();
        var context = lab.Send("read", new string(' ', StrictCanonicalJson.MaxBodyBytes));
        var headers = context.Request.Headers;
        var fields = 64 - headers.Count;
        var budget = 16384 - headers.Sum(pair => pair.Key.Length + pair.Value.ToString().Length + 4)
            - fields * ("X-Pad".Length + 4);
        var values = new string[fields];
        for (int i = 0; i < fields; i++)
        {
            int length = Math.Min(4096, budget - (fields - i - 1));
            values[i] = new string('a', length);
            budget -= length;
        }
        headers["X-Pad"] = new StringValues(values);
        await lab.Handle(context);
        lab.AssertSigned(context, 400, Error("E03"));
    }

    [Fact]
    public async Task Unknown_length_is_read_only_through_first_excess_byte()
    {
        var lab = new Lab();
        var context = lab.Send();
        var body = new MemoryStream(new byte[StrictCanonicalJson.MaxBodyBytes + 100]);
        context.Request.Headers["Transfer-Encoding"] = "chunked";
        context.Request.Body = body;
        await lab.AssertRejected(context, 413);
        Assert.Equal(StrictCanonicalJson.MaxBodyBytes + 1L, body.Position);
    }

    [Fact]
    public async Task The_backend_receives_the_assigned_principal_even_when_the_body_names_another()
    {
        var lab = new Lab();
        lab.Admission = lab.Admission with { Principal = "assigned-principal" };
        var context = lab.Send();
        await lab.Handle(context);
        Assert.Equal("assigned-principal", Assert.Single(lab.Calls).Principal);
        lab.AssertSigned(context, 404, Error("E05"));
    }

    [Theory]
    [InlineData("E06", 409)]
    [InlineData("E07", 410)]
    [InlineData("E08", 409)]
    [InlineData("E09", 503)]
    [InlineData("E10", 409)]
    [InlineData("E11", 422)]
    [InlineData("E15", 410)]
    [InlineData("E14", 503)]
    public async Task Errors_never_serialize_backend_data(string outcome, int status)
    {
        var lab = new Lab { Result = new(outcome, Bytes("private")) };
        var context = lab.Send();
        await lab.Handle(context);
        lab.AssertSigned(context, status, Error(outcome == "E14" ? "E09" : outcome));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Late_pending_becomes_signed_unavailable_without_a_second_read(int lateBy)
    {
        var lab = new Lab(Until - 2) { Result = new("ok", Bytes(Pending), Until) };
        var context = lab.Send();
        lab.OnExecute = _ => lab.Now = Until + lateBy;
        await lab.Handle(context);
        Assert.Single(lab.Calls);
        lab.AssertSigned(context, 503, Error("E09"));
    }

    [Fact]
    public async Task Expired_readback_is_signable_at_equality()
    {
        var expired = Pending.Replace("\",\"commit\":", "\",\"closed\":1800000320,\"commit\":")
            .Replace("\"pending\"", "\"expired\"");
        var lab = new Lab(Until) { Result = new("ok", Bytes(expired)) };
        var context = lab.Send();
        await lab.Handle(context);
        lab.AssertSigned(context, 200, expired);
    }

    [Fact]
    public async Task Time_spent_preparing_the_base_cannot_send_a_late_pending_to_the_signer()
    {
        var lab = new Lab(Until - 1) { Result = new("ok", Bytes(Pending), Until) };
        var context = lab.Send();
        int samples = 0;
        lab.Clock = () =>
        {
            if (++samples == 3) lab.Now = Until;
            return lab.Now;
        };
        await lab.Handle(context);
        Assert.Equal(1, lab.Signatures);
        lab.AssertSigned(context, 503, Error("E09"));
    }

    [Fact]
    public async Task Crossing_the_deadline_in_the_signer_discards_the_stale_signature()
    {
        var lab = new Lab(Until - 1) { Result = new("ok", Bytes(Pending), Until) };
        var context = lab.Send();
        lab.DuringSigning = () => lab.Now = Until;
        await lab.Handle(context);
        Assert.Single(lab.Calls);
        lab.AssertSigned(context, 503, Error("E09"));
    }

    [Theory]
    [InlineData("backend")]
    [InlineData("missing-until")]
    [InlineData("different-until")]
    [InlineData("oversized")]
    [InlineData("extra")]
    [InlineData("future-issued")]
    public async Task Unsafe_snapshot_is_never_disclosed(string failure)
    {
        var lab = new Lab();
        var context = failure == "future-issued" ? lab.Send("offer", Offer) : lab.Send();
        switch (failure)
        {
            case "backend": lab.OnExecute = _ => throw new InvalidOperationException("private"); break;
            case "missing-until": lab.Result = new("ok", Bytes(Pending)); break;
            case "different-until": lab.Result = new("ok", Bytes(Pending), Until + 1); break;
            case "extra": lab.Result = new("ok", Bytes(Pending.Replace("\"opened\"", "\"note\":\"private\",\"opened\"")), Until); break;
            case "oversized": lab.Result = new("ok", new byte[StrictCanonicalJson.MaxBodyBytes + 1]); break;
            case "future-issued": lab.Result = new("ok", Bytes(Offered.Replace("1800000010", "1800000028"))); break;
        }
        await lab.Handle(context);
        lab.AssertSigned(context, 503, Error("E09"));
    }

    [Theory]
    [InlineData("request-expired", 401)]
    [InlineData("backend-auth", 401)]
    [InlineData("clock-rollback", 503)]
    [InlineData("signer-expired", 503)]
    [InlineData("wrong-signer", 503)]
    [InlineData("signer-failed", 503)]
    public async Task Cannot_publish_an_unsafe_signature(string failure, int status)
    {
        var lab = new Lab();
        var context = lab.Send();
        switch (failure)
        {
            case "request-expired": lab.OnExecute = _ => lab.Now = lab.Sent.Expires; break;
            case "backend-auth": lab.Result = new("E02"); break;
            case "clock-rollback": lab.OnExecute = _ => lab.Now--; break;
            case "signer-expired": lab.OnExecute = _ => lab.Now = lab.Response.ValidUntilSeconds; break;
            case "wrong-signer": lab.WrongSigner = true; break;
            case "signer-failed": lab.FailSigning = true; break;
        }
        await lab.Handle(context);
        AssertUnsigned(context, status);
    }

    private static byte[] Bytes(string value) => Encoding.UTF8.GetBytes(value);
    private static string Error(string code) => "{\"code\":\"" + code + "\",\"v\":1}";

    private static void AssertUnsigned(HttpContext context, int status)
    {
        Assert.Equal(status, context.Response.StatusCode);
        Assert.Equal(0L, context.Response.Body.Length);
        Assert.False(context.Response.Headers.ContainsKey("Signature"));
        Assert.False(context.Response.Headers.ContainsKey("Signature-Input"));
    }

    private sealed class Lab(long second = Epoch + 21) : IStrictLabBackend, IStrictLabResponseSigner
    {
        private static readonly Ed25519PrivateKeyParameters RequestKey = Key("request");
        private static readonly Ed25519PrivateKeyParameters ResponseKey = Key("response");

        private static Ed25519PrivateKeyParameters Key(string role) =>
            new(System.Security.Cryptography.SHA256.HashData(Bytes("synthetic-http-test-" + role)), 0);

        private static readonly StrictCredentialExpectation Request = new(
            "lab-request", RequestKey.GeneratePublicKey().GetEncoded(), "request-signature",
            null, Epoch, Epoch + 1000, WriteIntents.Request);

        public StrictLabHttpAdmission Admission = new(Origin, "fixture-requester", Request,
            new StrictCredentialExpectation("lab-reply", ResponseKey.GeneratePublicKey().GetEncoded(),
                "response-signature", null, Epoch, second + 10, WriteIntents.Response));

        public StrictCredentialExpectation Response => Admission.Response;

        public long Now = second;
        public Func<long>? Clock;
        public int Signatures;
        public CapturedSignedRequest Sent { get; private set; } = null!;
        public StrictLabResult Result = new("E05");
        public bool WrongSigner;
        public bool FailSigning;
        public Action? DuringSigning;
        public Action<StrictInboundVerifiedRequest>? OnExecute;
        public List<(StrictInboundVerifiedRequest Request, string Principal, CancellationToken Token)> Calls { get; } = [];

        public Task<StrictLabResult> ExecuteAsync(StrictInboundVerifiedRequest request, string principal,
            CancellationToken cancellationToken)
        {
            Calls.Add((request, principal, cancellationToken));
            OnExecute?.Invoke(request);
            return Task.FromResult(Result);
        }

        public byte[] Sign(ReadOnlySpan<byte> signatureBase)
        {
            Signatures++;
            DuringSigning?.Invoke();
            if (FailSigning) throw new InvalidOperationException("private");
            return SignBytes(WrongSigner ? RequestKey : ResponseKey, signatureBase.ToArray());
        }

        private static byte[] SignBytes(Ed25519PrivateKeyParameters key, byte[] input)
        {
            var signer = new Ed25519Signer();
            signer.Init(true, key);
            signer.BlockUpdate(input, 0, input.Length);
            return signer.GenerateSignature();
        }

        public DefaultHttpContext Send(string route = "read", string body = Read)
        {
            var path = Prefix + route;
            long created = Now - 1, expires = created + 30;
            var bytes = Bytes(body);
            var unsigned = new CapturedSignedRequest("POST", Origin + path, bytes, "application/json",
                StrictSigningBase.ContentDigest(bytes), Exchange, Request.KeyId, created, expires,
                StrictSigningBase.RequestSignatureInput(created, expires, Request.KeyId), "");
            // Inbound base construction permits signing deliberately malformed JSON.
            Assert.True(StrictSigningBase.TryBuildInboundRequestBase(unsigned, out var input));
            Sent = unsigned with { Signature = "ohpp=:" + Convert.ToBase64String(SignBytes(RequestKey, input)) + ":" };
            var context = new DefaultHttpContext();
            context.Features.Get<IHttpRequestFeature>()!.RawTarget = path;
            context.Request.Method = Sent.Method;
            context.Request.Scheme = "https";
            context.Request.Protocol = "HTTP/1.1";
            context.Request.Body = new MemoryStream(bytes);
            var headers = context.Request.Headers;
            headers.Host = Host;
            headers.ContentType = Sent.ContentType;
            headers["Content-Digest"] = Sent.ContentDigestField;
            headers["Ohpp-Exchange"] = Sent.ExchangeId;
            headers["Signature-Input"] = Sent.SignatureInput;
            headers["Signature"] = Sent.Signature;
            context.Response.Body = new MemoryStream();
            return context;
        }

        public Task Handle(HttpContext context)
        {
            var adapter = new StrictLabHttpAdapter(Admission, this, this, () => Clock?.Invoke() ?? Now);
            return adapter.HandleAsync(context, Host);
        }

        public async Task AssertRejected(HttpContext context, int status)
        {
            await Handle(context);
            AssertUnsigned(context, status);
            Assert.Empty(Calls);
        }

        public void AssertSigned(HttpContext context, int status, string body)
        {
            var reply = context.Response;
            var headers = reply.Headers;
            Assert.Equal(status, reply.StatusCode);
            var original = ((MemoryStream)reply.Body).ToArray();
            Assert.Equal(Bytes(body), original);
            var captured = new CapturedSignedResponse(reply.StatusCode, original,
                headers.ContentType.ToString(), headers["Content-Digest"].ToString(),
                headers.CacheControl.ToString(), Response.KeyId, Now, Sent.Expires,
                headers["Signature-Input"].ToString()) { Signature = headers["Signature"].ToString() };
            var held = StrictTransportAuth.RecordLocallySentRequest(Sent,
                new(Request.KeyId, Request.RawPublicKey, Request.ValidFromSeconds, Request.ValidUntilSeconds),
                Sent.TargetUri);
            var verified = StrictTransportAuth.VerifyResponseForRequest(held, captured,
                Response with { ReceiptSeconds = Now });
            Assert.Equal(StrictAuthStatus.Verified, verified.Status);
        }
    }

    private sealed class ObservedStream(byte[] body, Action atEnd) : MemoryStream(body)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var count = await base.ReadAsync(buffer, cancellationToken);
            if (Position == Length) atEnd();
            return count;
        }
    }

    private sealed class TestTrailers : IHttpRequestTrailersFeature
    {
        public bool Available => true;
        public IHeaderDictionary Trailers { get; set; } = new HeaderDictionary { ["X-Extra"] = "value" };
    }
}
