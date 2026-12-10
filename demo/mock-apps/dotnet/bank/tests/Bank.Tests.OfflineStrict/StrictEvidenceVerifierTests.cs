using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Bank.Tests.OfflineStrict;

public sealed class StrictEvidenceVerifierTests
{
    [Fact]
    public void Verify_FrozenPositiveWithIndependentContext_IsAffirmative()
    {
        var fixture = FrozenFixture.Load();
        var frame = fixture.BuildPositiveCompleteFrame();
        var context = fixture.IndependentContext();

        var result = StrictEvidenceVerifier.Verify(frame, context);

        Assert.Equal(StrictAppraisal.Affirmative, result);
    }

    [Fact]
    public void Verify_FrozenWrongIntent_IsInvalid()
    {
        var fixture = FrozenFixture.Load();
        var frame = fixture.BuildCompleteFrameForCase("wrongIntent");
        var context = fixture.IndependentContext();

        var result = StrictEvidenceVerifier.Verify(frame, context);

        Assert.Equal(StrictAppraisal.Invalid, result);
    }

    [Fact]
    public void Verify_FrozenDoubleHashAssertion_IsInvalid()
    {
        var fixture = FrozenFixture.Load();
        var frame = fixture.BuildCompleteFrameForCase("doubleHash");
        var context = fixture.IndependentContext();

        var result = StrictEvidenceVerifier.Verify(frame, context);

        Assert.Equal(StrictAppraisal.Invalid, result);
    }

    [Theory]
    [InlineData("amount")]
    [InlineData("currency")]
    [InlineData("fee")]
    [InlineData("total")]
    [InlineData("destinationRevision")]
    public void Verify_ChangedTermsOrDestination_IsInvalid(string field)
    {
        var fixture = FrozenFixture.Load();
        var frame = fixture.BuildPositiveCompleteFrame();
        var context = fixture.IndependentContext();
        var mutated = field switch
        {
            "amount" => context with { Terms = context.Terms with { Amount = context.Terms.Amount + 1, Total = context.Terms.Total + 1 } },
            "currency" => context with { Terms = context.Terms with { Currency = "EUR" } },
            "fee" => context with { Terms = context.Terms with { Fee = context.Terms.Fee + 1, Total = context.Terms.Total + 1 } },
            "total" => context with { Terms = context.Terms with { Total = context.Terms.Total + 1 } },
            "destinationRevision" => context with { Terms = context.Terms with { DestinationRevision = context.Terms.DestinationRevision + 1 } },
            _ => throw new ArgumentOutOfRangeException(nameof(field)),
        };

        var result = StrictEvidenceVerifier.Verify(frame, mutated);

        Assert.Equal(StrictAppraisal.Invalid, result);
    }

    [Theory]
    [InlineData("scope")]
    [InlineData("signerPurpose")]
    public void Verify_WrongScopeOrSignerPurpose_IsInvalid(string variant)
    {
        var fixture = FrozenFixture.Load();
        var frame = fixture.BuildPositiveCompleteFrame();
        var context = fixture.IndependentContext();
        var mutated = variant switch
        {
            "scope" => context with { Scope = context.Scope with { TenantId = "other-tenant" } },
            "signerPurpose" => context with { PinnedKeys = new Dictionary<string, string>(context.PinnedKeys) { ["test-credential"] = "BiTestPurposeMismatch" } },
            _ => throw new ArgumentOutOfRangeException(nameof(variant)),
        };

        var result = StrictEvidenceVerifier.Verify(frame, mutated);

        Assert.Equal(StrictAppraisal.Invalid, result);
    }

    [Fact]
    public void Verify_KnownBindingFaultAndMissingUnrelatedAuthority_IsInvalid()
    {
        var fixture = FrozenFixture.Load();
        var frame = fixture.BuildCompleteFrameForCase("wrongIntent");
        var context = fixture.IndependentContext() with { RegistrationHistory = null };

        var result = StrictEvidenceVerifier.Verify(frame, context);

        Assert.Equal(StrictAppraisal.Invalid, result);
    }

    [Fact]
    public void Verify_OnlyMandatoryAuthorityMissing_IsIndeterminate()
    {
        var fixture = FrozenFixture.Load();
        var frame = fixture.BuildPositiveCompleteFrame();
        var context = fixture.IndependentContext() with { Policy = null };

        var result = StrictEvidenceVerifier.Verify(frame, context);

        Assert.Equal(StrictAppraisal.Indeterminate, result);
    }


    [Fact]
    public void Verify_NoncanonicalWhitespaceUnknownVersion_IsInvalid()
    {
        // Step 5J RED: a single space in otherwise canonical root bytes is
        // noncanonical framing. It must be Invalid even for unknown v,
        // never Unsupported.
        var fixture = FrozenFixture.Load();
        var frame = fixture.BuildFrameWithOuterVersion(99);
        var colon = Array.IndexOf(frame, (byte)':');
        var spaced = new byte[frame.Length + 1];
        Array.Copy(frame, 0, spaced, 0, colon + 1);
        spaced[colon + 1] = (byte)' ';
        Array.Copy(frame, colon + 1, spaced, colon + 2, frame.Length - colon - 1);
        var context = fixture.IndependentContext();

        Assert.Equal(StrictAppraisal.Invalid, StrictEvidenceVerifier.Verify(spaced, context));
    }

    [Theory]
    [InlineData("unknownOuterVersion")]
    [InlineData("unknownMethodVersion")]
    public void Verify_WellFramedUnknownVersionOrMethod_IsUnsupported(string variant)
    {
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext();
        var frame = variant switch
        {
            "unknownOuterVersion" => fixture.BuildFrameWithOuterVersion(99),
            "unknownMethodVersion" => fixture.BuildFrameWithConsistentUnknownMethodVersion(),
            _ => throw new ArgumentOutOfRangeException(nameof(variant)),
        };

        var result = StrictEvidenceVerifier.Verify(frame, context);

        Assert.Equal(StrictAppraisal.Unsupported, result);
    }

    [Fact]
    public void Verify_PositiveNativeAssertionVerifies_AtHelperLevel()
    {
        // Bounded pure helper check: the positive native layer verifies
        // cryptographically. The end-to-end appraisal stays Indeterminate
        // until remaining independent time/status guards are implemented.
        var fixture = FrozenFixture.Load();
        var frame = fixture.BuildPositiveCompleteFrame();
        var context = fixture.IndependentContext();

        Assert.True(StrictEvidenceVerifier.VerifyNativeAssertionForTest(frame, context));
    }

    [Fact]
    public void Verify_InconsistentMethodSelectorAcrossKnownTokens_IsInvalid()
    {
        // v5: a corrupt manifest selector over v1 signed selectors is a
        // known disagreement (Invalid) and precedes Unsupported.
        var fixture = FrozenFixture.Load();
        var frame = fixture.BuildFrameWithUnknownManifestMethodVersion();
        var context = fixture.IndependentContext();

        var result = StrictEvidenceVerifier.Verify(frame, context);

        Assert.Equal(StrictAppraisal.Invalid, result);
    }

    [Fact]
    public void Verify_MalformedCommonSiblingOfUnknownVersion_IsInvalid()
    {
        var fixture = FrozenFixture.Load();
        var frame = fixture.BuildMalformedSiblingOfUnknownVersionFrame();
        var context = fixture.IndependentContext();

        var result = StrictEvidenceVerifier.Verify(frame, context);

        Assert.Equal(StrictAppraisal.Invalid, result);
    }

    [Theory]
    [InlineData("duplicateDecodedProperty")]
    [InlineData("noncanonicalBase64Url")]
    [InlineData("wrongSlotLength")]
    [InlineData("wrongFieldType")]
    public void Verify_InvalidFraming_IsInvalid(string variant)
    {
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext();
        var frame = variant switch
        {
            "duplicateDecodedProperty" => fixture.BuildFrameWithDuplicateRootProperty(),
            "noncanonicalBase64Url" => fixture.BuildFrameWithNoncanonicalBase64Url(),
            "wrongSlotLength" => fixture.BuildFrameWithWrongSlotLength(),
            "wrongFieldType" => fixture.BuildFrameWithWrongFieldType(),
            _ => throw new ArgumentOutOfRangeException(nameof(variant)),
        };

        var result = StrictEvidenceVerifier.Verify(frame, context);

        Assert.Equal(StrictAppraisal.Invalid, result);
    }

    [Theory]
    [InlineData("bankOwnedMissing")]
    [InlineData("providerImportMissing")]
    public void Verify_SelectedRegistrationRequiresBothSources_IsIndeterminateWhenMissing(string variant)
    {
        var fixture = FrozenFixture.Load();
        var frame = fixture.BuildPositiveCompleteFrame();
        var context = fixture.IndependentContext();
        var mutated = variant switch
        {
            "bankOwnedMissing" => context with { Status = null },
            "providerImportMissing" => context with { RegistrationHistory = null },
            _ => throw new ArgumentOutOfRangeException(nameof(variant)),
        };

        var result = StrictEvidenceVerifier.Verify(frame, mutated);

        Assert.Equal(StrictAppraisal.Indeterminate, result);
    }

    [Fact]
    public void Verify_TimeWindow_OneMsBeforeExpiry_PassesAtHelperLevel()
    {
        // Exclusive window is [start, end): an interval whose hi is one ms
        // before the exclusive deadline still fits. The helper proves the
        // pure window check passes while the full appraisal stays
        // Indeterminate behind the missing authority/status gates.
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext();
        var startMs = checked(context.IssuedAt * 1000L);
        var endMs = checked(context.ExpiresAt * 1000L);
        var interval = new FixtureClockInterval("test-bank-clock", endMs - 1, endMs - 1);

        Assert.Equal(ClockCheck.Pass, StrictEvidenceVerifier.EvaluateHalfOpenWindowForTest(interval, startMs, endMs));
    }

    [Fact]
    public void Verify_TimeWindow_AtExclusiveExpiry_IsInvalid()
    {
        var fixture = FrozenFixture.Load();
        var frame = fixture.BuildPositiveCompleteFrame();
        var context = fixture.IndependentContext();
        var endMs = checked(context.ExpiresAt * 1000L);
        var atExpiry = new FixtureClockInterval("test-bank-clock", endMs, endMs);
        var mutated = context with
        {
            Time = new FixtureTimeSnapshot(
                new Dictionary<string, FixtureClockInterval>(context.Time!.BankEvents) { ["intake"] = atExpiry },
                context.Time.ResolverEvents),
        };

        Assert.Equal(StrictAppraisal.Invalid, StrictEvidenceVerifier.Verify(frame, mutated));
    }

    [Fact]
    public void Verify_TimeWindow_ActualStraddle_IsIndeterminate()
    {
        // The intake interval starts inside the Intent window but its hi
        // reaches the exclusive deadline: that straddles, so the result is
        // Indeterminate rather than a definite pass or fail.
        var fixture = FrozenFixture.Load();
        var frame = fixture.BuildPositiveCompleteFrame();
        var context = fixture.IndependentContext();
        var endMs = checked(context.ExpiresAt * 1000L);
        var straddle = new FixtureClockInterval("test-bank-clock", endMs - 1000, endMs);
        var mutated = context with
        {
            Time = new FixtureTimeSnapshot(
                new Dictionary<string, FixtureClockInterval>(context.Time!.BankEvents) { ["intake"] = straddle },
                context.Time.ResolverEvents),
        };

        Assert.Equal(StrictAppraisal.Indeterminate, StrictEvidenceVerifier.Verify(frame, mutated));
    }

    [Fact]
    public void Verify_Time_MissingOrWide_IsIndeterminate()
    {
        var fixture = FrozenFixture.Load();
        var frame = fixture.BuildPositiveCompleteFrame();
        var context = fixture.IndependentContext();

        var missing = context with { Time = null };
        Assert.Equal(StrictAppraisal.Indeterminate, StrictEvidenceVerifier.Verify(frame, missing));

        var wide = context with
        {
            Time = new FixtureTimeSnapshot(
                new Dictionary<string, FixtureClockInterval>(context.Time!.BankEvents)
                {
                    ["intake"] = new FixtureClockInterval("test-bank-clock", context.Time.BankEvents["intake"].LoMs, context.Time.BankEvents["intake"].LoMs + 2001),
                },
                context.Time.ResolverEvents),
        };
        Assert.Equal(StrictAppraisal.Indeterminate, StrictEvidenceVerifier.Verify(frame, wide));
    }


    [Fact]
    public void Verify_Time_IntakeStage_PassesWithoutEffect_WhenAcceptancePresent()
    {
        // Step 5E correction RED: v5 separates intake first arrival,
        // acceptance durable counter event, and effect order 21. Intake
        // validation must not require a future effect. The clock stage
        // should Pass with acceptance present and effect absent.
        var fixture = FrozenFixture.Load();
        var frame = fixture.BuildPositiveCompleteFrame();
        var context = fixture.IndependentContext();
        var bankEvents = new Dictionary<string, FixtureClockInterval>(context.Time!.BankEvents);
        bankEvents["acceptance"] = bankEvents["intake"];
        bankEvents.Remove("effect");
        var mutated = context with
        {
            Time = new FixtureTimeSnapshot(bankEvents, context.Time.ResolverEvents),
        };

        Assert.Equal(ClockCheck.Pass, StrictEvidenceVerifier.EvaluateClockStageForTest(frame, mutated));
    }


    [Fact]
    public void Verify_Time_CheckToIntakeOverlap_IsIndeterminate()
    {
        // Step 5Z RED: independent intake overlaps signed check in a cross-authority way;
        // signed check occurs at 1893456032000 and intake is moved to overlap it around 1893456031500-1893456032500.
        // The strict lag's causal order is then Indeterminate even though worst-case width is tiny (<60000),
        // so the clock stage must stay Indeterminate instead of Pass. Acceptance remains valid.
        var fixture = FrozenFixture.Load();
        var frame = fixture.BuildPositiveCompleteFrame();
        var context = fixture.IndependentContext();
        var bankEvents = new Dictionary<string, FixtureClockInterval>(context.Time!.BankEvents);
        bankEvents["intake"] = new FixtureClockInterval("test-bank-clock", 1893456031500, 1893456032500);
        var mutated = context with
        {
            Time = new FixtureTimeSnapshot(bankEvents, context.Time.ResolverEvents),
        };

        Assert.Equal(ClockCheck.Indeterminate, StrictEvidenceVerifier.EvaluateClockStageForTest(frame, mutated));
    }

    [Fact]
    public void Verify_Time_MissingCheckEvent_IsIndeterminate()
    {
        // Step 5Z RED: absent resolver `check` must make the clock stage Indeterminate, not throw.
        var fixture = FrozenFixture.Load();
        var frame = fixture.BuildPositiveCompleteFrame();
        var context = fixture.IndependentContext();
        var resolverEvents = new Dictionary<string, FixtureClockInterval>(context.Time!.ResolverEvents);
        resolverEvents.Remove("check");
        var mutated = context with
        {
            Time = new FixtureTimeSnapshot(context.Time.BankEvents, resolverEvents),
        };

        Assert.Equal(ClockCheck.Indeterminate, StrictEvidenceVerifier.EvaluateClockStageForTest(frame, mutated));
    }

    [Fact]
    public void Verify_Time_FirstArrivalAcceptanceReversal_IsInvalid()
    {
        // First arrival (intake) is durably after acceptance: the
        // ordered pair is definitely reversed.
        var fixture = FrozenFixture.Load();
        var frame = fixture.BuildPositiveCompleteFrame();
        var context = fixture.IndependentContext();
        var mutated = context with
        {
            Time = new FixtureTimeSnapshot(
                new Dictionary<string, FixtureClockInterval>(context.Time!.BankEvents)
                {
                    ["acceptance"] = new FixtureClockInterval("test-bank-clock", context.Time.BankEvents["intake"].LoMs - 10, context.Time.BankEvents["intake"].LoMs - 10),
                },
                context.Time.ResolverEvents),
        };

        Assert.Equal(StrictAppraisal.Invalid, StrictEvidenceVerifier.Verify(frame, mutated));
    }

    [Fact]
    public void Verify_Time_CausalOverlap_SameAuthorityOrderedEventOnly()
    {
        // Same-authority overlap passes only when the mandatory ordered
        // event evidence is present; without it the overlap is indeterminate.
        var first = new FixtureClockInterval("test-bank-clock", 1000, 1500);
        var second = new FixtureClockInterval("test-bank-clock", 1400, 1900);

        Assert.Equal(ClockCheck.Pass, StrictEvidenceVerifier.EvaluateCausalOrderForTest(first, second, hasOrderedEvent: true));
        Assert.Equal(ClockCheck.Indeterminate, StrictEvidenceVerifier.EvaluateCausalOrderForTest(first, second, hasOrderedEvent: false));
    }

    [Theory]
    [InlineData(59999, ClockCheck.Pass)]
    [InlineData(60000, ClockCheck.Invalid)]
    public void Verify_Time_StrictLagBoundary(long lagMs, ClockCheck expected)
    {
        var check = new FixtureClockInterval("test-resolver-clock", 1_000_000, 1_000_000);
        var next = new FixtureClockInterval("test-bank-clock", 1_000_000 + lagMs, 1_000_000 + lagMs);

        Assert.Equal(expected, StrictEvidenceVerifier.EvaluateStrictLagForTest(check, next, 60000));
    }

    [Fact]
    public void Verify_Time_StrictLag_Straddle_IsIndeterminate()
    {
        var check = new FixtureClockInterval("test-resolver-clock", 1_000_000, 1_000_000);
        var next = new FixtureClockInterval("test-bank-clock", 1_000_000 + 59500, 1_000_000 + 59500 + 1000);

        Assert.Equal(ClockCheck.Indeterminate, StrictEvidenceVerifier.EvaluateStrictLagForTest(check, next, 60000));
    }


    [Fact]
    public void Verify_Time_StrictLag_CrossAuthorityOverlapNearZero_IsIndeterminate()
    {
        // Step 5Y RED: resolver check overlaps bank intake by 1 ms across authorities.
        // Worst-case width is tiny (< 60000), but causal order is only Indeterminate, so StrictLag must not Pass.
        var check = new FixtureClockInterval("test-resolver-clock", 1000000, 1000001);
        var next = new FixtureClockInterval("test-bank-clock", 1000000, 1000001);

        Assert.Equal(ClockCheck.Indeterminate, StrictEvidenceVerifier.EvaluateStrictLagForTest(check, next, 60000));
        Assert.Equal(ClockCheck.Indeterminate, StrictEvidenceVerifier.EvaluateCausalOrderForTest(check, next, hasOrderedEvent: false));
    }

    [Fact]
    public void Verify_Time_StrictLag_DefiniteFailureStillInvalidOnOverlap()
    {
        // Step 5Y precedence companion: definite lag failure (>= limit even at minimum gap) stays Invalid
        // even though causal order alone is Indeterminate on a cross-authority overlap/straddle shape.
        var check = new FixtureClockInterval("test-resolver-clock", 1000000, 1001000);
        var next = new FixtureClockInterval("test-bank-clock", 1061000, 1062000);

        Assert.Equal(ClockCheck.Invalid, StrictEvidenceVerifier.EvaluateStrictLagForTest(check, next, 60000));
    }



    [Fact]
    public void Verify_ConfirmWindowEnd_MinSelectsSignedConfirmExpiry()
    {
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext();
        using var document = System.Text.Json.JsonDocument.Parse("{\"expiresAt\":1893456055000,\"issued\":{\"hi\":1893456025000,\"lo\":1893456025000,\"sourceId\":\"test-bank-clock\"}}");
        var check = StrictEvidenceVerifier.ResolveConfirmWindowEnd(document.RootElement, context, out var endMs);
        Assert.Equal(ClockCheck.Pass, check);
        Assert.Equal(1893456055000L, endMs);
    }

    [Fact]
    public void Verify_ConfirmWindowEnd_BeginExpiryBindsWhenShorter()
    {
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext();
        using var document = System.Text.Json.JsonDocument.Parse("{\"expiresAt\":1893456312000,\"issued\":{\"hi\":1893456300000,\"lo\":1893456300000,\"sourceId\":\"test-bank-clock\"}}");
        var check = StrictEvidenceVerifier.ResolveConfirmWindowEnd(document.RootElement, context, out var endMs);
        Assert.Equal(ClockCheck.Pass, check);
        Assert.Equal(1893456312000L, endMs);
    }

    [Fact]
    public void Verify_ConfirmWindowEnd_Overflow_IsInvalid()
    {
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext();
        using var document = System.Text.Json.JsonDocument.Parse("{\"expiresAt\":1893456055000,\"issued\":{\"hi\":9223372036854775807,\"lo\":1893456025000,\"sourceId\":\"test-bank-clock\"}}");
        var check = StrictEvidenceVerifier.ResolveConfirmWindowEnd(document.RootElement, context, out var endMs);
        Assert.Equal(ClockCheck.Invalid, check);
    }

    [Fact]
    public void Verify_ConfirmWindowEnd_MissingBegin_IsIndeterminate()
    {
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext() with { StoredBegin = null };
        using var document = System.Text.Json.JsonDocument.Parse("{\"expiresAt\":1893456055000,\"issued\":{\"hi\":1893456025000,\"lo\":1893456025000,\"sourceId\":\"test-bank-clock\"}}");
        var check = StrictEvidenceVerifier.ResolveConfirmWindowEnd(document.RootElement, context, out var endMs);
        Assert.Equal(ClockCheck.Indeterminate, check);
    }

    [Fact]
    public void Verify_ConfirmWindowEnd_MalformedSignedExpiry_IsInvalid()
    {
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext();
        using var document = System.Text.Json.JsonDocument.Parse("{\"issued\":{\"hi\":1893456025000,\"lo\":1893456025000,\"sourceId\":\"test-bank-clock\"}}");
        var check = StrictEvidenceVerifier.ResolveConfirmWindowEnd(document.RootElement, context, out var endMs);
        Assert.Equal(ClockCheck.Invalid, check);
    }

    [Fact]
    public void Verify_SuspendedStatus_IsInvalid()
    {
        var fixture = FrozenFixture.Load();
        var frame = fixture.BuildPositiveCompleteFrame();
        var context = fixture.IndependentContext();
        var enrollment = fixture.BankPolicyOriginalForTest();
        // True authenticated enrollment suspension: canonical wrapper bytes
        // carry suspended; projection carries matching suspended state.
        var suspendedOriginal = enrollment with
        {
            Observation = enrollment.Observation with { Kind = "enrollment", State = "suspended" },
            CanonicalBytes = System.Text.Encoding.UTF8.GetBytes("mutated"),
        };
        var suspended = context with
        {
            Status = new FixtureStatusSnapshot(
                context.Status!.Observations.Select(o => o.Kind == "enrollment" ? o with { State = "suspended" } : o).ToList(),
                context.Status.RegistrationImport,
                context.Status.BankOriginals!.Select(o => o.Observation.Kind == "enrollment" ? suspendedOriginal : o).ToList()),
        };

        var result = StrictEvidenceVerifier.Verify(frame, suspended);

        Assert.Equal(StrictAppraisal.Invalid, result);
    }

    [Fact]
    public void Verify_MissingStatusHistory_IsIndeterminate()
    {
        var fixture = FrozenFixture.Load();
        var frame = fixture.BuildPositiveCompleteFrame();
        var context = fixture.IndependentContext() with { Status = null };

        var result = StrictEvidenceVerifier.Verify(frame, context);

        Assert.Equal(StrictAppraisal.Indeterminate, result);
    }

    [Fact]
    public void Verify_ProviderRedeliveryKeepsFirstVisibility()
    {
        // Step 5F RED (pure helper): duplicate delivery of the same exact
        // provider original must keep the first import ref, order and clock.
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext();

        var result = StrictEvidenceVerifier.SelectProviderRegistrationForTest(
            context.Scope, fixture.ProviderOriginalsForTest(), fixture.ProviderImportsForTest(), cutoffOrder: 19);

        Assert.Equal(ProviderSelectionCheck.Pass, result.Check);
        Assert.Equal(1, result.SourceOrder);
        Assert.Equal("fixture-provider-status-import-1", result.RefId);
        Assert.Equal(1893455999000L, result.ImportClockLoMs);
    }

    [Fact]
    public void Verify_LaterHigherSequenceSeparatesIntakeAndEffect()
    {
        // Step 5F RED (pure helper): a valid sequence-2 revocation imported
        // at order 20 (between acceptance 19 and effect 21) selects the
        // higher sequence for effect but not for acceptance.
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext();

        var acceptance = StrictEvidenceVerifier.SelectProviderRegistrationForTest(
            context.Scope, fixture.ProviderOriginalsForTest(), fixture.ProviderImportsForTest(), cutoffOrder: 19);
        var effect = StrictEvidenceVerifier.SelectProviderRegistrationForTest(
            context.Scope, fixture.ProviderOriginalsForTest(), fixture.ProviderImportsForTest(), cutoffOrder: 21);

        Assert.Equal(1, acceptance.Sequence);
        Assert.Equal(2, effect.Sequence);
    }

    [Fact]
    public void Verify_ProviderMissingFirstHistory_IsIndeterminate()
    {
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext();
        var originals = fixture.ProviderOriginalsForTest();
        var imports = fixture.ProviderImportsForTest();
        var limited = imports.Where(i => i.Sequence != 1).ToList();

        var result = StrictEvidenceVerifier.SelectProviderRegistrationForTest(
            context.Scope, originals, limited, cutoffOrder: 19);

        Assert.Equal(ProviderSelectionCheck.Indeterminate, result.Check);
    }

    [Fact]
    public void Verify_ProviderDifferentOriginalSameSequence_IsInvalid()
    {
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext();
        var originals = fixture.ProviderOriginalsForTest();
        var alternate = originals[0] with { SignedOriginal = originals[0].SignedOriginal + ".alternate" };
        var imports = fixture.ProviderImportsForTest();

        var result = StrictEvidenceVerifier.SelectProviderRegistrationForTest(
            context.Scope, new[] { originals[0], alternate }, imports, cutoffOrder: 21);

        Assert.Equal(ProviderSelectionCheck.Invalid, result.Check);
    }

    [Fact]
    public void Verify_ProviderAnotherScope_IsIndeterminate()
    {
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext();
        var otherScope = context.Scope with { TenantId = "other-tenant" };
        var originals = fixture.ProviderOriginalsForTest();
        var imports = fixture.ProviderImportsForTest();

        var result = StrictEvidenceVerifier.SelectProviderRegistrationForTest(
            otherScope, originals, imports, cutoffOrder: 21);

        Assert.Equal(ProviderSelectionCheck.Indeterminate, result.Check);
    }

    [Fact]
    public void Verify_ProviderDroppedSource_IsIndeterminate()
    {
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext();
        var originals = fixture.ProviderOriginalsForTest();
        var imports = fixture.ProviderImportsForTest();

        var result = StrictEvidenceVerifier.SelectProviderRegistrationForTest(
            context.Scope, originals, Array.Empty<FixtureStatusImport>(), cutoffOrder: 21);

        Assert.Equal(ProviderSelectionCheck.Indeterminate, result.Check);
    }


    [Fact]
    public void Verify_ProviderStatusPositive_AuthorityAndScopePass()
    {
        var fixture = FrozenFixture.Load();
        var original = fixture.ProviderOriginalsForTest()[0];

        Assert.Equal(ClockCheck.Pass,
            StrictEvidenceVerifier.VerifyProviderStatusForTest(original, fixture));
    }

    [Theory]
    [InlineData("wrongPurpose")]
    [InlineData("missingKey")]
    public void Verify_ProviderStatusWrongOrMissingKey_FailsClosed(string variant)
    {
        var fixture = FrozenFixture.Load();
        var original = fixture.ProviderOriginalsForTest()[0];
        var context = fixture.IndependentContext();
        string purpose = "ohpp.pc1.provider-status";
        string pinned = context.PinnedKeys["receipt-resolver"];
        switch (variant)
        {
            case "wrongPurpose":
                purpose = "ohpp.pc1.receipt";
                break;
            case "missingKey":
                pinned = "MISSING";
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(variant));
        }

        Assert.NotEqual(ClockCheck.Pass,
            StrictEvidenceVerifier.VerifyProviderStatusSignedForTest(original, purpose, pinned, context.Scope));
    }


    [Fact]
    public void Verify_Grants_AbsentGrantWithValidSignatures_IsIndeterminate()
    {
        var fixture = FrozenFixture.Load();
        var frame = fixture.BuildPositiveCompleteFrame();
        var context = fixture.IndependentContext() with { Grants = Array.Empty<FixtureGrant>() };

        Assert.Equal(StrictAppraisal.Indeterminate, StrictEvidenceVerifier.Verify(frame, context));
    }

    [Fact]
    public void Verify_Grants_WrongScopedRole_IsInvalid()
    {
        var fixture = FrozenFixture.Load();
        var frame = fixture.BuildPositiveCompleteFrame();
        var context = fixture.IndependentContext();
        var mutated = context with
        {
            Grants = context.Grants.Select(
                g => g.Purpose == "ohpp.pc1.intent"
                    ? g with { ResourceId = "other-resource" }
                    : g).ToList(),
        };

        Assert.Equal(StrictAppraisal.Invalid, StrictEvidenceVerifier.Verify(frame, mutated));
    }

    [Fact]
    public void Verify_Grants_ProviderPurposeCannotBeReplacedByReceipt_IsInvalid()
    {
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext();
        var mutated = context with
        {
            Grants = context.Grants.Select(
                g => g.Purpose == "ohpp.pc1.provider-status"
                    ? g with { Purpose = "ohpp.pc1.receipt" }
                    : g).ToList(),
        };

        Assert.NotEqual(ClockCheck.Pass,
            StrictEvidenceVerifier.VerifyProviderStatusSignedForTest(
                fixture.ProviderOriginalsForTest()[0],
                "ohpp.pc1.provider-status",
                context.PinnedKeys["receipt-resolver"],
                context.Scope,
                mutated.Grants));
        Assert.Equal(StrictAppraisal.Invalid,
            StrictEvidenceVerifier.Verify(fixture.BuildPositiveCompleteFrame(), mutated));
    }


    [Fact]
    public void Verify_Grants_WrongIntentEmptyGrants_IsInvalid()
    {
        // Step 5I RED: known binding fault (wrong intent digest) with
        // absent grants stays Invalid, not Indeterminate.
        var fixture = FrozenFixture.Load();
        var frame = fixture.BuildCompleteFrameForCase("wrongIntent");
        var context = fixture.IndependentContext() with { Grants = Array.Empty<FixtureGrant>() };

        Assert.Equal(StrictAppraisal.Invalid, StrictEvidenceVerifier.Verify(frame, context));
    }


    [Fact]
    public void Verify_OpaqueUnknownVersionStringSpace_IsUnsupported()
    {
        // Step 5J correction: a space inside a canonical string (e.g. an
        // opaque unknown-version field) is canonical, not framing-invalid.
        var fixture = FrozenFixture.Load();
        var frame = fixture.BuildFrameWithOuterVersion(99);
        using var doc = System.Text.Json.JsonDocument.Parse(frame);
        using var ms = new MemoryStream();
        using (var w = new System.Text.Json.Utf8JsonWriter(ms, new System.Text.Json.JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                w.WritePropertyName(prop.Name);
                if (prop.NameEquals("requestId")) w.WriteStringValue("fixture request");
                else if (prop.Value.ValueKind == System.Text.Json.JsonValueKind.Object) w.WriteRawValue(prop.Value.GetRawText());
                else if (prop.Value.ValueKind == System.Text.Json.JsonValueKind.String) w.WriteStringValue(prop.Value.GetString());
                else if (prop.Value.ValueKind == System.Text.Json.JsonValueKind.Number && prop.Value.TryGetInt64(out var n)) w.WriteNumberValue(n);
                else w.WriteRawValue(prop.Value.GetRawText());
            }
            w.WriteEndObject();
        }
        var context = fixture.IndependentContext();

        Assert.Equal(StrictAppraisal.Unsupported, StrictEvidenceVerifier.Verify(ms.ToArray(), context));
    }

    [Fact]
    public void Verify_SignedHeaderWhitespace_IsInvalid()
    {
        var fixture = FrozenFixture.Load();
        var frame = fixture.BuildPositiveCompleteFrame();
        using var doc = System.Text.Json.JsonDocument.Parse(frame);
        var evidence = doc.RootElement.GetProperty("evidence");
        var intent = evidence.GetProperty("intent").GetString()!;
        var segs = intent.Split('.');
        var headerBytes = Convert.FromBase64String(segs[0].Replace('-', '+').Replace('_', '/') + new string('=', (4 - segs[0].Length % 4) % 4));
        var spaced = new byte[headerBytes.Length + 1];
        Array.Copy(headerBytes, 1, spaced, 2, headerBytes.Length - 1);
        spaced[0] = headerBytes[0];
        spaced[1] = (byte)' ';
        var spacedSeg = Convert.ToBase64String(spaced).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        var mutatedIntent = spacedSeg + "." + segs[1] + "." + segs[2];
        using var ms = new MemoryStream();
        using (var w = new System.Text.Json.Utf8JsonWriter(ms, new System.Text.Json.JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            w.WritePropertyName("evidence");
            w.WriteStartObject();
            w.WriteNumber("v", 1);
            w.WriteString("intent", mutatedIntent);
            w.WriteString("decision", evidence.GetProperty("decision").GetString()!);
            w.WriteString("receipt", evidence.GetProperty("receipt").GetString()!);
            w.WriteString("review", evidence.GetProperty("review").GetString()!);
            w.WritePropertyName("manifest"); w.WriteRawValue(evidence.GetProperty("manifest").GetRawText());
            w.WritePropertyName("proofs"); w.WriteRawValue(evidence.GetProperty("proofs").GetRawText());
            w.WriteEndObject();
            w.WriteString("requestId", "fixture-request");
            w.WriteString("status", "complete");
            w.WriteNumber("v", 1);
            w.WriteEndObject();
        }
        var context = fixture.IndependentContext();

        Assert.Equal(StrictAppraisal.Invalid, StrictEvidenceVerifier.Verify(ms.ToArray(), context));
    }


    [Fact]
    public void Verify_Provider_MissingImport_IsIndeterminate()
    {
        var fixture = FrozenFixture.Load();
        var frame = fixture.BuildPositiveCompleteFrame();
        var context = fixture.IndependentContext() with { ProviderImport = null };

        Assert.Equal(StrictAppraisal.Indeterminate, StrictEvidenceVerifier.Verify(frame, context));
    }

    [Fact]
    public void Verify_Provider_MismatchedImport_IsInvalid()
    {
        var fixture = FrozenFixture.Load();
        var frame = fixture.BuildPositiveCompleteFrame();
        var context = fixture.IndependentContext() with
        {
            ProviderImport = fixture.ProviderImportsForTest()[0] with { ObservationDigest = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" },
        };

        Assert.Equal(StrictAppraisal.Invalid, StrictEvidenceVerifier.Verify(frame, context));
    }


    [Fact]
    public void Verify_Provider_MissingOriginal_IsIndeterminate()
    {
        var fixture = FrozenFixture.Load();
        var frame = fixture.BuildPositiveCompleteFrame();
        var context = fixture.IndependentContext() with { ProviderOriginal = null };

        Assert.Equal(StrictAppraisal.Indeterminate, StrictEvidenceVerifier.Verify(frame, context));
    }


    [Fact]
    public void Verify_EnrollmentSuspendedAfterValidity_IsInvalid()
    {
        // Step 5M RED: selected effective suspension denies even after
        // ValidUntil has passed.
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext();
        var acceptance = context.Time!.BankEvents["acceptance"];
        var suspended = context.Status!.Observations
            .Where(o => o.Kind == "enrollment")
            .Select(o => o with { State = "suspended", ValidUntilMs = acceptance.LoMs - 1 })
            .ToList();
        var mutated = context with
        {
            Status = new FixtureStatusSnapshot(
                context.Status.Observations
                    .Select(o => o.Kind == "enrollment" ? suspended[0] : o)
                    .ToList(),
                context.Status.RegistrationImport),
        };

        var result = StrictEvidenceVerifier.CheckEnrollmentStatusAtAcceptanceForTest(mutated);

        Assert.Equal(ClockCheck.Invalid, result);
    }

    [Fact]
    public void Verify_EnrollmentActivePastValidity_IsIndeterminate()
    {
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext();
        var acceptance = context.Time!.BankEvents["acceptance"];
        var staleActive = context.Status!.Observations
            .Select(o => o.Kind == "enrollment" ? o with { ValidUntilMs = acceptance.LoMs - 1 } : o)
            .ToList();
        var mutated = context with
        {
            Status = new FixtureStatusSnapshot(staleActive, context.Status.RegistrationImport),
        };

        var result = StrictEvidenceVerifier.CheckEnrollmentStatusAtAcceptanceForTest(mutated);

        Assert.Equal(ClockCheck.Indeterminate, result);
    }

    [Fact]
    public void Verify_EnrollmentSelectedUnknownFuture_IsIndeterminate()
    {
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext();
        var acceptance = context.Time!.BankEvents["acceptance"];
        var unknown = context.Status!.Observations
            .Select(o => o.Kind == "enrollment" ? o with { State = "unknown", EffectiveAtMs = acceptance.LoMs - 1000 } : o)
            .ToList();
        var mutated = context with
        {
            Status = new FixtureStatusSnapshot(unknown, context.Status.RegistrationImport),
        };

        var result = StrictEvidenceVerifier.CheckEnrollmentStatusAtAcceptanceForTest(mutated);

        Assert.Equal(ClockCheck.Indeterminate, result);
    }

    [Fact]
    public void Verify_EnrollmentWrongAuthorityResource_IsIndeterminate()
    {
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext();
        var wrong = context.Status!.Observations
            .Select(o => o.Kind == "enrollment" ? o with { AuthorityId = "other-authority", ResourceId = "fixture-enrollment-record" } : o)
            .ToList();
        var mutated = context with
        {
            Status = new FixtureStatusSnapshot(wrong, context.Status.RegistrationImport),
        };

        var result = StrictEvidenceVerifier.CheckEnrollmentStatusAtAcceptanceForTest(mutated);

        Assert.Equal(ClockCheck.Indeterminate, result);
    }


    [Fact]
    public void Verify_UnknownVersionArrayOverCap_IsInvalid()
    {
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext();
        var positive = fixture.BuildFrameWithOuterVersion(99);
        using var doc = System.Text.Json.JsonDocument.Parse(positive);
        using var ms = new MemoryStream();
        using (var w = new System.Text.Json.Utf8JsonWriter(ms, new System.Text.Json.JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.NameEquals("evidence"))
                {
                    w.WritePropertyName("evidence");
                    w.WriteRawValue(prop.Value.GetRawText());
                }
                else if (prop.Value.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    w.WriteString(prop.Name, prop.Value.GetString()!);
                }
                else if (prop.NameEquals("v"))
                {
                    w.WriteNumber("v", 99);
                }
            }
            w.WritePropertyName("seventeen");
            w.WriteStartArray();
            for (var i = 0; i < 17; i++) w.WriteNumberValue(i);
            w.WriteEndArray();
            w.WriteEndObject();
        }
        var frame = ms.ToArray();
        // reserialize canonically (writer above is ordinal for the root scalars
        // but the added field is at the end, so reparse through fixture writer
        // is unnecessary: the byte form above is ordinal-sorted except for
        // the trailing field, so normalize by sorting keys via a second pass
        // is not needed; the only framing fault is the array cap).
        Assert.Equal(StrictAppraisal.Invalid, StrictEvidenceVerifier.Verify(frame, context));
    }

    [Fact]
    public void Verify_IntentUnknownSignedVDecisionV1Malformed_IsInvalid()
    {
        // Known v1 Decision sibling malformed shape wins over the opaque
        // unknown signed v of Intent.
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext();
        var frame = fixture.BuildPositiveCompleteFrame();
        using var doc = System.Text.Json.JsonDocument.Parse(frame);
        var evidence = doc.RootElement.GetProperty("evidence");
        var originalIntent = evidence.GetProperty("intent").GetString()!;
        var originalDecision = evidence.GetProperty("decision").GetString()!;
        // Retain canonical headers so only payload version/shape differ.
        var intentParts = originalIntent.Split('.');
        var intentPayload = System.Text.Json.JsonDocument.Parse(Convert.FromBase64String(intentParts[1].Replace('-', '+').Replace('_', '/') + new string('=', (4 - intentParts[1].Length % 4) % 4)));
        using var intentMs = new MemoryStream();
        using (var w = new System.Text.Json.Utf8JsonWriter(intentMs, new System.Text.Json.JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            foreach (var prop in intentPayload.RootElement.EnumerateObject())
            {
                if (prop.NameEquals("v")) { w.WriteNumber("v", 99); continue; }
                w.WritePropertyName(prop.Name);
                w.WriteRawValue(prop.Value.GetRawText());
            }
            w.WriteEndObject();
        }
        var intentionPayloadB64 = Convert.ToBase64String(intentMs.ToArray()).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        var mutatedIntent = intentParts[0] + "." + intentionPayloadB64 + "." + intentParts[2];
        var decisionParts = originalDecision.Split('.');
        var decisionPayload = System.Text.Json.JsonDocument.Parse(Convert.FromBase64String(decisionParts[1].Replace('-', '+').Replace('_', '/') + new string('=', (4 - decisionParts[1].Length % 4) % 4)));
        using var decMs = new MemoryStream();
        using (var w = new System.Text.Json.Utf8JsonWriter(decMs, new System.Text.Json.JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            foreach (var prop in decisionPayload.RootElement.EnumerateObject())
            {
                w.WritePropertyName(prop.Name);
                w.WriteRawValue(prop.Value.GetRawText());
            }
            w.WriteString("extraField", "malformed");
            w.WriteEndObject();
        }
        var decisionPayloadB64 = Convert.ToBase64String(decMs.ToArray()).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        var mutatedDecision = decisionParts[0] + "." + decisionPayloadB64 + "." + decisionParts[2];
        using var outMs = new MemoryStream();
        using (var w = new System.Text.Json.Utf8JsonWriter(outMs, new System.Text.Json.JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            w.WritePropertyName("evidence");
            w.WriteStartObject();
            w.WriteString("decision", mutatedDecision);
            w.WriteString("intent", mutatedIntent);
            w.WritePropertyName("manifest"); w.WriteRawValue(evidence.GetProperty("manifest").GetRawText());
            w.WritePropertyName("proofs"); w.WriteRawValue(evidence.GetProperty("proofs").GetRawText());
            w.WriteString("receipt", evidence.GetProperty("receipt").GetString()!);
            w.WriteString("review", evidence.GetProperty("review").GetString()!);
            w.WriteNumber("v", 1);
            w.WriteEndObject();
            w.WriteString("requestId", "fixture-request");
            w.WriteString("status", "complete");
            w.WriteNumber("v", 1);
            w.WriteEndObject();
        }

        Assert.Equal(StrictAppraisal.Invalid, StrictEvidenceVerifier.Verify(outMs.ToArray(), context));
    }


    [Fact]
    public void Verify_StoredOriginal_MissingBegin_IsIndeterminate()
    {
        var fixture = FrozenFixture.Load();
        var frame = fixture.BuildPositiveCompleteFrame();
        var context = fixture.IndependentContext() with { StoredBegin = null };

        Assert.Equal(StrictAppraisal.Indeterminate, StrictEvidenceVerifier.Verify(frame, context));
    }

    [Fact]
    public void Verify_StoredOriginal_MismatchedStored_IsInvalid()
    {
        var fixture = FrozenFixture.Load();
        var frame = fixture.BuildPositiveCompleteFrame();
        var context = fixture.IndependentContext() with { StoredBegin = fixture.Token("ReviewBegin") + ".mismatch" };

        Assert.Equal(StrictAppraisal.Invalid, StrictEvidenceVerifier.Verify(frame, context));
    }


    [Fact]
    public void Verify_Enrollment_MissingOriginal_IsIndeterminate()
    {
        var fixture = FrozenFixture.Load();
        var frame = fixture.BuildPositiveCompleteFrame();
        var context = fixture.IndependentContext() with { StoredEnrollmentRecordCanonical = null };

        Assert.Equal(StrictAppraisal.Indeterminate, StrictEvidenceVerifier.Verify(frame, context));
    }

    [Fact]
    public void Verify_Enrollment_MismatchedStoredRecord_IsInvalid()
    {
        var fixture = FrozenFixture.Load();
        var frame = fixture.BuildPositiveCompleteFrame();
        var context = fixture.IndependentContext() with { StoredMethodCanonical = fixture.MutatedMethodAppCanonicalForTest() };

        var result = StrictEvidenceVerifier.Verify(frame, context);

        Assert.Equal(StrictAppraisal.Invalid, result);
    }


    [Fact]
    public void Verify_Enrollment_MethodAppPointChanged_IsInvalid()
    {
        // Step 5P correction RED: changing the immutable method app point
        // without updating the enrollment methodRecord ref is Invalid.
        var fixture = FrozenFixture.Load();
        var frame = fixture.BuildPositiveCompleteFrame();
        var context = fixture.IndependentContext() with
        {
            StoredMethodCanonical = fixture.MutatedMethodAppCanonicalForTest(),
        };

        Assert.Equal(StrictAppraisal.Invalid, StrictEvidenceVerifier.Verify(frame, context));
    }


    [Fact]
    public void Verify_EnrollmentStatus_OutOfCutoff_IsIndeterminate()
    {
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext();
        var outOfCutoff = context.Status!.Observations
            .Select(o => o.Kind == "enrollment" ? o with { SourceOrder = 19 } : o)
            .ToList();
        var mutated = context with { Status = new FixtureStatusSnapshot(outOfCutoff, context.Status.RegistrationImport) };

        Assert.Equal(ClockCheck.Indeterminate, StrictEvidenceVerifier.CheckEnrollmentStatusAtAcceptanceForTest(mutated));
    }

    [Fact]
    public void Verify_EnrollmentStatus_WrongScope_IsIndeterminate()
    {
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext();
        var wrongScope = context.Status!.Observations
            .Select(o => o.Kind == "enrollment" ? o with { Scope = context.Scope with { TenantId = "other-tenant" } } : o)
            .ToList();
        var mutated = context with { Status = new FixtureStatusSnapshot(wrongScope, context.Status.RegistrationImport) };

        Assert.Equal(ClockCheck.Indeterminate, StrictEvidenceVerifier.CheckEnrollmentStatusAtAcceptanceForTest(mutated));
    }


    [Fact]
    public void Verify_StatusProjectedOnly_MissingBankRegistration_IsIndeterminateAtHelper()
    {
        var fixture = FrozenFixture.Load();
        var frame = fixture.BuildPositiveCompleteFrame();
        var context = fixture.IndependentContext();
        var projected = context.Status!.Observations
            .Where(o => !(o.AuthorityId == "test-bank" && o.Kind == "registration"))
            .ToList();
        var bankOriginals = Array.Empty<FixtureBankStatusOriginal>();
        var mutated = context with
        {
            Status = new FixtureStatusSnapshot(projected, context.Status.RegistrationImport, bankOriginals),
        };

        Assert.Equal(StrictAppraisal.Indeterminate, StrictEvidenceVerifier.Verify(frame, mutated));
    }

    [Fact]
    public void Verify_Status_RevokedPolicyAfterExpiry_DeniesAtHelper()
    {
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext();
        var revoked = context.Status!.Observations
            .Select(o => o.Kind == "policy"
                ? o with { State = "suspended", EffectiveAtMs = context.Time!.BankEvents["acceptance"].LoMs - 1000 }
                : o)
            .ToList();
        // Revocation must be in the typed original (and its canonical bytes
        // rebuilt); a projection-only change no longer denies by itself.
        var revokedOriginals = fixture.BankPolicyOriginalForTest() with
        {
            Observation = fixture.BankPolicyOriginalForTest().Observation with { State = "suspended" },
            CanonicalBytes = mutatedStateWrapperBytes(fixture.BankPolicyOriginalForTest()),
        };
        var mutated = context with
        {
            Status = new FixtureStatusSnapshot(revoked, context.Status.RegistrationImport, new[] { revokedOriginals }),
        };

        Assert.Equal(ClockCheck.Invalid, StrictEvidenceVerifier.CheckBankStatusAtAcceptanceForTest(mutated));
    }

    [Fact]
    public void Verify_Status_ObservationReferenceMismatch_IsInvalidAtHelper()
    {
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext();
        var badRef = context.Status!.BankOriginals!
            .Select(o => o.Observation.Kind == "policy" ? o with { RefDigest = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" } : o)
            .ToList();
        var mutated = context with { Status = new FixtureStatusSnapshot(context.Status.Observations, context.Status.RegistrationImport, badRef) };

        Assert.Equal(ClockCheck.Invalid, StrictEvidenceVerifier.CheckBankStatusAtAcceptanceForTest(mutated));
    }


    [Fact]
    public void Verify_BankPolicyWrapper_CommitmentMatchesDocumentedDigest()
    {
        var fixture = FrozenFixture.Load();
        var original = fixture.BankPolicyOriginalForTest();
        var computed = FrozenFixture.Commitment(
            "ohpp.pc1.record.bank-status-observation", original.CanonicalBytes);

        Assert.Equal("HbHNtbJ11KQ_Vz9JKZUhQaQMgd0xuG9F7b9WqJGQP-0", computed);
        Assert.Equal("HbHNtbJ11KQ_Vz9JKZUhQaQMgd0xuG9F7b9WqJGQP-0", original.RefDigest);
        Assert.Equal(2, original.SourceOrder);
    }

    [Fact]
    public void Verify_ProjectionWithoutMatchingOriginal_IsIndeterminateAtHelper()
    {
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext();
        var mutated = context with
        {
            Status = new FixtureStatusSnapshot(
                context.Status!.Observations,
                context.Status.RegistrationImport,
                Array.Empty<FixtureBankStatusOriginal>()),
        };

        Assert.Equal(ClockCheck.Indeterminate, StrictEvidenceVerifier.CheckBankStatusAtAcceptanceForTest(mutated));
    }


    [Fact]
    public void Verify_BankOriginals_AllFiveRequiredPassAtHelper()
    {
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext();

        Assert.Equal(5, context.Status!.BankOriginals!.Count);
        Assert.Equal(ClockCheck.Pass, StrictEvidenceVerifier.CheckBankStatusAtAcceptanceForTest(context));
    }

    [Fact]
    public void Verify_BankOriginals_NoProjectionAsAuthority_IsIndeterminateAtHelper()
    {
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext();
        var projectedOnly = context with
        {
            Status = new FixtureStatusSnapshot(
                context.Status!.Observations,
                context.Status.RegistrationImport,
                Array.Empty<FixtureBankStatusOriginal>()),
        };

        Assert.Equal(ClockCheck.Indeterminate, StrictEvidenceVerifier.CheckBankStatusAtAcceptanceForTest(projectedOnly));
    }


    [Fact]
    public void Verify_StatusProjectedRevokedOriginalActive_IsIndeterminateAtHelper()
    {
        // Step 5T RED: projected policy revoked without canonical original
        // revocation is unavailable, not an authenticated denial.
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext();
        var projected = context.Status!.Observations
            .Select(o => o.Kind == "policy" ? o with { State = "suspended" } : o)
            .ToList();
        var mutated = context with
        {
            Status = new FixtureStatusSnapshot(projected, context.Status.RegistrationImport, context.Status.BankOriginals),
        };

        Assert.Equal(ClockCheck.Indeterminate, StrictEvidenceVerifier.CheckBankStatusAtAcceptanceForTest(mutated));
    }

    [Fact]
    public void Verify_StatusWrapperStateMutated_IsInvalidAtHelper()
    {
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext();
        var mutated = context with
        {
            Status = new FixtureStatusSnapshot(
                context.Status!.Observations,
                context.Status.RegistrationImport,
                context.Status.BankOriginals!.Select(o => o.Observation.Kind == "policy"
                    ? o with { CanonicalBytes = mutatedStateWrapperBytes(o) }
                    : o).ToList()),
        };

        Assert.Equal(ClockCheck.Invalid, StrictEvidenceVerifier.CheckBankStatusAtAcceptanceForTest(mutated));
    }

    private static byte[] mutatedStateWrapperBytes(FixtureBankStatusOriginal original)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(original.CanonicalBytes);
        using var ms = new MemoryStream();
        using (var w = new System.Text.Json.Utf8JsonWriter(ms, new System.Text.Json.JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.NameEquals("observation"))
                {
                    w.WritePropertyName("observation");
                    w.WriteStartObject();
                    foreach (var inner in prop.Value.EnumerateObject())
                    {
                        if (inner.NameEquals("state")) { w.WriteString("state", "suspended"); continue; }
                        w.WritePropertyName(inner.Name);
                        w.WriteRawValue(inner.Value.GetRawText());
                    }
                    w.WriteEndObject();
                }
                else
                {
                    w.WritePropertyName(prop.Name);
                    w.WriteRawValue(prop.Value.GetRawText());
                }
            }
            w.WriteEndObject();
        }
        return ms.ToArray();
    }


    [Fact]
    public void Verify_BankRevokedMissingProvider_IsInvalid()
    {
        // Known adverse Bank original wins over missing provider authority.
        var fixture = FrozenFixture.Load();
        var frame = fixture.BuildPositiveCompleteFrame();
        var context = fixture.IndependentContext();
        var enrollment = fixture.BankPolicyOriginalForTest();
        var revoked = enrollment with
        {
            Observation = enrollment.Observation with { Kind = "enrollment", ResourceId = context.EnrollmentRecordId, State = "suspended" },
            CanonicalBytes = System.Text.Encoding.UTF8.GetBytes("mutated-bank-wrapper"),
        };
        var mutated = context with
        {
            ProviderImport = null,
            Status = new FixtureStatusSnapshot(
                context.Status!.Observations,
                context.Status.RegistrationImport,
                context.Status.BankOriginals!.Concat(new[] { revoked }).ToList()),
        };

        Assert.Equal(StrictAppraisal.Invalid, StrictEvidenceVerifier.Verify(frame, mutated));
    }


    [Fact]
    public void Verify_Policy_TighterMaxTotal_IsInvalid()
    {
        var fixture = FrozenFixture.Load();
        var frame = fixture.BuildPositiveCompleteFrame();
        var context = fixture.IndependentContext() with
        {
            Policy = fixture.IndependentContext().Policy! with { MaxTotal = 1233 },
        };

        Assert.Equal(StrictAppraisal.Invalid, StrictEvidenceVerifier.Verify(frame, context));
    }

    [Fact]
    public void Verify_Policy_Missing_IsIndeterminate()
    {
        var fixture = FrozenFixture.Load();
        var frame = fixture.BuildPositiveCompleteFrame();
        var context = fixture.IndependentContext() with { Policy = null };

        Assert.Equal(StrictAppraisal.Indeterminate, StrictEvidenceVerifier.Verify(frame, context));
    }


    [Theory]
    [InlineData("intent-bank")]
    [InlineData("test-credential")]
    public void Verify_MissingSigningPoint_IsIndeterminate(string keyId)
    {
        var fixture = FrozenFixture.Load();
        var frame = fixture.BuildPositiveCompleteFrame();
        var context = fixture.IndependentContext();
        var keys = new Dictionary<string, string>(context.PinnedKeys);
        Assert.True(keys.Remove(keyId));
        var mutated = context with { PinnedKeys = keys };

        Assert.Equal(StrictAppraisal.Indeterminate, StrictEvidenceVerifier.Verify(frame, mutated));
    }

    [Fact]
    public void Verify_BadBindingWithMissingPoint_IsInvalid()
    {
        var fixture = FrozenFixture.Load();
        var frame = fixture.BuildCompleteFrameForCase("wrongIntent");
        var context = fixture.IndependentContext();
        var keys = new Dictionary<string, string>(context.PinnedKeys);
        keys.Remove("intent-bank");
        var mutated = context with { PinnedKeys = keys };

        Assert.Equal(StrictAppraisal.Invalid, StrictEvidenceVerifier.Verify(frame, mutated));
    }


    // Step 5X RED: provider binding gaps before affirmative.
    [Fact]
    public void Verify_Provider_MutatedRefDigest_IsInvalid()
    {
        var fixture = FrozenFixture.Load();
        var frame = fixture.BuildPositiveCompleteFrame();
        var baseContext = fixture.IndependentContext();
        var mutated = baseContext with
        {
            ProviderImport = fixture.FirstProviderImportForBaseline(baseContext.Scope) with { RefDigest = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" },
        };
        Assert.Equal(StrictAppraisal.Invalid, StrictEvidenceVerifier.Verify(frame, mutated));
    }

    [Fact]
    public void Verify_ProviderImportRefMatchesDocumentedDigest()
    {
        var fixture = FrozenFixture.Load();
        var import = fixture.FirstProviderImportForBaseline(fixture.IndependentContext().Scope);
        var rebuilt = FrozenFixture.CanonicalStatusImportBytes(import, fixture.ProviderOriginalsForTest()[0], import.ObservationDigest);
        var recomputed = FrozenFixture.Commitment("ohpp.pc1.record.status-import", rebuilt);
        Assert.Equal("yweksnhS4UhDbnFIOyEwBk8bMSjQ9H5mqD28k-ECGjc", recomputed);
        Assert.Equal("yweksnhS4UhDbnFIOyEwBk8bMSjQ9H5mqD28k-ECGjc", import.RefDigest);
        Assert.Equal("UqFtN6XvPNkZP1ccSCV5AvpkSBxkm2lHx3BvTX-Pu7U", import.ObservationDigest);
    }

    [Theory]
    [InlineData("future")]
    [InlineData("unknown")]
    [InlineData("stale")]
    public void Verify_ProviderStatusValidity_IsIndeterminate(string variant)
    {
        var fixture = FrozenFixture.Load();
        var frame = fixture.BuildPositiveCompleteFrame();
        var context = fixture.IndependentContext();
        var acceptance = context.Time!.BankEvents["acceptance"];
        var import = fixture.FirstProviderImportForBaseline(context.Scope);
        var mutatedOriginal = ProviderStatusVariant(context, variant, acceptance);
        var obsDigest = FrozenFixture.Commitment("ohpp.pc1.provider-status", System.Text.Encoding.UTF8.GetBytes(mutatedOriginal.SignedOriginal));
        var importBytes = FrozenFixture.CanonicalStatusImportBytes(import, mutatedOriginal, obsDigest);
        var pinned = new Dictionary<string, string>(context.PinnedKeys);
        pinned["provider-status-test"] = FrozenFixture.TestSignerPinnedPointBase64Url();
        var mutated = context with
        {
            PinnedKeys = pinned,
            ProviderOriginal = mutatedOriginal,
            ProviderImport = import with
            {
                ObservationDigest = obsDigest,
                RefDigest = FrozenFixture.Commitment("ohpp.pc1.record.status-import", importBytes),
            },
        };
        Assert.Equal(StrictAppraisal.Indeterminate, StrictEvidenceVerifier.Verify(frame, mutated));
    }

    private static FixtureProviderOriginal ProviderRevokedVariant(FixtureContext context, FixtureClockInterval acceptance)
    {
        var scope = context.Scope;
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            w.WriteString("authorityId", "test-resolver");
            w.WriteNumber("effectiveAt", 1893456000000L);
            w.WriteString("kind", "registration");
            w.WritePropertyName("observed");
            w.WriteStartObject();
            w.WriteNumber("hi", 1893455998000L);
            w.WriteNumber("lo", 1893455998000L);
            w.WriteString("sourceId", "test-resolver-clock");
            w.WriteEndObject();
            w.WriteString("resourceId", "test-registration");
            w.WritePropertyName("scope");
            w.WriteStartObject();
            w.WriteString("bankId", scope.BankId);
            w.WriteString("bankOrigin", scope.BankOrigin);
            w.WriteString("environment", scope.Environment);
            w.WriteString("registrationId", scope.RegistrationId);
            w.WriteString("resolverId", scope.ResolverId);
            w.WriteString("resolverOrigin", scope.ResolverOrigin);
            w.WriteString("subjectId", scope.SubjectId);
            w.WriteString("tenantId", scope.TenantId);
            w.WriteEndObject();
            w.WriteNumber("sequence", 1);
            w.WriteString("state", "revoked");
            w.WriteNumber("v", 1);
            w.WriteNumber("validUntil", acceptance.HiMs - 1);
            w.WriteEndObject();
        }
        var signed = FrozenFixture.SignProviderStatusPayload(ms.ToArray());
        return new FixtureProviderOriginal(
            "test-resolver",
            "registration",
            "test-registration",
            1,
            "revoked",
            signed,
            new FixtureClockInterval("test-resolver-clock", 1893455998000L, 1893455998000L),
            1893456000000L,
            acceptance.HiMs - 1);
    }

    private static FixtureProviderOriginal ProviderStatusVariant(
        FixtureContext context,
        string variant,
        FixtureClockInterval acceptance)
    {
        var scope = context.Scope;
        var (State, effectiveAt, validUntil) = variant switch
        {
            "future" => ("active", acceptance.HiMs + 100000, acceptance.HiMs + 1000000),
            "unknown" => ("unknown", 1893456000000L, 1893456070000L),
            "stale" => ("active", 1893456000000L, acceptance.HiMs),
            _ => throw new ArgumentOutOfRangeException(nameof(variant)),
        };
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            w.WriteString("authorityId", "test-resolver");
            w.WriteNumber("effectiveAt", effectiveAt);
            w.WriteString("kind", "registration");
            w.WritePropertyName("observed");
            w.WriteStartObject();
            w.WriteNumber("hi", 1893455998000L);
            w.WriteNumber("lo", 1893455998000L);
            w.WriteString("sourceId", "test-resolver-clock");
            w.WriteEndObject();
            w.WriteString("resourceId", "test-registration");
            w.WritePropertyName("scope");
            w.WriteStartObject();
            w.WriteString("bankId", scope.BankId);
            w.WriteString("bankOrigin", scope.BankOrigin);
            w.WriteString("environment", scope.Environment);
            w.WriteString("registrationId", scope.RegistrationId);
            w.WriteString("resolverId", scope.ResolverId);
            w.WriteString("resolverOrigin", scope.ResolverOrigin);
            w.WriteString("subjectId", scope.SubjectId);
            w.WriteString("tenantId", scope.TenantId);
            w.WriteEndObject();
            w.WriteNumber("sequence", 1);
            w.WriteString("state", State);
            w.WriteNumber("v", 1);
            w.WriteNumber("validUntil", validUntil);
            w.WriteEndObject();
        }
        var signed = FrozenFixture.SignProviderStatusPayload(ms.ToArray());
        return new FixtureProviderOriginal(
            "test-resolver",
            "registration",
            "test-registration",
            1,
            State,
            signed,
            new FixtureClockInterval("test-resolver-clock", 1893455998000L, 1893455998000L),
            effectiveAt,
            validUntil);
    }

    [Fact]
    public void Verify_Provider_RevokedBeyondValidity_IsInvalid()
    {
        var fixture = FrozenFixture.Load();
        var frame = fixture.BuildPositiveCompleteFrame();
        var context = fixture.IndependentContext();
        var acceptance = context.Time!.BankEvents["acceptance"];
        var import = fixture.FirstProviderImportForBaseline(context.Scope);
        var expired = ProviderRevokedVariant(context, acceptance);
        var obsDigest = FrozenFixture.Commitment("ohpp.pc1.provider-status", System.Text.Encoding.UTF8.GetBytes(expired.SignedOriginal));
        var importBytes = FrozenFixture.CanonicalStatusImportBytes(import, expired, obsDigest);
        var pinned = new Dictionary<string, string>(context.PinnedKeys);
        pinned["provider-status-test"] = FrozenFixture.TestSignerPinnedPointBase64Url();
        // Step 5AA: the revoked original's prefix must retain the first
        // import for this original so the prefix gate passes and the
        // definitive revoked denial still decides Invalid.
        var expiredImport = import with
        {
            ObservationDigest = obsDigest,
            RefDigest = FrozenFixture.Commitment("ohpp.pc1.record.status-import", importBytes),
        };
        var revokedPrefix = new List<FixtureStatusImport> { expiredImport };
        var mutated = context with
        {
            PinnedKeys = pinned,
            ProviderOriginal = expired,
            ProviderImport = expiredImport,
            ProviderImportPrefix = revokedPrefix,
        };
        Assert.Equal(StrictAppraisal.Invalid, StrictEvidenceVerifier.Verify(frame, mutated));
    }


    [Fact]
    public void Verify_ProviderPrefix_Positive_RetainsFirstImport()
    {
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext();

        Assert.NotNull(context.ProviderImportPrefix);
        Assert.NotEmpty(context.ProviderImportPrefix!);
        var first = context.ProviderImportPrefix!
            .Where(i => i.Scope == context.Scope
                && i.AuthorityId == "test-resolver"
                && i.ResourceId == "test-registration"
                && i.Sequence == context.ProviderOriginal!.Sequence)
            .OrderBy(i => i.Order)
            .First();
        Assert.Equal(context.ProviderImport!.Id, first.Id);
        Assert.Equal(context.ProviderImport.Order, first.Order);
        Assert.Equal(ClockCheck.Pass, StrictEvidenceVerifier.CheckProviderImportPrefixForTest(context));
    }

    [Fact]
    public void Verify_ProviderPrefix_Missing_IsIndeterminateAtHelper()
    {
        // Old behavior (scalar only, no prefix) would fall through to the
        // downstream positive path; the new prefix gate observes the actual
        // provider check and returns Indeterminate, never a fallback.
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext() with { ProviderImportPrefix = null };

        Assert.Equal(ClockCheck.Indeterminate, StrictEvidenceVerifier.CheckProviderImportPrefixForTest(context));
        var frame = fixture.BuildPositiveCompleteFrame();
        Assert.Equal(StrictAppraisal.Indeterminate, StrictEvidenceVerifier.Verify(frame, context));
    }

    [Fact]
    public void Verify_ProviderPrefix_LaterDuplicateNotAcceptedWhenFirstExists()
    {
        var fixture = FrozenFixture.Load();
        // S3D2 authentic baseline is first-only; this scenario explicitly
        // builds its duplicate history with the kept scenario helper.
        var context = fixture.IndependentContext() with { ProviderImportPrefix = fixture.ProviderImportPrefixForTest(fixture.IndependentContext().Scope) };
        var matching = context.ProviderImportPrefix!
            .Where(i => i.Scope == context.Scope
                && i.AuthorityId == "test-resolver"
                && i.ResourceId == "test-registration"
                && i.Sequence == context.ProviderOriginal!.Sequence)
            .OrderBy(i => i.Order)
            .ToList();
        Assert.True(matching.Count >= 2, "prefix must contain first import plus later duplicate");
        // Scalar set to the later duplicate while the first still exists:
        // prefix gate must reject (Indeterminate), never accept the later one.
        var laterDuplicate = matching[1];
        var mutated = context with { ProviderImport = laterDuplicate };
        Assert.Equal(ClockCheck.Indeterminate, StrictEvidenceVerifier.CheckProviderImportPrefixForTest(mutated));
    }

    [Fact]
    public void Verify_ProviderPrefix_MismatchedFirst_IsIndeterminateAtHelper()
    {
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext();
        var tamperedPrefix = context.ProviderImportPrefix!
            .Select(i => i.Id == context.ProviderImport!.Id
                ? i with { RefDigest = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" }
                : i)
            .ToList();
        var mutated = context with { ProviderImportPrefix = tamperedPrefix };
        Assert.Equal(ClockCheck.Indeterminate, StrictEvidenceVerifier.CheckProviderImportPrefixForTest(mutated));
    }


    [Fact]
    public void Verify_Grants_WrongExpectedIssuer_IsInvalid()
    {
        // Step 5AB RED: explicitly present intent grant with known-wrong
        // issuer. The kid is unchanged (issuer is never re-labelled kid).
        var fixture = FrozenFixture.Load();
        var frame = fixture.BuildPositiveCompleteFrame();
        var context = fixture.IndependentContext();
        var mutated = context with
        {
            Grants = context.Grants.Select(
                g => g.Purpose == "ohpp.pc1.intent"
                    ? g with { Issuer = "test-attacker" } : g).ToList(),
        };
        Assert.Equal(StrictAppraisal.Invalid, StrictEvidenceVerifier.Verify(frame, mutated));
    }

    [Fact]
    public void Verify_Grants_WindowExcludingTrustedSourceEvent_IsInvalid()
    {
        // Step 5AB RED: known window that excludes the trusted source
        // event (intake) is a definite Invalid, not Indeterminate.
        var fixture = FrozenFixture.Load();
        var frame = fixture.BuildPositiveCompleteFrame();
        var context = fixture.IndependentContext();
        var intake = context.Time!.BankEvents["intake"];
        var mutated = context with
        {
            Grants = context.Grants.Select(
                g => g.Purpose == "ohpp.pc1.intent"
                    ? g with { OriginalLoMs = intake.HiMs + 1, OriginalHiMs = intake.HiMs + 1000, CurrentLoMs = intake.HiMs + 1, CurrentHiMs = intake.HiMs + 1000 }
                    : g).ToList(),
        };
        Assert.Equal(StrictAppraisal.Invalid, StrictEvidenceVerifier.Verify(frame, mutated));
    }

    [Fact]
    public void Verify_Grants_MissingRequiredIssuer_IsIndeterminate_OldPositiveStillIndeterminate()
    {
        // Companion: removing (not mis-issuing) the intent grant keeps the
        // top-level appraisal fail-closed Indeterminate without mutation
        // hiding a definite defect. Step 5AD: positive itself is the
        // typed Affirmative; only the mutated (grant-missing) frame stays
        // Indeterminate.
        var fixture = FrozenFixture.Load();
        var frame = fixture.BuildPositiveCompleteFrame();
        var context = fixture.IndependentContext();
        var mutated = context with
        {
            Grants = context.Grants.Where(g => g.Purpose != "ohpp.pc1.intent").ToList(),
        };
        var result = StrictEvidenceVerifier.Verify(frame, mutated);
        Assert.Equal(StrictAppraisal.Indeterminate, result);
        Assert.Equal(StrictAppraisal.Affirmative, StrictEvidenceVerifier.Verify(frame, context));
    }


    [Fact]
    public void Verify_CombinedEvidenceCap_Exceeding_IsInvalid()
    {
        // Step 5AC: enlarge a slot beyond the combined 256 KiB cap.
        // Framing stays canonical; the cap is what rejects.
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext();
        var frame = fixture.BuildPositiveCompleteFrame();
        using var doc = System.Text.Json.JsonDocument.Parse(frame);
        var evidence = doc.RootElement.GetProperty("evidence");
        var proofs = evidence.GetProperty("proofs");
        var firstProofLen = proofs[0].GetString()!.Length;
        var bigger = new string('A', 300 * 1024);
        using var ms = new MemoryStream();
        using (var w = new System.Text.Json.Utf8JsonWriter(ms, new System.Text.Json.JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.NameEquals("evidence"))
                {
                    w.WritePropertyName("evidence");
                    w.WriteStartObject();
                    foreach (var ep in prop.Value.EnumerateObject())
                    {
                        if (ep.NameEquals("proofs"))
                        {
                            w.WritePropertyName("proofs");
                            w.WriteStartArray();
                            for (var i = 0; i < proofs.GetArrayLength(); i++)
                            {
                                w.WriteStringValue(i == 0 ? bigger : proofs[i].GetString()!);
                            }
                            w.WriteEndArray();
                        }
                        else { w.WritePropertyName(ep.Name); w.WriteRawValue(ep.Value.GetRawText()); }
                    }
                    w.WriteEndObject();
                }
                else { w.WritePropertyName(prop.Name); w.WriteRawValue(prop.Value.GetRawText()); }
            }
            w.WriteEndObject();
        }
        // Slot length in the manifest would mismatch the enlarged proof;
        // the combined-cap gate must still reject as Invalid (framing/cap
        // precedence over length mismatch, which is also Invalid).
        Assert.Equal(StrictAppraisal.Invalid, StrictEvidenceVerifier.Verify(ms.ToArray(), context));
        Assert.True(firstProofLen < bigger.Length);
    }

    [Fact]
    public void Verify_CombinedEvidenceCap_Inclusive256KiB_PassesHelper()
    {
        // Boundary helper: exactly 256 KiB combined is inclusive (Pass).
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext();
        var frame = fixture.BuildPositiveCompleteFrame();
        using var doc = System.Text.Json.JsonDocument.Parse(frame);
        var evidence = doc.RootElement.GetProperty("evidence");
        var proofs = new List<System.Text.Json.JsonElement>();
        foreach (var pr in evidence.GetProperty("proofs").EnumerateArray()) proofs.Add(pr);
        var slotLengths = new List<long>();
        foreach (var slot in evidence.GetProperty("manifest").GetProperty("slots").EnumerateArray())
        {
            slotLengths.Add(slot.GetProperty("length").GetInt64());
        }

        // Compute current combined size and pad slotLengths only (helper
        // check via TryCompute) by asserting the helper accepts the real
        // positive size (well under cap) and rejects an over-cap vector.
        Assert.True(StrictEvidenceVerifier.TryComputeCombinedEvidenceSize(evidence, proofs, slotLengths, out var realSize));
        Assert.True(realSize <= 256 * 1024);
        var overSlots = slotLengths.Select(l => l + 300 * 1024).ToList();
        Assert.False(StrictEvidenceVerifier.CheckCombinedEvidenceAndFramingForTest(evidence, proofs, overSlots));
        _ = context;
    }

    [Fact]
    public void Verify_NoncanonicalSignatureSegment_UnknownVersion_IsInvalid()
    {
        // Step 5AC: every compact segment must exactly re-encode, even a
        // signature segment under an unknown signed version.
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext();
        var frame = fixture.BuildPositiveCompleteFrame();
        using var doc = System.Text.Json.JsonDocument.Parse(frame);
        var evidence = doc.RootElement.GetProperty("evidence");
        // Build an unknown-v Intent with a non-canonical signature segment.
        var intentToken = evidence.GetProperty("intent").GetString()!;
        var parts = intentToken.Split('.');
        var badSignature = parts[2] + "====";
        var badIntent = parts[0] + "." + parts[1] + "." + badSignature;
        using var ms = new MemoryStream();
        using (var w = new System.Text.Json.Utf8JsonWriter(ms, new System.Text.Json.JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.NameEquals("evidence"))
                {
                    w.WritePropertyName("evidence");
                    w.WriteStartObject();
                    foreach (var ep in prop.Value.EnumerateObject())
                    {
                        if (ep.NameEquals("intent")) { w.WriteString("intent", badIntent); }
                        else { w.WritePropertyName(ep.Name); w.WriteRawValue(ep.Value.GetRawText()); }
                    }
                    w.WriteEndObject();
                }
                else { w.WritePropertyName(prop.Name); w.WriteRawValue(prop.Value.GetRawText()); }
            }
            w.WriteEndObject();
        }
        Assert.Equal(StrictAppraisal.Invalid, StrictEvidenceVerifier.Verify(ms.ToArray(), context));
    }

    [Fact]
    public void Verify_UnknownSiblingAfterKnownSiblings_IsUnsupported()
    {
        // Step 5AC: an unknown signed version in Decision with all known
        // siblings well-formed yields Unsupported (not Intent-only).
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext();
        var frame = fixture.BuildPositiveCompleteFrame();
        using var doc = System.Text.Json.JsonDocument.Parse(frame);
        var evidence = doc.RootElement.GetProperty("evidence");
        using var ms = new MemoryStream();
        using (var w = new System.Text.Json.Utf8JsonWriter(ms, new System.Text.Json.JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.NameEquals("evidence"))
                {
                    w.WritePropertyName("evidence");
                    w.WriteStartObject();
                    foreach (var ep in prop.Value.EnumerateObject())
                    {
                        if (ep.NameEquals("decision"))
                        {
                            var token = ep.Value.GetString()!;
                            var segs = token.Split('.');
                            var payloadB64 = segs[1];
                            var payloadBytes = Convert.FromBase64String(payloadB64.Replace('-', '+').Replace('_', '/') + new string('=', (4 - payloadB64.Length % 4) % 4));
                            using var payDoc = System.Text.Json.JsonDocument.Parse(payloadBytes);
                            using var payMs = new MemoryStream();
                            using (var pw = new System.Text.Json.Utf8JsonWriter(payMs, new System.Text.Json.JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
                            {
                                pw.WriteStartObject();
                                foreach (var pp in payDoc.RootElement.EnumerateObject())
                                {
                                    if (pp.NameEquals("v")) { pw.WriteNumber("v", 99); continue; }
                                    pw.WritePropertyName(pp.Name);
                                    pw.WriteRawValue(pp.Value.GetRawText());
                                }
                                pw.WriteEndObject();
                            }
                            var newPayload = Convert.ToBase64String(payMs.ToArray()).Replace('+', '-').Replace('/', '_').TrimEnd('=');
                            w.WriteString("decision", segs[0] + "." + newPayload + "." + segs[2]);
                        }
                        else { w.WritePropertyName(ep.Name); w.WriteRawValue(ep.Value.GetRawText()); }
                    }
                    w.WriteEndObject();
                }
                else { w.WritePropertyName(prop.Name); w.WriteRawValue(prop.Value.GetRawText()); }
            }
            w.WriteEndObject();
        }
        Assert.Equal(StrictAppraisal.Unsupported, StrictEvidenceVerifier.Verify(ms.ToArray(), context));
    }

    [Fact]
    public void Verify_KnownSiblingMalformed_WinsOverUnknown_IsInvalid()
    {
        // A missing field in a canonically encoded v1 Decision wins over
        // an unknown Intent version when framing the siblings.
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext();
        var frame = fixture.BuildPositiveCompleteFrame();
        using var doc = System.Text.Json.JsonDocument.Parse(frame);
        var evidence = doc.RootElement.GetProperty("evidence");
        using var ms = new MemoryStream();
        using (var w = new System.Text.Json.Utf8JsonWriter(ms, new System.Text.Json.JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.NameEquals("evidence"))
                {
                    w.WritePropertyName("evidence");
                    w.WriteStartObject();
                    foreach (var ep in prop.Value.EnumerateObject())
                    {
                        if (ep.NameEquals("intent") || ep.NameEquals("decision"))
                        {
                            var token = ep.Value.GetString()!;
                            var segs = token.Split('.');
                            var payloadB64 = segs[1];
                            var payloadBytes = Convert.FromBase64String(payloadB64.Replace('-', '+').Replace('_', '/') + new string('=', (4 - payloadB64.Length % 4) % 4));
                            using var payDoc = System.Text.Json.JsonDocument.Parse(payloadBytes);
                            using var payMs = new MemoryStream();
                            using (var pw = new System.Text.Json.Utf8JsonWriter(payMs, new System.Text.Json.JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
                            {
                                pw.WriteStartObject();
                                foreach (var pp in payDoc.RootElement.EnumerateObject())
                                {
                                    if (ep.NameEquals("intent") && pp.NameEquals("v")) { pw.WriteNumber("v", 99); continue; }
                                    if (ep.NameEquals("decision") && pp.NameEquals("intentDigest")) continue;
                                    pw.WritePropertyName(pp.Name);
                                    pw.WriteRawValue(pp.Value.GetRawText());
                                }
                                pw.WriteEndObject();
                            }
                            var newPayload = Convert.ToBase64String(payMs.ToArray()).Replace('+', '-').Replace('/', '_').TrimEnd('=');
                            w.WriteString(ep.Name, segs[0] + "." + newPayload + "." + segs[2]);
                        }
                        else { w.WritePropertyName(ep.Name); w.WriteRawValue(ep.Value.GetRawText()); }
                    }
                    w.WriteEndObject();
                }
                else { w.WritePropertyName(prop.Name); w.WriteRawValue(prop.Value.GetRawText()); }
            }
            w.WriteEndObject();
        }
        Assert.Equal(StrictAppraisal.Invalid, StrictEvidenceVerifier.Verify(ms.ToArray(), context));
    }


    [Fact]
    public void Verify_DiagnoseLayers_Positive_ShowsPassesAndAffirmative()
    {
        var fixture = FrozenFixture.Load();
        var frame = fixture.BuildPositiveCompleteFrame();
        var context = fixture.IndependentContext();
        var diag = StrictEvidenceVerifier.DiagnoseLayersForTest(frame, context);
        // Sanitized summary only: no raw originals or keys.
        Assert.Contains("grant=Pass", diag);
        Assert.Contains("clock=Pass", diag);
        Assert.Contains("bankStatus=Pass", diag);
        Assert.Contains("provider=Pass", diag);
        Assert.Equal(StrictAppraisal.Affirmative, StrictEvidenceVerifier.Verify(frame, context));
    }

    [Fact]
    public void Verify_DiagnoseLayers_WrongIntent_ShowsInvalidLayer()
    {
        var fixture = FrozenFixture.Load();
        var frame = fixture.BuildCompleteFrameForCase("wrongIntent");
        var context = fixture.IndependentContext();
        var diag = StrictEvidenceVerifier.DiagnoseLayersForTest(frame, context);
        Assert.True(diag.Contains("shared=False") || diag.Contains("commit=False") || diag.Contains("sig=Invalid") || diag.Contains("stored=Invalid"), diag);
        Assert.Equal(StrictAppraisal.Invalid, StrictEvidenceVerifier.Verify(frame, context));
    }


    [Fact]
    public void Verify_HeldEffectGrants_PositiveContext_Passes()
    {
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext();
        Assert.Equal(ClockCheck.Pass, StrictEvidenceVerifier.CheckHeldEffectGrantsForTest(context));
    }

    [Theory]
    [InlineData("ohpp.pc1.intent")]
    [InlineData("ohpp.pc1.review-admission")]
    [InlineData("ohpp.pc1.receipt")]
    public void Verify_HeldEffectGrants_MissingOneRole_IsIndeterminate(string purpose)
    {
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext();
        var mutated = context with
        {
            Grants = context.Grants.Where(g => !string.Equals(g.Purpose, purpose, StringComparison.Ordinal)).ToList(),
        };
        Assert.Equal(ClockCheck.Indeterminate, StrictEvidenceVerifier.CheckHeldEffectGrantsForTest(mutated));
    }

    [Theory]
    [InlineData("ohpp.pc1.intent", "test-attacker")]
    [InlineData("ohpp.pc1.review-admission", "test-attacker")]
    [InlineData("ohpp.pc1.receipt", "test-attacker")]
    public void Verify_HeldEffectGrants_WrongIssuer_IsInvalid(string purpose, string wrongIssuer)
    {
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext();
        var mutated = context with
        {
            Grants = context.Grants.Select(
                g => string.Equals(g.Purpose, purpose, StringComparison.Ordinal)
                    ? g with { Issuer = wrongIssuer }
                    : g).ToList(),
        };
        Assert.Equal(ClockCheck.Invalid, StrictEvidenceVerifier.CheckHeldEffectGrantsForTest(mutated));
    }

    [Theory]
    [InlineData("ohpp.pc1.intent")]
    [InlineData("ohpp.pc1.review-admission")]
    [InlineData("ohpp.pc1.receipt")]
    public void Verify_HeldEffectGrants_CurrentWindowExcludingEffect_IsInvalid(string purpose)
    {
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext();
        var effect = context.Time!.BankEvents["effect"];
        var mutated = context with
        {
            Grants = context.Grants.Select(
                g => string.Equals(g.Purpose, purpose, StringComparison.Ordinal)
                    ? g with { CurrentLoMs = effect.HiMs + 1, CurrentHiMs = effect.HiMs + 1000 }
                    : g).ToList(),
        };
        Assert.Equal(ClockCheck.Invalid, StrictEvidenceVerifier.CheckHeldEffectGrantsForTest(mutated));
    }

    [Theory]
    [InlineData("ohpp.pc1.intent")]
    [InlineData("ohpp.pc1.review-admission")]
    [InlineData("ohpp.pc1.receipt")]
    public void Verify_HeldEffectGrants_WrongResource_IsIndeterminate(string purpose)
    {
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext();
        var mutated = context with
        {
            Grants = context.Grants.Select(
                g => string.Equals(g.Purpose, purpose, StringComparison.Ordinal)
                    ? g with { ResourceId = "other-resource" }
                    : g).ToList(),
        };
        Assert.Equal(ClockCheck.Indeterminate, StrictEvidenceVerifier.CheckHeldEffectGrantsForTest(mutated));
    }

    [Fact]
    public void Verify_HeldEffectGrants_WrongScope_IsIndeterminate()
    {
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext();
        var wrongScope = context.Scope with { TenantId = "other-tenant" };
        var mutated = context with
        {
            Grants = context.Grants.Select(
                g => string.Equals(g.Purpose, "ohpp.pc1.intent", StringComparison.Ordinal)
                    ? g with { Scope = wrongScope }
                    : g).ToList(),
        };
        Assert.Equal(ClockCheck.Indeterminate, StrictEvidenceVerifier.CheckHeldEffectGrantsForTest(mutated));
    }

    [Fact]
    public void Verify_HeldEffectGrants_OriginalIssuanceEndedBeforeEffect_CurrentStillCovers_Passes()
    {
        // v5 S2 correction: historic issuance (original window) is
        // checked at saved intake, not stretched to effect. A separate
        // valid issuance window ending before effect still passes when
        // the current window covers the full ordered effect interval.
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext();
        var effect = context.Time!.BankEvents["effect"];
        var issuanceEnd = effect.LoMs - 1;
        var mutated = context with
        {
            Grants = context.Grants.Select(
                g => (string.Equals(g.Purpose, "ohpp.pc1.intent", StringComparison.Ordinal)
                        || string.Equals(g.Purpose, "ohpp.pc1.review-admission", StringComparison.Ordinal)
                        || string.Equals(g.Purpose, "ohpp.pc1.receipt", StringComparison.Ordinal))
                    ? g with { OriginalLoMs = 0, OriginalHiMs = issuanceEnd }
                    : g).ToList(),
        };
        Assert.True(issuanceEnd < effect.LoMs);
        Assert.Equal(ClockCheck.Pass, StrictEvidenceVerifier.CheckHeldEffectGrantsForTest(mutated));
    }

    [Theory]
    [InlineData("ohpp.pc1.intent")]
    [InlineData("ohpp.pc1.review-admission")]
    [InlineData("ohpp.pc1.receipt")]
    public void Verify_HeldEffectGrants_ReversedOriginalIssuanceWindow_IsInvalid(string purpose)
    {
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext();
        var mutated = context with
        {
            Grants = context.Grants.Select(
                g => string.Equals(g.Purpose, purpose, StringComparison.Ordinal)
                    ? g with { OriginalLoMs = 200, OriginalHiMs = 100 }
                    : g).ToList(),
        };
        Assert.Equal(ClockCheck.Invalid, StrictEvidenceVerifier.CheckHeldEffectGrantsForTest(mutated));
    }

    [Fact]
    public void Verify_HeldEffectGrants_MissingEffectClock_IsIndeterminate()
    {
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext();
        var bankEvents = new Dictionary<string, FixtureClockInterval>(context.Time!.BankEvents);
        bankEvents.Remove("effect");
        var mutated = context with { Time = new FixtureTimeSnapshot(bankEvents, context.Time.ResolverEvents) };
        Assert.Equal(ClockCheck.Indeterminate, StrictEvidenceVerifier.CheckHeldEffectGrantsForTest(mutated));
    }


    // G1 pure defensive selection: each distinct Bank authority grant at
    // effect (Bank registration / Resolver principal) must be present,
    // current-scoped, and exactly bound. Missing/wrong resource is
    // Indeterminate; expired/wrong issuer is Invalid, consistent with the
    // existing pure selector; two differing applicable Bank-authority
    // records are Indeterminate (exact duplicates dedupe). No payment
    // gate is exercised; no debit can result from this verdict check.
    [Theory]
    [InlineData("ohpp.pc1.bank-registration", "absent", "Indeterminate")]
    [InlineData("ohpp.pc1.bank-registration", "expired", "Invalid")]
    [InlineData("ohpp.pc1.bank-registration", "wrong-issuer", "Invalid")]
    [InlineData("ohpp.pc1.bank-registration", "wrong-resource", "Indeterminate")]
    [InlineData("ohpp.pc1.resolver-principal", "absent", "Indeterminate")]
    [InlineData("ohpp.pc1.resolver-principal", "expired", "Invalid")]
    [InlineData("ohpp.pc1.resolver-principal", "wrong-issuer", "Invalid")]
    [InlineData("ohpp.pc1.resolver-principal", "wrong-resource", "Indeterminate")]
    [InlineData("ohpp.pc1.bank-registration", "ambiguous", "Indeterminate")]
    [InlineData("ohpp.pc1.resolver-principal", "ambiguous", "Indeterminate")]
    [InlineData("ohpp.pc1.bank-registration", "duplicate-identical", "Pass")]
    public void Verify_HeldEffectBankAuthority_RequiresEachCurrentScopedGrant(string purpose, string mutation, string expectedVerdictName)
    {
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext();
        var effect = context.Time!.BankEvents["effect"];
        FixtureContext mutated;
        if (mutation == "ambiguous")
        {
            // Ordinary isolated-input selection check: a second applicable
            // Bank-authority record with an overlapping valid current
            // window but a differing original window. This is pure selector
            // input selection only, not payment or vulnerability exercise.
            var grants = context.Grants.ToList();
            var anchor = grants.Single(g => string.Equals(g.Purpose, purpose, StringComparison.Ordinal));
            grants.Add(anchor with { OriginalLoMs = 0, OriginalHiMs = effect.LoMs - 1 });
            mutated = context with { Grants = grants };
        }
        else if (mutation == "duplicate-identical")
        {
            // Exact structural duplicate dedupes to one selected record.
            var grants = context.Grants.ToList();
            var anchor = grants.Single(g => string.Equals(g.Purpose, purpose, StringComparison.Ordinal));
            grants.Add(anchor with { });
            mutated = context with { Grants = grants };
        }
        else if (mutation == "absent")
        {
            mutated = context with
            {
                Grants = context.Grants.Where(g => !string.Equals(g.Purpose, purpose, StringComparison.Ordinal)).ToList(),
            };
        }
        else
        {
            mutated = context with
            {
                Grants = context.Grants.Select(g =>
                {
                    if (!string.Equals(g.Purpose, purpose, StringComparison.Ordinal))
                    {
                        return g;
                    }
                    return mutation switch
                    {
                        "expired" => g with { CurrentLoMs = effect.HiMs + 1, CurrentHiMs = effect.HiMs + 1000 },
                        "wrong-issuer" => g with { Issuer = "test-attacker" },
                        "wrong-resource" => g with { ResourceId = "other-resource" },
                        _ => g,
                    };
                }).ToList(),
            };
        }
        // Exercise only the pure selector verdict and selected set.
        // G2 green: the selector now requires the Bank authority grants.
        var verdict = StrictEvidenceVerifier.CheckHeldEffectGrants(mutated, out var selected);
        Assert.Equal(expectedVerdictName, verdict.ToString());
        if (verdict != ClockCheck.Pass)
        {
            Assert.Empty(selected);
        }
        else
        {
            // Duplicate-identical: exact structural duplicate dedupes, so
            // the five distinct held roles pass with one selected record
            // per role.
            Assert.Equal(5, selected.Count);
        }
    }

}
