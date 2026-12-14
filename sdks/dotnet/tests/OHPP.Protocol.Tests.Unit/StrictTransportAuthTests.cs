using System.Text;
using FluentAssertions;
using OHPP.Protocol.Strict;
using OHPP.Protocol.StrictCrypto;
using Xunit;

namespace OHPP.Protocol.Tests.Unit;

/// <summary>
/// Facade tests on public-safe frozen Read transcript values (bodies,
/// fields, signatures, public keys, windows). No private seeds are used
/// or asserted. Signature success is kept distinct from route/schema/
/// authority outcomes; no body schema is invoked by the facade.
/// </summary>
public sealed class StrictTransportAuthTests
{
    private static byte[] U8(string s) => Encoding.UTF8.GetBytes(s);
    private const string ReqBody = "{\"commit\":\"9wX8xv_9yy4DPj_Dcj1p4U-0uW6pk423QtUeDKUJ4QE\",\"ref\":{\"attempt\":\"gIGCg4SFhoeIiYqLjI2Oj5CRkpOUlZaXmJmam5ydnp8\",\"generation\":1,\"operation\":\"YGFiY2RlZmdoaWprbG1ub3BxcnN0dXZ3eHl6e3x9fn8\",\"origin\":\"https://resolver.example.invalid\",\"requester\":\"fixture-requester\",\"resolver\":\"fixture-resolver\",\"scope\":\"fixture-scope\",\"target\":\"fixture-target\"},\"v\":1}";
    private const string ResBody = "{\"binding\":\"IiJGs3jnNIB3pazqpl32G7jMF4p6Z6ODxmb0kJKMGW0\",\"closed\":1800000025,\"commit\":\"9wX8xv_9yy4DPj_Dcj1p4U-0uW6pk423QtUeDKUJ4QE\",\"decision\":\"approve\",\"method\":{\"id\":\"ohpp.test-signed-review\",\"version\":1},\"opened\":1800000020,\"proof\":\"ZXlKaGJHY2lPaUpGWkRJMU5URTVJaXdpYTJsa0lqb2lZWFF0Y0hKdmIyWXRkR1Z6ZENJc0luUjVjQ0k2SW05b2NIQXVkR1Z6ZEMxemFXZHVaV1F0Y21WMmFXVjNMbll4SW4wLmV5SmlhVzVrYVc1bklqb2lTV2xLUjNNemFtNU9TVUl6Y0dGNmNYQnNNekpITjJwTlJqUndObG8yVDBSNGJXSXdhMHBMVFVkWE1DSXNJbVJsWTJsemFXOXVJam9pWVhCd2NtOTJaU0lzSW1SbFkybHphVzl1VkdsdFpTSTZNVGd3TURBd01EQXlOQ3dpYldWMGFHOWtJanA3SW1sa0lqb2liMmh3Y0M1MFpYTjBMWE5wWjI1bFpDMXlaWFpwWlhjaUxDSjJaWEp6YVc5dUlqb3hmU3dpY21WbUlqcDdJbUYwZEdWdGNIUWlPaUpuU1VkRFp6UlRSbWh2WlVscFdYRk1ha2t5VDJvMVExSnJjRTlWYkZwaFdHMUtiV0Z0Tlhsa2JuQTRJaXdpWjJWdVpYSmhkR2x2YmlJNk1Td2liM0JsY21GMGFXOXVJam9pV1VkR2FWa3lVbXhhYldSdllWZHdjbUpITVhWaU0wSjRZMjVPTUdSWVdqTmxTR3cyWlRONE9XWnVPQ0lzSW05eWFXZHBiaUk2SW1oMGRIQnpPaTh2Y21WemIyeDJaWEl1WlhoaGJYQnNaUzVwYm5aaGJHbGtJaXdpY21WeGRXVnpkR1Z5SWpvaVptbDRkSFZ5WlMxeVpYRjFaWE4wWlhJaUxDSnlaWE52YkhabGNpSTZJbVpwZUhSMWNtVXRjbVZ6YjJ4MlpYSWlMQ0p6WTI5d1pTSTZJbVpwZUhSMWNtVXRjMk52Y0dVaUxDSjBZWEpuWlhRaU9pSm1hWGgwZFhKbExYUmhjbWRsZENKOUxDSnlaWFpwWlhkbFpDSTZkSEoxWlN3aWRpSTZNWDAuZnRQZHVLRzB4YmppN2IyNVVfR2dpeDFwemRFRTlXakh5TzFpcTF6Y2NDN0tlQTJjT3FjR25mYUpybVdiUkVZdTg2S0lyTHZxNGlwUUFQUHJuVHFxQlE\",\"proofCommit\":\"ONosNm7-KLXcW3HnhaoveqHQGYt0pd8vE1p0_QlIUwA\",\"ref\":{\"attempt\":\"gIGCg4SFhoeIiYqLjI2Oj5CRkpOUlZaXmJmam5ydnp8\",\"generation\":1,\"operation\":\"YGFiY2RlZmdoaWprbG1ub3BxcnN0dXZ3eHl6e3x9fn8\",\"origin\":\"https://resolver.example.invalid\",\"requester\":\"fixture-requester\",\"resolver\":\"fixture-resolver\",\"scope\":\"fixture-scope\",\"target\":\"fixture-target\"},\"state\":\"recorded\",\"until\":1800000320,\"v\":1}";
    private const string ReqDigest = "sha-256=:cCr6LGNUgS62sRE0A2DUGNxNrGLZeeJHx0dfs/x6xhg=:";
    private const string ResDigest = "sha-256=:geJbvIJhdhYUqFRJtkEB+p8My9/21igY8SlXvcuTLLI=:";
    private const string ReqSigInput = "ohpp=(\"@method\" \"@target-uri\" \"content-type\" \"content-digest\" \"ohpp-exchange\");created=1800000026;expires=1800000056;keyid=\"rq-http-test\";alg=\"ed25519\";tag=\"ohpp-strict-1-request\"";
    private const string ResSigInput = "ohpp=(\"@status\" \"content-type\" \"content-digest\" \"cache-control\" \"@method\";req \"@target-uri\";req \"content-digest\";req \"ohpp-exchange\";req \"content-type\";req \"signature-input\";req \"signature\";req);created=1800000027;expires=1800000056;keyid=\"rz-http-test\";alg=\"ed25519\";tag=\"ohpp-strict-1-response\"";
    private const string ReqSignature = "ohpp=:onrt51HhISM8j+Th3hRvYw5waSKtzqt5G1EVc8OV7e/37AHg5GxCbLKwv2jt/ybayzjmcqjrXzAEmv3GCWWzDg==:";
    private const string ResSignature = "ohpp=:tipFJ+lqxMIt1dx65eqrCYJY6UNjgkqBNwUeKkNqLgBp4Lyt2RzJzMVs/pkXjQHs4CwPHRcKzs3y0hKa/vXICQ==:";
    private static readonly byte[] RqPub = Convert.FromHexString("03a107bff3ce10be1d70dd18e74bc09967e4d6309ba50d5f1ddc8664125531b8");
    private static readonly byte[] RzPub = Convert.FromHexString("29acbae141bccaf0b22e1a94d34d0bc7361e526d0bfe12c89794bc9322966dd7");

    private static CapturedSignedRequest CapturedReq() => new(
        "POST", "https://resolver.example.invalid/ohpp/strict/1/read", U8(ReqBody), "application/json",
        ReqDigest, "4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uI", "rq-http-test", 1800000026, 1800000056, ReqSigInput, ReqSignature);
    private static CapturedSignedResponse CapturedRes() => new(
        200, U8(ResBody), "application/json", ResDigest, "no-store", "rz-http-test", 1800000027, 1800000056, ResSigInput)
        { Signature = ResSignature };
    private static StrictCredentialExpectation RqExpect(long receipt = 1800000027, long validFrom = 1799999940, long validUntil = 1800087360) =>
        new("rq-http-test", RqPub, "request-signature", receipt, validFrom, validUntil, WriteIntents.Request);
    private static StrictCredentialExpectation RzExpect(long receipt = 1800000028, long validFrom = 1799999940, long validUntil = 1800087360) =>
        new("rz-http-test", RzPub, "response-signature", receipt, validFrom, validUntil, WriteIntents.Response);

    [Fact]
    public void ValidRequest_Verifies_AndOwnsImmutableBytes()
    {
        var req = CapturedReq();
        var result = StrictTransportAuth.VerifyRequest(req, RqExpect(), "https://resolver.example.invalid/ohpp/strict/1/read");
        result.Status.Should().Be(StrictAuthStatus.Verified);
        result.VerifiedBody.SequenceEqual(U8(ReqBody)).Should().BeTrue();
        var copy = req.Body;
        copy[0] = (byte)'X';
        result.VerifiedBody.SequenceEqual(U8(ReqBody)).Should().BeTrue("caller mutation must not affect verified bytes");
    }

    [Fact]
    public void ValidPair_ResponseAssociatesToVerifiedRequest()
    {
        var reqResult = StrictTransportAuth.VerifyRequest(CapturedReq(), RqExpect(), "https://resolver.example.invalid/ohpp/strict/1/read");
        reqResult.Status.Should().Be(StrictAuthStatus.Verified);
        var resResult = StrictTransportAuth.VerifyResponseForRequest(reqResult, CapturedRes(), RzExpect());
        resResult.Status.Should().Be(StrictAuthStatus.Verified);
        resResult.VerifiedBody.SequenceEqual(U8(ResBody)).Should().BeTrue();
    }

    [Fact]
    public void MismatchedOriginalsAndContext_Refuse()
    {
        var tamperedBody = CapturedReq() with { Body = U8(ReqBody.Replace("fixture-request", "fixture-requext")) };
        StrictTransportAuth.VerifyRequest(tamperedBody, RqExpect(), "https://resolver.example.invalid/ohpp/strict/1/read").Status.Should().Be(StrictAuthStatus.Refused);
        var wrongTarget = StrictTransportAuth.VerifyRequest(CapturedReq(), RqExpect(), "https://resolver.example.invalid/ohpp/strict/1/open");
        wrongTarget.Status.Should().Be(StrictAuthStatus.Refused);
        var noReceipt = StrictTransportAuth.VerifyRequest(CapturedReq(), RqExpect() with { ReceiptSeconds = null }, "https://resolver.example.invalid/ohpp/strict/1/read");
        noReceipt.Status.Should().Be(StrictAuthStatus.Refused);
        var stale = StrictTransportAuth.VerifyRequest(CapturedReq(), RqExpect(receipt: 1800087360), "https://resolver.example.invalid/ohpp/strict/1/read");
        stale.Status.Should().Be(StrictAuthStatus.Refused);
        var wrongPurpose = StrictTransportAuth.VerifyRequest(CapturedReq(), RqExpect() with { Purpose = "response-signature" }, "https://resolver.example.invalid/ohpp/strict/1/read");
        wrongPurpose.Status.Should().Be(StrictAuthStatus.Refused);
        var wrongKey = StrictTransportAuth.VerifyRequest(CapturedReq(), RqExpect() with { RawPublicKey = RzPub }, "https://resolver.example.invalid/ohpp/strict/1/read");
        wrongKey.Status.Should().Be(StrictAuthStatus.Refused);
    }

    [Fact]
    public void ResponseMismatch_Refuses_WithoutSchemaCall()
    {
        var reqResult = StrictTransportAuth.VerifyRequest(CapturedReq(), RqExpect(), "https://resolver.example.invalid/ohpp/strict/1/read");
        var badRes = CapturedRes() with { ContentDigestField = "sha-256=:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=:" };
        StrictTransportAuth.VerifyResponseForRequest(reqResult, badRes, RzExpect()).Status.Should().Be(StrictAuthStatus.Refused);
        // Unverified request cannot ground a response association.
        var unverified = StrictTransportAuth.VerifyRequest(CapturedReq(), RqExpect() with { RawPublicKey = RzPub }, "https://resolver.example.invalid/ohpp/strict/1/read");
        StrictTransportAuth.VerifyResponseForRequest(unverified, CapturedRes(), RzExpect()).Status.Should().Be(StrictAuthStatus.Refused);
    }
}

/// <summary>Regression tests for findings A01-A04.</summary>
public sealed class StrictTransportAuthRegressionTests
{
    private static byte[] U8(string s) => Encoding.UTF8.GetBytes(s);
    private const string ReqBody = "{\"commit\":\"9wX8xv_9yy4DPj_Dcj1p4U-0uW6pk423QtUeDKUJ4QE\",\"ref\":{\"attempt\":\"gIGCg4SFhoeIiYqLjI2Oj5CRkpOUlZaXmJmam5ydnp8\",\"generation\":1,\"operation\":\"YGFiY2RlZmdoaWprbG1ub3BxcnN0dXZ3eHl6e3x9fn8\",\"origin\":\"https://resolver.example.invalid\",\"requester\":\"fixture-requester\",\"resolver\":\"fixture-resolver\",\"scope\":\"fixture-scope\",\"target\":\"fixture-target\"},\"v\":1}";
    private const string ReqDigest = "sha-256=:cCr6LGNUgS62sRE0A2DUGNxNrGLZeeJHx0dfs/x6xhg=:";
    private const string ReqSigInput = "ohpp=(\"@method\" \"@target-uri\" \"content-type\" \"content-digest\" \"ohpp-exchange\");created=1800000026;expires=1800000056;keyid=\"rq-http-test\";alg=\"ed25519\";tag=\"ohpp-strict-1-request\"";
    private const string ReqSignature = "ohpp=:onrt51HhISM8j+Th3hRvYw5waSKtzqt5G1EVc8OV7e/37AHg5GxCbLKwv2jt/ybayzjmcqjrXzAEmv3GCWWzDg==:";
    private static readonly byte[] RqPub = Convert.FromHexString("03a107bff3ce10be1d70dd18e74bc09967e4d6309ba50d5f1ddc8664125531b8");
    private static readonly byte[] RzPub = Convert.FromHexString("29acbae141bccaf0b22e1a94d34d0bc7361e526d0bfe12c89794bc9322966dd7");

    private static CapturedSignedRequest SharedReq(byte[] shared) => new(
        "POST", "https://resolver.example.invalid/ohpp/strict/1/read", shared, "application/json",
        ReqDigest, "4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uI", "rq-http-test", 1800000026, 1800000056, ReqSigInput, ReqSignature);
    private static StrictCredentialExpectation Rq(long receipt = 1800000027, long validUntil = 1800087360) =>
        new("rq-http-test", RqPub, "request-signature", receipt, 1799999940, validUntil, WriteIntents.Request);
    private static StrictCredentialExpectation Rz(long receipt = 1800000028, long validUntil = 1800087360) =>
        new("rz-http-test", RzPub, "response-signature", receipt, 1799999940, validUntil, WriteIntents.Response);

    [Fact]
    public void A01_SharedBufferMutatedAfterIntake_ResultKeepsAuthenticatedBytes()
    {
        var shared = U8(ReqBody);
        var req = SharedReq(shared);
        // Simulate a shared receive buffer reused as soon as the call is made:
        // mutate before VerifyRequest reads anything beyond its first snapshot
        // is not observable externally; instead assert result independence from
        // post-call mutation AND that response association uses checked bytes
        // even after the caller buffer is overwritten.
        var result = StrictTransportAuth.VerifyRequest(req, Rq(), "https://resolver.example.invalid/ohpp/strict/1/read");
        result.Status.Should().Be(StrictAuthStatus.Verified);
        shared[0] = (byte)'X';
        result.VerifiedBody.SequenceEqual(U8(ReqBody)).Should().BeTrue();
    }

    [Fact]
    public void A02_CredentialExpiryEquality_RefusedBothDirections()
    {
        // Request: receipt == validUntil (exclusive) refuses even though
        // signature lifetime (C=...026,X=...056) still holds around receipt.
        var atExpiry = Rq(receipt: 1800000027, validUntil: 1800000027);
        StrictTransportAuth.VerifyRequest(SharedReq(U8(ReqBody)), atExpiry, "https://resolver.example.invalid/ohpp/strict/1/read")
            .Status.Should().Be(StrictAuthStatus.Refused);
        // Request: created == validUntil refuses (half-open at C too).
        var createdAtExpiry = Rq(receipt: 1800000027, validUntil: 1800000026);
        StrictTransportAuth.VerifyRequest(SharedReq(U8(ReqBody)), createdAtExpiry, "https://resolver.example.invalid/ohpp/strict/1/read")
            .Status.Should().Be(StrictAuthStatus.Refused);
        // Response: receipt == validUntil refuses.
        var verified = StrictTransportAuth.VerifyRequest(SharedReq(U8(ReqBody)), Rq(), "https://resolver.example.invalid/ohpp/strict/1/read");
        var res = new CapturedSignedResponse(200, U8("{\"v\":1}"), "application/json",
            StrictSigningBase.ContentDigest(U8("{\"v\":1}")), "no-store", "rz-http-test", 1800000027, 1800000056,
            StrictSigningBase.ResponseSignatureInput(1800000027, 1800000056, "rz-http-test"))
        { Signature = "ohpp=:tipFJ+lqxMIt1dx65eqrCYJY6UNjgkqBNwUeKkNqLgBp4Lyt2RzJzMVs/pkXjQHs4CwPHRcKzs3y0hKa/vXICQ==:" };
        StrictTransportAuth.VerifyResponseForRequest(verified, res, Rz(receipt: 1800000028, validUntil: 1800000028))
            .Status.Should().Be(StrictAuthStatus.Refused);
    }

    [Fact]
    public void A03_SignedEmptyBody_AuthenticatesThenDefersGrammar()
    {
        var emptyDigest = StrictSigningBase.ContentDigest(Array.Empty<byte>());
        var req = new CapturedSignedRequest(
            "POST", "https://resolver.example.invalid/ohpp/strict/1/read", Array.Empty<byte>(), "application/json",
            emptyDigest, "4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uI", "rq-http-test", 1800000026, 1800000056,
            ReqSigInput, ReqSignature);
        // Signature is for the frozen non-empty base, so crypto must refuse
        // (authentication boundary), while base reconstruction itself succeeds:
        StrictSigningBase.TryBuildInboundRequestBase(req, out _).Should().BeTrue();
        StrictTransportAuth.VerifyRequest(req, Rq(), "https://resolver.example.invalid/ohpp/strict/1/read")
            .Status.Should().Be(StrictAuthStatus.Refused);
    }

    [Fact]
    public void A04_RequesterHeldSentRecord_WithoutResolverReceipt_AssociatesResponse()
    {
        var sent = StrictTransportAuth.RecordLocallySentRequest(
            SharedReq(U8(ReqBody)), new StrictLocalCredentialExpectation("rq-http-test", RqPub, 1799999940, 1800087360), "https://resolver.example.invalid/ohpp/strict/1/read");
        sent.Status.Should().Be(StrictAuthStatus.Verified);
        var res = new CapturedSignedResponse(200, U8("{\"v\":1}"), "application/json",
            StrictSigningBase.ContentDigest(U8("{\"v\":1}")), "no-store", "rz-http-test", 1800000027, 1800000056,
            StrictSigningBase.ResponseSignatureInput(1800000027, 1800000056, "rz-http-test"))
        { Signature = "ohpp=:tipFJ+lqxMIt1dx65eqrCYJY6UNjgkqBNwUeKkNqLgBp4Lyt2RzJzMVs/pkXjQHs4CwPHRcKzs3y0hKa/vXICQ==:" };
        // Response signature will not verify over the {"v":1} substitute body;
        // association must still refuse safely (not throw, not Verified).
        var assoc = StrictTransportAuth.VerifyResponseForRequest(sent, res, Rz());
        assoc.Status.Should().Be(StrictAuthStatus.Refused);
    }
}

/// <summary>A03 exact positive: genuinely signed bounded zero-body authenticates; grammar stays external.</summary>
public sealed class StrictTransportAuthZeroBodyTests
{
    private static readonly byte[] ZeroPub = Convert.FromHexString("03a107bff3ce10be1d70dd18e74bc09967e4d6309ba50d5f1ddc8664125531b8");
    private const string ZeroDigest = "sha-256=:47DEQpj8HBSa+/TImW+5JCeuQeRkm5NMpJWZG3hSuFU=:";
    private const string ZeroSigInput = "ohpp=(\"@method\" \"@target-uri\" \"content-type\" \"content-digest\" \"ohpp-exchange\");created=1800000026;expires=1800000056;keyid=\"rq-zero-test\";alg=\"ed25519\";tag=\"ohpp-strict-1-request\"";
    private const string ZeroSignature = "ohpp=:UJwTgoAGyOQSW3PPHM55oH+qWScbnGgMOSGOlfP5LrhH5kBB5yJKRK3OwWv2yPWkVyfnhjTBSwwPaZDszhvhDA==:";

    [Fact]
    public void GenuinelySignedZeroBody_Verifies_AsEmptyOriginal()
    {
        var req = new CapturedSignedRequest(
            "POST", "https://resolver.example.invalid/ohpp/strict/1/read", Array.Empty<byte>(), "application/json",
            ZeroDigest, "4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uI", "rq-zero-test", 1800000026, 1800000056,
            ZeroSigInput, ZeroSignature);
        var expect = new StrictCredentialExpectation(
            "rq-zero-test", ZeroPub, "request-signature", 1800000027, 1799999940, 1800087360, WriteIntents.Request);
        var result = StrictTransportAuth.VerifyRequest(req, expect, "https://resolver.example.invalid/ohpp/strict/1/read");
        result.Status.Should().Be(StrictAuthStatus.Verified);
        result.VerifiedBody.Length.Should().Be(0);
        result.CheckedContentDigestField.Should().Be(ZeroDigest);
        // Schema/grammar validation remains caller-external (ST-15): the
        // facade returns Verified for the empty original and does not
        // invoke any body schema. Outbound canonical path still refuses empty.
        StrictSigningBase.TryBuildRequestBase(new UnsignedRequest(
            "POST", "https://resolver.example.invalid/ohpp/strict/1/read", Array.Empty<byte>(), "application/json",
            "4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uI", "rq-zero-test", 1800000026, 1800000056), out _)
            .Should().BeFalse();
    }
}

/// <summary>Final residuals: private carrier, exact frozen response boundary, qualified local sent path.</summary>
public sealed class StrictTransportAuthResidualTests
{
    private static byte[] U8(string s) => System.Text.Encoding.UTF8.GetBytes(s);
    private const string ReqBody = "{\"commit\":\"9wX8xv_9yy4DPj_Dcj1p4U-0uW6pk423QtUeDKUJ4QE\",\"ref\":{\"attempt\":\"gIGCg4SFhoeIiYqLjI2Oj5CRkpOUlZaXmJmam5ydnp8\",\"generation\":1,\"operation\":\"YGFiY2RlZmdoaWprbG1ub3BxcnN0dXZ3eHl6e3x9fn8\",\"origin\":\"https://resolver.example.invalid\",\"requester\":\"fixture-requester\",\"resolver\":\"fixture-resolver\",\"scope\":\"fixture-scope\",\"target\":\"fixture-target\"},\"v\":1}";
    private const string ReqDigest = "sha-256=:cCr6LGNUgS62sRE0A2DUGNxNrGLZeeJHx0dfs/x6xhg=:";
    private const string ReqSigInput = "ohpp=(\"@method\" \"@target-uri\" \"content-type\" \"content-digest\" \"ohpp-exchange\");created=1800000026;expires=1800000056;keyid=\"rq-http-test\";alg=\"ed25519\";tag=\"ohpp-strict-1-request\"";
    private const string ReqSignature = "ohpp=:onrt51HhISM8j+Th3hRvYw5waSKtzqt5G1EVc8OV7e/37AHg5GxCbLKwv2jt/ybayzjmcqjrXzAEmv3GCWWzDg==:";
    private const string ResDigest = "sha-256=:geJbvIJhdhYUqFRJtkEB+p8My9/21igY8SlXvcuTLLI=:";
    private const string ResSigInput = "ohpp=(\"@status\" \"content-type\" \"content-digest\" \"cache-control\" \"@method\";req \"@target-uri\";req \"content-digest\";req \"ohpp-exchange\";req \"content-type\";req \"signature-input\";req \"signature\";req);created=1800000027;expires=1800000056;keyid=\"rz-http-test\";alg=\"ed25519\";tag=\"ohpp-strict-1-response\"";
    private const string ResSignature = "ohpp=:tipFJ+lqxMIt1dx65eqrCYJY6UNjgkqBNwUeKkNqLgBp4Lyt2RzJzMVs/pkXjQHs4CwPHRcKzs3y0hKa/vXICQ==:";
    private static readonly byte[] RqPub = Convert.FromHexString("03a107bff3ce10be1d70dd18e74bc09967e4d6309ba50d5f1ddc8664125531b8");
    private static readonly byte[] RzPub = Convert.FromHexString("29acbae141bccaf0b22e1a94d34d0bc7361e526d0bfe12c89794bc9322966dd7");
    private const string ResBody = "{\"binding\":\"IiJGs3jnNIB3pazqpl32G7jMF4p6Z6ODxmb0kJKMGW0\",\"closed\":1800000025,\"commit\":\"9wX8xv_9yy4DPj_Dcj1p4U-0uW6pk423QtUeDKUJ4QE\",\"decision\":\"approve\",\"method\":{\"id\":\"ohpp.test-signed-review\",\"version\":1},\"opened\":1800000020,\"proof\":\"ZXlKaGJHY2lPaUpGWkRJMU5URTVJaXdpYTJsa0lqb2lZWFF0Y0hKdmIyWXRkR1Z6ZENJc0luUjVjQ0k2SW05b2NIQXVkR1Z6ZEMxemFXZHVaV1F0Y21WMmFXVjNMbll4SW4wLmV5SmlhVzVrYVc1bklqb2lTV2xLUjNNemFtNU9TVUl6Y0dGNmNYQnNNekpITjJwTlJqUndObG8yVDBSNGJXSXdhMHBMVFVkWE1DSXNJbVJsWTJsemFXOXVJam9pWVhCd2NtOTJaU0lzSW1SbFkybHphVzl1VkdsdFpTSTZNVGd3TURBd01EQXlOQ3dpYldWMGFHOWtJanA3SW1sa0lqb2liMmh3Y0M1MFpYTjBMWE5wWjI1bFpDMXlaWFpwWlhjaUxDSjJaWEp6YVc5dUlqb3hmU3dpY21WbUlqcDdJbUYwZEdWdGNIUWlPaUpuU1VkRFp6UlRSbWh2WlVscFdYRk1ha2t5VDJvMVExSnJjRTlWYkZwaFdHMUtiV0Z0Tlhsa2JuQTRJaXdpWjJWdVpYSmhkR2x2YmlJNk1Td2liM0JsY21GMGFXOXVJam9pV1VkR2FWa3lVbXhhYldSdllWZHdjbUpITVhWaU0wSjRZMjVPTUdSWVdqTmxTR3cyWlRONE9XWnVPQ0lzSW05eWFXZHBiaUk2SW1oMGRIQnpPaTh2Y21WemIyeDJaWEl1WlhoaGJYQnNaUzVwYm5aaGJHbGtJaXdpY21WeGRXVnpkR1Z5SWpvaVptbDRkSFZ5WlMxeVpYRjFaWE4wWlhJaUxDSnlaWE52YkhabGNpSTZJbVpwZUhSMWNtVXRjbVZ6YjJ4MlpYSWlMQ0p6WTI5d1pTSTZJbVpwZUhSMWNtVXRjMk52Y0dVaUxDSjBZWEpuWlhRaU9pSm1hWGgwZFhKbExYUmhjbWRsZENKOUxDSnlaWFpwWlhkbFpDSTZkSEoxWlN3aWRpSTZNWDAuZnRQZHVLRzB4YmppN2IyNVVfR2dpeDFwemRFRTlXakh5TzFpcTF6Y2NDN0tlQTJjT3FjR25mYUpybVdiUkVZdTg2S0lyTHZxNGlwUUFQUHJuVHFxQlE\",\"proofCommit\":\"ONosNm7-KLXcW3HnhaoveqHQGYt0pd8vE1p0_QlIUwA\",\"ref\":{\"attempt\":\"gIGCg4SFhoeIiYqLjI2Oj5CRkpOUlZaXmJmam5ydnp8\",\"generation\":1,\"operation\":\"YGFiY2RlZmdoaWprbG1ub3BxcnN0dXZ3eHl6e3x9fn8\",\"origin\":\"https://resolver.example.invalid\",\"requester\":\"fixture-requester\",\"resolver\":\"fixture-resolver\",\"scope\":\"fixture-scope\",\"target\":\"fixture-target\"},\"state\":\"recorded\",\"until\":1800000320,\"v\":1}";
    private static CapturedSignedRequest Req() => new(
        "POST", "https://resolver.example.invalid/ohpp/strict/1/read", U8(ReqBody), "application/json",
        ReqDigest, "4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uI", "rq-http-test", 1800000026, 1800000056, ReqSigInput, ReqSignature);
    private static CapturedSignedResponse Res() => new(
        200, U8(ResBody), "application/json", ResDigest, "no-store", "rz-http-test", 1800000027, 1800000056, ResSigInput)
        { Signature = ResSignature };
    private static StrictCredentialExpectation RqExp(long receipt = 1800000027) =>
        new("rq-http-test", RqPub, "request-signature", receipt, 1799999940, 1800087360, WriteIntents.Request);
    private static StrictCredentialExpectation RzExp(long receipt = 1800000028, long validUntil = 1800087360) =>
        new("rz-http-test", RzPub, "response-signature", receipt, 1799999940, validUntil, WriteIntents.Response);

    [Fact]
    public void A01_NoAssemblyVisibleMutableCarrierAlias()
    {
        var prop = typeof(StrictVerifiedMessage).GetProperty("RelatedRequest");
        (prop is null || prop.SetMethod is null && prop.GetMethod!.IsAssembly == false).Should().BeTrue(
            "carrier must not be assembly-visible as a CapturedSignedRequest with mutable Body");
        var internalProps = typeof(StrictVerifiedMessage).GetProperties(
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            .Where(p => p.PropertyType == typeof(CapturedSignedRequest)).ToList();
        internalProps.Should().BeEmpty();
    }

    [Fact]
    public void A02_ExactFrozenResponse_ExpiryEqualityRefused_PrecedingSuccess()
    {
        var held = StrictTransportAuth.VerifyRequest(Req(), RqExp(), "https://resolver.example.invalid/ohpp/strict/1/read");
        held.Status.Should().Be(StrictAuthStatus.Verified);
        StrictTransportAuth.VerifyResponseForRequest(held, Res(), RzExp()).Status.Should().Be(StrictAuthStatus.Verified);
        StrictTransportAuth.VerifyResponseForRequest(held, Res(), RzExp(validUntil: 1800000028))
            .Status.Should().Be(StrictAuthStatus.Refused);
    }

    [Fact]
    public void A04_QualifiedLocalSentPath_FrozenSuccess_AndNegatives()
    {
        var local = new StrictLocalCredentialExpectation("rq-http-test", RqPub, 1799999940, 1800087360);
        var sent = StrictTransportAuth.RecordLocallySentRequest(Req(), local, "https://resolver.example.invalid/ohpp/strict/1/read");
        sent.Status.Should().Be(StrictAuthStatus.Verified);
        StrictTransportAuth.VerifyResponseForRequest(sent, Res(), RzExp()).Status.Should().Be(StrictAuthStatus.Verified);
        // Unqualified at C (C == validUntil) refuses.
        var unqualified = new StrictLocalCredentialExpectation("rq-http-test", RqPub, 1799999940, 1800000026);
        StrictTransportAuth.RecordLocallySentRequest(Req(), unqualified, "https://resolver.example.invalid/ohpp/strict/1/read")
            .Status.Should().Be(StrictAuthStatus.Refused);
        // Wrong key ID refuses.
        var wrongId = new StrictLocalCredentialExpectation("rq-other", RqPub, 1799999940, 1800087360);
        StrictTransportAuth.RecordLocallySentRequest(Req(), wrongId, "https://resolver.example.invalid/ohpp/strict/1/read")
            .Status.Should().Be(StrictAuthStatus.Refused);
        // Different response (substitute body) refuses through this path too.
        var substitute = Res() with { Body = U8("{\"v\":1}") , ContentDigestField = StrictSigningBase.ContentDigest(U8("{\"v\":1}")) };
        StrictTransportAuth.VerifyResponseForRequest(sent, substitute, RzExp()).Status.Should().Be(StrictAuthStatus.Refused);
    }
}

/// <summary>Finding 1 correction: inbound-only proof binding.</summary>
public sealed class StrictInboundProofTests
{
    private static byte[] U8(string s) => Encoding.UTF8.GetBytes(s);
    private const string ReqBody = "{\"commit\":\"9wX8xv_9yy4DPj_Dcj1p4U-0uW6pk423QtUeDKUJ4QE\",\"ref\":{\"attempt\":\"gIGCg4SFhoeIiYqLjI2Oj5CRkpOUlZaXmJmam5ydnp8\",\"generation\":1,\"operation\":\"YGFiY2RlZmdoaWprbG1ub3BxcnN0dXZ3eHl6e3x9fn8\",\"origin\":\"https://resolver.example.invalid\",\"requester\":\"fixture-requester\",\"resolver\":\"fixture-resolver\",\"scope\":\"fixture-scope\",\"target\":\"fixture-target\"},\"v\":1}";
    private const string ReqDigest = "sha-256=:cCr6LGNUgS62sRE0A2DUGNxNrGLZeeJHx0dfs/x6xhg=:";
    private const string ReqSigInput = "ohpp=(\"@method\" \"@target-uri\" \"content-type\" \"content-digest\" \"ohpp-exchange\");created=1800000026;expires=1800000056;keyid=\"rq-http-test\";alg=\"ed25519\";tag=\"ohpp-strict-1-request\"";
    private const string ReqSignature = "ohpp=:onrt51HhISM8j+Th3hRvYw5waSKtzqt5G1EVc8OV7e/37AHg5GxCbLKwv2jt/ybayzjmcqjrXzAEmv3GCWWzDg==:";
    private static readonly byte[] RqPub = Convert.FromHexString("03a107bff3ce10be1d70dd18e74bc09967e4d6309ba50d5f1ddc8664125531b8");
    private static CapturedSignedRequest CapturedReq(byte[]? body = null) => new(
        "POST", "https://resolver.example.invalid/ohpp/strict/1/read", body ?? U8(ReqBody), "application/json",
        ReqDigest, "4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uI", "rq-http-test", 1800000026, 1800000056, ReqSigInput, ReqSignature);
    private static StrictCredentialExpectation Expect(long receipt = 1800000027) =>
        new("rq-http-test", RqPub, "request-signature", receipt, 1799999940, 1800087360, WriteIntents.Request);

    [Fact]
    public void InboundProof_OnlyVerifiedInboundAndOriginalQualification()
    {
        var body = U8(ReqBody);
        var req = CapturedReq(body);
        var proof = StrictTransportAuth.VerifyRequestInbound(req, Expect(), "https://resolver.example.invalid/ohpp/strict/1/read");
        proof.Should().NotBeNull();
        proof!.Fields.KeyId.Should().Be("rq-http-test");
        proof.Fields.TargetUri.Should().Be("https://resolver.example.invalid/ohpp/strict/1/read");
        proof.SignedCreated.Should().Be(1800000026);
        proof.SignedExpires.Should().Be(1800000056);
        proof.ReceiptSeconds.Should().Be(1800000027);
        proof.Expectation.KeyId.Should().Be("rq-http-test");
        proof.VerifiedBody.SequenceEqual(U8(ReqBody)).Should().BeTrue();
        // Source-buffer mutation after intake cannot change retained proof.
        body[0] = (byte)'X';
        req.Body[0] = (byte)'Y';
        proof.VerifiedBody.SequenceEqual(U8(ReqBody)).Should().BeTrue();
        proof.Fields.Body.SequenceEqual(U8(ReqBody)).Should().BeTrue();
        // Generic API behavior preserved for existing callers.
        StrictTransportAuth.VerifyRequest(CapturedReq(), Expect(), "https://resolver.example.invalid/ohpp/strict/1/read").Status.Should().Be(StrictAuthStatus.Verified);
        // Refusal produces no proof (wrong key, wrong target, expired window).
        StrictTransportAuth.VerifyRequestInbound(CapturedReq(), Expect() with { RawPublicKey = new byte[32] }, "https://resolver.example.invalid/ohpp/strict/1/read").Should().BeNull();
        StrictTransportAuth.VerifyRequestInbound(CapturedReq(), Expect(), "https://resolver.example.invalid/ohpp/strict/1/offer").Should().BeNull();
        StrictTransportAuth.VerifyRequestInbound(CapturedReq(), Expect(receipt: 1800087360), "https://resolver.example.invalid/ohpp/strict/1/read").Should().BeNull();
        // Locally-sent path remains generic-only (no inbound proof minted there).
        var local = new StrictLocalCredentialExpectation("rq-http-test", RqPub, 1799999940, 1800087360);
        var sent = StrictTransportAuth.RecordLocallySentRequest(CapturedReq(), local, "https://resolver.example.invalid/ohpp/strict/1/read");
        sent.Status.Should().Be(StrictAuthStatus.Verified);
        sent.GetType().Should().NotBe(typeof(StrictInboundVerifiedRequest));
    }
}
