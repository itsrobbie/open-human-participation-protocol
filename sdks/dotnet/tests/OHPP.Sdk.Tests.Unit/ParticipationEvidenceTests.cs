using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using OHPP.Protocol.Models;
using Xunit;

namespace OHPP.Sdk.Tests.Unit;

public sealed class ParticipationEvidenceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 0, 0, 0, TimeSpan.Zero);
    private static readonly EvidenceId Profile = new("payment-confirmation", 3);
    private static readonly EvidenceId BankV2 = new("bank-confirm", 2);
    private static readonly EvidenceId BankV1 = new("bank-confirm", 1);
    private static readonly EvidenceId PhoneV1 = new("phone-confirm", 1);
    private static readonly EvidenceId FutureV9 = new("future-confirm", 9);
    private static readonly string[] Floor = { "human-present", "action-reviewed" };

    private static EvidenceRequirement Requirement(
        IReadOnlyList<EvidenceId>? methods = null,
        IReadOnlyList<string>? claims = null) => new(
        new EvidenceId("policy-main", 2), Profile,
        methods ?? new[] { BankV2, PhoneV1 }, claims ?? Floor);

    private static EvidenceMethodDescriptor Descriptor(EvidenceId method) => new(Profile, method);

    private static byte[] Context(string text = "attempt-7|scope-pay|action-42") => Encoding.UTF8.GetBytes(text);

    private static EvidenceMethodRegistration Registration(
        EvidenceId method, EvidenceVerifier verify, IReadOnlyList<string>? claims = null) =>
        new(Descriptor(method), claims ?? Floor, verify);

    private static EvidenceMethodReport CheckedReport(System.Collections.Generic.IEnumerable<string> claims) =>
        new(EvidenceMethodReportStatus.Checked,
            claims.Select(id => new VerifiedEvidenceClaim(id, "synthetic-bank", "synthetic fixture only")).ToArray());

    private static EvidenceVerifier NeverCalled(string what) => (_, _, _, _) =>
        throw new InvalidOperationException($"{what} must not run");

    // Ephemeral synthetic future method (test-only, no SDK wiring): HMAC over descriptor|context|body.
    private sealed class SyntheticFutureVerifier
    {
        public byte[] Key { get; } = RandomNumberGenerator.GetBytes(32);
        public int Calls { get; private set; }
        public byte[]? LastBody { get; private set; }
        public byte[]? LastContext { get; private set; }

        public static byte[] Sign(byte[] key, EvidenceMethodDescriptor d, byte[] context, byte[] body)
        {
            var msg = Encoding.UTF8.GetBytes($"{d.Profile.Id}/{d.Profile.Version}|{d.Method.Id}/{d.Method.Version}|");
            using var hmac = new HMACSHA256(key);
            hmac.TransformBlock(msg, 0, msg.Length, null, 0);
            hmac.TransformBlock(context, 0, context.Length, null, 0);
            hmac.TransformBlock(new byte[] { 0x7c }, 0, 1, null, 0);
            hmac.TransformBlock(body, 0, body.Length, null, 0);
            hmac.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return hmac.Hash!;
        }

        public EvidenceMethodReport Verify(
            EvidenceMethodDescriptor descriptor, ReadOnlySpan<byte> expectedContext, ReadOnlySpan<byte> originalBytes, DateTimeOffset referenceTime)
        {
            Calls++;
            LastContext = expectedContext.ToArray();
            LastBody = originalBytes.ToArray();
            var body = originalBytes.ToArray();
            var context = expectedContext.ToArray();
            if (body.Length < 32) return new EvidenceMethodReport(EvidenceMethodReportStatus.Invalid);
            var mac = body[..32];
            var payload = body[32..];
            if (!CryptographicOperations.FixedTimeEquals(mac, Sign(Key, descriptor, context, payload)))
                return new EvidenceMethodReport(EvidenceMethodReportStatus.Invalid);
            return CheckedReport(new[] { "human-present", "action-reviewed" });
        }

        public byte[] BodyFor(EvidenceMethodDescriptor d, byte[] context, string payload = "ok")
        {
            var payloadBytes = Encoding.UTF8.GetBytes(payload);
            return Sign(Key, d, context, payloadBytes).Concat(payloadBytes).ToArray();
        }
    }

    private static EvidenceSelection Select(
        EvidenceVerifier verifier, EvidenceId method,
        IEnumerable<EvidenceMethodDescriptor>? offers = null,
        IReadOnlyList<string>? supported = null,
        EvidenceRequirement? requirement = null)
    {
        var req = requirement ?? Requirement();
        return ParticipationEvidence.SelectMethod(
            req, Context(), offers ?? new[] { Descriptor(method) },
            new[] { Registration(method, verifier, supported) })!;
    }

    [Fact]
    public void SelectMethod_OffersReordered_UsesFirstEligiblePolicyEntry()
    {
        var bankCalls = 0;
        var phoneCalls = 0;
        var bank = Registration(BankV2, (_, _, _, _) => { bankCalls++; return CheckedReport(Floor); });
        var phone = Registration(PhoneV1, (_, _, _, _) => { phoneCalls++; return CheckedReport(Floor); });

        var selection = ParticipationEvidence.SelectMethod(
            Requirement(), Context(),
            new[] { Descriptor(PhoneV1), Descriptor(BankV2) },
            new[] { phone, bank });

        selection.Should().NotBeNull();
        selection!.Descriptor.Should().Be(Descriptor(BankV2));
        selection.Requirement.Policy.Should().Be(new EvidenceId("policy-main", 2));

        var result = ParticipationEvidence.Verify(
            selection, new EvidenceSubmission(Descriptor(BankV2), new byte[] { 1 }), Now);
        bankCalls.Should().Be(1);
        phoneCalls.Should().Be(0);
        result.Status.Should().Be(EvidenceVerificationStatus.RequirementsMet);
    }

    [Fact]
    public void SelectMethod_HigherOfferVersionConfersNoPriority()
    {
        var selection = ParticipationEvidence.SelectMethod(
            Requirement(methods: new[] { BankV2, BankV1 }), Context(),
            new[] { Descriptor(BankV1), Descriptor(BankV2) },
            new[] { Registration(BankV2, NeverCalled("bank")), Registration(BankV1, NeverCalled("bank1")) });

        selection.Should().NotBeNull();
        selection!.Descriptor.Method.Should().Be(BankV2);
    }

    [Fact]
    public void SelectMethod_MissingOfferOrPolicyMismatch_ReturnsNoSelection()
    {
        var req = Requirement();
        var regs = new[] { Registration(BankV2, NeverCalled("bank")) };
        var ctx = Context();

        ParticipationEvidence.SelectMethod(req, ctx, null!, regs).Should().BeNull();
        ParticipationEvidence.SelectMethod(req, ctx, Array.Empty<EvidenceMethodDescriptor>(), regs).Should().BeNull();
        ParticipationEvidence.SelectMethod(req, ctx, new[] { Descriptor(PhoneV1) }, regs).Should().BeNull();
        ParticipationEvidence.SelectMethod(req, ctx,
            new[] { new EvidenceMethodDescriptor(new EvidenceId("other-profile", 3), BankV2) }, regs).Should().BeNull();
        ParticipationEvidence.SelectMethod(req, ctx,
            new[] { new EvidenceMethodDescriptor(new EvidenceId("payment-confirmation", 4), BankV2) }, regs).Should().BeNull();
        ParticipationEvidence.SelectMethod(req, ctx, new[] { Descriptor(BankV1) }, regs).Should().BeNull();
        ParticipationEvidence.SelectMethod(req, ctx,
            new[] { new EvidenceMethodDescriptor(Profile, new EvidenceId("unknown-method", 1)) }, regs).Should().BeNull();
        ParticipationEvidence.SelectMethod(req, ctx, new[] { Descriptor(BankV2) },
            Array.Empty<EvidenceMethodRegistration>()).Should().BeNull();
        ParticipationEvidence.SelectMethod(req, ctx, new[] { Descriptor(BankV2) },
            new[] { Registration(BankV2, NeverCalled("weak"), new[] { "human-present" }) }).Should().BeNull();
    }

    [Fact]
    public void SelectMethod_DuplicateLocalRegistration_RejectsConfiguration()
    {
        var dup = new[]
        {
            Registration(BankV2, NeverCalled("a")),
            Registration(BankV2, NeverCalled("b"))
        };
        ((Func<EvidenceSelection?>)(() => ParticipationEvidence.SelectMethod(
            Requirement(), Context(), new[] { Descriptor(BankV2) }, dup)))
            .Should().Throw<ArgumentException>();
    }

    [Fact]
    public void SelectMethod_InvalidLocalConfiguration_RejectsBeforeSelection()
    {
        var ctx = Context();
        var offers = new[] { Descriptor(BankV2) };
        var regs = new[] { Registration(BankV2, NeverCalled("x")) };

        ((Func<EvidenceSelection?>)(() => ParticipationEvidence.SelectMethod(null!, ctx, offers, regs)))
            .Should().Throw<ArgumentException>();
        ((Func<EvidenceSelection?>)(() => ParticipationEvidence.SelectMethod(
            Requirement(), ctx, offers, null!))).Should().Throw<ArgumentException>();
        ((Func<EvidenceSelection?>)(() => ParticipationEvidence.SelectMethod(
            Requirement(), ctx, null!, null!))).Should().Throw<ArgumentException>();

        ((Func<EvidenceSelection?>)(() => ParticipationEvidence.SelectMethod(
            Requirement(), ctx, new EvidenceMethodDescriptor[] { null! }, regs)))
            .Should().Throw<ArgumentException>();
        ((Func<EvidenceSelection?>)(() => ParticipationEvidence.SelectMethod(
            Requirement(), ctx, offers, new EvidenceMethodRegistration[] { null! })))
            .Should().Throw<ArgumentException>();

        // Registration validates eagerly at construction. Invalid catalog entries
        // cannot even be constructed, so selection never sees them.
        ((Func<object>)(() => new EvidenceMethodRegistration(null!, Floor, NeverCalled("x"))))
            .Should().Throw<ArgumentException>();
        ((Func<object>)(() => new EvidenceMethodRegistration(Descriptor(BankV2), null!, NeverCalled("x"))))
            .Should().Throw<ArgumentException>();
        ((Func<object>)(() => new EvidenceMethodRegistration(Descriptor(BankV2), Floor, null!)))
            .Should().Throw<ArgumentException>();
        ((Func<object>)(() => new EvidenceMethodRegistration(Descriptor(BankV2), new string[] { null! }, NeverCalled("x"))))
            .Should().Throw<ArgumentException>();
        ((Func<object>)(() => new EvidenceMethodRegistration(Descriptor(BankV2), new[] { "Bad Claim" }, NeverCalled("x"))))
            .Should().Throw<ArgumentException>();
        ((Func<object>)(() => new EvidenceMethodRegistration(Descriptor(BankV2),
            new[] { "human-present", "human-present" }, NeverCalled("x"))))
            .Should().Throw<ArgumentException>();
        ((Func<object>)(() => new EvidenceMethodRegistration(Descriptor(BankV2),
            Enumerable.Range(0, 65).Select(i => $"claim-{i}").ToArray(), NeverCalled("x"))))
            .Should().Throw<ArgumentException>();
    }

    [Fact]
    public void SelectMethod_ExpectedContextBoundaries_EnforcedBeforeCopy()
    {
        var offers = new[] { Descriptor(BankV2) };
        var regs = new[] { Registration(BankV2, NeverCalled("x")) };

        var max = ParticipationEvidence.SelectMethod(Requirement(), new byte[64 * 1024], offers, regs);
        max.Should().NotBeNull();

        ((Func<EvidenceSelection?>)(() => ParticipationEvidence.SelectMethod(
            Requirement(), new byte[64 * 1024 + 1], offers, regs))).Should().Throw<ArgumentException>();
        ((Func<EvidenceSelection?>)(() => ParticipationEvidence.SelectMethod(
            Requirement(), ReadOnlySpan<byte>.Empty, offers, regs))).Should().Throw<ArgumentException>();
    }

    private sealed class CountingEnumerable<T>(IReadOnlyList<T> items) : IReadOnlyList<T>
    {
        public int Enumerations { get; private set; }
        public int Count => items.Count;
        public T this[int index] => items[index];
        public IEnumerator<T> GetEnumerator() { Enumerations++; return items.GetEnumerator(); }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Fact]
    public void SelectMethod_OversizedLocalLists_RejectBeforeEnumeration()
    {
        var offers65 = new CountingEnumerable<EvidenceMethodDescriptor>(
            Enumerable.Range(0, 65).Select(i => Descriptor(new EvidenceId($"m-{i}", 1))).ToArray());
        ((Func<EvidenceSelection?>)(() => ParticipationEvidence.SelectMethod(
            Requirement(), Context(), offers65, new[] { Registration(BankV2, NeverCalled("x")) })))
            .Should().Throw<ArgumentException>();
        offers65.Enumerations.Should().Be(0);

        var regs65 = new CountingEnumerable<EvidenceMethodRegistration>(
            Enumerable.Range(0, 65).Select(i => Registration(new EvidenceId($"m-{i}", 1), NeverCalled("x"))).ToArray());
        ((Func<EvidenceSelection?>)(() => ParticipationEvidence.SelectMethod(
            Requirement(), Context(), new[] { Descriptor(BankV2) }, regs65)))
            .Should().Throw<ArgumentException>();
        regs65.Enumerations.Should().Be(0);

        // Exactly 64 offers and exactly 64 registrations are accepted (bank is the last pair).
        var offers64 = Enumerable.Range(0, 63).Select(i => Descriptor(new EvidenceId($"m-{i}", 1))).Append(Descriptor(BankV2)).ToArray();
        var regs64 = Enumerable.Range(0, 63).Select(i => Registration(new EvidenceId($"m-{i}", 1), NeverCalled("x")))
            .Append(Registration(BankV2, NeverCalled("bank"))).ToArray();
        ParticipationEvidence.SelectMethod(Requirement(), Context(), offers64, regs64)
            .Should().NotBeNull();
    }

    [Fact]
    public void VerifiedEvidenceClaims_RegisteredExtraClaim_KeptAndFloorPartitioned()
    {
        var selection = Select((_, _, _, _) => CheckedReport(new[] { "human-present", "extra-fact" }),
            BankV2, supported: new[] { "human-present", "action-reviewed", "extra-fact" });

        var result = ParticipationEvidence.Verify(selection,
            new EvidenceSubmission(Descriptor(BankV2), new byte[] { 1, 2, 3 }), Now);

        result.Status.Should().Be(EvidenceVerificationStatus.RequiredClaimsUnverified);
        result.VerifiedClaims.Select(c => c.Id).Should().Equal("human-present", "extra-fact");
        result.UnverifiedRequiredClaims.Should().Equal("action-reviewed");
    }

    [Fact]
    public void Verify_AdmittedSyntheticFutureMethod_ProjectsOnlyCheckedFacts()
    {
        var synthetic = new SyntheticFutureVerifier();
        var requirement = Requirement(methods: new[] { FutureV9 });
        var context = Context();
        var body = synthetic.BodyFor(Descriptor(FutureV9), context);

        var selection = ParticipationEvidence.SelectMethod(
            requirement, context,
            new[] { Descriptor(FutureV9) },
            new[] { new EvidenceMethodRegistration(Descriptor(FutureV9), Floor, synthetic.Verify) });

        selection.Should().NotBeNull();
        var result = ParticipationEvidence.Verify(
            selection!, new EvidenceSubmission(Descriptor(FutureV9), body), Now);

        result.Status.Should().Be(EvidenceVerificationStatus.RequirementsMet);
        result.Selection.Should().BeSameAs(selection);
        result.ReferenceTime.Should().Be(Now);
        result.VerifiedClaims.Select(c => c.Id).Should().Equal("human-present", "action-reviewed");
        result.VerifiedClaims.Should().AllSatisfy(c =>
        {
            c.Source.Should().Be("synthetic-bank");
            c.Limits.Should().Be("synthetic fixture only");
        });
        result.UnverifiedRequiredClaims.Should().BeEmpty();
        synthetic.Calls.Should().Be(1);
        synthetic.LastContext.Should().Equal(context);
        synthetic.LastBody.Should().Equal(body);
    }

    [Fact]
    public void Verify_LegacyResolutionWithoutEvidence_ReturnsMissing()
    {
        var selection = Select(NeverCalled("legacy must not run"), BankV2);

        var result = ParticipationEvidence.Verify(selection, null, Now);

        result.Status.Should().Be(EvidenceVerificationStatus.Missing);
        result.VerifiedClaims.Should().BeEmpty();
        result.UnverifiedRequiredClaims.Should().Equal(Floor);
        result.Selection.Should().BeSameAs(selection);
        result.ReferenceTime.Should().Be(Now);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(384 * 1024)]
    public void Verify_EmptyOversizedOrInBoundsSubmission_Boundaries(int size)
    {
        var calls = 0;
        var selection = Select((_, _, _, _) => { calls++; return CheckedReport(Floor); }, BankV2);

        var result = ParticipationEvidence.Verify(
            selection, new EvidenceSubmission(Descriptor(BankV2), new byte[size]), Now);

        if (size == 0)
        {
            result.Status.Should().Be(EvidenceVerificationStatus.Invalid);
            calls.Should().Be(0);
        }
        else
        {
            result.Status.Should().Be(EvidenceVerificationStatus.RequirementsMet);
            calls.Should().Be(1);
        }
        result.VerifiedClaims.Should().HaveCount(size == 0 ? 0 : 2);
        result.UnverifiedRequiredClaims.Should().Equal(size == 0 ? Floor : Array.Empty<string>());
    }

    [Fact]
    public void Verify_OversizedNullAndMalformedSubmission_ReturnsInvalidWithoutVerifier()
    {
        var calls = 0;
        var selection = Select((_, _, _, _) => { calls++; return CheckedReport(Floor); }, BankV2);
        var oversized = new byte[384 * 1024 + 1];

        ParticipationEvidence.Verify(selection,
            new EvidenceSubmission(Descriptor(BankV2), oversized), Now).Status.Should().Be(EvidenceVerificationStatus.Invalid);
        ParticipationEvidence.Verify(selection,
            new EvidenceSubmission(Descriptor(BankV2), null!), Now).Status.Should().Be(EvidenceVerificationStatus.Invalid);
        ParticipationEvidence.Verify(selection,
            new EvidenceSubmission(null, new byte[] { 1 }), Now).Status.Should().Be(EvidenceVerificationStatus.Invalid);
        calls.Should().Be(0);
    }

    [Fact]
    public void Verify_OtherMethodOrVersion_ReturnsUnsupportedWithoutVerifier()
    {
        var calls = 0;
        var selection = Select((_, _, _, _) => { calls++; return CheckedReport(Floor); }, BankV2);
        var body = new byte[] { 1, 2, 3 };

        ParticipationEvidence.Verify(selection,
            new EvidenceSubmission(Descriptor(BankV1), body), Now).Status.Should().Be(EvidenceVerificationStatus.Unsupported);
        ParticipationEvidence.Verify(selection,
            new EvidenceSubmission(new EvidenceMethodDescriptor(new EvidenceId("other-profile", 3), BankV2), body), Now)
            .Status.Should().Be(EvidenceVerificationStatus.Unsupported);
        ParticipationEvidence.Verify(selection,
            new EvidenceSubmission(Descriptor(new EvidenceId("unknown-method", 1)), body), Now)
            .Status.Should().Be(EvidenceVerificationStatus.Unsupported);
        calls.Should().Be(0);
    }

    [Fact]
    public void Verify_WrongContextAttemptScopeOrProof_ReturnsInvalidWithZeroClaims()
    {
        var synthetic = new SyntheticFutureVerifier();
        var requirement = Requirement(methods: new[] { FutureV9 });
        var context = Context();
        var selection = ParticipationEvidence.SelectMethod(
            requirement, context, new[] { Descriptor(FutureV9) },
            new[] { new EvidenceMethodRegistration(Descriptor(FutureV9), Floor, synthetic.Verify) })!;

        var wrongContextBody = synthetic.BodyFor(Descriptor(FutureV9), Context("attempt-99|scope-pay|action-42"));
        var wrongProof = synthetic.BodyFor(Descriptor(FutureV9), context, "tampered");
        wrongProof[^1] ^= 0xff;

        foreach (var body in new[] { wrongContextBody, wrongProof })
        {
            var result = ParticipationEvidence.Verify(
                selection!, new EvidenceSubmission(Descriptor(FutureV9), body), Now);
            result.Status.Should().Be(EvidenceVerificationStatus.Invalid);
            result.VerifiedClaims.Should().BeEmpty();
            result.UnverifiedRequiredClaims.Should().Equal(Floor);
        }
    }

    [Theory]
    [InlineData(EvidenceMethodReportStatus.Indeterminate)]
    [InlineData(EvidenceMethodReportStatus.Unsupported)]
    public void Verify_MissingTrustOrUnsupportedFormat_ReportsTypedUnavailable(EvidenceMethodReportStatus reportStatus)
    {
        var selection = Select((_, _, _, _) => new EvidenceMethodReport(reportStatus), BankV2);

        var result = ParticipationEvidence.Verify(
            selection, new EvidenceSubmission(Descriptor(BankV2), new byte[] { 9 }), Now);

        result.Status.Should().Be(reportStatus == EvidenceMethodReportStatus.Indeterminate
            ? EvidenceVerificationStatus.Indeterminate
            : EvidenceVerificationStatus.Unsupported);
        result.VerifiedClaims.Should().BeEmpty();
        result.UnverifiedRequiredClaims.Should().Equal(Floor);
    }

    [Fact]
    public void Verify_CheckedSubset_ReportsVerifiedClaimAndMissingFloor()
    {
        var selection = Select((_, _, _, _) => CheckedReport(new[] { "action-reviewed" }), BankV2);

        var result = ParticipationEvidence.Verify(
            selection, new EvidenceSubmission(Descriptor(BankV2), new byte[] { 7 }), Now);

        result.Status.Should().Be(EvidenceVerificationStatus.RequiredClaimsUnverified);
        result.VerifiedClaims.Should().HaveCount(1);
        result.VerifiedClaims[0].Id.Should().Be("action-reviewed");
        result.VerifiedClaims[0].Source.Should().Be("synthetic-bank");
        result.UnverifiedRequiredClaims.Should().Equal("human-present");
    }

    [Fact]
    public void Verify_InvalidMethodReport_ExposesNoClaims()
    {
        EvidenceMethodReport[] badReports =
        {
            new((EvidenceMethodReportStatus)999),
            new(EvidenceMethodReportStatus.Checked, Array.Empty<VerifiedEvidenceClaim>()),
            new(EvidenceMethodReportStatus.Checked,
                new[] { new VerifiedEvidenceClaim("human-present", "s", "l"), new VerifiedEvidenceClaim("human-present", "s", "l") }),
            new(EvidenceMethodReportStatus.Checked,
                new[] { new VerifiedEvidenceClaim("unregistered-claim", "s", "l"), new VerifiedEvidenceClaim("human-present", "s", "l"), new VerifiedEvidenceClaim("action-reviewed", "s", "l") }),
            new(EvidenceMethodReportStatus.Invalid,
                new[] { new VerifiedEvidenceClaim("human-present", "s", "l") }),
            new(EvidenceMethodReportStatus.Indeterminate,
                new[] { new VerifiedEvidenceClaim("human-present", "s", "l") }),
            new(EvidenceMethodReportStatus.Unsupported,
                new[] { new VerifiedEvidenceClaim("human-present", "s", "l") }),
        };

        foreach (var report in badReports)
        {
            var selection = Select((_, _, _, _) => report, BankV2);
            var result = ParticipationEvidence.Verify(
                selection, new EvidenceSubmission(Descriptor(BankV2), new byte[] { 5 }), Now);
            result.Status.Should().Be(EvidenceVerificationStatus.Invalid);
            result.VerifiedClaims.Should().BeEmpty();
            result.UnverifiedRequiredClaims.Should().Equal(Floor);
        }

        // Malformed claim: a verifier null entry in an otherwise checked report.
        var nullEntry = Select((_, _, _, _) => new EvidenceMethodReport(
            EvidenceMethodReportStatus.Checked, new VerifiedEvidenceClaim[] { null! }), BankV2);
        var nullResult = ParticipationEvidence.Verify(nullEntry,
            new EvidenceSubmission(Descriptor(BankV2), new byte[] { 5 }), Now);
        nullResult.Status.Should().Be(EvidenceVerificationStatus.Invalid);
        nullResult.VerifiedClaims.Should().BeEmpty();

        // A throwing verifier propagates its exception.
        var throwing = Select((_, _, _, _) => throw new InvalidOperationException("boom"), BankV2);
        ((Action)(() => ParticipationEvidence.Verify(
            throwing, new EvidenceSubmission(Descriptor(BankV2), new byte[] { 5 }), Now)))
            .Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Verify_NullSelection_Rejects()
    {
        ((Action)(() => ParticipationEvidence.Verify(
            null!, new EvidenceSubmission(Descriptor(BankV2), new byte[] { 1 }), Now)))
            .Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Verify_InputsMutate_KeepsPinnedContextAndResult()
    {
        var seenContext = (byte[]?)null;
        var seenBody = (byte[]?)null;
        EvidenceVerifier capture = (_, ctx, body, _) =>
        {
            seenContext = ctx.ToArray();
            seenBody = body.ToArray();
            return CheckedReport(Floor);
        };

        var context = Context();
        var originalContext = context.ToArray();
        var offers = new List<EvidenceMethodDescriptor> { Descriptor(BankV2) };
        var regs = new List<EvidenceMethodRegistration> { Registration(BankV2, capture) };
        var selection = ParticipationEvidence.SelectMethod(Requirement(), context, offers, regs)!;

        context[0] = (byte)'X';
        offers.Clear();
        regs.Clear();

        var submission = new byte[] { 10, 20, 30 };
        var originalSubmission = submission.ToArray();
        var result = ParticipationEvidence.Verify(
            selection, new EvidenceSubmission(Descriptor(BankV2), submission), Now);

        submission[0] = 99;
        seenContext.Should().Equal(originalContext);
        seenBody.Should().Equal(originalSubmission);
        result.Status.Should().Be(EvidenceVerificationStatus.RequirementsMet);
        result.VerifiedClaims.Select(c => c.Id).Should().Equal(Floor);

        var again = ParticipationEvidence.Verify(
            selection, new EvidenceSubmission(Descriptor(BankV2), new byte[] { 10, 20, 30 }), Now);
        again.Status.Should().Be(EvidenceVerificationStatus.RequirementsMet);
        seenContext.Should().Equal(originalContext);
    }

    [Fact]
    public void Verify_ResultClaimsSnapshot_ResistsCallerMutation()
    {
        var backing = new List<VerifiedEvidenceClaim>
        {
            new("human-present", "synthetic-bank", "synthetic fixture only"),
            new("action-reviewed", "synthetic-bank", "synthetic fixture only")
        };
        var selection = Select((_, _, _, _) => new EvidenceMethodReport(EvidenceMethodReportStatus.Checked, backing), BankV2);

        var result = ParticipationEvidence.Verify(
            selection, new EvidenceSubmission(Descriptor(BankV2), new byte[] { 3 }), Now);

        backing.Clear();
        backing.Add(new VerifiedEvidenceClaim("injected-claim", "evil", "evil"));

        result.Status.Should().Be(EvidenceVerificationStatus.RequirementsMet);
        result.VerifiedClaims.Select(c => c.Id).Should().Equal(Floor);
        result.VerifiedClaims.Should().NotBeAssignableTo<List<VerifiedEvidenceClaim>>();
        result.UnverifiedRequiredClaims.Should().NotBeAssignableTo<List<string>>();
        ((Action)(() => ((IList<string>)result.UnverifiedRequiredClaims).Add("late")))
            .Should().Throw<NotSupportedException>();
    }

    [Fact]
    public void Verify_OversizedReportList_RejectsWithoutEnumerationAndLeaksNoClaims()
    {
        var claims65 = new CountingEnumerable<VerifiedEvidenceClaim>(
            Enumerable.Range(0, 65).Select(i => new VerifiedEvidenceClaim($"claim-{i}", "s", "l")).ToArray());
        var selection = Select((_, _, _, _) => new EvidenceMethodReport(EvidenceMethodReportStatus.Checked, claims65), BankV2);

        var result = ParticipationEvidence.Verify(
            selection, new EvidenceSubmission(Descriptor(BankV2), new byte[] { 4 }), Now);

        result.Status.Should().Be(EvidenceVerificationStatus.Invalid);
        result.VerifiedClaims.Should().BeEmpty();
        result.UnverifiedRequiredClaims.Should().Equal(Floor);
        claims65.Enumerations.Should().Be(0);
    }

    [Fact]
    public void EvidenceMethodRegistration_CallerMutatesSupportedClaims_KeepsSnapshotAndSelection()
    {
        var callerClaims = new List<string> { "human-present", "action-reviewed" };
        var registration = new EvidenceMethodRegistration(Descriptor(BankV2), callerClaims, NeverCalled("x"));

        // Mutate the caller collection after construction, before any SelectMethod use.
        callerClaims[0] = "changed-claim";
        callerClaims.Add("late-claim");

        registration.SupportedClaims.Should().Equal("human-present", "action-reviewed");
        registration.SupportedClaims.Should().NotBeAssignableTo<List<string>>();
        registration.SupportedClaims.Should().NotBeAssignableTo<string[]>();
        ((Action)(() => ((IList<string>)registration.SupportedClaims).Add("late-claim")))
            .Should().Throw<NotSupportedException>();

        // Selection still uses the construction-time snapshot and meets the floor.
        var selection = ParticipationEvidence.SelectMethod(
            Requirement(), Context(), new[] { Descriptor(BankV2) }, new[] { registration });
        selection.Should().NotBeNull();

        // Mutating after selection cannot change the public snapshot either.
        callerClaims.Clear();
        registration.SupportedClaims.Should().Equal("human-present", "action-reviewed");

        // Array input is copied too.
        var arrayClaims = new[] { "human-present", "action-reviewed" };
        var fromArray = new EvidenceMethodRegistration(Descriptor(BankV2), arrayClaims, NeverCalled("x"));
        arrayClaims[0] = "changed-claim";
        fromArray.SupportedClaims.Should().Equal("human-present", "action-reviewed");
    }

    [Fact]
    public void SelectMethod_NullOffersStillValidatesLocalCatalogAndContext()
    {
        var ctx = Context();
        var dup = new[]
        {
            Registration(BankV2, NeverCalled("a")),
            Registration(BankV2, NeverCalled("b"))
        };
        // Duplicate registrations throw even when offers are absent (null).
        ((Func<EvidenceSelection?>)(() => ParticipationEvidence.SelectMethod(
            Requirement(), ctx, null!, dup)))
            .Should().Throw<ArgumentException>();
        // Null catalog throws even when offers are absent.
        ((Func<EvidenceSelection?>)(() => ParticipationEvidence.SelectMethod(
            Requirement(), ctx, null!, null!)))
            .Should().Throw<ArgumentException>();
        // Oversized expected context throws even when offers are absent.
        ((Func<EvidenceSelection?>)(() => ParticipationEvidence.SelectMethod(
            Requirement(), new byte[64 * 1024 + 1], null!,
            new[] { Registration(BankV2, NeverCalled("x")) })))
            .Should().Throw<ArgumentException>();
        // Null requirement throws even when offers are absent.
        ((Func<EvidenceSelection?>)(() => ParticipationEvidence.SelectMethod(
            null!, ctx, null!, new[] { Registration(BankV2, NeverCalled("x")) })))
            .Should().Throw<ArgumentException>();

        // With a valid local catalog, null offers return null (no match).
        ParticipationEvidence.SelectMethod(
            Requirement(), ctx, null!, new[] { Registration(BankV2, NeverCalled("x")) })
            .Should().BeNull();
    }

    [Fact]
    public void EvidenceApi_HasNoPublicConstructorOrTransportSurface()
    {
        typeof(EvidenceVerificationResult).GetConstructors().Should().BeEmpty();
        typeof(EvidenceSelection).GetConstructors().Should().BeEmpty();
        typeof(ParticipationEvidence).GetMethods()
            .Where(m => m.IsPublic && m.DeclaringType == typeof(ParticipationEvidence))
            .Select(m => m.Name).Should().BeEquivalentTo("SelectMethod", "Verify");
        typeof(ParticipationEvidence).Assembly.GetTypes()
            .Where(t => t.IsPublic && t.Name.Contains("Transport"))
            .Should().BeEmpty();
    }
}
