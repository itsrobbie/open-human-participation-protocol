using System.Text;
using FluentAssertions;
using OHPP.Protocol.Strict;
using Xunit;

namespace OHPP.Protocol.Tests.Unit;

/// <summary>
/// Focused-correction tests: unsigned vs captured-signed requests, exact
/// frozen Read bodies/bases, digest equality, canonical Signature/D32,
/// bounded URI/fields, 15-digit seconds, inbound reconstruction ordering,
/// response Signature-Input verification, ASCII domain + bounded
/// fingerprint inputs with the exact independent frozen value.
/// Synthetic transcript constants only; no signature verification here.
/// </summary>
public sealed class StrictSigningBaseCorrectionTests
{
    private static byte[] U8(string s) => Encoding.UTF8.GetBytes(s);
    private const string Uri = "https://resolver.example.invalid/ohpp/strict/1/read";
    private const string Exchange = "4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uI";
    private const string ReqBody = "{\"commit\":\"9wX8xv_9yy4DPj_Dcj1p4U-0uW6pk423QtUeDKUJ4QE\",\"ref\":{\"attempt\":\"gIGCg4SFhoeIiYqLjI2Oj5CRkpOUlZaXmJmam5ydnp8\",\"generation\":1,\"operation\":\"YGFiY2RlZmdoaWprbG1ub3BxcnN0dXZ3eHl6e3x9fn8\",\"origin\":\"https://resolver.example.invalid\",\"requester\":\"fixture-requester\",\"resolver\":\"fixture-resolver\",\"scope\":\"fixture-scope\",\"target\":\"fixture-target\"},\"v\":1}";
    private const string ReqDigest = "sha-256=:cCr6LGNUgS62sRE0A2DUGNxNrGLZeeJHx0dfs/x6xhg=:";
    private const string ReqSigInput = "ohpp=(\"@method\" \"@target-uri\" \"content-type\" \"content-digest\" \"ohpp-exchange\");created=1800000026;expires=1800000056;keyid=\"rq-http-test\";alg=\"ed25519\";tag=\"ohpp-strict-1-request\"";
    private const string ReqSignature = "ohpp=:onrt51HhISM8j+Th3hRvYw5waSKtzqt5G1EVc8OV7e/37AHg5GxCbLKwv2jt/ybayzjmcqjrXzAEmv3GCWWzDg==:";
    private const string ResBody = "{\"binding\":\"IiJGs3jnNIB3pazqpl32G7jMF4p6Z6ODxmb0kJKMGW0\",\"closed\":1800000025,\"commit\":\"9wX8xv_9yy4DPj_Dcj1p4U-0uW6pk423QtUeDKUJ4QE\",\"decision\":\"approve\",\"method\":{\"id\":\"ohpp.test-signed-review\",\"version\":1},\"opened\":1800000020,\"proof\":\"ZXlKaGJHY2lPaUpGWkRJMU5URTVJaXdpYTJsa0lqb2lZWFF0Y0hKdmIyWXRkR1Z6ZENJc0luUjVjQ0k2SW05b2NIQXVkR1Z6ZEMxemFXZHVaV1F0Y21WMmFXVjNMbll4SW4wLmV5SmlhVzVrYVc1bklqb2lTV2xLUjNNemFtNU9TVUl6Y0dGNmNYQnNNekpITjJwTlJqUndObG8yVDBSNGJXSXdhMHBMVFVkWE1DSXNJbVJsWTJsemFXOXVJam9pWVhCd2NtOTJaU0lzSW1SbFkybHphVzl1VkdsdFpTSTZNVGd3TURBd01EQXlOQ3dpYldWMGFHOWtJanA3SW1sa0lqb2liMmh3Y0M1MFpYTjBMWE5wWjI1bFpDMXlaWFpwWlhjaUxDSjJaWEp6YVc5dUlqb3hmU3dpY21WbUlqcDdJbUYwZEdWdGNIUWlPaUpuU1VkRFp6UlRSbWh2WlVscFdYRk1ha2t5VDJvMVExSnJjRTlWYkZwaFdHMUtiV0Z0Tlhsa2JuQTRJaXdpWjJWdVpYSmhkR2x2YmlJNk1Td2liM0JsY21GMGFXOXVJam9pV1VkR2FWa3lVbXhhYldSdllWZHdjbUpITVhWaU0wSjRZMjVPTUdSWVdqTmxTR3cyWlRONE9XWnVPQ0lzSW05eWFXZHBiaUk2SW1oMGRIQnpPaTh2Y21WemIyeDJaWEl1WlhoaGJYQnNaUzVwYm5aaGJHbGtJaXdpY21WeGRXVnpkR1Z5SWpvaVptbDRkSFZ5WlMxeVpYRjFaWE4wWlhJaUxDSnlaWE52YkhabGNpSTZJbVpwZUhSMWNtVXRjbVZ6YjJ4MlpYSWlMQ0p6WTI5d1pTSTZJbVpwZUhSMWNtVXRjMk52Y0dVaUxDSjBZWEpuWlhRaU9pSm1hWGgwZFhKbExYUmhjbWRsZENKOUxDSnlaWFpwWlhkbFpDSTZkSEoxWlN3aWRpSTZNWDAuZnRQZHVLRzB4YmppN2IyNVVfR2dpeDFwemRFRTlXakh5TzFpcTF6Y2NDN0tlQTJjT3FjR25mYUpybVdiUkVZdTg2S0lyTHZxNGlwUUFQUHJuVHFxQlE\",\"proofCommit\":\"ONosNm7-KLXcW3HnhaoveqHQGYt0pd8vE1p0_QlIUwA\",\"ref\":{\"attempt\":\"gIGCg4SFhoeIiYqLjI2Oj5CRkpOUlZaXmJmam5ydnp8\",\"generation\":1,\"operation\":\"YGFiY2RlZmdoaWprbG1ub3BxcnN0dXZ3eHl6e3x9fn8\",\"origin\":\"https://resolver.example.invalid\",\"requester\":\"fixture-requester\",\"resolver\":\"fixture-resolver\",\"scope\":\"fixture-scope\",\"target\":\"fixture-target\"},\"state\":\"recorded\",\"until\":1800000320,\"v\":1}";
    private const string ResDigest = "sha-256=:geJbvIJhdhYUqFRJtkEB+p8My9/21igY8SlXvcuTLLI=:";

    private static CapturedSignedRequest Captured() => new(
        Method: "POST", TargetUri: Uri, Body: U8(ReqBody), ContentType: "application/json",
        ContentDigestField: ReqDigest, ExchangeId: Exchange, KeyId: "rq-http-test",
        Created: 1800000026, Expires: 1800000056, SignatureInput: ReqSigInput, Signature: ReqSignature);

    private static UnsignedRequest Unsigned() => new(
        Method: "POST", TargetUri: Uri, Body: U8(ReqBody), ContentType: "application/json",
        ExchangeId: Exchange, KeyId: "rq-http-test", Created: 1800000026, Expires: 1800000056);

    [Fact]
    public void FrozenRead_RequestAndResponseBases_ByteEqual()
    {
        StrictSigningBase.TryBuildRequestBase(Unsigned(), out var reqBase).Should().BeTrue();
        var expectedReq =
            "\"@method\": POST\n\"@target-uri\": " + Uri + "\n\"content-type\": application/json\n" +
            "\"content-digest\": " + ReqDigest + "\n\"ohpp-exchange\": " + Exchange + "\n" +
            "\"@signature-params\": (\"@method\" \"@target-uri\" \"content-type\" \"content-digest\" \"ohpp-exchange\");created=1800000026;expires=1800000056;keyid=\"rq-http-test\";alg=\"ed25519\";tag=\"ohpp-strict-1-request\"";
        Encoding.UTF8.GetString(reqBase).Should().Be(expectedReq);

        var resp = new CapturedSignedResponse(
            Status: 200, Body: U8(ResBody), ContentType: "application/json", ContentDigestField: ResDigest,
            CacheControl: "no-store", KeyId: "rz-http-test", Created: 1800000027, Expires: 1800000056,
            SignatureInput: "ohpp=(\"@status\" \"content-type\" \"content-digest\" \"cache-control\" \"@method\";req \"@target-uri\";req \"content-digest\";req \"ohpp-exchange\";req \"content-type\";req \"signature-input\";req \"signature\";req);created=1800000027;expires=1800000056;keyid=\"rz-http-test\";alg=\"ed25519\";tag=\"ohpp-strict-1-response\"");
        StrictSigningBase.TryBuildInboundResponseBase(Captured(), resp, out var resBase).Should().BeTrue();
        var expectedRes =
            "\"@status\": 200\n" +
            "\"content-type\": application/json\n" +
            "\"content-digest\": sha-256=:geJbvIJhdhYUqFRJtkEB+p8My9/21igY8SlXvcuTLLI=:\n" +
            "\"cache-control\": no-store\n" +
            "\"@method\";req: POST\n" +
            "\"@target-uri\";req: https://resolver.example.invalid/ohpp/strict/1/read\n" +
            "\"content-digest\";req: sha-256=:cCr6LGNUgS62sRE0A2DUGNxNrGLZeeJHx0dfs/x6xhg=:\n" +
            "\"ohpp-exchange\";req: 4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uI\n" +
            "\"content-type\";req: application/json\n" +
            "\"signature-input\";req: ohpp=(\"@method\" \"@target-uri\" \"content-type\" \"content-digest\" \"ohpp-exchange\");created=1800000026;expires=1800000056;keyid=\"rq-http-test\";alg=\"ed25519\";tag=\"ohpp-strict-1-request\"\n" +
            "\"signature\";req: ohpp=:onrt51HhISM8j+Th3hRvYw5waSKtzqt5G1EVc8OV7e/37AHg5GxCbLKwv2jt/ybayzjmcqjrXzAEmv3GCWWzDg==:\n" +
            "\"@signature-params\": (\"@status\" \"content-type\" \"content-digest\" \"cache-control\" \"@method\";req \"@target-uri\";req \"content-digest\";req \"ohpp-exchange\";req \"content-type\";req \"signature-input\";req \"signature\";req);created=1800000027;expires=1800000056;keyid=\"rz-http-test\";alg=\"ed25519\";tag=\"ohpp-strict-1-response\"";
        Encoding.UTF8.GetString(resBase).Should().Be(expectedRes);
    }

    [Fact]
    public void DigestMismatch_Refused_BothDirections_AndNoOverride()
    {
        var badReq = Captured() with { ContentDigestField = "sha-256=:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=:" };
        StrictSigningBase.TryBuildInboundResponseBase(badReq, new CapturedSignedResponse(200, U8(ResBody), "application/json", ResDigest, "no-store", "rz-http-test", 1800000027, 1800000056, StrictSigningBase.ResponseSignatureInput(1800000027, 1800000056, "rz-http-test")), out _).Should().BeFalse();
        var badRes = new CapturedSignedResponse(200, U8(ResBody), "application/json", "sha-256=:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=:", "no-store", "rz-http-test", 1800000027, 1800000056, StrictSigningBase.ResponseSignatureInput(1800000027, 1800000056, "rz-http-test"));
        StrictSigningBase.TryBuildInboundResponseBase(Captured(), badRes, out _).Should().BeFalse();
    }

    [Fact]
    public void UnsignedNeedsNoSignature_CapturedRequiresCanonicalSignatureAndD32()
    {
        StrictSigningBase.TryBuildRequestBase(Unsigned(), out _).Should().BeTrue();
        // Non-canonical signature (unpadded) refused in captured context.
        var bad = Captured() with { Signature = "ohpp=:onrt51HhISM8j+Th3hRvYw5waSKtzqt5G1EVc8OV7e_37AHg5GxCbLKwv2jt/ybayzjmcqjrXzAEmv3GCWWzDg==:" };
        var resp = new CapturedSignedResponse(200, U8(ResBody), "application/json", ResDigest, "no-store", "rz-http-test", 1800000027, 1800000056, StrictSigningBase.ResponseSignatureInput(1800000027, 1800000056, "rz-http-test"));
        StrictSigningBase.TryBuildInboundResponseBase(bad, resp, out _).Should().BeFalse();
        // Non-canonical D32 trailing bits refused.
        var badD32 = Captured() with { ExchangeId = "4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uJ" };
        StrictSigningBase.TryBuildInboundResponseBase(badD32, resp, out _).Should().BeFalse();
    }

    [Fact]
    public void BoundedUriAndFifteenDigitSeconds_AndResponseInputVerified()
    {
        var badUri = Unsigned() with { TargetUri = "https://exa mple.invalid/" };
        StrictSigningBase.TryBuildRequestBase(badUri, out _).Should().BeFalse();
        var bigSeconds = Unsigned() with { Created = 9999999999999999L, Expires = 9999999999999999L + 30 };
        StrictSigningBase.TryBuildRequestBase(bigSeconds, out _).Should().BeFalse();
        var resp = new CapturedSignedResponse(200, U8(ResBody), "application/json", ResDigest, "no-store", "rz-http-test", 1800000027, 1800000056, "ohpp=WRONG");
        StrictSigningBase.TryBuildInboundResponseBase(Captured(), resp, out _).Should().BeFalse();
    }

    [Fact]
    public void InboundReconstruction_DoesNotRequireCanonicalBodyFirst()
    {
        // Inbound path hashes bounded original bytes before any ST-04
        // appraisal: a non-canonical (whitespace) body whose digest field
        // matches its bytes still reconstructs the base (ST-15 order).
        var body = U8("{ \"v\":1}");
        var digest = StrictSigningBase.ContentDigest(body);
        var req = Captured() with { Body = body, ContentDigestField = digest };
        var resp = new CapturedSignedResponse(200, U8(ResBody), "application/json", ResDigest, "no-store", "rz-http-test", 1800000027, 1800000056, StrictSigningBase.ResponseSignatureInput(1800000027, 1800000056, "rz-http-test"));
        StrictSigningBase.TryBuildInboundResponseBase(req, resp, out _).Should().BeTrue();
    }

    [Fact]
    public void Commitment_AsciiDomainOnly_AndExactFrozenFingerprint()
    {
        Action badDomain = () => StrictSigningBase.Commitment("ohpp.strict.1.tést", U8("abc"));
        badDomain.Should().Throw<ArgumentException>();
        var sigBytes = Convert.FromBase64String(ReqSignature["ohpp=:".Length..^1]);
        var fp = StrictSigningBase.ExchangeFingerprint(
            U8("\"@method\": POST\n\"@target-uri\": " + Uri + "\n\"content-type\": application/json\n\"content-digest\": " + ReqDigest + "\n\"ohpp-exchange\": " + Exchange + "\n\"@signature-params\": (\"@method\" \"@target-uri\" \"content-type\" \"content-digest\" \"ohpp-exchange\");created=1800000026;expires=1800000056;keyid=\"rq-http-test\";alg=\"ed25519\";tag=\"ohpp-strict-1-request\""),
            U8(ReqBody), "rq-http-test", sigBytes);
        fp.Should().Be("SV7prkLeXWhoVJ-yKU0KJ_8qywHrnlT0DHVKwwwcDOk");
    }
}

/// <summary>Final ST-05 items: exact signature length guard and complete frozen response base equality.</summary>
public sealed class StrictSigningBaseFinalTests
{
    private static byte[] U8(string s) => Encoding.UTF8.GetBytes(s);
    private const string Uri = "https://resolver.example.invalid/ohpp/strict/1/read";
    private const string Exchange = "4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uI";
    private const string ReqBody2 = "{\"commit\":\"9wX8xv_9yy4DPj_Dcj1p4U-0uW6pk423QtUeDKUJ4QE\",\"ref\":{\"attempt\":\"gIGCg4SFhoeIiYqLjI2Oj5CRkpOUlZaXmJmam5ydnp8\",\"generation\":1,\"operation\":\"YGFiY2RlZmdoaWprbG1ub3BxcnN0dXZ3eHl6e3x9fn8\",\"origin\":\"https://resolver.example.invalid\",\"requester\":\"fixture-requester\",\"resolver\":\"fixture-resolver\",\"scope\":\"fixture-scope\",\"target\":\"fixture-target\"},\"v\":1}";
    private const string ReqDigest2 = "sha-256=:cCr6LGNUgS62sRE0A2DUGNxNrGLZeeJHx0dfs/x6xhg=:";
    private const string ReqSigInput2 = "ohpp=(\"@method\" \"@target-uri\" \"content-type\" \"content-digest\" \"ohpp-exchange\");created=1800000026;expires=1800000056;keyid=\"rq-http-test\";alg=\"ed25519\";tag=\"ohpp-strict-1-request\"";
    private const string ReqSignature2 = "ohpp=:onrt51HhISM8j+Th3hRvYw5waSKtzqt5G1EVc8OV7e/37AHg5GxCbLKwv2jt/ybayzjmcqjrXzAEmv3GCWWzDg==:";
    private const string ResDigest2 = "sha-256=:geJbvIJhdhYUqFRJtkEB+p8My9/21igY8SlXvcuTLLI=:";
    private const string ResSigInput2 = "ohpp=(\"@status\" \"content-type\" \"content-digest\" \"cache-control\" \"@method\";req \"@target-uri\";req \"content-digest\";req \"ohpp-exchange\";req \"content-type\";req \"signature-input\";req \"signature\";req);created=1800000027;expires=1800000056;keyid=\"rz-http-test\";alg=\"ed25519\";tag=\"ohpp-strict-1-response\"";

    private static CapturedSignedRequest Captured2() => new(
        "POST", Uri, U8(ReqBody2), "application/json", ReqDigest2, Exchange,
        "rq-http-test", 1800000026, 1800000056, ReqSigInput2, ReqSignature2);

    private static CapturedSignedResponse Response2() => new(
        200, U8("{\"v\":1}"), "application/json",
        StrictSigningBase.ContentDigest(U8("{\"v\":1}")), "no-store",
        "rz-http-test", 1800000027, 1800000056, ResSigInput2);

    [Theory]
    [InlineData("ohpp=:")]
    [InlineData("ohpp=:A")]
    [InlineData("ohpp=:AA:")]
    [InlineData("ohpp=:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=:")]
    public void ShortAndOffBySignatureFields_RefusedWithoutThrowing(string signature)
    {
        var req = Captured2() with { Signature = signature };
        Action act = () => StrictSigningBase.TryBuildInboundResponseBase(req, Response2(), out _);
        act.Should().NotThrow();
        StrictSigningBase.TryBuildInboundResponseBase(req, Response2(), out _).Should().BeFalse();
    }

    [Fact]
    public void ExactLengthSignature_Accepted_OneCharOverAndUnder_Refused()
    {
        // Correct frozen signature is 95 chars total ("ohpp=:" + 88 + ":").
        ReqSignature2.Length.Should().Be(95);
        StrictSigningBase.TryBuildInboundResponseBase(Captured2(), Response2(), out _).Should().BeTrue();
        var oneShort = Captured2() with { Signature = ReqSignature2[..94] };
        StrictSigningBase.TryBuildInboundResponseBase(oneShort, Response2(), out _).Should().BeFalse();
        var oneOver = Captured2() with { Signature = ReqSignature2 + "A" };
        StrictSigningBase.TryBuildInboundResponseBase(oneOver, Response2(), out _).Should().BeFalse();
        var longField = Captured2() with { Signature = "ohpp=:" + new string('A', 5000) + ":" };
        StrictSigningBase.TryBuildInboundResponseBase(longField, Response2(), out _).Should().BeFalse();
    }
}
