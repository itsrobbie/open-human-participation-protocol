using FluentAssertions;
using OHPP.Protocol.StrictCrypto;
using Xunit;

namespace OHPP.Protocol.Tests.Unit;

/// <summary>
/// Conformance tests for the opt-in strict Ed25519 verifier. Vectors are
/// the official RFC 8032 public test vectors (public-safe). Wrong-message,
/// wrong-key and malformed/unsupported encodings must refuse safely
/// (false, never throw). Result is cryptographic verification only.
/// </summary>
public sealed class StrictEd25519VerifyTests
{
    // RFC 8032 TEST 1: empty message.
    private static readonly byte[] Pub1 = Convert.FromHexString("d75a980182b10ab7d54bfed3c964073a0ee172f3daa62325af021a68f707511a");
    private static readonly byte[] Sig1 = Convert.FromHexString("e5564300c360ac729086e2cc806e828a84877f1eb8e5d974d873e065224901555fb8821590a33bacc61e39701cf9b46bd25bf5f0595bbe24655141438e7a100b");

    [Fact]
    public void OfficialValidVectors_Verify()
    {
        StrictEd25519.Verify(Pub1, Array.Empty<byte>(), Sig1).Should().BeTrue();
    }

    [Fact]
    public void WrongMessageAndWrongKey_Refuse()
    {
        StrictEd25519.Verify(Pub1, new byte[] { 0x00 }, Sig1).Should().BeFalse();
        // Wrong key: a second valid RFC 8032 public key with TEST 1 signature.
        var otherPub = Convert.FromHexString("3d4017c3e843895a92b70aa74d1b7ebc9c982ccf2ec4968cc0cd55f12af4660c");
        StrictEd25519.Verify(otherPub, Array.Empty<byte>(), Sig1).Should().BeFalse();
    }

    [Theory]
    [InlineData("0100000000000000000000000000000000000000000000000000000000000000")] // identity point
    [InlineData("0000000000000000000000000000000000000000000000000000000000000000")] // zero
    [InlineData("ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff")] // non-canonical y
    public void MalformedPublicKeys_RefuseSafely(string pubHex)
    {
        var pub = Convert.FromHexString(pubHex);
        Action act = () => StrictEd25519.Verify(pub, Array.Empty<byte>(), Sig1);
        act.Should().NotThrow();
        StrictEd25519.Verify(pub, Array.Empty<byte>(), Sig1).Should().BeFalse();
    }

    [Fact]
    public void MalformedSignatures_RefuseSafely()
    {
        // S == L (little-endian) is outside [0, L).
        var sigSL = (byte[])Sig1.Clone();
        Array.Copy(Convert.FromHexString("edd3f55c1a631258d69cf7a2def9de1400000000000000000000000000000010"), 0, sigSL, 32, 32);
        StrictEd25519.Verify(Pub1, Array.Empty<byte>(), sigSL).Should().BeFalse();
        // R = identity (small order) refused.
        var sigSmallR = (byte[])Sig1.Clone();
        Array.Copy(Convert.FromHexString("0100000000000000000000000000000000000000000000000000000000000000"), 0, sigSmallR, 0, 32);
        StrictEd25519.Verify(Pub1, Array.Empty<byte>(), sigSmallR).Should().BeFalse();
        // Truncated / extended encodings refused without throwing.
        Action act = () => StrictEd25519.Verify(Pub1[..31], Array.Empty<byte>(), Sig1);
        act.Should().NotThrow();
        StrictEd25519.Verify(Pub1[..31], Array.Empty<byte>(), Sig1).Should().BeFalse();
        StrictEd25519.Verify(Pub1, Array.Empty<byte>(), Sig1[..63]).Should().BeFalse();
        StrictEd25519.Verify(Pub1, Array.Empty<byte>(), Sig1.Concat(new byte[] { 0 }).ToArray()).Should().BeFalse();
    }
}
