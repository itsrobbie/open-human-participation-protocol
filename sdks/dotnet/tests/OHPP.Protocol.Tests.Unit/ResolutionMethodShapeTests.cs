using FluentAssertions;
using OHPP.Protocol.Models;
using OHPP.Protocol.Validation;
using Xunit;

namespace OHPP.Protocol.Tests.Unit;

public sealed class ResolutionMethodShapeTests
{
    private static readonly DateTimeOffset FixedTs = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private const string Req = "req-1";

    private static SignatureInfo Sig() => new()
    {
        Algorithm = SignatureAlgorithm.ES256,
        Value = "sig-value",
        KeyId = "resolver-key"
    };

    private static ParticipationAttestation Nested(
        string requestId = Req,
        string version = "1.0",
        ResolutionMethod method = ResolutionMethod.Direct,
        string? autoApproveRule = null,
        string endpointType = "browser",
        string endpointId = "web:delegate-1",
        string? selectedOption = "confirm",
        IReadOnlyList<string>? selectedOptions = null,
        DateTimeOffset? timestamp = null) => new()
    {
        Id = "att-nested",
        RequestId = requestId,
        Version = version,
        Decision = new DecisionInfo
        {
            SelectedOption = selectedOption,
            SelectedOptions = selectedOptions,
            Timestamp = timestamp ?? FixedTs
        },
        Resolution = new ResolutionInfo
        {
            Method = method,
            AutoApproveRule = autoApproveRule,
            Endpoint = new EndpointInfo { Type = endpointType, Id = endpointId }
        },
        Signature = Sig(),
        IssuedAt = FixedTs
    };

    private static ResolutionInfo ValidDelegated(
        string? delegatedTo = "delegate-1",
        ParticipationAttestation? nested = null,
        SignatureInfo? delegatedSignature = null,
        string? autoApproveRule = null,
        bool includeNested = true,
        bool includeSignature = true) => new()
    {
        Method = ResolutionMethod.Delegated,
        Endpoint = new EndpointInfo { Type = "browser", Id = "web:owner-1" },
        AutoApproveRule = autoApproveRule,
        DelegatedTo = delegatedTo,
        DelegatedAttestation = includeNested ? nested ?? Nested() : null,
        DelegatedSignature = includeSignature ? delegatedSignature ?? Sig() : null
    };

    private static ParticipationAttestation Outer(ResolutionInfo resolution) => new()
    {
        Id = "att-outer",
        RequestId = Req,
        Version = "1.0",
        Decision = new DecisionInfo { SelectedOption = "confirm", Timestamp = FixedTs },
        Resolution = resolution,
        Signature = Sig(),
        IssuedAt = FixedTs
    };

    [Fact]
    public void Validate_NullResolution_IsInvalid()
    {
        ResolutionInfoValidator.Validate((ResolutionInfo?)null)
            .Should().ContainSingle(e => e.Contains("resolution is required"));
        ResolutionInfoValidator.Validate((ParticipationAttestation?)null)
            .Should().ContainSingle(e => e.Contains("is required"));
    }

    [Fact]
    public void Validate_DirectClean_IsValid()
    {
        var resolution = new ResolutionInfo
        {
            Method = ResolutionMethod.Direct,
            Endpoint = new EndpointInfo { Type = "device", Id = "dev-1" }
        };
        ResolutionInfoValidator.Validate(resolution).Should().BeEmpty();
    }

    [Theory]
    [InlineData("type")]
    [InlineData("id")]
    public void Validate_BlankEndpointField_IsInvalidForEveryMethod(string field)
    {
        var resolution = new ResolutionInfo
        {
            Method = ResolutionMethod.Direct,
            Endpoint = new EndpointInfo
            {
                Type = field == "type" ? " " : "device",
                Id = field == "id" ? "" : "dev-1"
            }
        };
        ResolutionInfoValidator.Validate(resolution)
            .Should().Contain(e => e.Contains($"endpoint.{field}"));
    }

    [Fact]
    public void Validate_DirectWithAnyDelegationOrRuleField_IsInvalid()
    {
        var variants = new ResolutionInfo[]
        {
            new() { Method = ResolutionMethod.Direct, Endpoint = new() { Type = "device", Id = "d" }, AutoApproveRule = "r" },
            new() { Method = ResolutionMethod.Direct, Endpoint = new() { Type = "device", Id = "d" }, DelegatedTo = "x" },
            new() { Method = ResolutionMethod.Direct, Endpoint = new() { Type = "device", Id = "d" }, DelegatedAttestation = Nested() },
            new() { Method = ResolutionMethod.Direct, Endpoint = new() { Type = "device", Id = "d" }, DelegatedSignature = Sig() }
        };
        foreach (var v in variants)
            ResolutionInfoValidator.Validate(v).Should().NotBeEmpty();
    }

    [Theory]
    [InlineData(ResolutionMethod.AutoApproved)]
    [InlineData(ResolutionMethod.LegacyAutoApproved)]
    public void Validate_AutomatedWithRuleAndNoDelegation_IsValid(ResolutionMethod method)
    {
        var resolution = new ResolutionInfo
        {
            Method = method,
            Endpoint = new EndpointInfo { Type = "device", Id = "dev-1" },
            AutoApproveRule = "user rule"
        };
        ResolutionInfoValidator.Validate(resolution).Should().BeEmpty();
    }

    [Theory]
    [InlineData(ResolutionMethod.AutoApproved)]
    [InlineData(ResolutionMethod.LegacyAutoApproved)]
    public void Validate_AutomatedWithoutNonblankRule_IsInvalid(ResolutionMethod method)
    {
        foreach (var rule in new string?[] { null, "", "  " })
        {
            var resolution = new ResolutionInfo
            {
                Method = method,
                Endpoint = new EndpointInfo { Type = "device", Id = "dev-1" },
                AutoApproveRule = rule
            };
            ResolutionInfoValidator.Validate(resolution)
                .Should().Contain(e => e.Contains("autoApproveRule"));
        }
    }

    [Fact]
    public void Validate_AutomatedWithAnyDelegationField_IsInvalid()
    {
        ResolutionInfo[] variants =
        [
            new() { Method = ResolutionMethod.AutoApproved, Endpoint = new() { Type = "device", Id = "d" }, AutoApproveRule = "r", DelegatedTo = "x" },
            new() { Method = ResolutionMethod.AutoApproved, Endpoint = new() { Type = "device", Id = "d" }, AutoApproveRule = "r", DelegatedAttestation = Nested() },
            new() { Method = ResolutionMethod.LegacyAutoApproved, Endpoint = new() { Type = "device", Id = "d" }, AutoApproveRule = "r", DelegatedSignature = Sig() }
        ];
        foreach (var v in variants)
            ResolutionInfoValidator.Validate(v).Should().NotBeEmpty();
    }

    [Fact]
    public void Validate_DelegatedComplete_IsValid()
    {
        ResolutionInfoValidator.Validate(ValidDelegated()).Should().BeEmpty();
        ResolutionInfoValidator.Validate(Outer(ValidDelegated())).Should().BeEmpty();
    }

    [Fact]
    public void Validate_DelegatedMissingParts_IsInvalid()
    {
        ResolutionInfoValidator.Validate(ValidDelegated(includeSignature: false))
            .Should().Contain(e => e.Contains("delegatedSignature"));
        ResolutionInfoValidator.Validate(ValidDelegated(includeNested: false))
            .Should().Contain(e => e.Contains("delegatedAttestation"));
        foreach (var to in new string?[] { null, "", " " })
            ResolutionInfoValidator.Validate(ValidDelegated(delegatedTo: to))
                .Should().Contain(e => e.Contains("delegatedTo"));
        ResolutionInfoValidator.Validate(ValidDelegated(autoApproveRule: "r"))
            .Should().Contain(e => e.Contains("autoApproveRule"));
    }

    [Fact]
    public void Validate_DelegatedSignatureShape_IsInvalidWhenNotEs256OrBlank()
    {
        var wrongAlg = new SignatureInfo { Algorithm = SignatureAlgorithm.EdDSA, Value = "v", KeyId = "k" };
        ResolutionInfoValidator.Validate(ValidDelegated(delegatedSignature: wrongAlg))
            .Should().Contain(e => e.Contains("delegatedSignature.algorithm"));
        var blankValue = new SignatureInfo { Algorithm = SignatureAlgorithm.ES256, Value = " ", KeyId = "k" };
        ResolutionInfoValidator.Validate(ValidDelegated(delegatedSignature: blankValue))
            .Should().Contain(e => e.Contains("delegatedSignature.value"));
        var blankKey = new SignatureInfo { Algorithm = SignatureAlgorithm.ES256, Value = "v", KeyId = "" };
        ResolutionInfoValidator.Validate(ValidDelegated(delegatedSignature: blankKey))
            .Should().Contain(e => e.Contains("delegatedSignature.keyId"));
    }

    [Fact]
    public void Validate_DelegatedNestedMustBeDirectBrowserWebForDelegate()
    {
        // Nested automated (even with its rule) is not a direct delegate answer.
        ResolutionInfoValidator.Validate(ValidDelegated(
            nested: Nested(method: ResolutionMethod.AutoApproved, autoApproveRule: "r")))
            .Should().NotBeEmpty();
        // Nested direct but carrying a rule is not a clean direct shape.
        ResolutionInfoValidator.Validate(ValidDelegated(
            nested: Nested(autoApproveRule: "r")))
            .Should().NotBeEmpty();
        // Wrong endpoint type / id for the delegate.
        ResolutionInfoValidator.Validate(ValidDelegated(
            nested: Nested(endpointType: "device", endpointId: "dev-9")))
            .Should().NotBeEmpty();
        ResolutionInfoValidator.Validate(ValidDelegated(
            nested: Nested(endpointId: "web:someone-else")))
            .Should().NotBeEmpty();
    }

    [Fact]
    public void Validate_UnknownMethod_IsInvalid()
    {
        var resolution = new ResolutionInfo
        {
            Method = (ResolutionMethod)999,
            Endpoint = new EndpointInfo { Type = "device", Id = "dev-1" }
        };
        ResolutionInfoValidator.Validate(resolution)
            .Should().Contain(e => e.Contains("method"));
    }

    [Fact]
    public void Validate_DelegatedNestedBindingToOuter_IsInvalidWhenRequestVersionOrDecisionDiffer()
    {
        ResolutionInfoValidator.Validate(Outer(ValidDelegated(nested: Nested(requestId: "req-other"))))
            .Should().Contain(e => e.Contains("requestId"));
        ResolutionInfoValidator.Validate(Outer(ValidDelegated(nested: Nested(version: "2.0"))))
            .Should().Contain(e => e.Contains("version"));
        ResolutionInfoValidator.Validate(Outer(ValidDelegated(nested: Nested(selectedOption: "deny"))))
            .Should().Contain(e => e.Contains("decision"));
        ResolutionInfoValidator.Validate(Outer(ValidDelegated(
                nested: Nested(selectedOptions: new[] { "a" }))))
            .Should().Contain(e => e.Contains("decision"));
        ResolutionInfoValidator.Validate(Outer(ValidDelegated(
                nested: Nested(timestamp: FixedTs.AddSeconds(1)))))
            .Should().Contain(e => e.Contains("decision"));
    }
}
