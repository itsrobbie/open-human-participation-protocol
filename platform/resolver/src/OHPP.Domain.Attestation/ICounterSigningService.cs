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

    Task<Result<string>> CounterSignDeviceAsync(
        ParticipationAttestation innerAttestation,
        string signedPayload,
        Jwk publicKeyJwk,
        CancellationToken cancellationToken = default);
}
