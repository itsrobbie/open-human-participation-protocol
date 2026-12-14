using System.Text;
using FluentAssertions;
using OHPP.Protocol.Strict;
using Xunit;

namespace OHPP.Protocol.Tests.Unit;

/// <summary>
/// Deterministic tests for the production strict canonical JSON intake
/// helper (ST-04 subset). Expectations derive from the written ST-04 text
/// and RFC 8785: UTF-8 JCS bytes, no BOM/final newline, duplicate names
/// rejected, integer lexemes in decimal ASCII without sign/fraction/
/// exponent/leading zeros (max 9007199254740991), literals true/false/null
/// accepted at the generic boundary, depth 12, 32 members, 64 array
/// elements, 4096 raw name-content bytes, 175000 decoded string bytes,
/// 262144 body cap, byte equality with JCS before any typed projection.
/// </summary>
public sealed class StrictJsonIntakeTests
{
    private static byte[] U8(string s) => Encoding.UTF8.GetBytes(s);

    [Fact]
    public void ExactPassedOriginal_RetainedUnchanged()
    {
        var original = U8("{\"a\":1,\"b\":[0,9007199254740991,\"x\"]}");
        var result = StrictCanonicalJson.TryIntake(original, out var accepted);
        result.Should().BeTrue();
        accepted.Should().NotBeNull();
        accepted!.Original.SequenceEqual(original).Should().BeTrue();
    }

    [Fact]
    public void LiteralsAcceptedAtGenericBoundary_IncludingBothBooleans()
    {
        StrictCanonicalJson.TryIntake(U8("{\"a\":true,\"b\":false,\"c\":null}"), out _).Should().BeTrue();
        // ST-17 shape: reviewed boolean in both values.
        StrictCanonicalJson.TryIntake(U8("{\"decision\":\"approve\",\"reviewed\":true}"), out _).Should().BeTrue();
        StrictCanonicalJson.TryIntake(U8("{\"decision\":\"decline\",\"reviewed\":false}"), out _).Should().BeTrue();
        StrictCanonicalJson.TryIntake(U8("true"), out _).Should().BeTrue();
        StrictCanonicalJson.TryIntake(U8("null"), out _).Should().BeTrue();
    }

    [Fact]
    public void OrderingAndEncoding_CanonicalJcsAccepted_NoncanonicalRejected()
    {
        StrictCanonicalJson.TryIntake(U8("{\"a\":1,\"b\":2}"), out _).Should().BeTrue();
        StrictCanonicalJson.TryIntake(U8("{\"b\":2,\"a\":1}"), out _).Should().BeFalse("keys must be in JCS order");
        StrictCanonicalJson.TryIntake(U8("{ \"a\":1}"), out _).Should().BeFalse("no insignificant whitespace in JCS");
        StrictCanonicalJson.TryIntake(U8("{\"a\":1}\n"), out _).Should().BeFalse("no final newline");
        var bom = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(U8("{\"a\":1}")).ToArray();
        StrictCanonicalJson.TryIntake(bom, out _).Should().BeFalse();
        StrictCanonicalJson.TryIntake(U8("{\"\\u0061\":1}"), out _).Should().BeFalse("JCS uses minimal escapes");
        StrictCanonicalJson.TryIntake(U8("{\"a\":\"é\"}"), out _).Should().BeTrue();
    }

    [Fact]
    public void CanonicalScalarText_ControlsAndSupplementaryPreserved()
    {
        // Required lowercase control escape is canonical JCS spelling.
        StrictCanonicalJson.TryIntake(U8("{\"a\":\"\\u0001\"}"), out var c1).Should().BeTrue();
        // Named short escapes canonical; long spelling of \n is not.
        StrictCanonicalJson.TryIntake(U8("{\"a\":\"x\\ny\"}"), out _).Should().BeTrue();
        StrictCanonicalJson.TryIntake(U8("{\"a\":\"x\\u000ay\"}"), out _).Should().BeFalse();
        // Uppercase hex in required escape is noncanonical.
        StrictCanonicalJson.TryIntake(U8("{\"a\":\"\\u000B\"}"), out _).Should().BeFalse();
        StrictCanonicalJson.TryIntake(U8("{\"a\":\"\\u000b\"}"), out _).Should().BeTrue();
        // Literal supplementary scalar in value and name.
        StrictCanonicalJson.TryIntake(U8("{\"a\":\"😀\"}"), out var sup).Should().BeTrue();
        sup.Should().NotBeNull();
        StrictCanonicalJson.TryIntake(U8("{\"😀\":1}"), out _).Should().BeTrue();
        // Escaped spelling of a literal-emitted scalar is noncanonical.
        StrictCanonicalJson.TryIntake(U8("{\"a\":\"\\ud83d\\ude00\"}"), out _).Should().BeFalse();
        // Redundant escape of quote/solidus handling: JCS emits \" and \\ only.
        StrictCanonicalJson.TryIntake(U8("{\"a\":\"\\/\"}"), out _).Should().BeFalse();
        StrictCanonicalJson.TryIntake(U8("{\"a\":\"\\\"\"}"), out _).Should().BeTrue();
    }

    [Fact]
    public void DuplicateNames_RejectedEvenWhenEscapedDifferently()
    {
        StrictCanonicalJson.TryIntake(U8("{\"a\":1,\"a\":2}"), out _).Should().BeFalse();
        StrictCanonicalJson.TryIntake(U8("{\"a\":1,\"\\u0061\":2}"), out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("{\"a\":-1}")]
    [InlineData("{\"a\":1.5}")]
    [InlineData("{\"a\":1e3}")]
    [InlineData("{\"a\":01}")]
    [InlineData("{\"a\":9007199254740992}")]
    [InlineData("{\"a\":}")]
    [InlineData("{\"a\":1,}")]
    [InlineData("[1,2")]
    [InlineData("")]
    [InlineData("{\"a\":\"\\ud800\"}")]
    [InlineData("{\"a\":\"\\udc00\"}")]
    [InlineData("{\"a\":\"\\ud800x\"}")]
    public void MalformedAndOutsideNumericSubset_Rejected(string json)
    {
        StrictCanonicalJson.TryIntake(U8(json), out var accepted).Should().BeFalse();
        accepted.Should().BeNull();
    }

    [Fact]
    public void RawControlBytesAndInvalidUtf8_Rejected()
    {
        var rawControl = new List<byte> { (byte)'{', (byte)'"', (byte)'a', (byte)'"', (byte)':', (byte)'"', 0x01, (byte)'"', (byte)'}' };
        StrictCanonicalJson.TryIntake(rawControl.ToArray(), out _).Should().BeFalse();
        var invalid = new List<byte> { (byte)'{', (byte)'"', (byte)'a', (byte)'"', (byte)':', (byte)'"', 0xC3, 0x28, (byte)'"', (byte)'}' };
        StrictCanonicalJson.TryIntake(invalid.ToArray(), out _).Should().BeFalse();
        // Overlong UTF-8 encoding of '/' rejected.
        var overlong = new List<byte> { (byte)'{', (byte)'"', (byte)'a', (byte)'"', (byte)':', (byte)'"', 0xC0, 0xAF, (byte)'"', (byte)'}' };
        StrictCanonicalJson.TryIntake(overlong.ToArray(), out _).Should().BeFalse();
    }

    [Fact]
    public void Boundaries_DepthMembersArrayStringAndBody()
    {
        static string Nested(int containers)
        {
            var sb = new StringBuilder();
            for (var i = 0; i < containers; i++) sb.Append("{\"a\":");
            sb.Append('1');
            for (var i = 0; i < containers; i++) sb.Append('}');
            return sb.ToString();
        }
        StrictCanonicalJson.TryIntake(U8(Nested(12)), out _).Should().BeTrue();
        StrictCanonicalJson.TryIntake(U8(Nested(13)), out _).Should().BeFalse();

        static string Members(int n)
        {
            var sb = new StringBuilder("{");
            for (var i = 0; i < n; i++) { if (i > 0) sb.Append(','); sb.Append($"\"a{i:D2}\":0"); }
            return sb.Append('}').ToString();
        }
        StrictCanonicalJson.TryIntake(U8(Members(32)), out _).Should().BeTrue();
        StrictCanonicalJson.TryIntake(U8(Members(33)), out _).Should().BeFalse();

        static string Arr(int n) => "[" + string.Join(",", Enumerable.Repeat("0", n)) + "]";
        StrictCanonicalJson.TryIntake(U8(Arr(64)), out _).Should().BeTrue();
        StrictCanonicalJson.TryIntake(U8(Arr(65)), out _).Should().BeFalse();

        var fillerA = new string('x', 175000);
        StrictCanonicalJson.TryIntake(U8("{\"a\":\"" + fillerA + "\"}"), out _).Should().BeTrue();
        StrictCanonicalJson.TryIntake(U8("{\"a\":\"" + fillerA + "x\"}"), out _).Should().BeFalse();
        var fillerB = new string('y', 262144 - 15 - 175000);
        var body = "{\"a\":\"" + fillerA + "\",\"b\":\"" + fillerB + "\"}";
        var bodyBytes = U8(body);
        bodyBytes.Length.Should().Be(262144);
        StrictCanonicalJson.TryIntake(bodyBytes, out _).Should().BeTrue();
        StrictCanonicalJson.TryIntake(U8(body + " "), out _).Should().BeFalse("trailing data/whitespace is noncanonical");
    }

    [Fact]
    public void RawNameBound_Exactly4096ContentBytes_AndEscapedContent()
    {
        // 4096 raw content bytes (single-byte chars) accepted; 4097 rejected.
        var name4096 = new string('a', 4096);
        StrictCanonicalJson.TryIntake(U8("{\"" + name4096 + "\":0}"), out _).Should().BeTrue();
        var name4097 = new string('a', 4097);
        StrictCanonicalJson.TryIntake(U8("{\"" + name4097 + "\":0}"), out _).Should().BeFalse();
        // Escaped raw content counts raw: 1024 copies of é (2 UTF-8 bytes
        // literal = 2048 raw) accepted; escaped spelling is noncanonical
        // anyway, so use literal multi-byte content at the boundary:
        // 2048 x 'é' = 4096 raw content bytes accepted, 2049 rejected.
        var e2048 = string.Concat(Enumerable.Repeat("é", 2048));
        StrictCanonicalJson.TryIntake(U8("{\"" + e2048 + "\":0}"), out _).Should().BeTrue();
        var e2049 = string.Concat(Enumerable.Repeat("é", 2049));
        StrictCanonicalJson.TryIntake(U8("{\"" + e2049 + "\":0}"), out _).Should().BeFalse();
        // Escaped name content: 4096 raw bytes via \u000b escapes would be
        // lowercase-canonical only in strings; for a name the canonical
        // spelling of U+000B is the escape, raw length 6 per char.
        // 682 chars * 6 = 4092 raw bytes accepted; 683 * 6 = 4098 rejected.
        var esc682 = string.Concat(Enumerable.Repeat("\\u000b", 682));
        StrictCanonicalJson.TryIntake(U8("{\"" + esc682 + "\":0}"), out _).Should().BeTrue();
        var esc683 = string.Concat(Enumerable.Repeat("\\u000b", 683));
        StrictCanonicalJson.TryIntake(U8("{\"" + esc683 + "\":0}"), out _).Should().BeFalse();
    }

    [Fact]
    public void CallerBufferMutation_DoesNotAffectRetainedOriginal()
    {
        var buffer = U8("{\"a\":1}");
        StrictCanonicalJson.TryIntake(buffer, out var accepted).Should().BeTrue();
        accepted.Should().NotBeNull();
        buffer[5] = (byte)'9';
        accepted!.Original.SequenceEqual(U8("{\"a\":1}")).Should().BeTrue();
        // Detached copies are independent of the retained snapshot.
        var copy = accepted.DetachedCopy();
        copy[5] = (byte)'7';
        accepted.Original.SequenceEqual(U8("{\"a\":1}")).Should().BeTrue();
    }
}

/// <summary>Second-correction tests: container array bound and pre-allocation string bound.</summary>
public sealed class StrictJsonIntakeSecondCorrectionTests
{
    private static byte[] U8(string s) => Encoding.UTF8.GetBytes(s);

    [Fact]
    public void Array64WithContainerElements_Accepted_65Rejected()
    {
        static string ArrOfEmptyArrays(int n) => "[" + string.Join(",", Enumerable.Repeat("[]", n)) + "]";
        StrictCanonicalJson.TryIntake(U8(ArrOfEmptyArrays(64)), out _).Should().BeTrue();
        StrictCanonicalJson.TryIntake(U8(ArrOfEmptyArrays(65)), out _).Should().BeFalse();
        static string ArrOfEmptyObjects(int n) => "[" + string.Join(",", Enumerable.Repeat("{}", n)) + "]";
        StrictCanonicalJson.TryIntake(U8(ArrOfEmptyObjects(64)), out _).Should().BeTrue();
        StrictCanonicalJson.TryIntake(U8(ArrOfEmptyObjects(65)), out _).Should().BeFalse();
    }

    [Fact]
    public void MixedArray_ContainerAsLastElement_At64Accepted_At65Rejected()
    {
        // 63 scalars + 1 container = 64 elements accepted.
        var at64 = "[" + string.Join(",", Enumerable.Repeat("0", 63)) + ",[]]";
        StrictCanonicalJson.TryIntake(U8(at64), out _).Should().BeTrue();
        // 64 scalars + 1 container = 65 elements rejected (container is last).
        var at65 = "[" + string.Join(",", Enumerable.Repeat("0", 64)) + ",[]]";
        StrictCanonicalJson.TryIntake(U8(at65), out _).Should().BeFalse();
        // Container first, then scalars to the boundary.
        var firstAt64 = "[[]" + string.Concat(Enumerable.Repeat(",0", 63)) + "]";
        StrictCanonicalJson.TryIntake(U8(firstAt64), out _).Should().BeTrue();
        var firstAt65 = "[[]" + string.Concat(Enumerable.Repeat(",0", 64)) + "]";
        StrictCanonicalJson.TryIntake(U8(firstAt65), out _).Should().BeFalse();
    }

    [Fact]
    public void EscapedNearCapString_RawLargerButDecodedAdmissible_Accepted_TooLongRejected()
    {
        // Each \u000b escape: 6 raw bytes, 1 decoded byte (U+000B -> UTF-8 1 byte).
        // 175000 escapes would be 1,050,000 raw bytes > body cap, so use a
        // smaller decoded-admissible mix: decoded exactly 175000 with raw
        // larger than decoded. Build: 'x' * 100000 (raw=decoded=100000)
        // + \u000b * 75000 (raw 450000) exceeds body cap; instead verify the
        // pre-allocation bound logic at a reachable scale: decoded 175000
        // via literal 'x' plus escapes for control chars within body cap by
        // using short escapes (\n = 2 raw, 1 decoded).
        // decoded = 100000 x + 75000 \n escapes (150000 raw) = 250000 raw
        // content + overhead < 262144 body cap. Decoded bytes = 175000 exactly.
        var admissible = "{\"a\":\"" + new string('x', 100000) + string.Concat(Enumerable.Repeat("\\n", 75000)) + "\"}";
        U8(admissible).Length.Should().BeLessThanOrEqualTo(262144);
        StrictCanonicalJson.TryIntake(U8(admissible), out _).Should().BeTrue();
        // One more decoded byte (175001) with same raw profile rejected.
        var tooLong = "{\"a\":\"" + new string('x', 100001) + string.Concat(Enumerable.Repeat("\\n", 75000)) + "\"}";
        StrictCanonicalJson.TryIntake(U8(tooLong), out _).Should().BeFalse();
    }
}
