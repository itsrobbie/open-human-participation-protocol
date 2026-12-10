using FsCheck;
using FsCheck.Xunit;
using OHPP.Protocol.Models;

namespace OHPP.Sdk.Tests.Unit;

public sealed class EvidencePropertyTests
{
    private static readonly EvidenceId Profile = new("payment-confirmation", 3);
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 0, 0, 0, TimeSpan.Zero);

    private static EvidenceId MethodId(int index) => new($"m-{index}", 1);

    private static EvidenceMethodDescriptor Descriptor(int index) => new(Profile, MethodId(index));

    private static string[] ClaimNames(int count) =>
        Enumerable.Range(0, count).Select(i => $"claim-{i}").ToArray();

    // Fixed replay seed so every run exercises the same sequence.
    [Property(Replay = "12345,67891", MaxTest = 100)]
    public bool PBT_SelectMethod_MatchesPolicyOrderOracle(
        NonEmptyArray<NonNegativeInt> policyOrderRaw,
        NonEmptyArray<byte> offerBytes,
        NonEmptyArray<byte> coverageBytes,
        NonNegativeInt seeds)
    {
        var n = 5;
        var policyOrder = policyOrderRaw.Get.Take(n).Select(v => v.Get % n).Distinct().ToArray();
        if (policyOrder.Length == 0) return true;
        var policyMethods = policyOrder.Select(MethodId).ToArray();

        // Cover the first policy entry too, so the oracle has a non-trivial case to match.
        var floor = ClaimNames(2);
        var requirement = new EvidenceRequirement(
            new EvidenceId("policy-main", 2), Profile, policyMethods, floor);

        // Declared coverage: first policy entry covers the floor (when policyOrder is nonempty,
        // always), later entries cover only the first claim.
        string[] SupportedFor(int methodIndex) =>
            methodIndex == policyOrder[0] ? floor : new[] { floor[0] };

        var registrations = Enumerable.Range(0, n)
            .Select(i => new EvidenceMethodRegistration(
                Descriptor(i), SupportedFor(i),
                (_, _, _, _) => new EvidenceMethodReport(EvidenceMethodReportStatus.Indeterminate)))
            .Where(r => policyMethods.Contains(r.Descriptor.Method))
            .ToArray();

        // Offers are a permutation of all method indices present in the policy.
        var offerOrder = offerBytes.Get
            .Select(b => policyMethods[b % policyMethods.Length])
            .Distinct()
            .ToArray();
        var offers = offerOrder.Select(m => new EvidenceMethodDescriptor(Profile, m)).ToArray();

        // Independent oracle: first policy-order entry offered with full coverage.
        EvidenceMethodDescriptor? oracle = null;
        foreach (var method in policyMethods)
        {
            var candidate = new EvidenceMethodDescriptor(Profile, method);
            if (offers.Contains(candidate) && SupportedFor(int.Parse(method.Id.AsSpan(2))).Length == floor.Length)
            {
                oracle = candidate;
                break;
            }
        }

        var selection = ParticipationEvidence.SelectMethod(
            requirement, new byte[] { 1 }, offers, registrations);
        return (selection?.Descriptor == oracle);
    }

    [Property(Replay = "24680,13579", MaxTest = 100)]
    public bool PBT_Verify_RequirementsMetImpliesExactFloorPartition(
        NonEmptyArray<byte> checkedBytes,
        PositiveInt statusPick,
        NonNegativeInt extraSeed)
    {
        var floor = ClaimNames(3);
        var extra = "extra-fact";
        var supported = floor.Concat(new[] { extra }).ToArray();
        var requirement = new EvidenceRequirement(
            new EvidenceId("policy-main", 2), Profile,
            new[] { MethodId(0) }, floor);
        var descriptor = Descriptor(0);
        var statusIndex = Math.Abs(statusPick.Get) % 4;

        // Checked claim set: independent subset of registered claims.
        var checkedIds = supported
            .Where((_, i) => ((checkedBytes.Get[i % checkedBytes.Get.Length] + i) & 1) == 0)
            .ToArray();
        var reportStatus = statusIndex switch
        {
            0 => EvidenceMethodReportStatus.Checked,
            1 => EvidenceMethodReportStatus.Indeterminate,
            2 => EvidenceMethodReportStatus.Unsupported,
            _ => EvidenceMethodReportStatus.Invalid
        };
        // Keep the report well formed: non-Checked reports carry no claims; a Checked report
        // with no claims is invalid and covered by the same partition assertion.
        var reportClaims = reportStatus == EvidenceMethodReportStatus.Checked
            ? checkedIds.Select(id => new VerifiedEvidenceClaim(id, "synthetic", "only")).ToArray()
            : Array.Empty<VerifiedEvidenceClaim>();

        var selection = ParticipationEvidence.SelectMethod(
            requirement, new byte[] { 2 },
            new[] { descriptor },
            new[]
            {
                new EvidenceMethodRegistration(descriptor, supported,
                    (_, _, _, _) => new EvidenceMethodReport(reportStatus, reportClaims))
            });
        if (selection is null) return false;

        var result = ParticipationEvidence.Verify(
            selection, new EvidenceSubmission(descriptor, new byte[] { 7 }), Now);

        var verifiedIds = result.VerifiedClaims.Select(c => c.Id).ToArray();
        var floorVerified = floor.Where(verifiedIds.Contains).ToArray();
        var partitionHolds = result.UnverifiedRequiredClaims.SequenceEqual(
            floor.Except(verifiedIds, StringComparer.Ordinal));

        if (result.Status == EvidenceVerificationStatus.RequirementsMet)
        {
            return floorVerified.Length == floor.Length
                && result.UnverifiedRequiredClaims.Count == 0
                && partitionHolds;
        }

        if (reportStatus != EvidenceMethodReportStatus.Checked)
        {
            return verifiedIds.Length == 0 && partitionHolds;
        }

        if (checkedIds.Length == 0)
        {
            return result.Status == EvidenceVerificationStatus.Invalid
                && verifiedIds.Length == 0 && partitionHolds;
        }

        return result.Status == EvidenceVerificationStatus.RequiredClaimsUnverified
            && verifiedIds.SequenceEqual(checkedIds)
            && partitionHolds;
    }
}
