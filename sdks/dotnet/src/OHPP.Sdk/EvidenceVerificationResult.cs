using OHPP.Protocol.Models;

namespace OHPP.Sdk;

public enum EvidenceVerificationStatus
{
    Indeterminate = 0,
    Missing,
    Unsupported,
    Invalid,
    RequiredClaimsUnverified,
    RequirementsMet
}

public sealed class EvidenceVerificationResult
{
    internal EvidenceVerificationResult(
        EvidenceVerificationStatus status,
        EvidenceSelection selection,
        DateTimeOffset referenceTime,
        IReadOnlyList<VerifiedEvidenceClaim> verifiedClaims,
        IReadOnlyList<string> unverifiedRequiredClaims)
    {
        Status = status;
        Selection = selection;
        ReferenceTime = referenceTime;
        VerifiedClaims = verifiedClaims;
        UnverifiedRequiredClaims = unverifiedRequiredClaims;
    }

    public EvidenceVerificationStatus Status { get; }

    public EvidenceSelection Selection { get; }

    public DateTimeOffset ReferenceTime { get; }

    public IReadOnlyList<VerifiedEvidenceClaim> VerifiedClaims { get; }

    public IReadOnlyList<string> UnverifiedRequiredClaims { get; }
}
