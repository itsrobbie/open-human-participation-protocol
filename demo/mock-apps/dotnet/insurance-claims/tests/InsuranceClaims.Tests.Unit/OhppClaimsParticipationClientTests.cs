using FluentAssertions;
using InsuranceClaims.Domain;
using InsuranceClaims.Infrastructure;
using NSubstitute;
using OHPP.Protocol;
using OHPP.Protocol.Models;
using OHPP.Sdk;
using Xunit;

namespace InsuranceClaims.Tests.Unit;

/// <summary>
/// Exercises the adapter's use of verified decisions bound to the polled request.
/// </summary>
public sealed class OhppClaimsParticipationClientTests
{
    private const string PolledRequestId = "req-1";
    private const string ResolverUrl = "https://resolver.test";
    private const string AccessToken = "test-token";
    private const string UserId = "demo-user";

    private readonly IOhppRequesterClient _sdk = Substitute.For<IOhppRequesterClient>();
    private readonly OhppClaimsParticipationClient _client;

    public OhppClaimsParticipationClientTests()
    {
        var registrations = Substitute.For<IInsuranceRegistrationStore>();
        registrations
            .GetForAppUserAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((RegistrationResponse?)null);
        _client = new OhppClaimsParticipationClient(_sdk, registrations, ResolverUrl, AccessToken, "insurance-claims.demo.test");
    }

    [Fact]
    public async Task GetStatus_ResolvedVerifiedInnerMoreInformation_IgnoresConflictingTopLevelProjection()
    {
        var attestation = CreateAttestation(PolledRequestId, selectedOption: "more-information");
        _sdk.GetStatusAsync(PolledRequestId, ResolverUrl, AccessToken, Arg.Any<CancellationToken>())
            .Returns(RequestStatusResult.Ok(
                RequestStatus.Resolved,
                attestation,
                selectedOption: "continue",
                selectedOptions: ["continue"],
                value: "continue"));
        _sdk.VerifyAttestationAsync(attestation, ResolverUrl, Arg.Any<CancellationToken>())
            .Returns(VerificationResult.Verified());

        var status = await _client.GetStatusAsync(PolledRequestId, UserId);

        status.IsResolved.Should().BeTrue();
        status.IsAttestationValid.Should().BeTrue();
        status.AttestationError.Should().BeNull();
        status.SelectedOption.Should().Be("more-information");
        status.SelectedOptions.Should().BeNull();
        status.Value.Should().BeNull();
        status.AttestationPayload.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task GetStatus_ResolvedVerifiedInnerSelectedOptionsAndValue_IgnoreTopLevelProjections()
    {
        var attestation = CreateAttestation(
            PolledRequestId,
            selectedOption: null,
            selectedOptions: ["building", "contents"],
            value: "1250");
        _sdk.GetStatusAsync(PolledRequestId, ResolverUrl, AccessToken, Arg.Any<CancellationToken>())
            .Returns(RequestStatusResult.Ok(
                RequestStatus.Resolved,
                attestation,
                selectedOption: "escalate",
                selectedOptions: ["temporary-accommodation"],
                value: "9999"));
        _sdk.VerifyAttestationAsync(attestation, ResolverUrl, Arg.Any<CancellationToken>())
            .Returns(VerificationResult.Verified());

        var status = await _client.GetStatusAsync(PolledRequestId, UserId);

        status.IsResolved.Should().BeTrue();
        status.IsAttestationValid.Should().BeTrue();
        status.SelectedOption.Should().BeNull();
        status.SelectedOptions.Should().BeEquivalentTo(["building", "contents"]);
        status.Value.Should().Be("1250");
    }

    [Fact]
    public async Task GetStatus_ResolvedInnerRequestIdMismatch_ReturnsNoActionableFields()
    {
        var attestation = CreateAttestation("req-other", selectedOption: "more-information");
        _sdk.GetStatusAsync(PolledRequestId, ResolverUrl, AccessToken, Arg.Any<CancellationToken>())
            .Returns(RequestStatusResult.Ok(
                RequestStatus.Resolved,
                attestation,
                selectedOption: "more-information",
                selectedOptions: ["more-information"],
                value: "more-information"));
        _sdk.VerifyAttestationAsync(attestation, ResolverUrl, Arg.Any<CancellationToken>())
            .Returns(VerificationResult.Verified());

        var status = await _client.GetStatusAsync(PolledRequestId, UserId);

        status.IsAttestationValid.Should().BeFalse();
        status.AttestationError.Should().Contain("does not match");
        status.SelectedOption.Should().BeNull();
        status.SelectedOptions.Should().BeNull();
        status.Value.Should().BeNull();
        status.AttestationPayload.Should().BeNull();
    }

    [Fact]
    public async Task GetStatus_ResolvedMissingAttestation_ReturnsNoActionableFields()
    {
        _sdk.GetStatusAsync(PolledRequestId, ResolverUrl, AccessToken, Arg.Any<CancellationToken>())
            .Returns(RequestStatusResult.Ok(
                RequestStatus.Resolved,
                attestation: null,
                selectedOption: "continue",
                selectedOptions: ["continue"],
                value: "continue"));

        var status = await _client.GetStatusAsync(PolledRequestId, UserId);

        status.IsAttestationValid.Should().BeFalse();
        status.AttestationError.Should().Contain("attestation");
        status.SelectedOption.Should().BeNull();
        status.SelectedOptions.Should().BeNull();
        status.Value.Should().BeNull();
        status.AttestationPayload.Should().BeNull();
        await _sdk.DidNotReceive().VerifyAttestationAsync(
            Arg.Any<AttestationEnvelope>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetStatus_ResolvedInvalidVerification_ReturnsNoActionableFields()
    {
        var attestation = CreateAttestation(PolledRequestId, selectedOption: "more-information");
        _sdk.GetStatusAsync(PolledRequestId, ResolverUrl, AccessToken, Arg.Any<CancellationToken>())
            .Returns(RequestStatusResult.Ok(
                RequestStatus.Resolved,
                attestation,
                selectedOption: "continue"));
        _sdk.VerifyAttestationAsync(attestation, ResolverUrl, Arg.Any<CancellationToken>())
            .Returns(VerificationResult.Invalid("Outer signature verification failed"));

        var status = await _client.GetStatusAsync(PolledRequestId, UserId);

        status.IsAttestationValid.Should().BeFalse();
        status.AttestationError.Should().Contain("signature");
        status.SelectedOption.Should().BeNull();
        status.SelectedOptions.Should().BeNull();
        status.Value.Should().BeNull();
        status.AttestationPayload.Should().BeNull();
    }

    [Fact]
    public async Task GetStatus_Pending_ReturnsNotResolvedWithoutActionableFields()
    {
        _sdk.GetStatusAsync(PolledRequestId, ResolverUrl, AccessToken, Arg.Any<CancellationToken>())
            .Returns(RequestStatusResult.Ok(
                RequestStatus.Pending,
                attestation: null,
                selectedOption: "more-information",
                selectedOptions: ["more-information"],
                value: "more-information"));

        var status = await _client.GetStatusAsync(PolledRequestId, UserId);

        status.IsResolved.Should().BeFalse();
        status.IsExpired.Should().BeFalse();
        status.SelectedOption.Should().BeNull();
        status.SelectedOptions.Should().BeNull();
        status.Value.Should().BeNull();
        await _sdk.DidNotReceive().VerifyAttestationAsync(
            Arg.Any<AttestationEnvelope>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetStatus_Expired_ReturnsExpiredWithoutActionableFields()
    {
        _sdk.GetStatusAsync(PolledRequestId, ResolverUrl, AccessToken, Arg.Any<CancellationToken>())
            .Returns(RequestStatusResult.Ok(
                RequestStatus.Expired,
                attestation: null,
                selectedOption: "continue"));

        var status = await _client.GetStatusAsync(PolledRequestId, UserId);

        status.IsResolved.Should().BeFalse();
        status.IsExpired.Should().BeTrue();
        status.SelectedOption.Should().BeNull();
        status.SelectedOptions.Should().BeNull();
        status.Value.Should().BeNull();
    }

    [Fact]
    public void TrustedResolverOrigins_RequiresExactHttpsOrigin()
    {
        var origins = new TrustedResolverOrigins(new[] { "https://resolver:8443", "https://alternate:8443" });

        origins.IsActive.Should().BeTrue();
        origins.IsAdmittedOrigin("https://alternate:8443").Should().BeTrue();
        origins.IsAdmittedOrigin("https://alternate:8443/").Should().BeTrue();
        origins.IsAdmittedOrigin("http://alternate:8443").Should().BeFalse();
        origins.IsAdmittedOrigin("https://alternate:443").Should().BeFalse();
        origins.IsAdmittedOrigin("https://evil.test:8443").Should().BeFalse();
        origins.IsAdmittedOrigin("not-a-url").Should().BeFalse();
        new TrustedResolverOrigins(null).IsActive.Should().BeFalse();
    }

    [Fact]
    public async Task TrustedProfile_GetStatus_UsesRegistrationBindingAndDirectDeviceVerifier()
    {
        var attestation = CreateAttestation(PolledRequestId, selectedOption: "more-information");
        var registrations = Substitute.For<IInsuranceRegistrationStore>();
        registrations.GetForAppUserAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(Registration("https://alternate:8443"));
        var client = TrustedClient(registrations);
        _sdk.GetStatusAsync(PolledRequestId, "https://alternate:8443", "token-b", Arg.Any<CancellationToken>())
            .Returns(RequestStatusResult.Ok(RequestStatus.Resolved, attestation));
        _sdk.VerifyDirectDeviceAttestationAsync(attestation, PolledRequestId, "https://alternate:8443", Arg.Any<CancellationToken>())
            .Returns(VerificationResult.Verified());
        _sdk.VerifyAttestationAsync(attestation, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(VerificationResult.Verified());

        var status = await client.GetStatusAsync(PolledRequestId, UserId, binding: new("https://alternate:8443", "challenge-1"));

        status.IsResolved.Should().BeTrue();
        status.SelectedOption.Should().Be("more-information");
        status.AttestationPayload.Should().NotBeNullOrWhiteSpace();
        await _sdk.Received(1).VerifyDirectDeviceAttestationAsync(
            attestation, PolledRequestId, "https://alternate:8443", Arg.Any<CancellationToken>());
        await _sdk.DidNotReceive().VerifyAttestationAsync(
            Arg.Any<AttestationEnvelope>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TrustedProfile_GetStatus_DirectDeviceFailure_NoActionableFieldsEvenIfOuterValid()
    {
        var attestation = CreateAttestation(PolledRequestId, selectedOption: "more-information");
        var registrations = Substitute.For<IInsuranceRegistrationStore>();
        registrations.GetForAppUserAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(Registration("https://resolver:8443"));
        var client = TrustedClient(registrations);
        _sdk.GetStatusAsync(PolledRequestId, "https://resolver:8443", "token-b", Arg.Any<CancellationToken>())
            .Returns(RequestStatusResult.Ok(RequestStatus.Resolved, attestation));
        _sdk.VerifyDirectDeviceAttestationAsync(attestation, PolledRequestId, "https://resolver:8443", Arg.Any<CancellationToken>())
            .Returns(VerificationResult.Invalid("Direct device proof is required but was not supplied."));
        _sdk.VerifyAttestationAsync(attestation, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(VerificationResult.Verified());

        var status = await client.GetStatusAsync(PolledRequestId, UserId, binding: new("https://resolver:8443", "challenge-1"));

        status.IsAttestationValid.Should().BeFalse();
        status.AttestationError.Should().Contain("Direct device");
        status.SelectedOption.Should().BeNull();
        status.AttestationPayload.Should().BeNull();
    }

    [Fact]
    public async Task TrustedProfile_GetStatus_InadmittedOrigin_NoSdkCallNoActionableFields()
    {
        var registrations = Substitute.For<IInsuranceRegistrationStore>();
        registrations.GetForAppUserAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(Registration("https://evil.test:8443"));
        var client = TrustedClient(registrations);

        var status = await client.GetStatusAsync(PolledRequestId, UserId, binding: new("https://evil.test:8443", "challenge-1"));

        status.IsResolved.Should().BeFalse();
        status.SelectedOption.Should().BeNull();
        status.AttestationPayload.Should().BeNull();
        await _sdk.DidNotReceive().GetStatusAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _sdk.DidNotReceive().VerifyDirectDeviceAttestationAsync(
            Arg.Any<AttestationEnvelope>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _sdk.DidNotReceive().VerifyAttestationAsync(
            Arg.Any<AttestationEnvelope>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TrustedProfile_Request_UsesRegistrationBindingInsteadOfFixedUrl()
    {
        var registrations = Substitute.For<IInsuranceRegistrationStore>();
        registrations.GetForAppUserAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(Registration("https://alternate:8443"));
        var client = TrustedClient(registrations);
        ParticipationRequest? sent = null;
        _sdk.SendRequestAsync(
                Arg.Do<ParticipationRequest>(request => sent = request),
                "https://alternate:8443", "token-b", Arg.Any<CancellationToken>())
            .Returns(ParticipationResult.Ok(PolledRequestId));

        var result = await client.RequestAsync(
            TrustedClaim(), ParticipationScenarioCatalog.Get(ClaimScenario.SelectDisposition));

        result.IsSuccess.Should().BeTrue();
        result.RequestId.Should().Be(PolledRequestId);
        result.Binding.Should().Be(new ParticipationBinding("https://alternate:8443", "challenge-1"));
        sent.Should().NotBeNull();
        sent!.Validation.UserId.Should().Be("resolver-user-b");
    }

    [Fact]
    public async Task TrustedProfile_RequestWithoutRegistration_FailsWithoutSdkCall()
    {
        var registrations = Substitute.For<IInsuranceRegistrationStore>();
        registrations.GetForAppUserAsync(UserId, Arg.Any<CancellationToken>())
            .Returns((RegistrationResponse?)null);
        var client = TrustedClient(registrations);

        var result = await client.RequestAsync(
            TrustedClaim(), ParticipationScenarioCatalog.Get(ClaimScenario.SelectDisposition));

        result.IsSuccess.Should().BeFalse();
        await _sdk.DidNotReceive().SendRequestAsync(
            Arg.Any<ParticipationRequest>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("https://resolver:8443", "challenge-1")]
    [InlineData("https://alternate:8443", "previous")]
    public async Task PendingRequestDoesNotFollowANewLink(string origin, string challenge)
    {
        var registrations = Substitute.For<IInsuranceRegistrationStore>();
        registrations.GetForAppUserAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(Registration("https://alternate:8443"));

        var result = await TrustedClient(registrations).GetStatusAsync(
            PolledRequestId, UserId, binding: new(origin, challenge));

        result.IsResolved.Should().BeFalse();
        await _sdk.DidNotReceiveWithAnyArgs().GetStatusAsync(default!, default!, default!, default);
    }

    [Theory]
    [InlineData(401, true)]
    [InlineData(404, true)]
    [InlineData(503, false)]
    public async Task LostRegistrationEndsTheWaitWithoutAnAnswer(int code, bool terminal)
    {
        var registrations = Substitute.For<IInsuranceRegistrationStore>();
        const string origin = "https://alternate:8443";
        registrations.GetForAppUserAsync(UserId, Arg.Any<CancellationToken>()).Returns(Registration(origin));
        _sdk.GetStatusAsync(PolledRequestId, origin, "token-b", Arg.Any<CancellationToken>())
            .Returns(RequestStatusResult.Fail("provider status", code));

        var result = await TrustedClient(registrations).GetStatusAsync(
            PolledRequestId, UserId, binding: new(origin, "challenge-1"));

        result.IsExpired.Should().Be(terminal);
        result.IsResolved.Should().BeFalse();
        result.SelectedOption.Should().BeNull();
    }

    private OhppClaimsParticipationClient TrustedClient(IInsuranceRegistrationStore registrations) =>
        new(_sdk, registrations, ResolverUrl, AccessToken, "insurance-claims.demo.test",
            new TrustedResolverOrigins(new[] { "https://resolver:8443", "https://alternate:8443" }));

    private static RegistrationResponse Registration(string resolverBaseUrl) => new()
    {
        ChallengeId = "challenge-1",
        ResolverBaseUrl = resolverBaseUrl,
        UserId = "resolver-user-b",
        AccessToken = "token-b",
        RegistrationId = "registration-b",
        CreatedAt = new DateTimeOffset(2026, 7, 31, 12, 0, 0, TimeSpan.Zero)
    };

    private static InsuranceClaim TrustedClaim() => new()
    {
        Id = "claim-1",
        UserId = UserId,
        PolicyId = "policy-1",
        ClaimNumber = "CLM-1",
        ClaimantName = "Demo User",
        IncidentDate = new DateOnly(2026, 7, 30),
        IncidentAt = new DateTimeOffset(2026, 7, 30, 12, 0, 0, TimeSpan.Zero),
        Description = "Water damage",
        EstimatedAmount = 100,
        Status = ClaimStatus.Submitted,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow
    };

    private static AttestationEnvelope CreateAttestation(
        string requestId,
        string? selectedOption,
        IReadOnlyList<string>? selectedOptions = null,
        string? value = null)
    {
        var issuedAt = new DateTimeOffset(2026, 7, 31, 12, 0, 0, TimeSpan.Zero);
        return new AttestationEnvelope
        {
            InnerAttestation = new ParticipationAttestation
            {
                Id = "attestation-1",
                RequestId = requestId,
                Version = "1.0",
                Decision = new DecisionInfo
                {
                    SelectedOption = selectedOption,
                    SelectedOptions = selectedOptions,
                    Value = value,
                    Timestamp = issuedAt
                },
                Resolution = new ResolutionInfo
                {
                    Method = ResolutionMethod.Direct,
                    Endpoint = new EndpointInfo { Type = "browser", Id = "device-1" }
                },
                Signature = new SignatureInfo
                {
                    Algorithm = SignatureAlgorithm.ES256,
                    Value = "inner-signature",
                    KeyId = "device-key"
                },
                IssuedAt = issuedAt
            },
            OuterSignature = new SignatureInfo
            {
                Algorithm = SignatureAlgorithm.ES256,
                Value = "outer-signature",
                KeyId = "resolver-key"
            },
            IssuedAt = issuedAt
        };
    }
}
