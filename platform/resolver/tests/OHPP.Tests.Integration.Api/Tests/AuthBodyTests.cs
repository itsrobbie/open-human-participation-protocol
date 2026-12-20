using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using OHPP.Domain.Auth;
using OHPP.Domain.Shared;
using OHPP.Presentation.Api.Controllers;
using Xunit;

namespace OHPP.Tests.Integration.Api.Tests;

public sealed class AuthBodyTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task Both_endpoints_forward_only_email_and_password_and_return_provider_tokens()
    {
        const string json = """{"email":"alice@example.com","password":" pw "}""";
        var broker = Substitute.For<IIdentityBroker>();
        var tokens = Result<BrokeredAuth>.Success(new BrokeredAuth("access", "refresh", 123, "subject"));
        broker.RegisterAsync(new RegisterRequest("alice@example.com", " pw ")).Returns(tokens);
        broker.AuthenticateAsync(new AuthenticateRequest("alice@example.com", " pw ")).Returns(tokens);
        var controller = new AuthController(broker);

        var registration = await controller.Register(JsonSerializer.Deserialize<RegisterBody>(json, Web)!, default);
        var login = await controller.Login(JsonSerializer.Deserialize<LoginBody>(json, Web)!, default);

        var expected = new AuthResponse("access", "refresh", 123, "subject");
        registration.Should().BeOfType<OkObjectResult>().Which.Value.Should().Be(expected);
        login.Should().BeOfType<OkObjectResult>().Which.Value.Should().Be(expected);
    }

    [Theory]
    [InlineData("username")]
    [InlineData("firstName")]
    [InlineData("lastName")]
    [InlineData("extra")]
    public void Both_endpoints_reject_extra_fields_even_with_valid_credentials(string field)
    {
        var json = $$"""{"email":"alice@example.com","password":"pw","{{field}}":"alice"}""";

        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<RegisterBody>(json, Web));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<LoginBody>(json, Web));
    }

    [Theory]
    [InlineData("""{"email":"alice","password":"pw"}""")]
    [InlineData("""{"email":"alice@example.com"}""")]
    [InlineData("""{"password":"pw"}""")]
    public async Task Invalid_credentials_never_reach_the_configured_broker(string json)
    {
        var broker = Substitute.For<IIdentityBroker>();
        var controller = new AuthController(broker);

        var registration = await controller.Register(JsonSerializer.Deserialize<RegisterBody>(json, Web)!, default);
        var login = await controller.Login(JsonSerializer.Deserialize<LoginBody>(json, Web)!, default);

        registration.Should().BeOfType<BadRequestObjectResult>();
        login.Should().BeOfType<BadRequestObjectResult>();
        broker.ReceivedCalls().Should().BeEmpty();
    }
}
