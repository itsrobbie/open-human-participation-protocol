using Bank.Domain;
using Bank.Infrastructure;
using FluentAssertions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using OHPP.Protocol;
using OHPP.Protocol.Models;
using OHPP.Sdk;
using Xunit;

namespace Bank.Tests.Unit;

/// <summary>
/// Tests for OhppParticipationClient resilience.
/// These prove the bank handles SDK/network failures gracefully:
/// - Transient failures during initial request return null (not throw)
/// - Transient failures during status polling return PendingApproval (not Failed)
/// </summary>
public sealed class OhppParticipationClientTests
{
    private readonly IOhppRequesterClient _requesterClient = Substitute.For<IOhppRequesterClient>();
    private readonly OhppParticipationClient _client;
    private readonly OhppRegistration _registration = new()
    {
        ResolverUrl = "http://resolver.test",
        AccessToken = "test-token",
        UserId = "user-1"
    };

    public OhppParticipationClientTests()
    {
        _client = new OhppParticipationClient(_requesterClient, "bank.test");
    }

    // --- RequestParticipationAsync ---

    [Fact]
    public async Task RequestParticipation_SdkThrowsHttpException_ReturnsNull()
    {
        _requesterClient
            .SendRequestAsync(Arg.Any<ParticipationRequest>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Throws(new HttpRequestException("Connection refused"));

        var result = await _client.RequestParticipationAsync(
            _registration, "Transfer £50", "desc", 50m, "John");

        result.Should().BeNull();
    }

    [Fact]
    public async Task RequestParticipation_SdkReturnsFailure_ReturnsNull()
    {
        _requesterClient
            .SendRequestAsync(Arg.Any<ParticipationRequest>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ParticipationResult.Fail("Resolver error", 500));

        var result = await _client.RequestParticipationAsync(
            _registration, "Transfer £50", "desc", 50m, "John");

        result.Should().BeNull();
    }

    [Fact]
    public async Task RequestParticipation_SdkReturnsSuccess_ReturnsRequestId()
    {
        _requesterClient
            .SendRequestAsync(Arg.Any<ParticipationRequest>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ParticipationResult.Ok("req-abc"));

        var result = await _client.RequestParticipationAsync(
            _registration, "Transfer £50", "desc", 50m, "John");

        result.Should().Be("req-abc");
    }

    // --- CheckStatusAsync ---

    [Fact]
    public async Task CheckStatus_SdkThrowsHttpException_ReturnsPendingApproval()
    {
        _requesterClient
            .GetStatusAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Throws(new HttpRequestException("Connection timed out"));

        var result = await _client.CheckStatusAsync(_registration, "req-123");

        result.Status.Should().Be(TransferStatus.PendingApproval);
    }

    [Fact]
    public async Task CheckStatus_SdkReturnsFailure_ReturnsPendingApproval()
    {
        _requesterClient
            .GetStatusAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(RequestStatusResult.Fail("Network error", 500));

        var result = await _client.CheckStatusAsync(_registration, "req-123");

        result.Status.Should().Be(TransferStatus.PendingApproval);
    }

    [Theory]
    [InlineData(403)]
    [InlineData(404)]
    [InlineData(410)]
    public async Task Recovery_InaccessibleOrMissingRequestFails(int code)
    {
        _requesterClient.GetStatusAsync("req-123", _registration.ResolverUrl, _registration.AccessToken)
            .Returns(RequestStatusResult.Fail("Unavailable", code));

        (await _client.CheckStatusAsync(_registration, "req-123")).Status.Should().Be(TransferStatus.Failed);
    }

    [Theory]
    [InlineData("Could not discover Resolver metadata", TransferStatus.PendingApproval)]
    [InlineData("Key 'unknown' not found in Resolver JWKS", TransferStatus.Failed)]
    public async Task Recovery_DiscoveryOutageDiffersFromUnknownSigningKey(string error, TransferStatus expected)
    {
        var proof = CreateAttestation();
        _requesterClient.GetStatusAsync("req-123", _registration.ResolverUrl, _registration.AccessToken)
            .Returns(RequestStatusResult.Ok(RequestStatus.Resolved, proof));
        _requesterClient.VerifyDirectAttestationAsync(proof, "req-123", _registration.ResolverUrl)
            .Returns(VerificationResult.Invalid(error));

        (await _client.CheckStatusAsync(_registration, "req-123")).Status.Should().Be(expected);
    }

    [Fact]
    public async Task Recovery_TimeoutIsRetryableUnlessCallerCancelled()
    {
        _requesterClient.GetStatusAsync("req-123", _registration.ResolverUrl, _registration.AccessToken, Arg.Any<CancellationToken>())
            .Throws(new TaskCanceledException());

        (await _client.CheckStatusAsync(_registration, "req-123")).Status.Should().Be(TransferStatus.PendingApproval);
        await Assert.ThrowsAsync<TaskCanceledException>(() =>
            _client.CheckStatusAsync(_registration, "req-123", cancellationToken: new CancellationToken(true)));
    }

    [Fact]
    public async Task CheckStatus_Pending_ReturnsPendingApproval()
    {
        _requesterClient
            .GetStatusAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(RequestStatusResult.Ok(RequestStatus.Pending, null));

        var result = await _client.CheckStatusAsync(_registration, "req-123");

        result.Status.Should().Be(TransferStatus.PendingApproval);
    }

    [Fact]
    public async Task CheckStatus_Resolved_ReturnsCompleted()
    {
        var attestation = CreateAttestation();
        _requesterClient
            .GetStatusAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(RequestStatusResult.Ok(RequestStatus.Resolved, attestation, selectedOption: "approve"));
        _requesterClient
            .VerifyDirectAttestationAsync(attestation, "req-123", _registration.ResolverUrl, Arg.Any<CancellationToken>())
            .Returns(VerificationResult.Verified());

        var result = await _client.CheckStatusAsync(_registration, "req-123");

        result.Status.Should().Be(TransferStatus.Completed);
    }

    [Fact]
    public async Task CheckStatus_InvalidAttestation_ReturnsFailed()
    {
        var attestation = CreateAttestation();
        _requesterClient
            .GetStatusAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(RequestStatusResult.Ok(RequestStatus.Resolved, attestation, selectedOption: "approve"));
        _requesterClient
            .VerifyDirectAttestationAsync(attestation, "req-123", _registration.ResolverUrl, Arg.Any<CancellationToken>())
            .Returns(VerificationResult.Invalid("Outer signature verification failed"));

        var result = await _client.CheckStatusAsync(_registration, "req-123");

        result.Status.Should().Be(TransferStatus.Failed);
    }

    [Fact]
    public async Task CheckStatus_ResolvedWithUnofferedAnswer_ReturnsFailed()
    {
        var attestation = CreateAttestation("unexpected");
        _requesterClient
            .GetStatusAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(RequestStatusResult.Ok(RequestStatus.Resolved, attestation, selectedOption: "unexpected"));
        _requesterClient
            .VerifyDirectAttestationAsync(attestation, "req-123", _registration.ResolverUrl, Arg.Any<CancellationToken>())
            .Returns(VerificationResult.Verified());

        var result = await _client.CheckStatusAsync(_registration, "req-123");

        result.Status.Should().Be(TransferStatus.Failed);
    }

    [Fact]
    public async Task CheckStatus_Expired_ReturnsExpired()
    {
        _requesterClient
            .GetStatusAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(RequestStatusResult.Ok(RequestStatus.Expired, null));

        var result = await _client.CheckStatusAsync(_registration, "req-123");

        result.Status.Should().Be(TransferStatus.Expired);
    }

    [Fact]
    public async Task CheckStatus_Cancelled_ReturnsDenied()
    {
        _requesterClient
            .GetStatusAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(RequestStatusResult.Ok(RequestStatus.Cancelled, null));

        var result = await _client.CheckStatusAsync(_registration, "req-123");

        result.Status.Should().Be(TransferStatus.Denied);
    }

    [Fact]
    public async Task CheckStatus_SignedDenialOverridesProjectedApproval()
    {
        var proof = CreateAttestation("deny");
        _requesterClient.GetStatusAsync("req-123", _registration.ResolverUrl, _registration.AccessToken)
            .Returns(RequestStatusResult.Ok(RequestStatus.Resolved, proof, selectedOption: "approve"));
        _requesterClient.VerifyAttestationAsync(proof, _registration.ResolverUrl)
            .Returns(VerificationResult.Verified());
        _requesterClient.VerifyDirectAttestationAsync(proof, "req-123", _registration.ResolverUrl)
            .Returns(VerificationResult.Verified());

        (await _client.CheckStatusAsync(_registration, "req-123")).Status.Should().Be(TransferStatus.Denied);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CheckStatus_BindsVerificationToPolledIdEvenIfProofNamesAnother(bool device)
    {
        var proof = CreateAttestation();
        _requesterClient.GetStatusAsync("expected", _registration.ResolverUrl, _registration.AccessToken)
            .Returns(RequestStatusResult.Ok(RequestStatus.Resolved, proof, selectedOption: "approve"));
        var mismatch = VerificationResult.Invalid("Wrong request");
        _requesterClient.VerifyDirectAttestationAsync(proof, "expected", _registration.ResolverUrl).Returns(mismatch);
        _requesterClient.VerifyDirectDeviceAttestationAsync(proof, "expected", _registration.ResolverUrl).Returns(mismatch);

        var decision = await _client.CheckStatusAsync(_registration, "expected", device);
        decision.Status.Should().Be(TransferStatus.Failed);
        if (device)
            await _requesterClient.Received(1).VerifyDirectDeviceAttestationAsync(proof, "expected", _registration.ResolverUrl);
        else
            await _requesterClient.Received(1).VerifyDirectAttestationAsync(proof, "expected", _registration.ResolverUrl);
    }

    internal static AttestationEnvelope CreateAttestation(string option = "approve")
    {
        var issuedAt = new DateTimeOffset(2026, 7, 31, 12, 0, 0, TimeSpan.Zero);
        return new AttestationEnvelope
        {
            InnerAttestation = new ParticipationAttestation
            {
                Id = "attestation-1",
                RequestId = "req-123",
                Version = "1.0",
                Decision = new DecisionInfo
                {
                    SelectedOption = option,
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
