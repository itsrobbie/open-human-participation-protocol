using FluentAssertions;
using OHPP.Protocol.Models;
using OHPP.Protocol.Serialisation;
using Xunit;

namespace OHPP.Protocol.Tests.Unit;

public sealed class ResolutionMethodSerialisationTests
{
    private static ResolutionInfo ResolutionWith(ResolutionMethod method) => new()
    {
        Method = method,
        Endpoint = new EndpointInfo { Type = "device", Id = "dev-1" }
    };

    [Theory]
    [InlineData(ResolutionMethod.Direct, "direct")]
    [InlineData(ResolutionMethod.AutoApproved, "auto-approved")]
    [InlineData(ResolutionMethod.Delegated, "delegated")]
    public void ResolutionMethod_StandardSerialise_UsesCanonicalWireSpelling(ResolutionMethod method, string expected)
    {
        var json = OhppJsonSerialiser.Serialise(ResolutionWith(method));

        json.Should().Contain($"\"method\":\"{expected}\"");
    }

    [Theory]
    [InlineData(ResolutionMethod.Direct, "direct")]
    [InlineData(ResolutionMethod.AutoApproved, "auto-approved")]
    [InlineData(ResolutionMethod.Delegated, "delegated")]
    public void ResolutionMethod_CanonicalSerialise_UsesCanonicalWireSpelling(ResolutionMethod method, string expected)
    {
        var json = OhppJsonSerialiser.SerialiseCanonical(ResolutionWith(method));

        json.Should().Contain($"\"method\":\"{expected}\"");
    }

    [Theory]
    [InlineData("direct", ResolutionMethod.Direct)]
    [InlineData("auto-approved", ResolutionMethod.AutoApproved)]
    [InlineData("delegated", ResolutionMethod.Delegated)]
    public void ResolutionMethod_Deserialise_AcceptsCanonicalWireSpelling(string wire, ResolutionMethod expected)
    {
        var json = $"{{\"method\":\"{wire}\",\"endpoint\":{{\"type\":\"device\",\"id\":\"dev-1\"}}}}";

        var resolution = OhppJsonSerialiser.Deserialise<ResolutionInfo>(json);

        resolution.Should().NotBeNull();
        resolution!.Method.Should().Be(expected);
    }

    [Theory]
    [InlineData("auto_approved")]
    [InlineData("AutoApproved")]
    [InlineData("AUTO-APPROVED")]
    [InlineData("autoapproved")]
    public void ResolutionMethod_Deserialise_RejectsNonExactSpellings(string wire)
    {
        var json = $"{{\"method\":\"{wire}\",\"endpoint\":{{\"type\":\"device\",\"id\":\"dev-1\"}}}}";

        var act = () => OhppJsonSerialiser.Deserialise<ResolutionInfo>(json);

        act.Should().Throw<System.Text.Json.JsonException>();
    }

    [Fact]
    public void DelegatedSignature_SerialisesLastAndRoundTrips()
    {
        var resolution = new ResolutionInfo
        {
            Method = ResolutionMethod.Delegated,
            Endpoint = new EndpointInfo { Type = "browser", Id = "web:owner-1" },
            DelegatedTo = "delegate-1",
            DelegatedSignature = new SignatureInfo
            {
                Algorithm = SignatureAlgorithm.ES256,
                Value = "delegated-sig",
                KeyId = "resolver-key"
            }
        };

        var json = OhppJsonSerialiser.SerialiseCanonical(resolution);

        var delegatedIndex = json.IndexOf("\"delegatedSignature\"", StringComparison.Ordinal);
        var innerSignatureIndex = json.IndexOf("\"signature\"", StringComparison.Ordinal);
        delegatedIndex.Should().BeGreaterThan(json.IndexOf("\"method\"", StringComparison.Ordinal));
        // delegatedSignature is the last resolution property: it appears
        // after every sibling field and closes the resolution object.
        json.TrimEnd().Should().EndWith("\"keyId\":\"resolver-key\"}}");
        delegatedIndex.Should().BeGreaterThan(innerSignatureIndex >= 0 ? innerSignatureIndex : 0);

        var roundTripped = OhppJsonSerialiser.Deserialise<ResolutionInfo>(json);
        roundTripped!.DelegatedSignature.Should().NotBeNull();
        roundTripped.DelegatedSignature!.Value.Should().Be("delegated-sig");
        roundTripped.DelegatedSignature.Algorithm.Should().Be(SignatureAlgorithm.ES256);
    }

    [Fact]
    public void DelegatedSignature_OmittedWhenNull_PreservesHistoricalBytes()
    {
        var withNull = new ResolutionInfo
        {
            Method = ResolutionMethod.Direct,
            Endpoint = new EndpointInfo { Type = "device", Id = "dev-1" }
        };

        OhppJsonSerialiser.Serialise(withNull)
            .Should().NotContain("delegatedSignature");
        OhppJsonSerialiser.SerialiseCanonical(withNull)
            .Should().NotContain("delegatedSignature");
    }
}
