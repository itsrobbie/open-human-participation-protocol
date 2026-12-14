using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using OHPP.Presentation.Api.Strict.Phone;
using Xunit;

namespace OHPP.Tests.Integration.Api.Strict.Phone;

// No listener. The frozen issuer can only replay the signature of the exact v5 signing input.
public sealed class PhoneDecisionTests
{
    private const string Id = "fixture-request";
    private const string Route = "/ohpp-strict/payment/v1/requests/" + Id + "/decision";
    private const long Epoch = 1893456000000;
    private static readonly JsonElement Vector = LoadVector();

    private static JsonElement LoadVector()
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var file = Path.Combine(dir.FullName, "demo/mock-apps/dotnet/bank/tests/Bank.Tests.OfflineStrict/FrozenAppendix.json");
            if (File.Exists(file)) return JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(file));
        }
        throw new FileNotFoundException("Frozen v5 appendix");
    }

    private static string Token(string name) => Vector.GetProperty("tokens").GetProperty(name).GetProperty("original").GetString()!;
    private static string Point(string name) => Vector.GetProperty("keyPoints").GetProperty(name).GetString()!;
    private static string Digest(string name) => Vector.GetProperty("expectedCommitments").GetProperty(name).GetString()!;
    private static string Proof => Vector.GetProperty("native").GetProperty("assertions").GetProperty("payment").GetProperty("proofB64").GetString()!;
    private static string Body(string decision = "Decision")
    {
        var slot = Vector.GetProperty("cases").GetProperty("positive").GetProperty("manifest").GetProperty("slots")[0];
        var manifest = new { method = "ohpp.apple.app-attest", methodVersion = 1,
            slots = new[] { new { digest = slot.GetProperty("digest"), format = "apple-app-attest-assertion-cbor-1", id = "app-assertion", length = 205 } } };
        return JsonSerializer.Serialize(new { decision = Token(decision), manifest, proofs = new[] { Proof }, review = Token("ReviewConfirm"), v = 1 });
    }

    private static PhoneTime At(int seconds, bool bank = false) =>
        new(bank ? "test-bank-clock" : "test-resolver-clock", Epoch + seconds * 1000, Epoch + seconds * 1000);

    private sealed class Host : IPhoneCustody, IPhoneLease, IPhoneVerifier, IPhoneClock, IPhoneSigner
    {
        public PhoneOpen Open { get; set; } = new(Id, "fixture-operation", 1, "fixture-attester", "open-1", "assignment-1",
            Digest("intent"), Token("Intent"), Token("Capabilities"), At(13));
        public PhoneProjection? Projection { get; set; } = new(Token("Intent"), Token("Capabilities"), Token("ReviewBegin"),
            Token("ReviewConfirm"), Vector.GetProperty("input").GetProperty("terms"), Digest("floor"),
            new("fixture-enrollment-record", Digest("enrollment")), new("fixture-qualification", Digest("qualification")),
            "101", "test-credential", 1, Point("test-credential"), Point("test-app"), At(10), At(11,true),
            At(12,true), At(14,true), At(25,true), "pending");
        public PhonePins Pins { get; set; } = new(new("demo-isolated","test-bank","test-resolver","test-tenant",
            "test-subject","test-registration","https://bank.test","https://resolver.test"),
            "test-bank-clock","test-resolver-clock","fixture-appraisal",
            new("intent-bank",Point("intent-bank")), new("review-bank",Point("review-bank")),
            new("cap-resolver",Point("cap-resolver")), new("receipt-resolver",Point("receipt-resolver")));
        public PhoneTime Received { get; set; } = At(30);
        public PhoneTime Checked { get; set; } = At(32);
        public PhoneStage? Saved { get; private set; }
        public bool Durable = true;
        public bool Granted = true;
        public bool MissingAuthority;
        public bool SharedAuthority;
        private PhoneDecisionAdapter? adapter;
        public bool BadSignature;
        public int Signatures;
        public string ReceiptId => "fixture-resolver-receipt";
        public ValueTask<IPhoneLease?> AcquireAsync(string exchange, CancellationToken ct) =>
            ValueTask.FromResult<IPhoneLease?>(exchange == "channel" ? this : null);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public bool Authorize(IPhoneLease lease, PhonePins pins, string exchange, string resource) =>
            Granted && lease == this && exchange == "channel" && resource == Id;
        public PhoneProjection? Resolve(IPhoneLease lease, PhonePins pins) => Projection;
        public PhoneAuthorities? VerifyGrants(IPhoneLease lease, PhonePins pins, PhoneProjection projection, PhoneTime received, PhoneTime check)
        {
            if (MissingAuthority) return null;
            return new(pins.Scope, Open, new("bank-trust", Digest("floor")),
                new(SharedAuthority ? "bank-trust" : "resolver-registration", Digest("enrollment")),
                new("resolver-appraisal", Digest("intent")), new("vendor-status", Digest("qualification")));
        }
        public PhoneTime FirstReceipt(IPhoneLease lease, string submission) => Received;
        public PhoneTime CheckBound(IPhoneLease lease) => Checked;
        public byte[] SignReceipt(IPhoneLease lease, PhonePoint key, ReadOnlySpan<byte> input)
        {
            Signatures++;
            var token = Token("Receipt");
            var split = token.LastIndexOf('.');
            if (BadSignature || Encoding.ASCII.GetString(input) != token[..split]) return new byte[64];
            return Convert.FromBase64String(token[(split + 1)..].Replace('-', '+').Replace('_', '/') + "==");
        }
        public ValueTask<bool> CommitAsync(PhoneStage? stage, CancellationToken ct)
        {
            if (Durable && stage != null && Saved == null) Saved = stage;
            return ValueTask.FromResult(Durable);
        }

        public async Task<DefaultHttpContext> Send(string body, string target = Route)
        {
            var context = new DefaultHttpContext();
            var request = context.Request;
            request.Method = "POST";
            request.Scheme = "https";
            request.Host = new HostString("resolver.test");
            request.Protocol = "HTTP/1.1";
            request.ContentType = "application/json";
            context.Features.Get<IHttpRequestFeature>()!.RawTarget = target;
            request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
            request.ContentLength = request.Body.Length;
            context.Response.Body = new MemoryStream();
            adapter ??= new PhoneDecisionAdapter(new PhoneDecisionMethod(Pins, this, this, this, this));
            await adapter.HandleAsync(context, "channel");
            return context;
        }
    }

    private static string Reply(HttpContext context) => Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());

    [Fact]
    public async Task FrozenSubmissionYieldsExactSwiftFrameAndHistoricalRetryUnderCurrentAccess()
    {
        var host = new Host();
        var body = Body();
        if (Environment.GetEnvironmentVariable("OHPP_MOBILE_REHEARSAL") is { } directory)
        {
            // Use the exact bytes exported by the Swift signer boundary. File
            // absence or drift must fail the host rehearsal before dispatch.
            var actual = await File.ReadAllBytesAsync(Path.Combine(directory, "decision.json"));
            Assert.Equal(Encoding.UTF8.GetBytes(body), actual);
            body = Encoding.UTF8.GetString(actual);
        }
        var expected = "{\"evidence\":" + body.Replace("\"manifest\":", $"\"intent\":\"{Token("Intent")}\",\"manifest\":")
            .Replace("\"review\":", $"\"receipt\":\"{Token("Receipt")}\",\"review\":")
            + ",\"requestId\":\"fixture-request\",\"status\":\"complete\",\"v\":1}";
        var first = await host.Send(body);
        Assert.Equal(200, first.Response.StatusCode);
        Assert.Equal("application/json", first.Response.ContentType);
        Assert.Equal("no-store", first.Response.Headers.CacheControl.ToString());
        Assert.Equal((long)expected.Length, first.Response.ContentLength);
        Assert.Equal(expected, Reply(first));
        host.Projection = null;
        host.Checked = At(900);
        Assert.Equal(expected, Reply(await host.Send(body)));
        Assert.Equal(1, host.Signatures);
        host.Granted = false;
        Assert.Equal(404, (await host.Send(body)).Response.StatusCode);
    }

    [Theory]
    [InlineData("wrong-binding")]
    [InlineData("signature")]
    [InlineData("proof")]
    [InlineData("format")]
    [InlineData("length")]
    [InlineData("duplicate")]
    [InlineData("export")]
    [InlineData("alias")]
    [InlineData("projection")]
    [InlineData("begin")]
    [InlineData("confirm")]
    [InlineData("missing-authority")]
    [InlineData("shared-authority")]
    [InlineData("role")]
    [InlineData("clock")]
    [InlineData("confirm-edge")]
    [InlineData("overlap")]
    [InlineData("unavailable")]
    public async Task RefusesBeforeReceiptSigning(string fault)
    {
        var h = new Host();
        var body = Body();
        var route = Route;
        var p = h.Projection!;
        switch (fault)
        {
            case "wrong-binding": body = Body("WrongIntentDecision"); break;
            case "signature": body = body.Replace(Token("Decision"), Token("Decision")[..^86] + new string('A',86)); break;
            case "proof": body = body.Replace(Proof, "A" + Proof[1..]); break;
            case "format": body = body.Replace("assertion-cbor", "assertion-json"); break;
            case "length": body = body.Replace(":205}", ":204}"); break;
            case "duplicate": body = body.Replace("\"v\":1", "\"v\":1,\"v\":1"); break;
            case "export": body = "{\"begin\":\"" + Token("ReviewBegin") + "\",\"intent\":\"" + Token("Intent") + "\"," + body[1..]; break;
            case "alias": route += "?retry"; break;
            case "projection": h.Projection = p with { Intent = Token("Decision") }; break;
            case "begin": h.Projection = p with { Begin = p.Confirm }; break;
            case "confirm": h.Projection = p with { Confirm = p.Begin }; break;
            case "missing-authority": h.MissingAuthority = true; break;
            case "shared-authority": h.SharedAuthority = true; break;
            case "role": h.Pins = h.Pins with { Receipt = h.Pins.Review }; break;
            case "clock": h.Checked = At(32,true); break;
            case "confirm-edge": h.Received = At(55); h.Checked = At(56); break;
            case "overlap": h.Received = At(30) with { Hi = Epoch + 31000 }; h.Checked = At(30); break;
            case "unavailable": h.Projection = null; break;
        }
        Assert.NotEqual(200, (await h.Send(body,route)).Response.StatusCode);
        Assert.Equal(0, h.Signatures);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NeverReleasesAnUnverifiedOrUncommittedReceipt(bool badSignature)
    {
        var host = new Host { BadSignature = badSignature, Durable = badSignature };
        Assert.Equal(503, (await host.Send(Body())).Response.StatusCode);
        Assert.Null(host.Saved);
    }
}
