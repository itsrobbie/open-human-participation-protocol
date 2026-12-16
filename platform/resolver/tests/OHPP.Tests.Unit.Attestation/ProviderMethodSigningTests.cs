using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using NSubstitute;
using OHPP.Domain.Attestation;
using OHPP.Domain.Shared;
using OHPP.Infrastructure.DotNet.Cryptography;
using OHPP.Infrastructure.Protocol.Local;
using OHPP.Protocol;
using OHPP.Protocol.Models;
using OHPP.Protocol.Serialisation;
using Xunit;

namespace OHPP.Tests.Unit.Attestation;

/// <summary>
/// Provider-only signing methods. These are invoked by trusted provider
/// server code after authorization; no client payload reaches them.
/// Tests use a real ES256 key and the real signer so canonical-byte
/// verification mirrors what a requester does.
/// </summary>
public sealed class ProviderMethodSigningTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 7, 27, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset DecisionTime = new(2026, 7, 27, 11, 0, 0, TimeSpan.Zero);

    private readonly ECDsa _resolverKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly IKeyStore _keyStore = Substitute.For<IKeyStore>();
    private readonly IKeyEncryptor _keyEncryptor = Substitute.For<IKeyEncryptor>();
    private readonly IClock _clock = Substitute.For<IClock>();
    private readonly CounterSigningService _sut;
    private readonly SigningKey _activeKey = new()
    {
        KeyId = "resolver-key-1",
        Algorithm = "ES256",
        PublicKeyPem = "public-pem",
        PrivateKeyPem = "encrypted-private",
        IsActive = true,
        CreatedAt = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)
    };

    public ProviderMethodSigningTests()
    {
        _clock.UtcNow.Returns(Now);
        _keyEncryptor.Decrypt("encrypted-private").Returns(_resolverKey.ExportECPrivateKeyPem());
        _sut = new CounterSigningService(_keyStore, new Es256Signer(), _keyEncryptor, _clock);
    }

    public void Dispose() => _resolverKey.Dispose();

    private static DecisionInfo Decision() => new()
    {
        SelectedOption = "approve",
        Timestamp = DecisionTime
    };

    [Fact]
    public async Task SignRule_ProducesAutoApprovedEnvelopeWithRuleEndpoint()
    {
        _keyStore.GetActiveKeyAsync(Arg.Any<CancellationToken>()).Returns(_activeKey);
        var ruleId = Guid.NewGuid();

        var result = await _sut.SignRuleAsync(Guid.NewGuid(), Decision(), ruleId, "orders under $50");

        result.IsSuccess.Should().BeTrue();
        var envelope = OhppJsonSerialiser.Deserialise<AttestationEnvelope>(result.Value!)!;
        envelope.InnerAttestation.Resolution.Method.Should().Be(ResolutionMethod.AutoApproved);
        envelope.InnerAttestation.Resolution.AutoApproveRule.Should().Be("orders under $50");
        envelope.InnerAttestation.Resolution.Endpoint.Type.Should().Be("rule");
        envelope.InnerAttestation.Resolution.Endpoint.Id.Should().Be(ruleId.ToString());
        envelope.InnerAttestation.Resolution.DelegatedTo.Should().BeNull();
        envelope.InnerAttestation.Resolution.DelegatedAttestation.Should().BeNull();
        envelope.InnerAttestation.Resolution.DelegatedSignature.Should().BeNull();
        envelope.InnerAttestation.Decision.SelectedOption.Should().Be("approve");
        envelope.InnerAttestation.Decision.Timestamp.Should().Be(DecisionTime);
        VerifyEs256(envelope.InnerAttestation, envelope.OuterSignature.Value);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public async Task SignRule_BlankRuleDescription_IsRejected(string? ruleDescription)
    {
        _keyStore.GetActiveKeyAsync(Arg.Any<CancellationToken>()).Returns(_activeKey);

        var result = await _sut.SignRuleAsync(Guid.NewGuid(), Decision(), Guid.NewGuid(), ruleDescription!);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("VALIDATION_ERROR");
    }

    [Fact]
    public async Task SignRule_EmptyRuleId_IsRejected()
    {
        _keyStore.GetActiveKeyAsync(Arg.Any<CancellationToken>()).Returns(_activeKey);

        var result = await _sut.SignRuleAsync(Guid.NewGuid(), Decision(), Guid.Empty, "rule");

        result.IsFailure.Should().BeTrue();
    }

    [Fact]
    public async Task SignRule_NoActiveKey_ReturnsServiceUnavailable()
    {
        _keyStore.GetActiveKeyAsync(Arg.Any<CancellationToken>()).Returns((SigningKey?)null);

        var result = await _sut.SignRuleAsync(Guid.NewGuid(), Decision(), Guid.NewGuid(), "rule");

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("SERVICE_UNAVAILABLE");
    }

    [Fact]
    public async Task SignDelegated_ProducesDelegatedEnvelopeWithNestedProof()
    {
        _keyStore.GetActiveKeyAsync(Arg.Any<CancellationToken>()).Returns(_activeKey);
        var requestId = Guid.NewGuid();
        var delegateId = Guid.NewGuid();

        var result = await _sut.SignDelegatedAsync(requestId, Decision(), delegateId);

        result.IsSuccess.Should().BeTrue();
        var envelope = OhppJsonSerialiser.Deserialise<AttestationEnvelope>(result.Value!)!;
        var resolution = envelope.InnerAttestation.Resolution;
        resolution.Method.Should().Be(ResolutionMethod.Delegated);
        resolution.Endpoint.Type.Should().Be("browser");
        resolution.Endpoint.Id.Should().Be("web:" + delegateId);
        resolution.DelegatedTo.Should().Be(delegateId.ToString());
        resolution.AutoApproveRule.Should().BeNull();
        resolution.DelegatedAttestation.Should().NotBeNull();
        resolution.DelegatedSignature.Should().NotBeNull();

        var nested = resolution.DelegatedAttestation!;
        nested.Resolution.Method.Should().Be(ResolutionMethod.Direct);
        nested.Resolution.Endpoint.Type.Should().Be("browser");
        nested.Resolution.Endpoint.Id.Should().Be("web:" + delegateId);
        nested.RequestId.Should().Be(requestId.ToString());
        nested.Version.Should().Be(envelope.InnerAttestation.Version);
        nested.Decision.SelectedOption.Should().Be(envelope.InnerAttestation.Decision.SelectedOption);
        nested.Decision.Timestamp.Should().Be(envelope.InnerAttestation.Decision.Timestamp);
        nested.Resolution.AutoApproveRule.Should().BeNull();
        nested.Resolution.DelegatedTo.Should().BeNull();
        nested.Resolution.DelegatedAttestation.Should().BeNull();
        nested.Resolution.DelegatedSignature.Should().BeNull();

        // Detached signature: same provider key/algorithm, over the nested
        // attestation's canonical bytes exactly as for the inner signature.
        resolution.DelegatedSignature!.Algorithm.Should().Be(SignatureAlgorithm.ES256);
        resolution.DelegatedSignature.KeyId.Should().Be(envelope.OuterSignature.KeyId);
        VerifyEs256(nested, resolution.DelegatedSignature.Value);
        VerifyEs256(envelope.InnerAttestation, envelope.OuterSignature.Value);
    }

    [Fact]
    public async Task SignDelegated_EmptyDelegate_IsRejected()
    {
        _keyStore.GetActiveKeyAsync(Arg.Any<CancellationToken>()).Returns(_activeKey);

        var result = await _sut.SignDelegatedAsync(Guid.NewGuid(), Decision(), Guid.Empty);

        result.IsFailure.Should().BeTrue();
    }

    [Fact]
    public async Task SignDelegated_NoActiveKey_ReturnsServiceUnavailable()
    {
        _keyStore.GetActiveKeyAsync(Arg.Any<CancellationToken>()).Returns((SigningKey?)null);

        var result = await _sut.SignDelegatedAsync(Guid.NewGuid(), Decision(), Guid.NewGuid());

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("SERVICE_UNAVAILABLE");
    }

    private void VerifyEs256(ParticipationAttestation attestation, string signatureBase64Url)
    {
        var canonical = OhppJsonSerialiser.SerialiseCanonical(attestation);
        var signatureBytes = DecodeBase64Url(signatureBase64Url);
        signatureBytes.Should().HaveCount(64);
        _resolverKey.VerifyData(Encoding.UTF8.GetBytes(canonical), signatureBytes,
            HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)
            .Should().BeTrue();
    }

    private static byte[] DecodeBase64Url(string value)
    {
        var padded = value.Replace('-', '+').Replace('_', '/');
        padded = padded.PadRight((padded.Length + 3) / 4 * 4, '=');
        return Convert.FromBase64String(padded);
    }
}
