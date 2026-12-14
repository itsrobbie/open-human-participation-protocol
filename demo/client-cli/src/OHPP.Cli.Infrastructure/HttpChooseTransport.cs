using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using OHPP.Cli.Domain;
using OHPP.Cli.Infrastructure.Generated;

namespace OHPP.Cli.Infrastructure;

// Generated operations omit the response bodies needed for login and device enrollment.
public sealed class HttpChooseTransport : IChooseTransport
{
    public async Task<string?> LoginAsync(Uri origin, string username, string password, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(origin, HttpMethod.Post, "/api/auth/login",
            JsonContent(new { username, password }), accessToken: null, cancellationToken);
        if (!response.IsSuccessStatusCode) return null;
        return await ReadStringPropertyAsync(response, "accessToken", "access_token", cancellationToken);
    }

    public Task<bool> EnsureUserAsync(Uri origin, string accessToken, CancellationToken cancellationToken = default) =>
        AuthenticatedAsync(origin, accessToken, api => api.CreateOrGetProfileAsync(cancellationToken));

    public async Task<(string? DeviceToken, Guid DeviceId)> CreateDeviceAsync(Uri origin, string accessToken, string deviceName, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(origin, HttpMethod.Post, "/api/devices",
            JsonContent(new { name = deviceName, deviceType = "cli" }), accessToken, cancellationToken);
        if (!response.IsSuccessStatusCode) return (null, Guid.Empty);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var root = document.RootElement;
        var deviceToken = root.TryGetProperty("deviceToken", out var tokenElement) && tokenElement.ValueKind == JsonValueKind.String
            ? tokenElement.GetString() : null;
        var deviceId = root.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.String
            && Guid.TryParse(idElement.GetString(), out var parsed) ? parsed : Guid.Empty;
        return (deviceToken, deviceId);
    }

    public Task<bool> ProcessChallengeAsync(Uri origin, string accessToken, string challengePayload, CancellationToken cancellationToken = default) =>
        AuthenticatedAsync(origin, accessToken, api => api.ProcessRegistrationChallengeAsync(
            new ProcessChallengeRequest { ChallengePayload = challengePayload }, cancellationToken));

    private static async Task<bool> AuthenticatedAsync(Uri origin, string accessToken, Func<IResolverApiClient, Task> operation)
    {
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = origin };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        try
        {
            await operation(new ResolverApiClient(http));
            return true;
        }
        catch (ApiException)
        {
            return false;
        }
    }

    private static async Task<HttpResponseMessage> SendAsync(
        Uri origin, HttpMethod method, string path, HttpContent? content,
        string? accessToken, CancellationToken cancellationToken)
    {
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            BaseAddress = origin
        };
        using var request = new HttpRequestMessage(method, path) { Content = content };
        if (accessToken is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return await client.SendAsync(request, cancellationToken);
    }

    private static StringContent JsonContent(object value) =>
        new(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");

    private static async Task<string?> ReadStringPropertyAsync(
        HttpResponseMessage response, string first, string second, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        foreach (var name in new[] { first, second })
        {
            if (document.RootElement.TryGetProperty(name, out var property)
                && property.ValueKind == JsonValueKind.String)
                return property.GetString();
        }
        return null;
    }
}
