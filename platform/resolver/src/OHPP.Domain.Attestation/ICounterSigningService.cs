using OHPP.Domain.Shared;
using OHPP.Protocol.Models;

namespace OHPP.Domain.Attestation;

public interface ICounterSigningService
{
    Task<Result<string>> CounterSignAsync(
        string innerAttestationJson,
        string deviceSignature,
        string deviceKeyId,
        CancellationToken cancellationToken = default,
        Guid? boundRequestId = null);

    /// <summary>
    /// Provider-server-only: signs an auto-approved (rule) result. Callers
    /// must already have evaluated the named rule for the request owner;
    /// client-supplied payloads must never reach this method.
    /// </summary>
    Task<Result<string>> SignRuleAsync(
        Guid requestId,
        DecisionInfo decision,
        Guid ruleId,
        string ruleDescription,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Provider-server-only: signs a delegated result with nested delegate
    /// evidence. Callers must already have obtained the delegate's
    /// authenticated answer; client-supplied payloads must never reach
    /// this method.
    /// </summary>
    Task<Result<string>> SignDelegatedAsync(
        Guid requestId,
        DecisionInfo decision,
        Guid delegateUserId,
        CancellationToken cancellationToken = default);

    Task<Result<string>> CounterSignDeviceAsync(
        ParticipationAttestation innerAttestation,
        string signedPayload,
        Jwk publicKeyJwk,
        CancellationToken cancellationToken = default);
}
