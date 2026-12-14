using System.Text;
using FluentAssertions;
using OHPP.Protocol.Strict;
using Xunit;

namespace OHPP.Protocol.Tests.Unit;

/// <summary>
/// ST-06 closed inbound parsing (Offer/Open/Read) over checked canonical
/// intake, verified against REAL frozen vector bodies (public synthetic
/// constants only). Projection is post-authentication by caller contract;
/// parser never authenticates, never infers authority, never parses action
/// semantics. Unsupported v (E04) distinguished from malformed shape (E03).
/// </summary>
public sealed class StrictInboundParserTests
{
    private static byte[] U8(string s) => Encoding.UTF8.GetBytes(s);
    private static string B64u(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static StrictCanonicalJsonIntake Intake(string body)
    {
        StrictCanonicalJson.TryIntake(U8(body), out var intake).Should().BeTrue($"fixture must be canonical: {body[..Math.Min(60, body.Length)]}");
        return intake!;
    }

    // Frozen exchange bodies (strict-transport-vectors.json fixture/exchanges[0..2].request.bodyUtf8).
    private const string OfferBody = """{"attempt":"gIGCg4SFhoeIiYqLjI2Oj5CRkpOUlZaXmJmam5ydnp8","operation":{"action":"moPsiCSsgrz6cYg-IZIheMTgwqDRqi9zfAQnPBSwicY","actionType":{"id":"ohpp.test-marker","version":1},"claims":["action-reviewed","decision-bound"],"created":1800000000,"deadline":1800000900,"generation":1,"id":"YGFiY2RlZmdoaWprbG1ub3BxcnN0dXZ3eHl6e3x9fn8","methods":[{"id":"ohpp.test-signed-review","version":1},{"id":"ohpp.test-signed-review","version":2},{"id":"ohpp.test-alt-review","version":1}],"origin":"https://resolver.example.invalid","policy":{"id":"fixture-policy","version":1},"profile":{"id":"ohpp.strict-decision","version":1},"requester":"fixture-requester","resolver":"fixture-resolver","scope":"fixture-scope","target":"fixture-target"},"v":1}""";
    private const string OpenBody = """{"action":"eyJraW5kIjoic2V0LW1hcmtlciIsIm5hbWUiOiJzYW1wbGUtbWFya2VyIiwidmFsdWUiOiJibHVlIn0","attempt":"gIGCg4SFhoeIiYqLjI2Oj5CRkpOUlZaXmJmam5ydnp8","method":{"id":"ohpp.test-signed-review","version":1},"offer":"kAYOwmxgvbxaVZlUNUkojaOfps5gh5R8xRBPaKUtbKU","operation":{"action":"moPsiCSsgrz6cYg-IZIheMTgwqDRqi9zfAQnPBSwicY","actionType":{"id":"ohpp.test-marker","version":1},"claims":["action-reviewed","decision-bound"],"created":1800000000,"deadline":1800000900,"generation":1,"id":"YGFiY2RlZmdoaWprbG1ub3BxcnN0dXZ3eHl6e3x9fn8","methods":[{"id":"ohpp.test-signed-review","version":1},{"id":"ohpp.test-signed-review","version":2},{"id":"ohpp.test-alt-review","version":1}],"origin":"https://resolver.example.invalid","policy":{"id":"fixture-policy","version":1},"profile":{"id":"ohpp.strict-decision","version":1},"requester":"fixture-requester","resolver":"fixture-resolver","scope":"fixture-scope","target":"fixture-target"},"v":1}""";
    private const string ReadBody = """{"commit":"9wX8xv_9yy4DPj_Dcj1p4U-0uW6pk423QtUeDKUJ4QE","ref":{"attempt":"gIGCg4SFhoeIiYqLjI2Oj5CRkpOUlZaXmJmam5ydnp8","generation":1,"operation":"YGFiY2RlZmdoaWprbG1ub3BxcnN0dXZ3eHl6e3x9fn8","origin":"https://resolver.example.invalid","requester":"fixture-requester","resolver":"fixture-resolver","scope":"fixture-scope","target":"fixture-target"},"v":1}""";

    [Fact]
    public void FrozenOffer_ParsesTypedImmutable()
    {
        var r = StrictInboundParser.ParseOffer(Intake(OfferBody));
        r.Ok.Should().BeTrue();
        r.Offer!.Operation.Id.Should().Be("YGFiY2RlZmdoaWprbG1ub3BxcnN0dXZ3eHl6e3x9fn8");
        r.Offer.Operation.Requester.Should().Be("fixture-requester");
        r.Offer.Operation.Resolver.Should().Be("fixture-resolver");
        r.Offer.Operation.Origin.Should().Be("https://resolver.example.invalid");
        r.Offer.Operation.Generation.Should().Be(1);
        r.Offer.Operation.ActionType.Should().Be(new StrictVId("ohpp.test-marker", 1));
        r.Offer.Operation.Profile.Should().Be(new StrictVId("ohpp.strict-decision", 1));
        r.Offer.Operation.Methods.Should().HaveCount(3);
        r.Offer.Operation.Methods[1].Should().Be(new StrictVId("ohpp.test-signed-review", 2));
        r.Offer.Operation.Claims.Should().Equal("action-reviewed", "decision-bound");
        r.Offer.Attempt.Should().Be("gIGCg4SFhoeIiYqLjI2Oj5CRkpOUlZaXmJmam5ydnp8");
    }

    [Fact]
    public void FrozenOpen_ParsesActionOpaque()
    {
        var r = StrictInboundParser.ParseOpen(Intake(OpenBody));
        r.Ok.Should().BeTrue();
        r.Open!.Offer.Should().Be("kAYOwmxgvbxaVZlUNUkojaOfps5gh5R8xRBPaKUtbKU");
        r.Open.Method.Should().Be(new StrictVId("ohpp.test-signed-review", 1));
        // Action stays opaque B64u string (never decoded/parsed here).
        r.Open.Action.Should().Be("eyJraW5kIjoic2V0LW1hcmtlciIsIm5hbWUiOiJzYW1wbGUtbWFya2VyIiwidmFsdWUiOiJibHVlIn0");
    }

    [Fact]
    public void FrozenRead_ParsesRefCommit()
    {
        var r = StrictInboundParser.ParseRead(Intake(ReadBody));
        r.Ok.Should().BeTrue();
        r.Read!.Ref.Operation.Should().Be("YGFiY2RlZmdoaWprbG1ub3BxcnN0dXZ3eHl6e3x9fn8");
        r.Read.Ref.Attempt.Should().Be("gIGCg4SFhoeIiYqLjI2Oj5CRkpOUlZaXmJmam5ydnp8");
        r.Read.Commit.Should().Be("9wX8xv_9yy4DPj_Dcj1p4U-0uW6pk423QtUeDKUJ4QE");
    }

    [Fact]
    public void UnsupportedVersion_DistinguishedFromMalformed()
    {
        var v2 = OfferBody.Replace("\"v\":1}", "\"v\":2}");
        StrictInboundParser.ParseOffer(Intake(v2)).Failure.Should().Be(StrictInboundParser.Failure.UnsupportedVersion);
        var v0 = OfferBody.Replace("\"v\":1}", "\"v\":0}");
        StrictInboundParser.ParseOffer(Intake(v0)).Failure.Should().Be(StrictInboundParser.Failure.Malformed);
    }

    [Fact]
    public void UnknownMissingAndBadForms_RejectedMalformed()
    {
        // Unknown top-level member.
        StrictInboundParser.ParseOffer(Intake(OfferBody.Replace("\"v\":1}", "\"v\":1,\"zz\":1}"))).Failure
            .Should().Be(StrictInboundParser.Failure.Malformed);
        // Missing operation member.
        StrictInboundParser.ParseOffer(Intake(OfferBody.Replace("\"attempt\":", "\"attemptX\":"))).Failure
            .Should().Be(StrictInboundParser.Failure.Malformed);
        // Bad Id (uppercase).
        StrictInboundParser.ParseOffer(Intake(OfferBody.Replace("fixture-requester", "Fixture-Requester"))).Failure
            .Should().Be(StrictInboundParser.Failure.Malformed);
        // Bad D32 (padded / wrong length).
        StrictInboundParser.ParseOffer(Intake(OfferBody.Replace("gIGCg4SFhoeIiYqLjI2Oj5CRkpOUlZaXmJmam5ydnp8", "gIGCg4SFhoeIiYqLjI2Oj5CRkpOUlZaXmJmam5ydnp8="))).Failure
            .Should().Be(StrictInboundParser.Failure.Malformed);
        // Duplicate method pair.
        var dup = OfferBody.Replace("\"version\":1},{\"id\":\"ohpp.test-signed-review\",\"version\":2}", "\"version\":1},{\"id\":\"ohpp.test-signed-review\",\"version\":1}");
        StrictInboundParser.ParseOffer(Intake(dup)).Failure.Should().Be(StrictInboundParser.Failure.Malformed);
        // Unsorted claims.
        var unsorted = OfferBody.Replace("[\"action-reviewed\",\"decision-bound\"]", "[\"decision-bound\",\"action-reviewed\"]");
        StrictInboundParser.ParseOffer(Intake(unsorted)).Failure.Should().Be(StrictInboundParser.Failure.Malformed);
        // Unknown nested member in method VId.
        var nested = OpenBody.Replace("\"method\":{\"id\":\"ohpp.test-signed-review\",\"version\":1}", "\"method\":{\"id\":\"ohpp.test-signed-review\",\"version\":1,\"x\":1}");
        StrictInboundParser.ParseOpen(Intake(nested)).Failure.Should().Be(StrictInboundParser.Failure.Malformed);
        // Read with missing ref.
        StrictInboundParser.ParseRead(Intake(ReadBody.Replace("\"ref\":", "\"refX\":"))).Failure
            .Should().Be(StrictInboundParser.Failure.Malformed);
        // Wrong-route shapes do not cross-parse (Open body as Offer).
        StrictInboundParser.ParseOffer(Intake(OpenBody)).Failure.Should().Be(StrictInboundParser.Failure.Malformed);
    }

    [Fact]
    public void IntakeOriginalIsPreservedUnchangedAfterParse()
    {
        var intake = Intake(OfferBody);
        var before = intake.DetachedCopy();
        _ = StrictInboundParser.ParseOffer(intake);
        intake.DetachedCopy().Should().Equal(before);
        Encoding.UTF8.GetString(before).Should().Be(OfferBody);
    }
    [Fact]
    public void MethodsClaims_AreImmutableViews()
    {
        var r = StrictInboundParser.ParseOffer(Intake(OfferBody));
        r.Ok.Should().BeTrue();
        // Returned collections are read-only views; no cast exposes the backing arrays.
        (r.Offer!.Operation.Methods is StrictVId[]).Should().BeFalse();
        (r.Offer.Operation.Claims is string[]).Should().BeFalse();
        // No IList surface exists at all (stronger than read-only): cast refused.
        (r.Offer.Operation.Methods is System.Collections.IList).Should().BeFalse();
        (r.Offer.Operation.Claims is System.Collections.IList).Should().BeFalse();
        r.Offer.Operation.Methods[0].Should().Be(new StrictVId("ohpp.test-signed-review", 1));
        r.Offer.Operation.Claims[0].Should().Be("action-reviewed");
    }

    [Fact]
    public void OpenAction_EncodedBoundBeforeDecode_MaxAcceptedOverRejectedNoncanonicalRejected()
    {
        var maxBody = OpenBody.Replace("eyJraW5kIjoic2V0LW1hcmtlciIsIm5hbWUiOiJzYW1wbGUtbWFya2VyIiwidmFsdWUiOiJibHVlIn0", B64u(new byte[32768]));
        var overBody = OpenBody.Replace("eyJraW5kIjoic2V0LW1hcmtlciIsIm5hbWUiOiJzYW1wbGUtbWFya2VyIiwidmFsdWUiOiJibHVlIn0", B64u(new byte[32769]));
        StrictInboundParser.ParseOpen(Intake(maxBody)).Ok.Should().BeTrue("32768-byte action is the inclusive maximum");
        StrictInboundParser.ParseOpen(Intake(overBody)).Failure.Should().Be(StrictInboundParser.Failure.Malformed, "32769 bytes exceeds the field cap");
        // Noncanonical trailing bits in final quantum ("AB" for 0x00) rejected.
        var noncanon = OpenBody.Replace("eyJraW5kIjoic2V0LW1hcmtlciIsIm5hbWUiOiJzYW1wbGUtbWFya2VyIiwidmFsdWUiOiJibHVlIn0", "AB");
        StrictInboundParser.ParseOpen(Intake(noncanon)).Failure.Should().Be(StrictInboundParser.Failure.Malformed);
        // Empty action rejected (range starts at 1 byte).
        var emptyA = OpenBody.Replace("eyJraW5kIjoic2V0LW1hcmtlciIsIm5hbWUiOiJzYW1wbGUtbWFya2VyIiwidmFsdWUiOiJibHVlIn0", "");
        StrictInboundParser.ParseOpen(Intake(emptyA)).Failure.Should().Be(StrictInboundParser.Failure.Malformed);
    }

    [Fact]
    public void EmptyOrigin_StructurallyValid_AdmittedComparisonStaysCaller()
    {
        // ST-06 declares origin:string; empty string is structurally valid here.
        // Admitted-origin equality remains the caller's authorized-routing check.
        var emptyOrigin = OfferBody.Replace("https://resolver.example.invalid", "");
        var r = StrictInboundParser.ParseOffer(Intake(emptyOrigin));
        r.Ok.Should().BeTrue();
        r.Offer!.Operation.Origin.Should().Be("");
        var emptyOriginRead = ReadBody.Replace("https://resolver.example.invalid", "");
        var rr = StrictInboundParser.ParseRead(Intake(emptyOriginRead));
        rr.Ok.Should().BeTrue();
        rr.Read!.Ref.Origin.Should().Be("");
    }

    [Fact]
    public void MethodsClaims_SyncRootNeverExposesMutableBacking()
    {
        var r = StrictInboundParser.ParseOffer(Intake(OfferBody));
        r.Ok.Should().BeTrue();
        var methods = r.Offer!.Operation.Methods;
        var claims = r.Offer.Operation.Claims;

        // Not ICollection/IList at all: no SyncRoot surface exists to abuse.
        (methods is System.Collections.ICollection).Should().BeFalse();
        (claims is System.Collections.ICollection).Should().BeFalse();
        (methods is System.Collections.IList).Should().BeFalse();
        (claims is System.Collections.IList).Should().BeFalse();
        (methods is StrictVId[]).Should().BeFalse();
        (claims is string[]).Should().BeFalse();

        // Even via IEnumerable casts, enumeration yields detached snapshots:
        // mutating a materialized copy cannot affect the parsed operation.
        var copy = ((System.Collections.IEnumerable)methods).Cast<object>().ToList();
        copy.Clear();
        methods.Should().HaveCount(3);
        claims.Should().HaveCount(2);
        methods[0].Should().Be(new StrictVId("ohpp.test-signed-review", 1));
    }

}
