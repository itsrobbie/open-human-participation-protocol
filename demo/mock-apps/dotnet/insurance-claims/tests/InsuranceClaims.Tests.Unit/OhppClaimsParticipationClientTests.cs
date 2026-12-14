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
