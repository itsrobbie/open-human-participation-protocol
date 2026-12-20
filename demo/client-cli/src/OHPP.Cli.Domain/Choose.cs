namespace OHPP.Cli.Domain;

/// <summary>
/// Parses the explicit, trusted HTTPS provider origins configured for
/// interactive choose mode (OHPP_CLI_PROVIDERS, comma-separated).
/// Configured before startup; never discovered or redirected to at runtime.
/// </summary>
public static class ProviderList
{
    public static IReadOnlyList<Uri> Parse(string? value)
    {
        var providers = new List<Uri>();
        foreach (var entry in (value ?? string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (!Uri.TryCreate(entry, UriKind.Absolute, out var uri)
                || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                || !string.IsNullOrEmpty(uri.UserInfo)
                || uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            {
                throw new ArgumentException("Provider must be a trusted HTTPS origin.");
            }

            var origin = new Uri($"{uri.Scheme}://{uri.Authority}");
            if (!providers.Contains(origin))
                providers.Add(origin);
        }
        return providers;
    }
}

public enum IdentityOperationResult
{
    Failed,
    Unauthorized,
    Succeeded
}

/// <summary>
/// Provider-specific identity transport for first-time setup and interactive provider choice.
/// Each call targets the single origin chosen for that turn; no state is
/// kept across turns by the transport itself.
/// </summary>
public interface IChooseTransport
{
    Task<string?> LoginAsync(Uri origin, string email, string password, CancellationToken cancellationToken = default);
    Task<bool> EnsureUserAsync(Uri origin, string accessToken, CancellationToken cancellationToken = default);
    Task<(string? DeviceToken, Guid DeviceId)> CreateDeviceAsync(Uri origin, string accessToken, string deviceName, CancellationToken cancellationToken = default);
    Task<IdentityOperationResult> ProcessChallengeAsync(Uri origin, string accessToken, string challengePayload, CancellationToken cancellationToken = default);
}
