using OHPP.Domain.Auth;
using OHPP.Domain.Shared;

namespace OHPP.Infrastructure.Firebase;

/// <summary>
/// Firebase supports validation of existing identity tokens separately.
/// This broker has no account creation, sign-in or refresh implementation.
/// Keep these operations unavailable until provider integration is configured.
/// </summary>
public sealed class FirebaseIdentityBroker : IIdentityBroker
{
    public Task<Result<BrokeredAuth>> RegisterAsync(RegisterRequest request, CancellationToken cancellationToken = default)
        => Task.FromResult<Result<BrokeredAuth>>(
            Error.Unauthorized("Account creation is not available right now."));

    public Task<Result<BrokeredAuth>> AuthenticateAsync(AuthenticateRequest request, CancellationToken cancellationToken = default)
        => Task.FromResult<Result<BrokeredAuth>>(
            Error.Unauthorized("Sign-in is not available right now."));

    public Task<Result<BrokeredAuth>> RefreshAsync(string refreshToken, CancellationToken cancellationToken = default)
        => Task.FromResult<Result<BrokeredAuth>>(
            Error.Unauthorized("Session refresh is not available right now."));
}
