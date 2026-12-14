using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using OHPP.Protocol;
using OHPP.Protocol.Models;
using OHPP.Protocol.Serialisation;
using Xunit;

namespace OHPP.Sdk.Tests.Unit;

public sealed class DeviceAttestationTests
{
    private static readonly string ResolverBaseUrl = "https://resolver.test";
    private static readonly JsonSerializerOptions RelaxedOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver()
    };

    [Fact]
    public async Task VerifyAttestation_SharedVector_VerifiesBothLayers()
    {
        var (envelope, jwksJson) = LoadSharedVector();
        var client = CreateClient(jwksJson);

        var result = await client.VerifyAttestationAsync(envelope, ResolverBaseUrl);

        result.Valid.Should().BeTrue(result.Error);
    }

    [Fact]
    public async Task VerifyDirectDeviceAttestation_SharedVector_MatchingRequestInNFormat_Verifies()
    {
        var (envelope, jwksJson) = LoadSharedVector();
        var client = CreateClient(jwksJson);
        var expectedRequestId = Guid.Parse(envelope.InnerAttestation.RequestId).ToString("N");

        var result = await client.VerifyDirectDeviceAttestationAsync(envelope, expectedRequestId, ResolverBaseUrl);

        result.Valid.Should().BeTrue(result.Error);
    }

    [Fact]
    public async Task VerifyDirectDeviceAttestation_MissingDeviceProof_RejectedWhileLegacyVerificationStillPasses()
    {
        var (envelope, jwksJson) = LoadSharedVector();
        var client = CreateClient(jwksJson);
        var withoutProof = new AttestationEnvelope
        {
            InnerAttestation = envelope.InnerAttestation,
            OuterSignature = envelope.OuterSignature,
            IssuedAt = envelope.IssuedAt
        };

        var direct = await client.VerifyDirectDeviceAttestationAsync(
            withoutProof, envelope.InnerAttestation.RequestId, ResolverBaseUrl);
        var legacy = await client.VerifyAttestationAsync(withoutProof, ResolverBaseUrl);

        direct.Valid.Should().BeFalse();
        legacy.Valid.Should().BeTrue(legacy.Error);
    }

    [Fact]
    public async Task VerifyDirectDeviceAttestation_MismatchedExpectedRequest_Rejected()
    {
        var (envelope, jwksJson) = LoadSharedVector();
        var client = CreateClient(jwksJson);

        var result = await client.VerifyDirectDeviceAttestationAsync(
            envelope, "99999999-9999-4999-8999-999999999999", ResolverBaseUrl);

        result.Valid.Should().BeFalse();
    }

    [Fact]
    public async Task VerifyAttestation_TamperedDevicePayload_RejectedWithoutFallback()
    {
        var (envelope, jwksJson) = LoadSharedVector();
        var client = CreateClient(jwksJson);
        var tampered = WithTamperedPayloadValue(envelope);

        var result = await client.VerifyAttestationAsync(tampered, ResolverBaseUrl);

        result.Valid.Should().BeFalse();
    }

    [Fact]
    public async Task VerifyDirectDeviceAttestation_MalformedSignedInner_Rejected()
    {
        var (envelope, jwksJson) = LoadSharedVector();
        var client = CreateClient(jwksJson);
        var malformed = WithSignedInner(envelope, "!!!not-base64url!!!");

        var result = await client.VerifyDirectDeviceAttestationAsync(
            malformed, envelope.InnerAttestation.RequestId, ResolverBaseUrl);

        result.Valid.Should().BeFalse();
    }

    [Fact]
    public async Task VerifyDirectDeviceAttestation_InvalidDeviceSignatureWithValidCountersignature_Rejected()
    {
        var (envelope, jwksJson) = MintDeviceEnvelope(validDeviceSignature: false);
        var client = CreateClient(jwksJson);

        var result = await client.VerifyDirectDeviceAttestationAsync(
            envelope, envelope.InnerAttestation.RequestId, ResolverBaseUrl);

        result.Valid.Should().BeFalse();
    }

    [Fact]
    public async Task VerifyDirectDeviceAttestation_DeviceAndInnerDecisionMismatch_Rejected()
    {
        var (envelope, jwksJson) = MintDeviceEnvelope(mismatchDecision: true);
        var client = CreateClient(jwksJson);

        var result = await client.VerifyDirectDeviceAttestationAsync(
            envelope, envelope.InnerAttestation.RequestId, ResolverBaseUrl);

        result.Valid.Should().BeFalse();
    }

    [Fact]
    public async Task VerifyDirectDeviceAttestation_EndpointIdDiffersFromDeviceKeyId_Rejected()
    {
        var (envelope, jwksJson) = MintDeviceEnvelope(endpointKeyMismatch: true);
        var client = CreateClient(jwksJson);

        var result = await client.VerifyDirectDeviceAttestationAsync(
            envelope, envelope.InnerAttestation.RequestId, ResolverBaseUrl);

        result.Valid.Should().BeFalse();
    }

    private static (AttestationEnvelope Envelope, string JwksJson) LoadSharedVector()
    {
        var path = FindFixturePath();
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var jwksJson = doc.RootElement.GetProperty("jwks").GetRawText();
        var envelope = OhppJsonSerialiser.Deserialise<AttestationEnvelope>(
            doc.RootElement.GetProperty("attestation").GetRawText());
        envelope.Should().NotBeNull();
        envelope!.DeviceAttestation.Should().NotBeNull();
        return (envelope, jwksJson);
    }

    private static string FindFixturePath()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            while (dir is not null)
            {
                var candidate = Path.Combine(dir.FullName, "docs", "04-specification", "examples", "device-attestation.json");
                if (File.Exists(candidate))
                    return candidate;
                dir = dir.Parent;
            }
        }
        throw new FileNotFoundException("Shared device attestation fixture was not found.");
    }

    private static AttestationEnvelope WithSignedInner(AttestationEnvelope envelope, string signedInner) => new()
    {
        InnerAttestation = envelope.InnerAttestation,
        OuterSignature = envelope.OuterSignature,
        IssuedAt = envelope.IssuedAt,
        DeviceAttestation = new DeviceAttestation
        {
            SignedInner = signedInner,
            OuterSignature = envelope.DeviceAttestation!.OuterSignature
        }
    };

    private static AttestationEnvelope WithTamperedPayloadValue(AttestationEnvelope envelope)
    {
        var signedInner = JsonNode.Parse(
            Encoding.UTF8.GetString(Base64UrlDecode(envelope.DeviceAttestation!.SignedInner)))!.AsObject();
        var payload = JsonNode.Parse(
            Encoding.UTF8.GetString(Base64UrlDecode(signedInner["payload"]!.GetValue<string>())))!.AsObject();
        payload["decision"]!.AsObject()["value"] = "other";
        signedInner["payload"] = Base64UrlEncode(Encoding.UTF8.GetBytes(payload.ToJsonString(RelaxedOptions)));
        return WithSignedInner(envelope, Base64UrlEncode(Encoding.UTF8.GetBytes(signedInner.ToJsonString(RelaxedOptions))));
    }

    private static (AttestationEnvelope Envelope, string JwksJson) MintDeviceEnvelope(
        bool validDeviceSignature = true,
        bool mismatchDecision = false,
        bool endpointKeyMismatch = false)
    {
        const string resolverKid = "mint-resolver-key";
        const string deviceId = "44444444-4444-4444-8444-444444444444";
        const string requestId = "55555555-5555-4555-8555-555555555555";
        const string attestationId = "66666666-6666-4666-8666-666666666666";
        var issuedAt = DateTimeOffset.Parse("2026-12-01T09:30:00+00:00", System.Globalization.CultureInfo.InvariantCulture);

        using var resolverKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var deviceKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var resolverParams = resolverKey.ExportParameters(false);
        var deviceParams = deviceKey.ExportParameters(false);

        var payload = new JsonObject
        {
            ["id"] = attestationId,
            ["requestId"] = requestId,
            ["version"] = "1.0",
            ["decision"] = new JsonObject
            {
                ["selectedOptions"] = new JsonArray { "caf\u00e9", "tea" },
                ["timestamp"] = "2026-12-01T09:30:00Z"
            },
            ["resolution"] = new JsonObject
            {
                ["method"] = "direct",
                ["endpoint"] = new JsonObject { ["type"] = "device", ["id"] = endpointKeyMismatch ? "77777777-7777-4777-8777-777777777777" : deviceId }
            },
            ["issuedAt"] = "2026-12-01T09:30:00Z"
        };
        var payloadBytes = Encoding.UTF8.GetBytes(payload.ToJsonString(RelaxedOptions));

        var deviceSignatureBytes = deviceKey.SignData(payloadBytes, HashAlgorithmName.SHA256);
        if (!validDeviceSignature)
            deviceSignatureBytes[0] ^= 0xFF;
        var deviceSignature = Base64UrlEncode(deviceSignatureBytes);

        var signedInner = new JsonObject
        {
            ["payload"] = Base64UrlEncode(payloadBytes),
            ["signature"] = new JsonObject
            {
                ["algorithm"] = "ES256",
                ["keyId"] = deviceId,
                ["value"] = deviceSignature
            },
            ["publicKeyJwk"] = new JsonObject
            {
                ["kid"] = deviceId,
                ["kty"] = "EC",
                ["crv"] = "P-256",
                ["use"] = "sig",
                ["alg"] = "ES256",
                ["x"] = Base64UrlEncode(deviceParams.Q.X!),
                ["y"] = Base64UrlEncode(deviceParams.Q.Y!)
            }
        };
        var signedInnerBytes = Encoding.UTF8.GetBytes(signedInner.ToJsonString(RelaxedOptions));
        var countersignature = Base64UrlEncode(resolverKey.SignData(signedInnerBytes, HashAlgorithmName.SHA256));

        var inner = new ParticipationAttestation
        {
            Id = attestationId,
            RequestId = requestId,
            Version = "1.0",
            Decision = new DecisionInfo
            {
                SelectedOptions = mismatchDecision ? new[] { "tea" } : new[] { "caf\u00e9", "tea" },
                Timestamp = issuedAt
            },
            Resolution = new ResolutionInfo
            {
                Method = ResolutionMethod.Direct,
                Endpoint = new EndpointInfo { Type = "device", Id = endpointKeyMismatch ? "77777777-7777-4777-8777-777777777777" : deviceId }
            },
            Signature = new SignatureInfo
            {
                Algorithm = SignatureAlgorithm.ES256,
                Value = deviceSignature,
                KeyId = deviceId
            },
            IssuedAt = issuedAt
        };
        var outerSignature = Base64UrlEncode(resolverKey.SignData(
            Encoding.UTF8.GetBytes(OhppJsonSerialiser.SerialiseCanonical(inner)), HashAlgorithmName.SHA256));

        var envelope = new AttestationEnvelope
        {
            InnerAttestation = inner,
            OuterSignature = new SignatureInfo
            {
                Algorithm = SignatureAlgorithm.ES256,
                Value = outerSignature,
                KeyId = resolverKid
            },
            IssuedAt = issuedAt,
            DeviceAttestation = new DeviceAttestation
            {
                SignedInner = Base64UrlEncode(signedInnerBytes),
                OuterSignature = new SignatureInfo
                {
                    Algorithm = SignatureAlgorithm.ES256,
                    Value = countersignature,
                    KeyId = resolverKid
                }
            }
        };
        var jwksJson = OhppJsonSerialiser.Serialise(new JwkSet
        {
            Keys = new[]
            {
                new Jwk
                {
                    Kty = "EC",
                    Kid = resolverKid,
                    Alg = "ES256",
                    Use = "sig",
                    Crv = "P-256",
                    X = Base64UrlEncode(resolverParams.Q.X!),
                    Y = Base64UrlEncode(resolverParams.Q.Y!)
                }
            }
        });
        return (envelope, jwksJson);
    }

    private static ServiceMetadata CreateMetadata() => new()
    {
        Name = "Test Resolver",
        ProtocolVersion = new ProtocolVersionRange { Min = "1.0", Max = "1.0" },
        Endpoints = new ServiceEndpoints
        {
            Participate = $"{ResolverBaseUrl}/api/participate",
            ParticipateStatus = $"{ResolverBaseUrl}/api/participate/{{requestId}}/status",
            Keys = $"{ResolverBaseUrl}/.well-known/ohpp/keys"
        }
    };

    private static OhppRequesterClient CreateClient(string jwksJson)
    {
        var handler = new MultiResponseHandler(new Dictionary<string, (string body, HttpStatusCode status)>
        {
            ["/.well-known/ohpp/metadata"] = (OhppJsonSerialiser.Serialise(CreateMetadata()), HttpStatusCode.OK),
            ["/.well-known/ohpp/keys"] = (jwksJson, HttpStatusCode.OK)
        });
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri(ResolverBaseUrl) };
        return new OhppRequesterClient(httpClient, new EndpointDiscovery(httpClient));
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Base64UrlDecode(string encoded)
    {
        var base64 = encoded.Replace('-', '+').Replace('_', '/');
        switch (base64.Length % 4)
        {
            case 2: base64 += "=="; break;
            case 3: base64 += "="; break;
        }
        return Convert.FromBase64String(base64);
    }

    private sealed class MultiResponseHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, (string body, HttpStatusCode status)> _responses;

        public MultiResponseHandler(Dictionary<string, (string body, HttpStatusCode status)> responses)
        {
            _responses = responses;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (_responses.TryGetValue(path, out var response))
            {
                return Task.FromResult(new HttpResponseMessage(response.status)
                {
                    Content = new StringContent(response.body, Encoding.UTF8, "application/json")
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
