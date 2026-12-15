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
}
