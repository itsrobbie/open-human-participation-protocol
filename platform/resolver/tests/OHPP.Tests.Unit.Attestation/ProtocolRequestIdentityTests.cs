using FluentAssertions;
using OHPP.Infrastructure.Protocol.Local;
using OHPP.Protocol;
using OHPP.Protocol.Models;
using OHPP.Protocol.Serialisation;
using Xunit;

namespace OHPP.Tests.Unit.Attestation;

public class ProtocolRequestIdentityTests
{
    private static readonly DateTimeOffset Now = new(2026, 7, 27, 12, 0, 0, TimeSpan.Zero);
    private readonly ProtocolRequestDeserialiser _deserialiser = new();
    private readonly ProtocolRequestValidator _validator = new();

    private static string Serialise(string id, string version = "1.0", string appId = "bank.test")
    {
        return OhppJsonSerialiser.Serialise(new ParticipationRequest
        {
            Id = id,
            Version = version,
            Requester = new RequesterInfo { AppId = appId },
            Validation = new ValidationInfo { UserId = Guid.NewGuid().ToString() },
            Action = new ActionInfo { Summary = "Approve payment" },
            Type = RequestType.Select,
            Options = new[]
            {
                new RequestOption { Key = "yes", Label = "Yes" },
                new RequestOption { Key = "no", Label = "No" }
            },
            Expiry = Now.AddMinutes(30),
            CreatedAt = Now
        });
    }

    [Fact]
    public void Deserialise_CarriesRequestIdAndAppId()
    {
        var id = Guid.NewGuid().ToString("N");

        var result = _deserialiser.Deserialise(Serialise(id));

        result.Should().NotBeNull();
        result!.Id.Should().Be(id);
        result.AppId.Should().Be("bank.test");
    }

    [Fact]
    public void Validate_SupportedVersion_Passes()
    {
        _validator.Validate(Serialise(Guid.NewGuid().ToString("D")), Now).Should().BeEmpty();
    }

    [Fact]
    public void Validate_UnsupportedVersion_Fails()
    {
        var errors = _validator.Validate(Serialise(Guid.NewGuid().ToString("D"), version: "2.0"), Now);

        errors.Should().ContainSingle(e => e.Contains("version"));
    }

    [Fact]
    public void Validate_OpaqueLegacyId_Passes()
    {
        _validator.Validate(Serialise("order-42"), Now).Should().BeEmpty();
    }
}
