using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using OHPP.Cli.Domain;
using OHPP.Cli.Infrastructure.Generated;

namespace OHPP.Cli.Infrastructure;

public sealed class HttpChooseTransport(Func<HttpMessageHandler>? handlerFactory = null) : IChooseTransport
{
    private HttpClient CreateClient(Uri origin) =>
        new(handlerFactory?.Invoke() ?? new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = origin };

    public async Task<string?> LoginAsync(Uri origin, string email, string password, CancellationToken cancellationToken = default)
    {
        using var http = CreateClient(origin);
        try
        {
            var response = await new ResolverApiClient(http).LoginAsync(
                new LoginBody { Email = email, Password = password }, cancellationToken);
            return response.AccessToken;
        }
        catch (ApiException)
        {
            return null;
        }
    }

    public async Task<bool> EnsureUserAsync(Uri origin, string accessToken, CancellationToken cancellationToken = default) =>
        await AuthenticatedAsync(origin, accessToken, api => api.CreateOrGetProfileAsync(cancellationToken))
            == IdentityOperationResult.Succeeded;

    public async Task<(string? DeviceToken, Guid DeviceId)> CreateDeviceAsync(Uri origin, string accessToken, string deviceName, CancellationToken cancellationToken = default)
    {
        // The generated CreateDevice operation omits the enrollment response body.
        using var http = CreateClient(origin);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        var body = new CreateDeviceRequest { Name = deviceName, DeviceType = "cli" };
        using var content = new StringContent(Newtonsoft.Json.JsonConvert.SerializeObject(body), Encoding.UTF8, "application/json");
        using var response = await http.PostAsync("/api/devices", content, cancellationToken);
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

    public Task<IdentityOperationResult> ProcessChallengeAsync(Uri origin, string accessToken, string challengePayload, CancellationToken cancellationToken = default) =>
        AuthenticatedAsync(origin, accessToken, api => api.ProcessRegistrationChallengeAsync(
            new ProcessChallengeRequest { ChallengePayload = challengePayload }, cancellationToken));

    private async Task<IdentityOperationResult> AuthenticatedAsync(Uri origin, string accessToken, Func<IResolverApiClient, Task> operation)
    {
        using var http = CreateClient(origin);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        try
        {
            await operation(new ResolverApiClient(http));
            return IdentityOperationResult.Succeeded;
        }
        catch (ApiException ex)
        {
            return ex.StatusCode == 401 ? IdentityOperationResult.Unauthorized : IdentityOperationResult.Failed;
        }
    }
}
