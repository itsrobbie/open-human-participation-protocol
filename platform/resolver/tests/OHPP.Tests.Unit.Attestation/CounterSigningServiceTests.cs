using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using OHPP.Domain.Attestation;
using OHPP.Domain.Shared;
using OHPP.Protocol.Models;
using OHPP.Protocol.Serialisation;
using OHPP.Infrastructure.Protocol.Local;
using Xunit;

namespace OHPP.Tests.Unit.Attestation;

public class CounterSigningServiceTests
{
    private readonly IKeyStore _keyStore = Substitute.For<IKeyStore>();
    private readonly ISigner _signer = Substitute.For<ISigner>();
    private readonly IKeyEncryptor _keyEncryptor = Substitute.For<IKeyEncryptor>();
    private readonly IClock _clock = Substitute.For<IClock>();
    private readonly CounterSigningService _sut;

    private static readonly DateTimeOffset Now = new(2026, 7, 27, 12, 0, 0, TimeSpan.Zero);

    public CounterSigningServiceTests()
    {
        _clock.UtcNow.Returns(Now);
        _sut = new CounterSigningService(_keyStore, _signer, _keyEncryptor, _clock);
    }

    [Fact]
    public async Task CounterSign_ProducesValidEnvelope_WithInnerAndOuterSignature()
    {
        var activeKey = CreateActiveKey();
        var innerJson = "{\"requestId\":\"abc\",\"decision\":\"approve\"}";
        var deviceSignature = "device-sig-123";
        var deviceKeyId = "device-key-1";
        var resolverSignature = "resolver-sig-456";
        var decryptedPrivateKey = "decrypted-private-key-pem";

        _keyStore.GetActiveKeyAsync(Arg.Any<CancellationToken>()).Returns(activeKey);
        _keyEncryptor.Decrypt(activeKey.PrivateKeyPem).Returns(decryptedPrivateKey);
        _signer.Sign(Arg.Any<string>(), decryptedPrivateKey).Returns(resolverSignature);

        var result = await _sut.CounterSignAsync(innerJson, deviceSignature, deviceKeyId);

        result.IsSuccess.Should().BeTrue();

        var envelope = OhppJsonSerialiser.Deserialise<AttestationEnvelope>(result.Value!);
        envelope.Should().NotBeNull();
        envelope!.InnerAttestation.RequestId.Should().Be("abc");
        envelope.InnerAttestation.Decision.SelectedOption.Should().Be("approve");
        envelope.InnerAttestation.Signature.Value.Should().Be(deviceSignature);
        envelope.InnerAttestation.Signature.KeyId.Should().Be(deviceKeyId);
        envelope.OuterSignature.Value.Should().Be(resolverSignature);
        envelope.OuterSignature.KeyId.Should().Be(activeKey.KeyId);
    }

    [Fact]
    public async Task CounterSign_UsesActiveResolverKey()
    {
        var activeKey = CreateActiveKey();
        var innerJson = "{\"decision\":\"approve\"}";
        var decryptedPrivateKey = "decrypted-key";

        _keyStore.GetActiveKeyAsync(Arg.Any<CancellationToken>()).Returns(activeKey);
        _keyEncryptor.Decrypt(activeKey.PrivateKeyPem).Returns(decryptedPrivateKey);
        _signer.Sign(Arg.Any<string>(), decryptedPrivateKey).Returns("sig");

        await _sut.CounterSignAsync(innerJson, "dev-sig", "dev-key");

        await _keyStore.Received(1).GetActiveKeyAsync(Arg.Any<CancellationToken>());
        _keyEncryptor.Received(1).Decrypt(activeKey.PrivateKeyPem);
    }

    [Fact]
    public async Task CounterSign_NoActiveKey_ReturnsError()
    {
        _keyStore.GetActiveKeyAsync(Arg.Any<CancellationToken>()).Returns((SigningKey?)null);

        var result = await _sut.CounterSignAsync("{}", "dev-sig", "dev-key");

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("SERVICE_UNAVAILABLE");
    }

    [Fact]
    public async Task CounterSign_InnerSignaturePreservedInEnvelope()
    {
        var activeKey = CreateActiveKey();
        var innerJson = "{\"requestId\":\"r1\",\"decision\":\"deny\"}";
        var deviceSignature = "original-device-signature";
        var deviceKeyId = "device-key-abc";

        _keyStore.GetActiveKeyAsync(Arg.Any<CancellationToken>()).Returns(activeKey);
        _keyEncryptor.Decrypt(activeKey.PrivateKeyPem).Returns("pk");
        _signer.Sign(Arg.Any<string>(), "pk").Returns("resolver-sig");

        var result = await _sut.CounterSignAsync(innerJson, deviceSignature, deviceKeyId);

        result.IsSuccess.Should().BeTrue();

        var envelope = OhppJsonSerialiser.Deserialise<AttestationEnvelope>(result.Value!);
        envelope.Should().NotBeNull();
        envelope!.InnerAttestation.Decision.SelectedOption.Should().Be("deny");
        envelope.InnerAttestation.Signature.Value.Should().Be(deviceSignature);
        envelope.InnerAttestation.Signature.KeyId.Should().Be(deviceKeyId);
    }

    private static SigningKey CreateActiveKey() => new()
    {
        KeyId = "resolver-key-1",
        Algorithm = "ES256",
        PublicKeyPem = "-----BEGIN PUBLIC KEY-----\nMIIBIjAN...\n-----END PUBLIC KEY-----",
        PrivateKeyPem = "encrypted-private-key-data",
        IsActive = true,
        CreatedAt = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)
    };
}
// --- Legacy direct admission (CounterSignAsync) ---
// Stage 1: written before the provider-only methods existed. These pin the
// legacy boundary: only genuine direct (or absent-method / Portal
// "WebApproval") client payloads may be counter-signed by this entry point.

public sealed class CounterSigningLegacyTests
{
    private readonly IKeyStore _keyStore = Substitute.For<IKeyStore>();
    private readonly ISigner _signer = Substitute.For<ISigner>();
    private readonly IKeyEncryptor _keyEncryptor = Substitute.For<IKeyEncryptor>();
    private readonly IClock _clock = Substitute.For<IClock>();
    private readonly CounterSigningService _sut;

    private static readonly DateTimeOffset Now = new(2026, 7, 27, 12, 0, 0, TimeSpan.Zero);
    private static readonly SigningKey ActiveKey = new()
    {
        KeyId = "resolver-key-1",
        Algorithm = "ES256",
        PublicKeyPem = "public-pem",
        PrivateKeyPem = "encrypted-private",
        IsActive = true,
        CreatedAt = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)
    };

    public CounterSigningLegacyTests()
    {
        _clock.UtcNow.Returns(Now);
        _keyStore.GetActiveKeyAsync(Arg.Any<CancellationToken>()).Returns(ActiveKey);
        _keyEncryptor.Decrypt("encrypted-private").Returns("decrypted-private");
        _signer.Sign(Arg.Any<string>(), "decrypted-private").Returns("resolver-sig");
        _sut = new CounterSigningService(_keyStore, _signer, _keyEncryptor, _clock);
    }

    [Fact]
    public async Task Legacy_DirectMethod_SignsAsDirect()
    {
        var result = await _sut.CounterSignAsync(
            """{"requestId":"r1","decision":"approve","method":"Direct"}""", "dev-sig", "dev-1");

        result.IsSuccess.Should().BeTrue();
        var envelope = OhppJsonSerialiser.Deserialise<AttestationEnvelope>(result.Value!)!;
        envelope.InnerAttestation.Resolution.Method.Should().Be(OHPP.Protocol.ResolutionMethod.Direct);
        envelope.InnerAttestation.Resolution.AutoApproveRule.Should().BeNull();
        envelope.InnerAttestation.Resolution.DelegatedTo.Should().BeNull();
        envelope.InnerAttestation.Resolution.DelegatedAttestation.Should().BeNull();
    }

    [Fact]
    public async Task Legacy_AbsentMethod_SignsAsDirect()
    {
        var result = await _sut.CounterSignAsync(
            """{"requestId":"r1","decision":"approve"}""", "dev-sig", "dev-1");

        result.IsSuccess.Should().BeTrue();
        var envelope = OhppJsonSerialiser.Deserialise<AttestationEnvelope>(result.Value!)!;
        envelope.InnerAttestation.Resolution.Method.Should().Be(OHPP.Protocol.ResolutionMethod.Direct);
    }

    [Fact]
    public async Task Legacy_WebApprovalMethod_SignsAsDirectBrowser()
    {
        var result = await _sut.CounterSignAsync(
            """{"requestId":"r1","decision":"approve","method":"WebApproval"}""",
            "identity-provider-authenticated", "web:user-1");

        result.IsSuccess.Should().BeTrue();
        var envelope = OhppJsonSerialiser.Deserialise<AttestationEnvelope>(result.Value!)!;
        envelope.InnerAttestation.Resolution.Method.Should().Be(OHPP.Protocol.ResolutionMethod.Direct);
        envelope.InnerAttestation.Resolution.Endpoint.Type.Should().Be("browser");
        envelope.InnerAttestation.Resolution.Endpoint.Id.Should().Be("web:user-1");
    }

    [Theory]
    [InlineData("AutoApproved")]
    [InlineData("auto-approved")]
    [InlineData("autoApproved")]
    [InlineData("Delegated")]
    [InlineData("delegated")]
    [InlineData("direct")]
    [InlineData("bogus")]
    public async Task Legacy_ClientNonDirectOrUnknownMethod_IsRejected(string method)
    {
        var json = $$"""{"requestId":"r1","decision":"approve","method":"{{method}}","delegatedTo":"delegate-1"}""";
        var result = await _sut.CounterSignAsync(json, "dev-sig", "dev-1");

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("VALIDATION_ERROR");
    }

    [Theory]
    [InlineData("""{"requestId":"r1","decision":"approve","method":"Direct","autoApproveRule":"client-rule"}""")]
    [InlineData("""{"requestId":"r1","decision":"approve","method":"Direct","delegatedTo":"delegate-1"}""")]
    [InlineData("""{"requestId":"r1","decision":"approve","method":"Direct","delegatedAttestation":{"id":"x"}}""")]
    [InlineData("""{"requestId":"r1","decision":"approve","method":"Direct","delegatedSignature":{"algorithm":"ES256","value":"x","keyId":"k"}}""")]
    [InlineData("""{"requestId":"r1","decision":"approve","delegatedTo":"delegate-1"}""")]
    [InlineData("""{"requestId":"r1","decision":"approve","method":"WebApproval","delegatedTo":"delegate-1"}""")]
    public async Task Legacy_DirectWithStrayRuleOrDelegationData_IsRejected(string json)
    {
        var result = await _sut.CounterSignAsync(json, "dev-sig", "dev-1");

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("VALIDATION_ERROR");
    }

    [Fact]
    public async Task Legacy_BlankOrMissingDeviceKeyId_ForDirect_IsRejected()
    {
        var result = await _sut.CounterSignAsync(
            """{"requestId":"r1","decision":"approve","method":"Direct"}""", "dev-sig", "  ");

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("VALIDATION_ERROR");
    }
}
