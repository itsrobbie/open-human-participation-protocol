using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using OHPP.Domain.Attestation;
using OHPP.Domain.Auth;
using OHPP.Domain.Participation;
using OHPP.Domain.Registration;
using OHPP.Domain.Shared;
using OHPP.Infrastructure.Protocol.Local;
using OHPP.Presentation.Api.Auth;
using OHPP.Presentation.Api.Controllers;
using OHPP.Services.Participation;
using Xunit;

namespace OHPP.Tests.Integration.Api.Tests;

public sealed class DeviceResumeTests
{
    [Theory]
    [InlineData("new")]
    [InlineData("revoked")]
    [InlineData("missing")]
    [InlineData("algorithm")]
    [InlineData("different")]
    [InlineData("ready")]
    [InlineData("race")]
    [InlineData("invalid")]
    [InlineData("badKey")]
    [InlineData("badAlgorithm")]
    public async Task ResumeOnlyRotatesAnUnchangedActiveRegistration(string scenario)
    {
        var devices = Substitute.For<IDeviceTokenRepository>();
        var tokens = Substitute.For<ITokenGenerator>();
        tokens.GenerateDeviceToken().Returns("fresh");
        var controller = new PortalController(null!, devices, null!, null!, null!, tokens, null!, null!, null!);
        var user = Guid.NewGuid();
        SetUser(controller, user);
        var install = Guid.NewGuid().ToString();
        using var signer = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var key = signer.ExportSubjectPublicKeyInfoPem();
        var device = new Device
        {
            Id = Guid.NewGuid(), UserId = user, DeviceIdentifier = install, DeviceToken = "old",
            Name = "Phone", DeviceType = "ios", IsActive = scenario != "revoked",
            PublicKey = scenario switch { "missing" => null, "different" => key + "\n", _ => key },
            KeyAlgorithm = scenario == "algorithm" ? "es256" : "ES256"
        };
        devices.GetByUserAndDeviceIdentifierAsync(user, install).Returns(scenario == "new" ? null : device);
        devices.TryRotateTokenAsync(device, "fresh").Returns(scenario == "ready");

        var result = await controller.ResumeDevice(new ResumeDeviceRequest(
            scenario == "invalid" ? "oops" : install, scenario == "badKey" ? "oops" : key,
            scenario == "badAlgorithm" ? "other" : "ES256"));

        Assert.Equal("old", device.DeviceToken);
        Assert.Equal(scenario is "ready" or "race" ? 1 : 0,
            devices.ReceivedCalls().Count(c => c.GetMethodInfo().Name == nameof(devices.TryRotateTokenAsync)));
        await devices.DidNotReceive().CreateAsync(Arg.Any<Device>());
        await devices.DidNotReceive().UpdateAsync(Arg.Any<Device>());
        if (scenario is "invalid" or "badKey" or "badAlgorithm")
            Assert.IsAssignableFrom<BadRequestResult>(result);
        else if (scenario == "race")
            Assert.IsType<ConflictResult>(result);
        else
        {
            var body = Assert.IsType<ResumeDeviceResponse>(Assert.IsType<OkObjectResult>(result).Value);
            if (scenario == "ready")
                Assert.Equal(new ResumeDeviceResponse("ready", device.Id, "fresh"), body);
            else
            {
                var status = scenario is "new" or "revoked" ? scenario : "changed";
                Assert.Equal("{\"status\":\"" + status + "\"}",
                    JsonSerializer.Serialize(body, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            }
        }
    }

    private static void SetUser(ControllerBase controller, Guid userId)
    {
        var context = new DefaultHttpContext();
        context.SetAuthenticatedPrincipal(new AuthenticatedPrincipal
        {
            UserId = userId, TokenType = TokenType.IdentityProvider
        });
        controller.ControllerContext = new ControllerContext { HttpContext = context };
    }
}
