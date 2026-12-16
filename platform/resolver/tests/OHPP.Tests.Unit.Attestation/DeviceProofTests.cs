using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NSubstitute;
using OHPP.Domain.Attestation;
using OHPP.Domain.Auth;
using OHPP.Domain.Participation;
using OHPP.Domain.Shared;
using OHPP.Infrastructure.DotNet.Cryptography;
using OHPP.Infrastructure.Protocol.Local;
using OHPP.Protocol.Models;
using OHPP.Protocol.Serialisation;
using OHPP.Services.Attestation;
using Xunit;

namespace OHPP.Tests.Unit.Attestation;

public sealed class DeviceProofTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 7, 27, 12, 0, 0, TimeSpan.Zero);
    private readonly ECDsa _deviceKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly ECDsa _resolverKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly IDeviceTokenRepository _devices = Substitute.For<IDeviceTokenRepository>();
    private readonly IPendingRequestRepository _requests = Substitute.For<IPendingRequestRepository>();
    private readonly IKeyStore _keys = Substitute.For<IKeyStore>();
    private readonly Device _device;
    private readonly PendingRequest _request;
    private readonly AttestationProcessingService _service;

    public DeviceProofTests()
    {
        _device = new Device
        {
            Id = Guid.NewGuid(), UserId = Guid.NewGuid(), Name = "Test device", DeviceType = "mobile",
            DeviceToken = "test-token", IsActive = true, DeviceIdentifier = "install-id", KeyAlgorithm = "ES256",
            PublicKey = _deviceKey.ExportSubjectPublicKeyInfoPem()
        };
        _request = new PendingRequest
        {
            Id = Guid.NewGuid(), UserId = _device.UserId, AppRegistrationId = Guid.NewGuid(), Status = "Pending",
            Type = "Multiselect", CreatedAt = Now.AddMinutes(-1), ExpiresAt = Now.AddMinutes(1),
            AppId = "pizza.test", ActionSummary = "Choose toppings",
            RequestPayload = """{"options":[{"key":"a"},{"key":"b"},{"key":"custom","freeText":true}]}"""
        };

        _devices.GetByIdAsync(_device.Id, Arg.Any<CancellationToken>()).Returns(_device);
        _requests.GetByIdAsync(_request.Id, Arg.Any<CancellationToken>()).Returns(_request);
        _requests.TryCompleteAsync(Arg.Any<ParticipationRecord>(), null, Now, Arg.Any<CancellationToken>())
            .Returns(true);
        _keys.GetActiveKeyAsync(Arg.Any<CancellationToken>()).Returns(new SigningKey
        {
            KeyId = "resolver-key", Algorithm = "ES256", IsActive = true,
            PublicKeyPem = _resolverKey.ExportSubjectPublicKeyInfoPem(),
            PrivateKeyPem = "encrypted-key"
        });
        var encryptor = Substitute.For<IKeyEncryptor>();
        encryptor.Decrypt("encrypted-key").Returns(_resolverKey.ExportECPrivateKeyPem());
        var clock = Substitute.For<IClock>();
        clock.UtcNow.Returns(Now);
        _service = new AttestationProcessingService(_devices, _requests, new Es256SignatureVerifier(),
            new CounterSigningService(_keys, new Es256Signer(), encryptor, clock), clock);
    }

    [Theory]
    [InlineData("Select", "selectedOption", "\"a\"")]
    [InlineData("Multiselect", "selectedOptions", """["b","a"]""")]
    [InlineData("Text", "value", "\"Jalapeño 🌶\"")]
    [InlineData("Select", "value", "\"Jalapeño 🌶\"")]
    public async Task DeviceProof_PreservesExactSignedBytesAndExplicitDecision(
        string type, string decisionField, string decisionValue)
    {
        _request.Type = type;
        var payload = CreatePayload();
        var decision = new JsonObject { [decisionField] = JsonNode.Parse(decisionValue), ["timestamp"] = Now };
        payload["decision"] = decision;
        var json = " \n" + payload.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        }) + "\n";
        var result = await SubmitAsync(json);

        Assert.True(result.IsSuccess);
        var envelope = OhppJsonSerialiser.Deserialise<AttestationEnvelope>(result.Value!)!;
        var proof = Assert.IsType<DeviceAttestation>(envelope.DeviceAttestation);
        Assert.Equal("resolver-key", proof.OuterSignature.KeyId);
        Assert.Equal(proof.OuterSignature.KeyId, envelope.OuterSignature.KeyId);
        Assert.Equal(OHPP.Protocol.SignatureAlgorithm.ES256, proof.OuterSignature.Algorithm);

        var proofBytes = Decode(proof.SignedInner);
        Assert.True(Verify(_resolverKey, proofBytes, proof.OuterSignature.Value));
        Assert.True(Verify(_resolverKey, Encoding.UTF8.GetBytes(
            OhppJsonSerialiser.SerialiseCanonical(envelope.InnerAttestation)), envelope.OuterSignature.Value));

        using var signedInner = JsonDocument.Parse(proofBytes);
        var inner = signedInner.RootElement;
        var signedPayload = Decode(inner.GetProperty("payload").GetString()!);
        Assert.True(signedPayload.AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(json)));
        var signature = inner.GetProperty("signature").Deserialize<SignatureInfo>(OhppJsonSerialiser.GetOptions())!;
        var jwk = inner.GetProperty("publicKeyJwk").Deserialize<Jwk>(OhppJsonSerialiser.GetOptions())!;
        Assert.Equal(_device.Id.ToString(), signature.KeyId);
        Assert.Equal(OHPP.Protocol.SignatureAlgorithm.ES256, signature.Algorithm);
        Assert.Equal((signature.KeyId, "EC", "P-256", "sig", "ES256"), (jwk.Kid, jwk.Kty, jwk.Crv, jwk.Use, jwk.Alg));
        using var enrolledKey = ECDsa.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = Decode(jwk.X, 32), Y = Decode(jwk.Y!, 32) }
        });
        Assert.True(Verify(enrolledKey, signedPayload, signature.Value));

        var projection = envelope.InnerAttestation;
        Assert.Equal(payload["id"]!.GetValue<string>(), projection.Id);
        Assert.Equal(_request.Id.ToString(), projection.RequestId);
        Assert.Equal("1.0", projection.Version);
        Assert.Equal(Now, projection.IssuedAt);
        Assert.Equal(Now, projection.Decision.Timestamp);
        Assert.Equal(OHPP.Protocol.ResolutionMethod.Direct, projection.Resolution.Method);
        Assert.Equal(("device", signature.KeyId), (projection.Resolution.Endpoint.Type, projection.Resolution.Endpoint.Id));
        Assert.Equal(signature.KeyId, projection.Signature.KeyId);
        Assert.Equal(signature.Algorithm, projection.Signature.Algorithm);
        Assert.True(signature.Value == projection.Signature.Value);
        using var typedProjection = JsonDocument.Parse(OhppJsonSerialiser.Serialise(projection.Decision));
        AssertDecision(typedProjection.RootElement, decisionField, decisionValue);

        var completeCall = Assert.Single(_requests.ReceivedCalls(),
            call => call.GetMethodInfo().Name == nameof(IPendingRequestRepository.TryCompleteAsync));
        var record = completeCall.GetArguments()[0] as ParticipationRecord;
        Assert.Null(completeCall.GetArguments()[1]);
        Assert.Equal(Now, completeCall.GetArguments()[2]);
        Assert.True(record!.AttestationPayload == result.Value);
        using var decisionPayload = JsonDocument.Parse(record.DecisionPayload!);
        AssertDecision(decisionPayload.RootElement, decisionField, decisionValue);
    }

    [Theory]
    [InlineData("id")]
    [InlineData("request")]
    [InlineData("version")]
    [InlineData("method")]
    [InlineData("missing method")]
    [InlineData("endpoint id")]
    [InlineData("endpoint type")]
    [InlineData("before creation")]
    [InlineData("after expiry")]
    [InlineData("future")]
    [InlineData("missing timestamp")]
    [InlineData("different issued-at")]
    [InlineData("non-UTC")]
    [InlineData("unknown option")]
    [InlineData("null answer")]
    [InlineData("mixed answer")]
    [InlineData("malformed decision")]
    [InlineData("duplicate field")]
    [InlineData("elsewhere enrolled")]
    [InlineData("inactive")]
    [InlineData("wrong enrollment algorithm")]
    [InlineData("padded signature")]
    [InlineData("DER signature")]
    [InlineData("altered payload")]
    public async Task DeviceProof_InvalidSubmissionDoesNotResolve(string invalid)
    {
        var payload = CreatePayload();
        var decision = payload["decision"]!;
        var resolution = payload["resolution"]!;
        switch (invalid)
        {
            case "id": payload["id"] = "not-an-id"; break;
            case "request": payload["requestId"] = Guid.NewGuid().ToString(); break;
            case "version": payload["version"] = "2.0"; break;
            case "method": resolution["method"] = "delegated"; break;
            case "missing method": resolution.AsObject().Remove("method"); break;
            case "endpoint id": resolution["endpoint"]!["id"] = _device.DeviceIdentifier; break;
            case "endpoint type": resolution["endpoint"]!["type"] = "browser"; break;
            case "before creation": SetTimes(_request.CreatedAt.AddTicks(-1)); break;
            case "after expiry":
                _request.ExpiresAt = Now.AddSeconds(1);
                SetTimes(Now.AddSeconds(2));
                break;
            case "future": SetTimes(Now.AddSeconds(45)); break;
            case "missing timestamp": decision.AsObject().Remove("timestamp"); break;
            case "different issued-at": payload["issuedAt"] = Now.AddTicks(-1); break;
            case "non-UTC":
                payload["issuedAt"] = Now.ToOffset(TimeSpan.FromHours(1));
                decision["timestamp"] = Now.ToOffset(TimeSpan.FromHours(1));
                break;
            case "unknown option": decision["selectedOptions"] = new JsonArray("a", "unknown"); break;
            case "null answer": decision["selectedOptions"] = null; break;
            case "mixed answer": decision["value"] = "extra value"; break;
            case "malformed decision": payload["decision"] = "a"; break;
            case "elsewhere enrolled": _device.UserId = Guid.NewGuid(); break;
            case "inactive": _device.IsActive = false; break;
            case "wrong enrollment algorithm": _device.KeyAlgorithm = "EdDSA"; break;
        }

        var json = payload.ToJsonString();
        if (invalid == "duplicate field")
            json = json.Insert(json.Length - 1, ""","decision":"a" """);
        var signature = Sign(json, invalid == "DER signature"
            ? DSASignatureFormat.Rfc3279DerSequence : DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        if (invalid == "padded signature")
            signature += "==";
        if (invalid == "altered payload")
            json += " ";

        var result = await SubmitAsync(json, signature);

        Assert.True(result.IsFailure);
        Assert.Empty(_keys.ReceivedCalls());
        Assert.DoesNotContain(_requests.ReceivedCalls(), call =>
            call.GetMethodInfo().Name == nameof(IPendingRequestRepository.TryCompleteAsync));

        void SetTimes(DateTimeOffset instant)
        {
            decision["timestamp"] = instant;
            payload["issuedAt"] = instant;
        }
    }

    [Fact]
    public async Task LegacySubmission_BindsPendingIdWithoutDeviceProof()
    {
        const string json = """{"requestId":"opaque-legacy-id","decision":"a","method":"Direct"}""";
        var result = await SubmitAsync(json);

        Assert.True(result.IsSuccess);
        var envelope = OhppJsonSerialiser.Deserialise<AttestationEnvelope>(result.Value!)!;
        Assert.Equal(_request.Id.ToString(), envelope.InnerAttestation.RequestId);
        Assert.Equal("a", envelope.InnerAttestation.Decision.SelectedOption);
        Assert.Null(envelope.DeviceAttestation);
    }

    [Theory]
    [InlineData("enrolled", true)]
    [InlineData("cli", true)]
    [InlineData("no binding", false)]
    [InlineData("other device", false)]
    [InlineData("changed key", false)]
    [InlineData("changed type", false)]
    [InlineData("legacy projection", false)]
    public async Task RequiredDevice_OnlyStructuredProofFromThePinnedEnrollmentResolves(string scenario, bool accepted)
    {
        // Before type snapshots, only iOS enrollments could be pinned.
        _device.DeviceType = scenario is "changed type" or "cli" ? "cli" : "ios";
        var pinned = new PendingRequest
        {
            Id = _request.Id, UserId = _request.UserId, AppRegistrationId = _request.AppRegistrationId,
            Status = _request.Status, Type = _request.Type, CreatedAt = _request.CreatedAt, ExpiresAt = _request.ExpiresAt,
            AppId = _request.AppId, ActionSummary = _request.ActionSummary, RequestPayload = _request.RequestPayload,
            RequiresDevice = true,
            RequiredDeviceType = scenario == "cli" ? "cli" : null,
            RequiredDeviceId = scenario switch { "no binding" => null, "other device" => Guid.NewGuid(), _ => _device.Id },
            RequiredDevicePublicKey = scenario switch { "no binding" => null, "changed key" => "previous-key", _ => _device.PublicKey }
        };
        _requests.GetByIdAsync(_request.Id, Arg.Any<CancellationToken>()).Returns(pinned);
        var json = scenario == "legacy projection"
            ? """{"requestId":"opaque-legacy-id","decision":"a","method":"Direct"}"""
            : CreatePayload().ToJsonString();

        var result = await SubmitAsync(json);

        Assert.Equal(accepted, result.IsSuccess);
        await _requests.ReceivedWithAnyArgs(accepted ? 1 : 0).TryCompleteAsync(default!, default, default, default);
    }

    private JsonObject CreatePayload() => new()
    {
        ["id"] = Guid.NewGuid().ToString(),
        ["requestId"] = _request.Id.ToString(),
        ["version"] = "1.0",
        ["decision"] = new JsonObject { ["selectedOptions"] = new JsonArray("a", "b"), ["timestamp"] = Now },
        ["resolution"] = new JsonObject
        {
            ["method"] = "direct",
            ["endpoint"] = new JsonObject { ["type"] = "device", ["id"] = _device.Id.ToString() }
        },
        ["issuedAt"] = Now
    };

    private Task<Result<string>> SubmitAsync(string json, string? signature = null) =>
        _service.ProcessDeviceAttestationAsync(_device.Id, _request.UserId, _request.Id.ToString("N"),
            json, signature ?? Sign(json));

    private string Sign(string json, DSASignatureFormat format = DSASignatureFormat.IeeeP1363FixedFieldConcatenation) =>
        Encode(_deviceKey.SignData(Encoding.UTF8.GetBytes(json), HashAlgorithmName.SHA256, format));

    private static bool Verify(ECDsa key, byte[] payload, string signature) =>
        key.VerifyData(payload, Decode(signature, 64), HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

    private static byte[] Decode(string encoded, int? length = null)
    {
        var base64 = encoded.Replace('-', '+').Replace('_', '/');
        var bytes = Convert.FromBase64String(base64.PadRight((base64.Length + 3) / 4 * 4, '='));
        Assert.True(Encode(bytes) == encoded);
        if (length is int expected)
            Assert.Equal(expected, bytes.Length);
        return bytes;
    }

    private static string Encode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static void AssertDecision(JsonElement actual, string field, string json)
    {
        using var expected = JsonDocument.Parse(json);
        Assert.Equal(JsonSerializer.Serialize(expected.RootElement), JsonSerializer.Serialize(actual.GetProperty(field)));
    }

    public void Dispose()
    {
        _deviceKey.Dispose();
        _resolverKey.Dispose();
    }
}
