using System.Net;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using OHPP.Domain.Registration.Models;
using OHPP.Infrastructure.DotNet;
using OHPP.Infrastructure.DotNet.Http;
using Xunit;

namespace OHPP.Tests.Unit.Auth.Infrastructure;

public sealed class RegistrationHttpTests
{
    [Theory]
    [InlineData("AppMetadata")]
    [InlineData("RegistrationCallback")]
    public void RegistrationClients_KeepRedirectHandlingDisabled(string name)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOhppInfrastructure("https://resolver.example.test", "test");
        using var provider = services.BuildServiceProvider();
        var handler = provider.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(name);

        while (handler is DelegatingHandler wrapper)
            handler = wrapper.InnerHandler!;

        Assert.False(handler switch
        {
            HttpClientHandler http => http.AllowAutoRedirect,
            SocketsHttpHandler sockets => sockets.AllowAutoRedirect,
            _ => throw new InvalidOperationException("Expected a standard HTTP handler")
        });
    }

    [Theory]
    [InlineData("/ohpp/callback", true)]
    [InlineData("callback", false)]
    [InlineData("/ohpp/callback#detail", false)]
    public async Task RegistrationCallback_PostsOnlyToAnAcceptedRequesterPath(string path, bool accepted)
    {
        var origin = new DevModeAppIdResolver(new Dictionary<string, string>
        {
            ["requester.example.test"] = "http://requester:8080"
        });
        var factory = Substitute.For<IHttpClientFactory>();
        var capture = new CaptureHandler();
        using var client = new HttpClient(capture);
        factory.CreateClient("RegistrationCallback").Returns(client);
        var sender = new HttpRegistrationCallbackSender(factory, origin);
        var response = new RegistrationResponseData
        {
            ChallengeId = Guid.NewGuid().ToString("N"),
            ResolverBaseUrl = "https://resolver.example.test",
            UserId = Guid.NewGuid().ToString(), RegistrationId = Guid.NewGuid().ToString(),
            AccessToken = "synthetic-test-value", CreatedAt = DateTimeOffset.UnixEpoch
        };

        var sent = await sender.SendAsync("requester.example.test", path, response);

        Assert.Equal(accepted, sent);
        Assert.Equal(accepted ? new Uri("http://requester:8080/ohpp/callback") : null, capture.RequestUri);
    }

    private sealed class CaptureHandler : HttpMessageHandler
    {
        public Uri? RequestUri { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestUri = request.RequestUri;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        }
    }
}
