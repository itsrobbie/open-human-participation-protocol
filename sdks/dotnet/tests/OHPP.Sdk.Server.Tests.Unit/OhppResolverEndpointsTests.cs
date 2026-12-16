using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using NSubstitute;
using OHPP.Protocol;
using OHPP.Protocol.Models;
using OHPP.Protocol.Serialisation;
using Xunit;

namespace OHPP.Sdk.Server.Tests.Unit;

public sealed class OhppResolverEndpointsTests : IAsyncDisposable
{
    private readonly IOhppResolverServices _services = Substitute.For<IOhppResolverServices>();
    private readonly IOhppAuthContextAccessor _authAccessor = Substitute.For<IOhppAuthContextAccessor>();
    private readonly IHost _host;
    private readonly HttpClient _client;

    public OhppResolverEndpointsTests()
    {
        _host = new HostBuilder()
            .ConfigureWebHost(webBuilder =>
            {
                webBuilder.UseTestServer();
                webBuilder.ConfigureServices(services =>
                {
                    services.AddRouting();
                    services.AddOhppResolver<FakeResolverServices, FakeAuthAccessor>(options =>
                    {
                        options.BaseUrl = "https://resolver.test";
                        options.Name = "Test Resolver";
                    });
                    // Replace the DI-registered fakes with our mocked instances
                    services.AddScoped<IOhppResolverServices>(_ => _services);
                    services.AddSingleton<IOhppAuthContextAccessor>(_ => _authAccessor);
                });
                webBuilder.Configure(app =>
                {
                    app.UseRouting();
                    app.UseEndpoints(endpoints =>
                    {
                        endpoints.UseOhppResolver();
                    });
                });
            })
            .Build();

        _host.Start();
        _client = _host.GetTestClient();
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task MetadataEndpoint_ReturnsServiceMetadata()
    {
        var response = await _client.GetAsync("/.well-known/ohpp/metadata");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync();
        var metadata = OhppJsonSerialiser.Deserialise<ServiceMetadata>(body);
        metadata.Should().NotBeNull();
        metadata!.Name.Should().Be("Test Resolver");
        metadata.ProtocolVersion.Min.Should().Be("1.0");
        metadata.Endpoints.Participate.Should().Contain("/api/participate");
    }

    [Fact]
    public async Task JwksEndpoint_ReturnsAllKeys()
    {
        var expectedJwks = new JwkSet
        {
            Keys = new[]
            {
                new Jwk { Kty = "EC", Kid = "active-1", Alg = "ES256", Use = "sig", Crv = "P-256", X = "x-value", Y = "y-value" },
                new Jwk { Kty = "EC", Kid = "retired-1", Alg = "ES256", Use = "sig", Crv = "P-256", X = "x2", Y = "y2" }
            }
        };
        _services.GetJwksAsync().Returns(expectedJwks);

        var response = await _client.GetAsync("/.well-known/ohpp/keys");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync();
        var jwks = OhppJsonSerialiser.Deserialise<JwkSet>(body);
        jwks.Should().NotBeNull();
        jwks!.Keys.Should().HaveCount(2);
        jwks.Keys[0].Kid.Should().Be("active-1");
        jwks.Keys[1].Kid.Should().Be("retired-1");
    }

    [Fact]
    public async Task ParticipateEndpoint_InvalidPayload_WithoutAuth_Returns401()
    {
        _authAccessor.GetAppContext(Arg.Any<HttpContext>()).Returns((OhppAppAuthContext?)null);

        var request = new HttpRequestMessage(HttpMethod.Post, "/api/participate");
        request.Content = new StringContent(
            """{"payload":"not valid json at all"}""",
            Encoding.UTF8, "application/json");

        var response = await _client.SendAsync(request);

        // Auth check runs first — no auth means 401 regardless of payload validity
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task ParticipateEndpoint_InvalidPayload_WithAuth_Returns422()
    {
        _authAccessor.GetAppContext(Arg.Any<HttpContext>()).Returns(new OhppAppAuthContext
        {
            AppRegistrationId = Guid.NewGuid(),
            UserId = Guid.NewGuid(),
            AppId = "test.app"
        });

        var request = new HttpRequestMessage(HttpMethod.Post, "/api/participate");
        request.Content = new StringContent(
            """{"payload":"not valid json at all"}""",
            Encoding.UTF8, "application/json");

        var response = await _client.SendAsync(request);

        // Auth passes, payload validation catches the bad JSON → 422
        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
    }

    [Fact]
    public async Task ParticipateEndpoint_MissingPayloadField_WithAuth_Returns422()
    {
        _authAccessor.GetAppContext(Arg.Any<HttpContext>()).Returns(new OhppAppAuthContext
        {
            AppRegistrationId = Guid.NewGuid(),
            UserId = Guid.NewGuid(),
            AppId = "test.app"
        });

        var request = new HttpRequestMessage(HttpMethod.Post, "/api/participate");
        request.Content = new StringContent(
            """{"notPayload":"something"}""",
            Encoding.UTF8, "application/json");

        var response = await _client.SendAsync(request);

        // Null payload caught by validation pipeline
        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
    }

    [Fact]
    public async Task ParticipateEndpoint_Success_ReturnsCreatedAndPendingStatus()
    {
        var auth = AuthenticatedContext();
        _authAccessor.GetAppContext(Arg.Any<HttpContext>()).Returns(auth);
        _services.ProcessParticipationRequestAsync(auth.AppRegistrationId, auth.UserId, auth.AppId, Arg.Any<string>())
            .Returns(ResolverResult<string>.Ok("request-created"));

        var response = await _client.PostAsync("/api/participate", ValidParticipationBody());
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        response.Headers.Location!.ToString().Should().Contain("request-created/status");
        body.Should().Contain("request-created").And.Contain("pending");
    }

    [Theory]
    [InlineData("1.2", "1.10", "1.10", true)]
    [InlineData("1.2", "1.10", "1.1", false)]
    [InlineData("1.2", "1.10", "1.11", false)]
    [InlineData("1.0", "1.0", "2.0", false)]
    [InlineData("1.0", "1.2", "1.02", false)]
    [InlineData("1.2", "1.1", "1.2", false)]
    [InlineData("1.0", "2.0", "1.0", false)]
    public async Task ParticipateEndpoint_EnforcesConfiguredVersionRange(
        string min, string max, string version, bool accepted)
    {
        var options = _host.Services.GetRequiredService<IOptions<OhppResolverOptions>>().Value;
        options.ProtocolVersionMin = min;
        options.ProtocolVersionMax = max;
        var auth = AuthenticatedContext();
        _authAccessor.GetAppContext(Arg.Any<HttpContext>()).Returns(auth);
        _services.ProcessParticipationRequestAsync(auth.AppRegistrationId, auth.UserId, auth.AppId, Arg.Any<string>())
            .Returns(ResolverResult<string>.Ok("synthetic-request"));

        using var body = ValidParticipationBody(version);
        using var response = await _client.PostAsync("/api/participate", body);

        if (accepted)
        {
            response.StatusCode.Should().Be(HttpStatusCode.Created);
            await _services.Received(1).ProcessParticipationRequestAsync(
                auth.AppRegistrationId, auth.UserId, auth.AppId,
                Arg.Is<string>(payload => OhppJsonSerialiser.Deserialise<ParticipationRequest>(payload)!.Version == version));
        }
        else
        {
            response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
            (await response.Content.ReadAsStringAsync()).Should().Contain("version");
            await _services.DidNotReceiveWithAnyArgs().ProcessParticipationRequestAsync(default, default, default!, default!);
        }
    }

    [Fact]
    public async Task ParticipateEndpoint_ServiceFailure_MapsSuggestedStatusCode()
    {
        var auth = AuthenticatedContext();
        _authAccessor.GetAppContext(Arg.Any<HttpContext>()).Returns(auth);
        _services.ProcessParticipationRequestAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>())
            .Returns(ResolverResult<string>.Fail("too many requests", StatusCodes.Status429TooManyRequests));

        var response = await _client.PostAsync("/api/participate", ValidParticipationBody());

        response.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task ParticipateEndpoint_DirectGuideBody_ReturnsCreatedAndForwardsBodyUnchanged()
    {
        var auth = AuthenticatedContext();
        _authAccessor.GetAppContext(Arg.Any<HttpContext>()).Returns(auth);
        _services.ProcessParticipationRequestAsync(auth.AppRegistrationId, auth.UserId, auth.AppId, Arg.Any<string>())
            .Returns(ResolverResult<string>.Ok("request-created"));

        var directBody = GuideStep4ParticipationBody();
        var response = await _client.PostAsync("/api/participate",
            new StringContent(directBody, Encoding.UTF8, "application/json"));
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        response.Headers.Location!.ToString().Should().Contain("request-created/status");
        body.Should().Contain("request-created").And.Contain("pending");
        await _services.Received(1).ProcessParticipationRequestAsync(
            auth.AppRegistrationId, auth.UserId, auth.AppId, directBody);
    }

    [Fact]
    public async Task ParticipateEndpoint_MixedDirectAndPayloadWrapper_Returns400AndDoesNotReachService()
    {
        var auth = AuthenticatedContext();
        _authAccessor.GetAppContext(Arg.Any<HttpContext>()).Returns(auth);
        _services.ProcessParticipationRequestAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>())
            .Returns(ResolverResult<string>.Ok("request-created"));

        var directBody = GuideStep4ParticipationBody();
        var mixedBody = directBody.TrimEnd()[..^1] + ",\"payload\":" + JsonSerializer.Serialize(directBody) + "}";
        var response = await _client.PostAsync("/api/participate",
            new StringContent(mixedBody, Encoding.UTF8, "application/json"));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await _services.DidNotReceiveWithAnyArgs().ProcessParticipationRequestAsync(default, default, default!, default!);
    }

    [Fact]
    public async Task StatusEndpoint_WithoutAuth_Returns401()
    {
        _authAccessor.GetAppContext(Arg.Any<HttpContext>()).Returns((OhppAppAuthContext?)null);

        var requestId = Guid.NewGuid();
        var response = await _client.GetAsync($"/api/participate/{requestId}/status");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task CancelEndpoint_WithoutAuth_Returns401()
    {
        _authAccessor.GetAppContext(Arg.Any<HttpContext>()).Returns((OhppAppAuthContext?)null);

        var requestId = Guid.NewGuid();
        var response = await _client.PostAsync($"/api/participate/{requestId}/cancel", null);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task CancelEndpoint_Success_ReturnsOk()
    {
        var auth = AuthenticatedContext();
        _authAccessor.GetAppContext(Arg.Any<HttpContext>()).Returns(auth);
        _services.CancelRequestAsync(Arg.Any<Guid>(), auth.AppRegistrationId)
            .Returns(ResolverResult<bool>.Ok(true));

        var response = await _client.PostAsync($"/api/participate/{Guid.NewGuid()}/cancel", null);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task CancelEndpoint_Conflict_MapsSuggestedConflictStatus()
    {
        var auth = AuthenticatedContext();
        _authAccessor.GetAppContext(Arg.Any<HttpContext>()).Returns(auth);
        _services.CancelRequestAsync(Arg.Any<Guid>(), auth.AppRegistrationId)
            .Returns(ResolverResult<bool>.Fail("already resolved", StatusCodes.Status409Conflict));

        var response = await _client.PostAsync($"/api/participate/{Guid.NewGuid()}/cancel", null);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task StatusEndpoint_Success_PreservesTypedAnswerFields()
    {
        var auth = AuthenticatedContext();
        _authAccessor.GetAppContext(Arg.Any<HttpContext>()).Returns(auth);
        _services.GetRequestStatusAsync(Arg.Any<Guid>(), auth.AppRegistrationId)
            .Returns(ResolverResult<RequestStatusResponse>.Ok(new RequestStatusResponse
            {
                Status = RequestStatus.Resolved,
                SelectedOption = "continue",
                SelectedOptions = ["building", "contents"],
                Value = "typed-value"
            }));

        var response = await _client.GetAsync($"/api/participate/{Guid.NewGuid()}/status");
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        body.Should().Contain("continue").And.Contain("building").And.Contain("typed-value");
    }

    [Fact]
    public async Task StatusEndpoint_ServiceFailure_MapsSuggestedStatusCode()
    {
        var auth = AuthenticatedContext();
        _authAccessor.GetAppContext(Arg.Any<HttpContext>()).Returns(auth);
        _services.GetRequestStatusAsync(Arg.Any<Guid>(), auth.AppRegistrationId)
            .Returns(ResolverResult<RequestStatusResponse>.Fail("missing", StatusCodes.Status404NotFound));

        var response = await _client.GetAsync($"/api/participate/{Guid.NewGuid()}/status");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task StatusEndpoint_InvalidGuid_DoesNotReachService()
    {
        var response = await _client.GetAsync("/api/participate/not-a-guid/status");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        await _services.DidNotReceiveWithAnyArgs().GetRequestStatusAsync(default, default);
    }

    private static string GuideStep4ParticipationBody()
    {
        var markdown = File.ReadAllText(FindIntegrateRequesterGuide());
        var step4Index = markdown.IndexOf("## Step 4", StringComparison.Ordinal);
        step4Index.Should().BeGreaterOrEqualTo(0, "the guide documents Step 4");
        var fenceIndex = markdown.IndexOf("```http", step4Index, StringComparison.Ordinal);
        fenceIndex.Should().BeGreaterOrEqualTo(0, "Step 4 contains an HTTP sample");
        var blockEnd = markdown.IndexOf("```", fenceIndex + "```http".Length, StringComparison.Ordinal);
        blockEnd.Should().BeGreaterThan(fenceIndex, "the Step 4 HTTP sample is fenced");
        var block = markdown[fenceIndex..blockEnd];
        var jsonStart = block.IndexOf('{');
        var jsonEnd = block.LastIndexOf('}');
        jsonStart.Should().BeGreaterOrEqualTo(0, "the Step 4 sample contains a JSON body");
        jsonEnd.Should().BeGreaterThan(jsonStart);
        return block[jsonStart..(jsonEnd + 1)].Trim();
    }

    private static string FindIntegrateRequesterGuide()
    {
        var relative = Path.Combine("docs", "06-getting-started", "02-integrate-requester.md");
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var directory = new DirectoryInfo(start);
            while (directory is not null)
            {
                var candidate = Path.Combine(directory.FullName, relative);
                if (File.Exists(candidate))
                    return candidate;
                directory = directory.Parent;
            }
        }

        throw new FileNotFoundException($"Could not locate {relative} above the test assembly or working directory.");
    }

    private static OhppAppAuthContext AuthenticatedContext() => new()
    {
        AppRegistrationId = Guid.NewGuid(),
        UserId = Guid.NewGuid(),
        AppId = "requester.test"
    };

    private static StringContent ValidParticipationBody(string version = ProtocolConstants.Version)
    {
        var payload = OhppJsonSerialiser.Serialise(new ParticipationRequest
        {
            Id = "request-valid",
            Version = version,
            Requester = new RequesterInfo { AppId = "requester.test" },
            Validation = new ValidationInfo { UserId = "user-valid" },
            Action = new ActionInfo { Summary = "Approve request" },
            Type = RequestType.Select,
            Options =
            [
                new RequestOption { Key = "approve", Label = "Approve" },
                new RequestOption { Key = "deny", Label = "Deny" }
            ],
            Expiry = DateTimeOffset.UtcNow.AddMinutes(5),
            CreatedAt = DateTimeOffset.UtcNow
        });
        return new StringContent(OhppJsonSerialiser.Serialise(new { payload }), Encoding.UTF8, "application/json");
    }
}

// Stub implementations to satisfy generic constraints on AddOhppResolver<TServices, TAuth>
// The real behaviour comes from the NSubstitute mocks injected via service override.
internal sealed class FakeResolverServices : IOhppResolverServices
{
    public Task<ResolverResult<string>> ProcessParticipationRequestAsync(Guid appRegistrationId, Guid userId, string appId, string requestPayload)
        => Task.FromResult(ResolverResult<string>.Ok("fake"));
    public Task<ResolverResult<RequestStatusResponse>> GetRequestStatusAsync(Guid requestId, Guid appRegistrationId)
        => Task.FromResult(ResolverResult<RequestStatusResponse>.Ok(new RequestStatusResponse { Status = Protocol.RequestStatus.Pending }));
    public Task<ResolverResult<bool>> CancelRequestAsync(Guid requestId, Guid appRegistrationId)
        => Task.FromResult(ResolverResult<bool>.Ok(true));
    public Task<JwkSet> GetJwksAsync()
        => Task.FromResult(new JwkSet { Keys = Array.Empty<Jwk>() });
}

internal sealed class FakeAuthAccessor : IOhppAuthContextAccessor
{
    public OhppAppAuthContext? GetAppContext(HttpContext context) => null;
}
