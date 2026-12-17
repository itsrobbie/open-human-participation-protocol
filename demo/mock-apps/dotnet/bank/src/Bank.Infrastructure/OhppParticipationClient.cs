using Bank.Domain;
using OHPP.Protocol;
using OHPP.Protocol.Models;
using OHPP.Sdk;

namespace Bank.Infrastructure;

/// <summary>
/// Bridges Bank.Domain.IParticipationClient to the OHPP.Sdk Requester SDK.
/// Sends participation requests via the SDK and polls for status.
/// </summary>
public sealed class OhppParticipationClient : IParticipationClient
{
    private readonly IOhppRequesterClient _requesterClient;
    private readonly string _appId;
    private readonly string[] _origins;

    public OhppParticipationClient(IOhppRequesterClient requesterClient, string appId, string[]? origins = null)
    {
        _requesterClient = requesterClient;
        _appId = appId;
        _origins = origins ?? [];
    }

    private bool Admitted(OhppRegistration registration) =>
        !string.IsNullOrWhiteSpace(registration.UserId) && !string.IsNullOrWhiteSpace(registration.AccessToken) &&
        (_origins.Length == 0 || _origins.Contains(registration.ResolverUrl, StringComparer.Ordinal));

    public async Task<string?> RequestParticipationAsync(
        OhppRegistration registration,
        string summary,
        string description,
        decimal amount,
        string payeeName,
        bool requireDevice = false,
        CancellationToken cancellationToken = default)
    {
        if (!Admitted(registration)) return null;
        var request = new ParticipationRequestBuilder()
            .ForUser(registration.UserId)
            .FromApp(_appId)
            .WithSummary(summary)
            .WithDescription(description)
            .WithCategory(requireDevice ? "agent-transfer" : "transfer")
            .OfType(RequestType.Select)
            .AddOption("approve", "Approve transfer")
            .AddOption("deny", "Deny transfer")
            .ExpiresIn(TransactionRecord.ApprovalLifetime)
            .Build();

        try
        {
            var result = await _requesterClient.SendRequestAsync(
                request, registration.ResolverUrl, registration.AccessToken, cancellationToken);

            return result.Success ? result.RequestId : null;
        }
        catch (HttpRequestException)
        {
            // Resolver unreachable — treat as transient failure
            return null;
        }
    }

    public async Task<TransferDecision> CheckStatusAsync(
        OhppRegistration registration,
        string requestId,
        bool requireDevice = false,
        CancellationToken cancellationToken = default)
    {
        if (!Admitted(registration)) return new(TransferStatus.Failed);
        try
        {
            var result = await _requesterClient.GetStatusAsync(
                requestId, registration.ResolverUrl, registration.AccessToken, cancellationToken);

            if (!result.Success)
            {
                // A rejected registration or missing request cannot be retried with this binding.
                return result.HttpStatusCode is 401 or 403 or 404 or 410
                    ? new(TransferStatus.Failed)
                    : new(TransferStatus.PendingApproval);
            }

            if (result.Status == RequestStatus.Resolved)
            {
                if (result.Attestation?.InnerAttestation?.Decision is not { SelectedOptions: null, Value: null } decision)
                    return new(TransferStatus.Failed);

                var verification = requireDevice
                    ? await _requesterClient.VerifyDirectDeviceAttestationAsync(
                        result.Attestation, requestId, registration.ResolverUrl, cancellationToken)
                    : await _requesterClient.VerifyDirectAttestationAsync(
                        result.Attestation, requestId, registration.ResolverUrl, cancellationToken);
                if (!verification.Valid)
                {
                    // The SDK exposes only error text. Retry only known discovery/key fetch outages.
                    return verification.Error is "Could not discover Resolver metadata" or "Could not fetch Resolver JWKS"
                        ? new(TransferStatus.PendingApproval)
                        : new(TransferStatus.Failed);
                }

                return decision.SelectedOption switch
                {
                    "approve" => new(TransferStatus.Completed, "direct"),
                    "deny" => new(TransferStatus.Denied, "direct"),
                    _ => new(TransferStatus.Failed)
                };
            }

            return result.Status switch
            {
                RequestStatus.Pending => new(TransferStatus.PendingApproval),
                RequestStatus.Expired => new(TransferStatus.Expired),
                RequestStatus.Cancelled => new(TransferStatus.Denied),
                _ => new(TransferStatus.Failed)
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // HttpClient timed out. Caller cancellation still propagates.
            return new(TransferStatus.PendingApproval);
        }
        catch (HttpRequestException)
        {
            // Resolver unreachable — treat as still pending, poll will retry
            return new(TransferStatus.PendingApproval);
        }
    }
}
