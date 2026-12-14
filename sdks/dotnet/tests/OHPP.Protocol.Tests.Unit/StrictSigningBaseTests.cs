using System.Text;
using FluentAssertions;
using OHPP.Protocol.Strict;
using Xunit;

namespace OHPP.Protocol.Tests.Unit;

/// <summary>
/// Tests for strict ST-05 signing-base construction and the generic ST-07
/// commitment (updated to the unsigned/captured API). Expectations derive
/// from the written ST-05/ST-07 templates. No signatures are verified.
/// </summary>
public sealed class StrictSigningBaseTests
{
    private static byte[] U8(string s) => Encoding.UTF8.GetBytes(s);
    private const string ReqUri = "https://resolver.example.invalid/ohpp/strict/1/read";
    private const string ReqExchange = "4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uI";
    private const string ReqBody = "{\"commit\":\"9wX8xv_9yy4DPj_Dcj1p4U-0uW6pk423QtUeDKUJ4QE\",\"ref\":{\"attempt\":\"gIGCg4SFhoeIiYqLjI2Oj5CRkpOUlZaXmJmam5ydnp8\",\"generation\":1,\"operation\":\"YGFiY2RlZmdoaWprbG1ub3BxcnN0dXZ3eHl6e3x9fn8\",\"origin\":\"https://resolver.example.invalid\",\"requester\":\"fixture-requester\",\"resolver\":\"fixture-resolver\",\"scope\":\"fixture-scope\",\"target\":\"fixture-target\"},\"v\":1}";
    private const string ReqDigest = "sha-256=:cCr6LGNUgS62sRE0A2DUGNxNrGLZeeJHx0dfs/x6xhg=:";
    private const string ReqSigInput = "ohpp=(\"@method\" \"@target-uri\" \"content-type\" \"content-digest\" \"ohpp-exchange\");created=1800000026;expires=1800000056;keyid=\"rq-http-test\";alg=\"ed25519\";tag=\"ohpp-strict-1-request\"";
    private const string ReqSignature = "ohpp=:onrt51HhISM8j+Th3hRvYw5waSKtzqt5G1EVc8OV7e/37AHg5GxCbLKwv2jt/ybayzjmcqjrXzAEmv3GCWWzDg==:";

    private static UnsignedRequest Unsigned(long created = 1800000026, long expires = 1800000056) => new(
        Method: "POST", TargetUri: ReqUri, Body: U8(ReqBody),
        ContentType: "application/json", ExchangeId: ReqExchange,
        KeyId: "rq-http-test", Created: created, Expires: expires);

    private static CapturedSignedRequest Captured() => new(
        Method: "POST", TargetUri: ReqUri, Body: U8(ReqBody), ContentType: "application/json",
        ContentDigestField: ReqDigest, ExchangeId: ReqExchange, KeyId: "rq-http-test",
        Created: 1800000026, Expires: 1800000056, SignatureInput: ReqSigInput, Signature: ReqSignature);

    private static CapturedSignedResponse Response(long created = 1800000027, long expires = 1800000056, byte[]? body = null)
    {
        body ??= U8("{\"v\":1}");
        return new CapturedSignedResponse(200, body, "application/json",
            StrictSigningBase.ContentDigest(body), "no-store", "rz-http-test", created, expires,
            StrictSigningBase.ResponseSignatureInput(created, expires, "rz-http-test"));
    }

    [Fact]
    public void ContentDigest_OverCanonicalOriginalBytes()
    {
        StrictSigningBase.ContentDigest(U8(ReqBody)).Should().Be(ReqDigest);
        StrictSigningBase.ContentDigest(U8("{\"v\":1}")).Should().Be("sha-256=:r7+dDzVgsP13legcQqCnnua2/GfgZPd4Jq7mQsrSjZE=:");
    }

    [Fact]
    public void RequestBase_ExactTemplate()
    {
        var expected =
            "\"@method\": POST\n" +
            "\"@target-uri\": " + ReqUri + "\n" +
            "\"content-type\": application/json\n" +
            "\"content-digest\": " + ReqDigest + "\n" +
            "\"ohpp-exchange\": " + ReqExchange + "\n" +
            "\"@signature-params\": (\"@method\" \"@target-uri\" \"content-type\" \"content-digest\" \"ohpp-exchange\");created=1800000026;expires=1800000056;keyid=\"rq-http-test\";alg=\"ed25519\";tag=\"ohpp-strict-1-request\"";
        StrictSigningBase.TryBuildRequestBase(Unsigned(), out var b64).Should().BeTrue();
        Encoding.UTF8.GetString(b64).Should().Be(expected);
    }

    [Fact]
    public void ResponseBase_IncludesRelatedRequestSignatureInputAndSignature()
    {
        StrictSigningBase.TryBuildInboundResponseBase(Captured(), Response(), out var b).Should().BeTrue();
        var text = Encoding.UTF8.GetString(b);
        text.Should().Contain("\"signature-input\";req: " + ReqSigInput);
        text.Should().Contain("\"signature\";req: " + ReqSignature);
        text.Should().Contain("\"@method\";req: POST");
        text.Should().Contain("\"@status\": 200");
        text.Should().EndWith("\"@signature-params\": (\"@status\" \"content-type\" \"content-digest\" \"cache-control\" \"@method\";req \"@target-uri\";req \"content-digest\";req \"ohpp-exchange\";req \"content-type\";req \"signature-input\";req \"signature\";req);created=1800000027;expires=1800000056;keyid=\"rz-http-test\";alg=\"ed25519\";tag=\"ohpp-strict-1-response\"");
        text.Should().NotEndWith("\n");
    }

    [Fact]
    public void WindowConstraints_EnforcedAtConstruction()
    {
        StrictSigningBase.TryBuildRequestBase(Unsigned(created: 100, expires: 100), out _).Should().BeFalse();
        StrictSigningBase.TryBuildRequestBase(Unsigned(created: 100, expires: 161), out _).Should().BeFalse();
        StrictSigningBase.TryBuildRequestBase(Unsigned(created: 100, expires: 160), out _).Should().BeTrue();
        StrictSigningBase.TryBuildInboundResponseBase(Captured(), Response(created: 1800000056, expires: 1800000060), out _).Should().BeFalse();
        StrictSigningBase.TryBuildInboundResponseBase(Captured(), Response(created: 1800000025), out _).Should().BeFalse();
        StrictSigningBase.TryBuildInboundResponseBase(Captured(), Response(expires: 1800000057), out _).Should().BeFalse();
    }

    [Fact]
    public void AmbiguousOrMalformedContext_RejectedAtThisLayer()
    {
        StrictSigningBase.TryBuildRequestBase(Unsigned() with { ContentType = "text/plain" }, out _).Should().BeFalse();
        StrictSigningBase.TryBuildRequestBase(Unsigned() with { Method = "GET" }, out _).Should().BeFalse();
        StrictSigningBase.TryBuildRequestBase(Unsigned() with { TargetUri = "http://resolver.example.invalid/ohpp/strict/1/read" }, out _).Should().BeFalse();
        StrictSigningBase.TryBuildRequestBase(Unsigned() with { KeyId = "" }, out _).Should().BeFalse();
        StrictSigningBase.TryBuildInboundResponseBase(Captured() with { SignatureInput = ReqSigInput + " " }, Response(), out _).Should().BeFalse();
        StrictSigningBase.TryBuildRequestBase(Unsigned() with { Body = U8("{ \"v\":1}") }, out _).Should().BeFalse();
    }

    [Fact]
    public void GenericCommitment_ST07()
    {
        StrictSigningBase.Commitment("ohpp.strict.1.test", U8("abc")).Should().Be("-_FwBsy900nOYgQPtGba1NWBzIDZEaGy2efsvI7knP4");
        StrictSigningBase.Commitment("ohpp.strict.1.exchange", Array.Empty<byte>()).Should().Be("13bnTIVxIKy0AD6dK4qzNuMx3wnGauCgY6opE4M_byM");
    }

    [Fact]
    public void ExchangeFingerprint_BoundedAndDeterministic()
    {
        var sig64 = new byte[64];
        var fp = StrictSigningBase.ExchangeFingerprint(U8("base-bytes"), U8(ReqBody), "rq-http-test", sig64);
        fp.Should().NotBeNull();
        fp!.Should().HaveLength(43);
        fp.Should().Be(StrictSigningBase.ExchangeFingerprint(U8("base-bytes"), U8(ReqBody), "rq-http-test", sig64));
        // Unbounded/short signature inputs refused before expansion.
        StrictSigningBase.ExchangeFingerprint(U8("base-bytes"), U8(ReqBody), "rq-http-test", U8("sig-bytes")).Should().BeNull();
    }
}
