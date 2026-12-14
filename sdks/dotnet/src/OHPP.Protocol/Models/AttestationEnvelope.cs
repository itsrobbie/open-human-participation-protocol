namespace OHPP.Protocol.Models;

/// <summary>
/// Resolver-signed attestation with optional independently verifiable device evidence.
/// </summary>
public sealed class AttestationEnvelope
{
    public required ParticipationAttestation InnerAttestation { get; init; }
    public required SignatureInfo OuterSignature { get; init; }
    public required DateTimeOffset IssuedAt { get; init; }
    public DeviceAttestation? DeviceAttestation { get; init; }
}

public sealed class DeviceAttestation
{
    public required string SignedInner { get; init; }
    public required SignatureInfo OuterSignature { get; init; }
}
