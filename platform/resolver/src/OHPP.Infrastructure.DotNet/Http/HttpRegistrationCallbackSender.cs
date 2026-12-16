using System.Net.Http.Json;
using OHPP.Domain.Registration;
using OHPP.Domain.Registration.Models;

namespace OHPP.Infrastructure.DotNet.Http;

public sealed class HttpRegistrationCallbackSender : IRegistrationCallbackSender
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IAppIdResolver _appIdResolver;

    private const string HttpClientName = "RegistrationCallback";

    public HttpRegistrationCallbackSender(IHttpClientFactory httpClientFactory, IAppIdResolver appIdResolver)
    {
        _httpClientFactory = httpClientFactory;
        _appIdResolver = appIdResolver;
    }

    public async Task<bool> SendAsync(string appId, string callbackPath, RegistrationResponseData response, CancellationToken cancellationToken = default)
    {
        // The requester publishes an origin-relative path. Only the configured
        // app origin can receive the registration response.
        if (!callbackPath.StartsWith('/') || callbackPath.StartsWith("//", StringComparison.Ordinal)
            || callbackPath.Contains('\\') || callbackPath.Contains('#'))
            return false;

        var baseUrl = _appIdResolver.ResolveBaseUrl(appId);
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var requester)
            || !Uri.TryCreate($"{requester.AbsoluteUri.TrimEnd('/')}{callbackPath}", UriKind.Absolute, out var destination)
            || !string.Equals(requester.GetLeftPart(UriPartial.Authority),
                destination.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase))
            return false;

        var client = _httpClientFactory.CreateClient(HttpClientName);

        using var httpResponse = await client.PostAsJsonAsync(destination, new
        {
            challengeId = response.ChallengeId,
            resolverBaseUrl = response.ResolverBaseUrl,
            userId = response.UserId,
            accessToken = response.AccessToken,
            registrationId = response.RegistrationId,
            createdAt = response.CreatedAt.ToString("O")
        }, cancellationToken);

        return httpResponse.IsSuccessStatusCode;
    }
}
