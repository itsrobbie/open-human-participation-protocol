using OHPP.Protocol.Models;

namespace OHPP.Sdk;

public enum EvidenceMethodReportStatus
{
    Indeterminate = 0,
    Checked,
    Invalid,
    Unsupported
}

public delegate EvidenceMethodReport EvidenceVerifier(
    EvidenceMethodDescriptor descriptor,
    ReadOnlySpan<byte> expectedContext,
    ReadOnlySpan<byte> originalBytes,
    DateTimeOffset referenceTime);

public sealed class EvidenceMethodReport
{
    public EvidenceMethodReport(EvidenceMethodReportStatus status, System.Collections.Generic.IEnumerable<VerifiedEvidenceClaim>? claims = null)
    {
        Status = status;
        Claims = claims;
    }

    public EvidenceMethodReportStatus Status { get; }

    public System.Collections.Generic.IEnumerable<VerifiedEvidenceClaim>? Claims { get; }
}

public sealed class EvidenceMethodRegistration
{
    private readonly string[] _supportedClaims;

    public EvidenceMethodRegistration(EvidenceMethodDescriptor descriptor, IReadOnlyList<string> supportedClaims, EvidenceVerifier verify)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(supportedClaims);
        ArgumentNullException.ThrowIfNull(verify);

        // Read Count once, then iterate over the fixed allocation only.
        var count = supportedClaims.Count;
        if (count > 64)
            throw new ArgumentException("Supported claims must contain at most 64 entries.", nameof(supportedClaims));

        var copy = new string[count];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < count; i++)
        {
            var claim = supportedClaims[i] ?? throw new ArgumentException("Supported claims must not contain null entries.", nameof(supportedClaims));
            try { _ = new EvidenceId(claim, 1); } catch (ArgumentException ex) { throw new ArgumentException("Supported claim is not a valid evidence claim ID.", nameof(supportedClaims), ex); }
            if (!seen.Add(claim))
                throw new ArgumentException("Supported claims must not contain duplicates.", nameof(supportedClaims));
            copy[i] = claim;
        }

        Descriptor = descriptor;
        _supportedClaims = copy;
        SupportedClaims = Array.AsReadOnly(copy);
        Verify = verify;
    }

    public EvidenceMethodDescriptor Descriptor { get; }

    public IReadOnlyList<string> SupportedClaims { get; }

    public EvidenceVerifier Verify { get; }

    internal string[] SnapshotSupportedClaims() => _supportedClaims;
}

public sealed class EvidenceSelection
{
    internal EvidenceSelection(
        EvidenceRequirement requirement,
        EvidenceMethodDescriptor descriptor,
        EvidenceVerifier verifier,
        string[] supportedClaims,
        byte[] expectedContext)
    {
        Requirement = requirement;
        Descriptor = descriptor;
        Verifier = verifier;
        SupportedClaims = supportedClaims;
        ExpectedContext = expectedContext;
    }

    public EvidenceRequirement Requirement { get; }

    public EvidenceMethodDescriptor Descriptor { get; }

    internal EvidenceVerifier Verifier { get; }

    internal string[] SupportedClaims { get; }

    internal byte[] ExpectedContext { get; }
}

public sealed record EvidenceSubmission(EvidenceMethodDescriptor? Descriptor, byte[]? OriginalBytes);

public static class ParticipationEvidence
{
    private const int MaxEntries = 64;
    private const int MaxExpectedContextBytes = 64 * 1024;
    private const int MaxEvidenceBytes = 384 * 1024;

    public static EvidenceSelection? SelectMethod(
        EvidenceRequirement requirement,
        ReadOnlySpan<byte> expectedContext,
        IEnumerable<EvidenceMethodDescriptor>? authenticatedOffers,
        IEnumerable<EvidenceMethodRegistration> methods)
    {
        // Validate local configuration first, independent of offers. A missing
        // offer list is no match, not a reason to skip catalog validation.
        ArgumentNullException.ThrowIfNull(requirement);
        if (expectedContext.Length is 0 or > MaxExpectedContextBytes)
            throw new ArgumentException("Expected context must be 1 to 65536 bytes.", nameof(expectedContext));
        ArgumentNullException.ThrowIfNull(methods);

        var registrations = BoundedCount(methods, nameof(methods));

        var byDescriptor = new Dictionary<EvidenceMethodDescriptor, EvidenceMethodRegistration>();
        foreach (var registration in registrations)
        {
            if (registration is null)
                throw new ArgumentException("Method registrations must not contain null entries.", nameof(methods));
            if (registration.Descriptor is null)
                throw new ArgumentException("Registration descriptor must not be null.", nameof(methods));
            if (registration.Verify is null)
                throw new ArgumentException("Registration verifier must not be null.", nameof(methods));
            if (!byDescriptor.TryAdd(registration.Descriptor, registration))
                throw new ArgumentException("Duplicate method registration for the same descriptor.", nameof(methods));
        }

        if (authenticatedOffers is null)
            return null;

        var offers = BoundedCount(authenticatedOffers, nameof(authenticatedOffers));
        foreach (var offer in offers)
        {
            if (offer is null)
                throw new ArgumentException("Authenticated offers must not contain null entries.", nameof(authenticatedOffers));
        }

        // Policy order decides. Offer order confers no priority.
        foreach (var method in requirement.AllowedMethods)
        {
            var candidate = new EvidenceMethodDescriptor(requirement.Profile, method);
            if (!offers.Contains(candidate))
                continue;
            if (!byDescriptor.TryGetValue(candidate, out var registration))
                continue;
            var supported = registration.SnapshotSupportedClaims();
            if (!CoversFloor(supported, requirement.RequiredClaims))
                continue;
            return new EvidenceSelection(
                requirement, candidate, registration.Verify, supported, expectedContext.ToArray());
        }
        return null;
    }

    public static EvidenceVerificationResult Verify(
        EvidenceSelection selection,
        EvidenceSubmission? submission,
        DateTimeOffset referenceTime)
    {
        ArgumentNullException.ThrowIfNull(selection);

        if (submission is null)
            return Result(selection, referenceTime, EvidenceVerificationStatus.Missing, Array.Empty<VerifiedEvidenceClaim>());

        var bytes = submission.OriginalBytes;
        if (submission.Descriptor is null || bytes is null || bytes.Length is 0 or > MaxEvidenceBytes)
            return Result(selection, referenceTime, EvidenceVerificationStatus.Invalid, Array.Empty<VerifiedEvidenceClaim>());

        if (!submission.Descriptor.Equals(selection.Descriptor))
            return Result(selection, referenceTime, EvidenceVerificationStatus.Unsupported, Array.Empty<VerifiedEvidenceClaim>());

        var pinnedBytes = bytes.ToArray();
        var report = selection.Verifier(
            selection.Descriptor, selection.ExpectedContext, pinnedBytes, referenceTime);

        if (report is null || !Enum.IsDefined(report.Status))
            return Result(selection, referenceTime, EvidenceVerificationStatus.Invalid, Array.Empty<VerifiedEvidenceClaim>());

        switch (report.Status)
        {
            case EvidenceMethodReportStatus.Checked:
                break;
            case EvidenceMethodReportStatus.Invalid:
            case EvidenceMethodReportStatus.Unsupported:
            case EvidenceMethodReportStatus.Indeterminate:
                if (HasAnyClaim(report.Claims))
                    return Result(selection, referenceTime, EvidenceVerificationStatus.Invalid, Array.Empty<VerifiedEvidenceClaim>());
                var status = report.Status == EvidenceMethodReportStatus.Invalid
                    ? EvidenceVerificationStatus.Invalid
                    : report.Status == EvidenceMethodReportStatus.Unsupported
                        ? EvidenceVerificationStatus.Unsupported
                        : EvidenceVerificationStatus.Indeterminate;
                return Result(selection, referenceTime, status, Array.Empty<VerifiedEvidenceClaim>());
            default:
                return Result(selection, referenceTime, EvidenceVerificationStatus.Invalid, Array.Empty<VerifiedEvidenceClaim>());
        }

        var claims = CheckedClaimsOrNull(report.Claims, selection.SupportedClaims);
        if (claims is null || claims.Length == 0)
            return Result(selection, referenceTime, EvidenceVerificationStatus.Invalid, Array.Empty<VerifiedEvidenceClaim>());

        var verifiedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var claim in claims)
            verifiedIds.Add(claim.Id);
        var met = CoversFloor(verifiedIds, selection.Requirement.RequiredClaims);
        return Result(selection, referenceTime,
            met ? EvidenceVerificationStatus.RequirementsMet : EvidenceVerificationStatus.RequiredClaimsUnverified,
            claims);
    }

    private static EvidenceVerificationResult Result(
        EvidenceSelection selection,
        DateTimeOffset referenceTime,
        EvidenceVerificationStatus status,
        VerifiedEvidenceClaim[] claims)
    {
        var verified = new HashSet<string>(StringComparer.Ordinal);
        foreach (var claim in claims)
            verified.Add(claim.Id);
        var unverified = new List<string>();
        foreach (var required in selection.Requirement.RequiredClaims)
        {
            if (!verified.Contains(required))
                unverified.Add(required);
        }
        return new EvidenceVerificationResult(
            status, selection, referenceTime,
            Array.AsReadOnly(claims), Array.AsReadOnly(unverified.ToArray()));
    }

    private static bool CoversFloor(IReadOnlyList<string> supported, IReadOnlyList<string> floor) =>
        CoversFloor(new HashSet<string>(supported, StringComparer.Ordinal), floor);

    private static bool CoversFloor(HashSet<string> verified, IReadOnlyList<string> floor)
    {
        foreach (var claim in floor)
        {
            if (!verified.Contains(claim))
                return false;
        }
        return true;
    }

    private static VerifiedEvidenceClaim[]? CheckedClaimsOrNull(
        System.Collections.Generic.IEnumerable<VerifiedEvidenceClaim>? claims,
        IReadOnlyList<string> supportedClaims)
    {
        if (claims is null)
            return null;
        if (claims is IReadOnlyList<VerifiedEvidenceClaim> list)
        {
            if (list.Count > MaxEntries)
                return null;
        }
        else if (claims is System.Collections.Generic.ICollection<VerifiedEvidenceClaim> collection)
        {
            if (collection.Count > MaxEntries)
                return null;
        }

        var allowed = new HashSet<string>(supportedClaims, StringComparer.Ordinal);
        var snapshot = new List<VerifiedEvidenceClaim>(MaxEntries);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var claim in claims)
        {
            if (snapshot.Count >= MaxEntries)
                return null;
            if (claim is null)
                return null;
            if (!allowed.Contains(claim.Id))
                return null;
            if (!seen.Add(claim.Id))
                return null;
            snapshot.Add(claim);
        }
        return snapshot.ToArray();
    }

    private static bool HasAnyClaim(System.Collections.Generic.IEnumerable<VerifiedEvidenceClaim>? claims)
    {
        if (claims is null)
            return false;
        if (claims is IReadOnlyList<VerifiedEvidenceClaim> { Count: 0 })
            return false;
        if (claims is System.Collections.Generic.ICollection<VerifiedEvidenceClaim> { Count: 0 })
            return false;
        foreach (var _ in claims)
            return true;
        return false;
    }

    private static List<T> BoundedCount<T>(IEnumerable<T> source, string paramName)
    {
        if (source is IReadOnlyList<T> { Count: > MaxEntries })
            throw new ArgumentException("Collection exceeds 64 entries.", paramName);
        if (source is System.Collections.Generic.ICollection<T> { Count: > MaxEntries })
            throw new ArgumentException("Collection exceeds 64 entries.", paramName);

        var result = new List<T>(MaxEntries);
        foreach (var item in source)
        {
            if (result.Count >= MaxEntries)
                throw new ArgumentException("Collection exceeds 64 entries.", paramName);
            result.Add(item);
        }
        return result;
    }
}
