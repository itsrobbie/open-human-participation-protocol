using FluentAssertions;
using OHPP.Protocol.Models;
using Xunit;

namespace OHPP.Protocol.Tests.Unit;

public sealed class EvidenceRequirementTests
{
    private static EvidenceId Id(string id, int version = 1) => new(id, version);

    private static EvidenceRequirement ValidRequirement(
        IReadOnlyList<EvidenceId>? allowedMethods = null,
        IReadOnlyList<string>? requiredClaims = null) => new(
        Id("policy-main", 2),
        Id("payment-confirmation", 3),
        allowedMethods ?? new[] { Id("bank-confirm", 2), Id("phone-confirm", 1), Id("hardware-key", 3) },
        requiredClaims ?? new[] { "human-present", "action-reviewed" });

    private static void RejectsArgumentError(Action act) =>
        Assert.ThrowsAny<ArgumentException>(act);

    [Fact]
    public void Constructor_ValidPolicy_PreservesOrderedMethodsAndExactVersions()
    {
        var requirement = ValidRequirement();

        requirement.Policy.Id.Should().Be("policy-main");
        requirement.Policy.Version.Should().Be(2);
        requirement.Profile.Id.Should().Be("payment-confirmation");
        requirement.Profile.Version.Should().Be(3);
        requirement.AllowedMethods.Should().Equal(
            Id("bank-confirm", 2), Id("phone-confirm", 1), Id("hardware-key", 3));
        requirement.RequiredClaims.Should().Equal("human-present", "action-reviewed");
    }

    [Fact]
    public void Constructor_EmptyNullDuplicateOrMalformedPolicy_Rejects()
    {
        var policy = Id("policy-main");
        var profile = Id("payment-confirmation");
        IReadOnlyList<EvidenceId> methods = new[] { Id("bank-confirm") };
        IReadOnlyList<string> claims = new[] { "human-present" };

        RejectsArgumentError(() => _ = new EvidenceRequirement(null!, profile, methods, claims));
        RejectsArgumentError(() => _ = new EvidenceRequirement(policy, null!, methods, claims));
        RejectsArgumentError(() => _ = new EvidenceRequirement(policy, profile, null!, claims));
        RejectsArgumentError(() => _ = new EvidenceRequirement(policy, profile, methods, null!));

        RejectsArgumentError(() => _ = new EvidenceRequirement(policy, profile, Array.Empty<EvidenceId>(), claims));
        RejectsArgumentError(() => _ = new EvidenceRequirement(policy, profile, methods, Array.Empty<string>()));

        RejectsArgumentError(() => _ = new EvidenceRequirement(
            policy, profile, new[] { Id("bank-confirm", 1), Id("bank-confirm", 1) }, claims));
        RejectsArgumentError(() => _ = new EvidenceRequirement(
            policy, profile, methods, new[] { "human-present", "human-present" }));

        RejectsArgumentError(() => _ = new EvidenceRequirement(
            policy, profile, new EvidenceId[] { null! }, claims));
        RejectsArgumentError(() => _ = new EvidenceRequirement(
            policy, profile, methods, new string[] { null! }));
        RejectsArgumentError(() => _ = new EvidenceRequirement(
            policy, profile, methods, new[] { "Human-Present" }));
        RejectsArgumentError(() => _ = new EvidenceRequirement(
            policy, profile, methods, new[] { "" }));
        RejectsArgumentError(() => _ = new EvidenceRequirement(
            policy, profile, methods, new[] { "bad_claim" }));
    }

    [Fact]
    public void Constructor_InputCollectionsChange_KeepsSnapshot()
    {
        var methods = new List<EvidenceId> { Id("bank-confirm", 2), Id("phone-confirm", 1) };
        var claims = new List<string> { "human-present", "action-reviewed" };

        var requirement = new EvidenceRequirement(
            Id("policy-main", 2), Id("payment-confirmation", 3), methods, claims);

        methods[0] = Id("changed-method", 9);
        methods.Add(Id("late-method", 1));
        claims[0] = "changed-claim";
        claims.Add("late-claim");

        requirement.AllowedMethods.Should().Equal(Id("bank-confirm", 2), Id("phone-confirm", 1));
        requirement.RequiredClaims.Should().Equal("human-present", "action-reviewed");

        methods.Clear();
        claims.Clear();

        requirement.AllowedMethods.Should().Equal(Id("bank-confirm", 2), Id("phone-confirm", 1));
        requirement.RequiredClaims.Should().Equal("human-present", "action-reviewed");

        var methodArray = new[] { Id("bank-confirm", 2) };
        var claimArray = new[] { "human-present" };
        var fromArrays = new EvidenceRequirement(
            Id("policy-main"), Id("payment-confirmation"), methodArray, claimArray);
        methodArray[0] = Id("changed-method", 9);
        claimArray[0] = "changed-claim";

        fromArrays.AllowedMethods.Should().Equal(Id("bank-confirm", 2));
        fromArrays.RequiredClaims.Should().Equal("human-present");

        requirement.AllowedMethods.Should().NotBeAssignableTo<List<EvidenceId>>();
        requirement.AllowedMethods.Should().NotBeAssignableTo<EvidenceId[]>();
        requirement.RequiredClaims.Should().NotBeAssignableTo<List<string>>();
        requirement.RequiredClaims.Should().NotBeAssignableTo<string[]>();

        Action mutateMethods = () => ((IList<EvidenceId>)requirement.AllowedMethods)[0] = Id("changed-method", 9);
        mutateMethods.Should().Throw<NotSupportedException>();
        Action mutateClaims = () => ((IList<string>)requirement.RequiredClaims).Add("late-claim");
        mutateClaims.Should().Throw<NotSupportedException>();

        requirement.AllowedMethods.Should().Equal(Id("bank-confirm", 2), Id("phone-confirm", 1));
        requirement.RequiredClaims.Should().Equal("human-present", "action-reviewed");
    }

    [Fact]
    public void Constructor_LimitExceeded_Rejects()
    {
        var methods64 = Enumerable.Range(0, 64).Select(i => Id($"method-{i}", 1)).ToArray();
        var claims64 = Enumerable.Range(0, 64).Select(i => $"claim-{i}").ToArray();

        var requirement = ValidRequirement(methods64, claims64);

        requirement.AllowedMethods.Should().HaveCount(64);
        requirement.AllowedMethods[0].Should().Be(Id("method-0", 1));
        requirement.AllowedMethods[63].Should().Be(Id("method-63", 1));
        requirement.RequiredClaims.Should().HaveCount(64);
        requirement.RequiredClaims[0].Should().Be("claim-0");
        requirement.RequiredClaims[63].Should().Be("claim-63");

        var methods65 = Enumerable.Range(0, 65).Select(i => Id($"method-{i}", 1)).ToArray();
        var claims65 = Enumerable.Range(0, 65).Select(i => $"claim-{i}").ToArray();

        RejectsArgumentError(() => _ = ValidRequirement(methods65, claims64));
        RejectsArgumentError(() => _ = ValidRequirement(methods64, claims65));
    }

    [Fact]
    public void Constructor_SameMethodIdDifferentVersions_AreDistinctEntries()
    {
        var requirement = ValidRequirement(
            allowedMethods: new[] { Id("confirm", 1), Id("confirm", 2) });

        requirement.AllowedMethods.Should().Equal(Id("confirm", 1), Id("confirm", 2));
    }

    [Fact]
    public void EvidenceId_ValidBoundaries_PreservesIdAndVersionWithOrdinalEquality()
    {
        Id("a", 1).Id.Should().Be("a");
        Id("a", 1).Version.Should().Be(1);

        var longest = "a" + new string('b', 127);
        var maxVersion = Id(longest, int.MaxValue);
        maxVersion.Id.Should().HaveLength(128);
        maxVersion.Version.Should().Be(int.MaxValue);

        Id("a1.b-c9", 2).Id.Should().Be("a1.b-c9");

        var first = Id("confirm", 2);
        var same = Id("confirm", 2);

        first.Should().Be(same);
        first.Equals(same).Should().BeTrue();
        (first == same).Should().BeTrue();
        first.GetHashCode().Should().Be(same.GetHashCode());
        first.Should().NotBe(Id("confirm", 3));
        first.Should().NotBe(Id("confirm-other", 2));
        first.Should().NotBe(Id("confirm.", 2));

        new HashSet<EvidenceId> { first }.Contains(same).Should().BeTrue();
    }

    [Theory]
    [InlineData("")]
    [InlineData("Abc")]
    [InlineData("1abc")]
    [InlineData("-abc")]
    [InlineData(".abc")]
    [InlineData("a_b")]
    [InlineData("a/b")]
    [InlineData("a b")]
    [InlineData("a:b")]
    [InlineData("éabc")]
    public void EvidenceId_MalformedId_Rejects(string id) =>
        RejectsArgumentError(() => _ = new EvidenceId(id, 1));

    [Fact]
    public void EvidenceId_NullOrOverLengthId_Rejects()
    {
        RejectsArgumentError(() => _ = new EvidenceId(null!, 1));
        RejectsArgumentError(() => _ = new EvidenceId("a" + new string('b', 128), 1));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public void EvidenceId_NonPositiveVersion_Rejects(int version) =>
        RejectsArgumentError(() => _ = new EvidenceId("confirm", version));

    [Fact]
    public void EvidenceMethodDescriptor_PreservesExactPairAndRejectsNulls()
    {
        var profile = Id("payment-confirmation", 3);
        var method = Id("bank-confirm", 2);

        var descriptor = new EvidenceMethodDescriptor(profile, method);

        descriptor.Profile.Should().BeSameAs(profile);
        descriptor.Method.Should().BeSameAs(method);
        descriptor.Should().Be(new EvidenceMethodDescriptor(Id("payment-confirmation", 3), Id("bank-confirm", 2)));
        descriptor.Should().NotBe(new EvidenceMethodDescriptor(profile, Id("bank-confirm", 3)));
        descriptor.Should().NotBe(new EvidenceMethodDescriptor(Id("other-profile", 3), method));

        RejectsArgumentError(() => _ = new EvidenceMethodDescriptor(null!, method));
        RejectsArgumentError(() => _ = new EvidenceMethodDescriptor(profile, null!));
    }

    [Fact]
    public void VerifiedEvidenceClaim_ValidBoundaries_PreservesIdSourceAndLimits()
    {
        var longestId = "a" + new string('b', 127);
        var source = new string('s', 256);
        var limits = new string('l', 256);

        var claim = new VerifiedEvidenceClaim(longestId, source, limits);

        claim.Id.Should().Be(longestId);
        claim.Source.Should().Be(source);
        claim.Limits.Should().Be(limits);
        claim.Should().Be(new VerifiedEvidenceClaim(longestId, source, limits));
        claim.Should().NotBe(new VerifiedEvidenceClaim(longestId, source, "different limits"));
    }

    [Fact]
    public void VerifiedEvidenceClaim_NullEmptyMalformedOrOversized_Rejects()
    {
        RejectsArgumentError(() => _ = new VerifiedEvidenceClaim(null!, "source", "limits"));
        RejectsArgumentError(() => _ = new VerifiedEvidenceClaim("", "source", "limits"));
        RejectsArgumentError(() => _ = new VerifiedEvidenceClaim("Human-Present", "source", "limits"));
        RejectsArgumentError(() => _ = new VerifiedEvidenceClaim("a" + new string('b', 128), "source", "limits"));

        RejectsArgumentError(() => _ = new VerifiedEvidenceClaim("human-present", null!, "limits"));
        RejectsArgumentError(() => _ = new VerifiedEvidenceClaim("human-present", "", "limits"));
        RejectsArgumentError(() => _ = new VerifiedEvidenceClaim("human-present", "   ", "limits"));
        RejectsArgumentError(() => _ = new VerifiedEvidenceClaim("human-present", new string('s', 257), "limits"));

        RejectsArgumentError(() => _ = new VerifiedEvidenceClaim("human-present", "source", null!));
        RejectsArgumentError(() => _ = new VerifiedEvidenceClaim("human-present", "source", ""));
        RejectsArgumentError(() => _ = new VerifiedEvidenceClaim("human-present", "source", "   "));
        RejectsArgumentError(() => _ = new VerifiedEvidenceClaim("human-present", "source", new string('l', 257)));
    }

    [Fact]
    public void EvidenceTypes_HaveNoRelationshipToLegacyWireDtos()
    {
        typeof(ParticipationRequest).IsAssignableFrom(typeof(EvidenceRequirement)).Should().BeFalse();
        typeof(EvidenceRequirement).IsAssignableFrom(typeof(ParticipationRequest)).Should().BeFalse();
        typeof(AttestationEnvelope).IsAssignableFrom(typeof(VerifiedEvidenceClaim)).Should().BeFalse();
        typeof(ParticipationAttestation).IsAssignableFrom(typeof(EvidenceId)).Should().BeFalse();
        typeof(ParticipationAttestation).IsAssignableFrom(typeof(EvidenceMethodDescriptor)).Should().BeFalse();
    }
}
