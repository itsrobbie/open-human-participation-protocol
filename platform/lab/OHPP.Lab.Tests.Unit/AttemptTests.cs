using System.Text;
using System.Text.Json;
using OHPP.Lab.PostgreSql;
using OHPP.Protocol.Strict;
using Xunit;

namespace OHPP.Lab.Tests.Unit;

public class AttemptTests
{
    // Public synthetic marker. Exact originals are independent of the runtime encoder.
    private const string Offer = """{"commit":"9wX8xv_9yy4DPj_Dcj1p4U-0uW6pk423QtUeDKUJ4QE","issued":1800000010,"methods":[{"id":"ohpp.test-signed-review","version":1}],"ref":{"attempt":"gIGCg4SFhoeIiYqLjI2Oj5CRkpOUlZaXmJmam5ydnp8","generation":1,"operation":"YGFiY2RlZmdoaWprbG1ub3BxcnN0dXZ3eHl6e3x9fn8","origin":"https://resolver.example.invalid","requester":"fixture-requester","resolver":"fixture-resolver","scope":"fixture-scope","target":"fixture-target"},"until":1800000070,"v":1}""";
    private const string Open = """{"action":"eyJraW5kIjoic2V0LW1hcmtlciIsIm5hbWUiOiJzYW1wbGUtbWFya2VyIiwidmFsdWUiOiJibHVlIn0","attempt":"gIGCg4SFhoeIiYqLjI2Oj5CRkpOUlZaXmJmam5ydnp8","method":{"id":"ohpp.test-signed-review","version":1},"offer":"kAYOwmxgvbxaVZlUNUkojaOfps5gh5R8xRBPaKUtbKU","operation":{"action":"moPsiCSsgrz6cYg-IZIheMTgwqDRqi9zfAQnPBSwicY","actionType":{"id":"ohpp.test-marker","version":1},"claims":["action-reviewed","decision-bound"],"created":1800000000,"deadline":1800000900,"generation":1,"id":"YGFiY2RlZmdoaWprbG1ub3BxcnN0dXZ3eHl6e3x9fn8","methods":[{"id":"ohpp.test-signed-review","version":1},{"id":"ohpp.test-signed-review","version":2},{"id":"ohpp.test-alt-review","version":1}],"origin":"https://resolver.example.invalid","policy":{"id":"fixture-policy","version":1},"profile":{"id":"ohpp.strict-decision","version":1},"requester":"fixture-requester","resolver":"fixture-resolver","scope":"fixture-scope","target":"fixture-target"},"v":1}""";
    private const string Pending = """{"binding":"IiJGs3jnNIB3pazqpl32G7jMF4p6Z6ODxmb0kJKMGW0","commit":"9wX8xv_9yy4DPj_Dcj1p4U-0uW6pk423QtUeDKUJ4QE","method":{"id":"ohpp.test-signed-review","version":1},"opened":1800000020,"ref":{"attempt":"gIGCg4SFhoeIiYqLjI2Oj5CRkpOUlZaXmJmam5ydnp8","generation":1,"operation":"YGFiY2RlZmdoaWprbG1ub3BxcnN0dXZ3eHl6e3x9fn8","origin":"https://resolver.example.invalid","requester":"fixture-requester","resolver":"fixture-resolver","scope":"fixture-scope","target":"fixture-target"},"state":"pending","until":1800000320,"v":1}""";

    private static OpenDecision Decide(long tick, string body = Open, bool valid = true) =>
        AttemptPolicy.Admit(Encoding.UTF8.GetBytes(body), Encoding.UTF8.GetBytes(Offer), tick,
            (_, _, bytes) => valid && bytes.Span.SequenceEqual("""{"kind":"set-marker","name":"sample-marker","value":"blue"}"""u8)
                ? new ProducerBinding("marker", 1) : null);

    [Fact]
    public void OpenBindsOriginalBytesAndReturnsExactPendingSnapshot()
    {
        var admitted = Decide(1800000020);
        Assert.Null(admitted.Error);
        Assert.Equal(Pending, Encoding.UTF8.GetString(admitted.Attempt!.Snapshot(1800000020)));
    }

    [Fact]
    public void EqualityYieldsLogicalExpiryWithoutChangingOriginal()
    {
        var attempt = Decide(1800000020).Attempt!;
        using var expired = JsonDocument.Parse(attempt.Snapshot(1800000320));
        Assert.Equal("expired", expired.RootElement.GetProperty("state").GetString());
        Assert.Equal(1800000320, expired.RootElement.GetProperty("closed").GetInt64());
        Assert.Equal(Pending, Encoding.UTF8.GetString(attempt.Snapshot(1800000319)));
    }

    [Fact]
    public void OriginalMismatchPrecedesGrammarAndUnsupportedSelectionIsDistinct()
    {
        Assert.Equal("E06", Decide(1800000020, Open.Replace("eyJr", "eyJs"), valid: false).Error);
        Assert.Equal("E03", Decide(1800000020, valid: false).Error);
        Assert.Equal("E11", Decide(1800000020, Open.Replace("review\",\"version\":1},\"offer", "review\",\"version\":2},\"offer")).Error);
    }

    [Fact]
    public void OfferExpiryExclusive() => Assert.Equal("E07", Decide(1800000070).Error);
}
