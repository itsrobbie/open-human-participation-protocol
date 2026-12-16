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

public sealed class OhppRequesterClientTests
{
    private static readonly string ResolverBaseUrl = "https://resolver.test";

    private static ServiceMetadata CreateMetadata(
        string min = "1.0", string max = "1.0", string? statusPath = null) => new()
    {
        Name = "Test Resolver",
        ProtocolVersion = new ProtocolVersionRange { Min = min, Max = max },
        Endpoints = new ServiceEndpoints
        {
            Participate = $"{ResolverBaseUrl}/api/participate",
            ParticipateStatus = $"{ResolverBaseUrl}{statusPath ?? "/api/participate/{requestId}/status"}",
            Keys = $"{ResolverBaseUrl}/.well-known/ohpp/keys"
        }
    };

    [Fact]
    public async Task SendRequest_ValidResponse_ReturnsRequestId()
    {
        var metadataJson = OhppJsonSerialiser.Serialise(CreateMetadata());
        var handler = new MultiResponseHandler(new Dictionary<string, (string body, HttpStatusCode status)>
        {
            ["/.well-known/ohpp/metadata"] = (metadataJson, HttpStatusCode.OK),
            ["/api/participate"] = ("{\"requestId\":\"__echo__\"}", HttpStatusCode.OK)
        });
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri(ResolverBaseUrl) };
        var client = new OhppRequesterClient(httpClient, new EndpointDiscovery(httpClient));
        var request = CreateRequest();

        var result = await client.SendRequestAsync(request, ResolverBaseUrl, "app-token");

        result.Success.Should().BeTrue();
        result.RequestId.Should().Be(request.Id);
    }

    [Fact]
    public async Task SendRequest_ReturnedDifferentRequestId_Fails()
    {
        var client = CreateClient(new Dictionary<string, (string body, HttpStatusCode status)>
        {
            ["/.well-known/ohpp/metadata"] = (OhppJsonSerialiser.Serialise(CreateMetadata()), HttpStatusCode.OK),
            ["/api/participate"] = ("{\"requestId\":\"22222222-2222-4222-8222-222222222222\"}", HttpStatusCode.OK)
        });
        var result = await client.SendRequestAsync(CreateRequest(), ResolverBaseUrl, "app-token");
        result.Success.Should().BeFalse();
        result.RequestId.Should().BeNull();
        result.Error.Should().Contain("requestId");
    }

    [Theory]
    [InlineData("legacy-opaque-123")]
    [InlineData("22222222-2222-4222-8222-222222222222")]
    public async Task SendRequest_LegacyOpaqueCallerId_AllowsResolverAssignedId(string assigned)
    {
        var opaque = new ParticipationRequest
        {
            Id = "legacy-opaque-123", Version = ProtocolConstants.Version,
            Requester = new RequesterInfo { AppId = "requester.test" },
            Validation = new ValidationInfo { UserId = "demo-user" },
            Action = new ActionInfo { Summary = "Test request" },
            Type = RequestType.Text, CreatedAt = DateTimeOffset.UtcNow
        };
        var client = CreateClient(new Dictionary<string, (string body, HttpStatusCode status)>
        {
            ["/.well-known/ohpp/metadata"] = (OhppJsonSerialiser.Serialise(CreateMetadata()), HttpStatusCode.OK),
            ["/api/participate"] = (OhppJsonSerialiser.Serialise(new { requestId = assigned }), HttpStatusCode.OK)
        });
        var result = await client.SendRequestAsync(opaque, ResolverBaseUrl, "app-token");
        result.Success.Should().BeTrue();
        result.RequestId.Should().Be(assigned);
    }

    [Fact]
    public async Task SendRequestAsync_SupportedMinorVersion_PreservesPayloadWrapperAndVersion()
    {
        var request = CreateRequest("1.10");
        var expectedPayload = OhppJsonSerialiser.Serialise(request);
        var capturedRequests = new List<HttpRequestMessage>();
        var capturedBodies = new List<string>();
        var handler = new MultiResponseHandler(
            new Dictionary<string, (string body, HttpStatusCode status)>
            {
                ["/.well-known/ohpp/metadata"] = (OhppJsonSerialiser.Serialise(CreateMetadata("1.2", "1.10")), HttpStatusCode.OK),
                ["/api/participate"] = ("{\"requestId\":\"__echo__\"}", HttpStatusCode.OK)
            },
            capturedRequests,
            capturedBodies);
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri(ResolverBaseUrl) };
        var client = new OhppRequesterClient(httpClient, new EndpointDiscovery(httpClient));

        var result = await client.SendRequestAsync(request, ResolverBaseUrl, "app-token");

        result.Success.Should().BeTrue();
        result.RequestId.Should().Be(request.Id);

        var participate = capturedRequests
            .Single(r => r.RequestUri!.AbsolutePath == "/api/participate");
        participate.Method.Should().Be(HttpMethod.Post);
        participate.Headers.Authorization!.Scheme.Should().Be("Bearer");
        participate.Headers.Authorization.Parameter.Should().Be("app-token");

        var bodyIndex = capturedRequests.IndexOf(participate);
        var body = capturedBodies[bodyIndex];
        using var bodyDoc = JsonDocument.Parse(body);
        bodyDoc.RootElement.EnumerateObject().Select(p => p.Name)
            .Should().BeEquivalentTo("payload");
        var payload = bodyDoc.RootElement.GetProperty("payload").GetString();
        payload.Should().Be(expectedPayload);

        using var payloadDoc = JsonDocument.Parse(payload!);
        var payloadRoot = payloadDoc.RootElement;
        payloadRoot.GetProperty("version").GetString().Should().Be("1.10");
        payloadRoot.GetProperty("id").GetString().Should().Be(request.Id);
        payloadRoot.GetProperty("requester").GetProperty("appId").GetString().Should().Be("requester.test");
        payloadRoot.GetProperty("validation").GetProperty("userId").GetString().Should().Be("demo-user");
        payloadRoot.GetProperty("action").GetProperty("summary").GetString().Should().Be("Test request");
        payloadRoot.GetProperty("type").GetString().Should().Be("text");

        // Zero evidence members anywhere on the baseline wire body or payload.
        var evidenceNames = new[] { "evidence", "evidenceRequirement", "evidenceMethod", "verifiedClaims", "requiredClaims", "allowedMethods", "policy", "profile" };
        foreach (var name in evidenceNames)
        {
            bodyDoc.RootElement.TryGetProperty(name, out _).Should().BeFalse($"body must not carry '{name}'");
            payloadRoot.TryGetProperty(name, out _).Should().BeFalse($"payload must not carry '{name}'");
        }

        // No evidence submission overload or conversion to the baseline transport.
        var sendParameters = typeof(IOhppRequesterClient).GetMethods()
            .Where(m => m.Name == "SendRequestAsync")
            .Should().ContainSingle()
            .Which.GetParameters().Select(p => p.ParameterType).ToArray();
        sendParameters.Should().Equal(
            typeof(ParticipationRequest), typeof(string), typeof(string), typeof(CancellationToken));
        typeof(ParticipationRequest).GetProperties()
            .Select(p => p.Name)
            .Should().NotContain(name => name.Contains("evidence", StringComparison.OrdinalIgnoreCase));
        typeof(OHPP.Sdk.OhppRequesterClient).GetMethods()
            .Where(m => m.IsPublic && m.DeclaringType == typeof(OHPP.Sdk.OhppRequesterClient))
            .Select(m => m.Name)
            .Should().NotContain(name => name.Contains("Evidence", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("1.1", "1.2", "1.9")]
    [InlineData("1.10", "1.2", "1.9")]
    [InlineData("2.0", "2.0", "2.0")]
    [InlineData("1.2", "1.0", "2.0")]
    [InlineData("1.2", "1.3", "1.2")]
    [InlineData("1.2", "1.02", "1.3")]
    [InlineData("1.2", "1.0", "1.2147483648")]
    [InlineData("01.2", "1.0", "1.3")]
    [InlineData("1.02", "1.0", "1.3")]
    [InlineData("1.+2", "1.0", "1.3")]
    [InlineData("1.2 ", "1.0", "1.3")]
    [InlineData("1.2.0", "1.0", "1.3")]
    [InlineData("1.２", "1.0", "1.3")]
    public async Task SendRequest_IncompatibleVersion_DoesNotSubmit(string version, string min, string max)
    {
        var requests = new List<HttpRequestMessage>();
        using var http = new HttpClient(new MultiResponseHandler(
            new Dictionary<string, (string, HttpStatusCode)>
            {
                ["/.well-known/ohpp/metadata"] = (OhppJsonSerialiser.Serialise(CreateMetadata(min, max)), HttpStatusCode.OK),
                ["/api/participate"] = ("{\"requestId\":\"__echo__\"}", HttpStatusCode.OK)
            },
            requests, []));
        var client = new OhppRequesterClient(http, new EndpointDiscovery(http));

        var result = await client.SendRequestAsync(CreateRequest(version), ResolverBaseUrl, "synthetic-token");

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("version");
        requests.Select(r => r.Method).Should().Equal(HttpMethod.Get);
    }

    [Fact]
    public async Task CancelRequest_ReplacesOnlyFinalStatusPathSegment()
    {
        var metadataJson = OhppJsonSerialiser.Serialise(CreateMetadata(statusPath: "/status/api/{requestId}/status?source=/status&detail=1"));
        var requests = new List<HttpRequestMessage>();
        var handler = new MultiResponseHandler(new Dictionary<string, (string body, HttpStatusCode status)>
        {
            ["/.well-known/ohpp/metadata"] = (metadataJson, HttpStatusCode.OK),
            ["/status/api/request-123/cancel"] = ("", HttpStatusCode.OK)
        }, requests, []);
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri(ResolverBaseUrl) };
        var client = new OhppRequesterClient(httpClient, new EndpointDiscovery(httpClient));

        var result = await client.CancelRequestAsync("request-123", ResolverBaseUrl, "app-token");

        result.Success.Should().BeTrue();
        var cancel = requests.Single(r => r.Method == HttpMethod.Post);
        cancel.RequestUri!.Query.Should().Be("?source=/status&detail=1");
    }

    [Fact]
    public async Task DiscoverMetadata_DelegatesToEndpointDiscovery()
    {
        var metadataJson = OhppJsonSerialiser.Serialise(CreateMetadata());
        var handler = new MultiResponseHandler(new Dictionary<string, (string body, HttpStatusCode status)>
        {
            ["/.well-known/ohpp/metadata"] = (metadataJson, HttpStatusCode.OK)
        });
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri(ResolverBaseUrl) };
        var client = new OhppRequesterClient(httpClient, new EndpointDiscovery(httpClient));

        var result = await client.DiscoverMetadataAsync(ResolverBaseUrl);

        result.Should().NotBeNull();
        result!.Name.Should().Be("Test Resolver");
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.UnprocessableEntity)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task SendRequest_HttpFailure_PreservesStatusAndError(HttpStatusCode status)
    {
        var client = CreateClient(new Dictionary<string, (string body, HttpStatusCode status)>
        {
            ["/.well-known/ohpp/metadata"] = (OhppJsonSerialiser.Serialise(CreateMetadata()), HttpStatusCode.OK),
            ["/api/participate"] = ("{\"error\":\"request rejected\"}", status)
        });

        var result = await client.SendRequestAsync(CreateRequest(), ResolverBaseUrl, "app-token");

        result.Success.Should().BeFalse();
        result.HttpStatusCode.Should().Be((int)status);
        result.Error.Should().Be("request rejected");
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{not-json")]
    public async Task SendRequest_MalformedSuccess_ReturnsFailure(string body)
    {
        var client = CreateClient(new Dictionary<string, (string body, HttpStatusCode status)>
        {
            ["/.well-known/ohpp/metadata"] = (OhppJsonSerialiser.Serialise(CreateMetadata()), HttpStatusCode.OK),
            ["/api/participate"] = (body, HttpStatusCode.OK)
        });

        var result = await client.SendRequestAsync(CreateRequest(), ResolverBaseUrl, "app-token");

        result.Success.Should().BeFalse();
        result.Error.Should().ContainEquivalentOf("response");
    }

    [Theory]
    [InlineData(RequestStatus.Pending)]
    [InlineData(RequestStatus.Expired)]
    [InlineData(RequestStatus.Cancelled)]
    public async Task GetStatus_NonResolvedStatus_ReturnsTypedStatus(RequestStatus status)
    {
        var statusJson = OhppJsonSerialiser.Serialise(new { status });
        var client = CreateClient(new Dictionary<string, (string body, HttpStatusCode status)>
        {
            ["/.well-known/ohpp/metadata"] = (OhppJsonSerialiser.Serialise(CreateMetadata()), HttpStatusCode.OK),
            ["/api/participate/request-123/status"] = (statusJson, HttpStatusCode.OK)
        });

        var result = await client.GetStatusAsync("request-123", ResolverBaseUrl, "app-token");

        result.Success.Should().BeTrue();
        result.Status.Should().Be(status);
    }

    [Fact]
    public async Task GetStatus_NotFound_ReturnsFailure()
    {
        var client = CreateClient(new Dictionary<string, (string body, HttpStatusCode status)>
        {
            ["/.well-known/ohpp/metadata"] = (OhppJsonSerialiser.Serialise(CreateMetadata()), HttpStatusCode.OK),
            ["/api/participate/missing/status"] = ("{\"error\":\"not found\"}", HttpStatusCode.NotFound)
        });

        var result = await client.GetStatusAsync("missing", ResolverBaseUrl, "app-token");

        result.Success.Should().BeFalse();
        result.HttpStatusCode.Should().Be(404);
    }

    [Fact]
    public async Task CancelRequest_Conflict_ReturnsFailure()
    {
        var client = CreateClient(new Dictionary<string, (string body, HttpStatusCode status)>
        {
            ["/.well-known/ohpp/metadata"] = (OhppJsonSerialiser.Serialise(CreateMetadata()), HttpStatusCode.OK),
            ["/api/participate/request-123/cancel"] = ("{\"error\":\"already resolved\"}", HttpStatusCode.Conflict)
        });

        var result = await client.CancelRequestAsync("request-123", ResolverBaseUrl, "app-token");

        result.Success.Should().BeFalse();
        result.HttpStatusCode.Should().Be(409);
    }

    [Fact]
    public async Task GetStatus_NFormatRequestId_NormalizesToCanonicalForPolling()
    {
        var dId = "11111111-1111-4111-8111-111111111111";
        var nId = "11111111111141118111111111111111";
        var statusJson = OhppJsonSerialiser.Serialise(new { status = RequestStatus.Pending });
        var captured = new List<HttpRequestMessage>();
        var bodies = new List<string>();
        var handler = new MultiResponseHandler(new Dictionary<string, (string body, HttpStatusCode status)>
        {
            ["/.well-known/ohpp/metadata"] = (OhppJsonSerialiser.Serialise(CreateMetadata()), HttpStatusCode.OK),
            [$"/api/participate/{dId}/status"] = (statusJson, HttpStatusCode.OK)
        }, captured, bodies);
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri(ResolverBaseUrl) };
        var client = new OhppRequesterClient(httpClient, new EndpointDiscovery(httpClient));
        var result = await client.GetStatusAsync(nId, ResolverBaseUrl, "app-token");
        result.Success.Should().BeTrue();
        captured.Any(r => r.RequestUri!.AbsolutePath == $"/api/participate/{dId}/status").Should().BeTrue();
    }


    [Fact]
    public async Task VerifyDirectDeviceAttestation_DefaultInterfaceImplementation_FailsClosedWithoutConcreteMethod()
    {
        // A hand-written implementer that does NOT override the direct-device
        // method must not silently accept an outer-only envelope.
        var inner = new ParticipationAttestation
        {
            Id = "att-1", RequestId = "11111111-1111-4111-8111-111111111111", Version = "1.0",
            Decision = new DecisionInfo { Timestamp = DateTimeOffset.UtcNow },
            Resolution = new ResolutionInfo { Method = ResolutionMethod.Direct, Endpoint = new EndpointInfo { Type = "device", Id = "dev-1" } },
            Signature = new SignatureInfo { Algorithm = SignatureAlgorithm.ES256, Value = "x", KeyId = "dev-key" },
            IssuedAt = DateTimeOffset.UtcNow
        };
        var envelope = new AttestationEnvelope
        {
            InnerAttestation = inner,
            OuterSignature = new SignatureInfo { Algorithm = SignatureAlgorithm.ES256, Value = "y", KeyId = "resolver-key" },
            IssuedAt = DateTimeOffset.UtcNow
        };
        IOhppRequesterClient fake = new MinimalFakeRequesterClient();
        var result = await fake.VerifyDirectDeviceAttestationAsync(envelope, inner.RequestId, ResolverBaseUrl);
        result.Valid.Should().BeFalse();
        result.Error.Should().Contain("not implemented");
    }

    private sealed class MinimalFakeRequesterClient : IOhppRequesterClient
    {
        public Task<ParticipationResult> SendRequestAsync(ParticipationRequest request, string resolverBaseUrl, string accessToken, CancellationToken cancellationToken = default) => Task.FromResult(ParticipationResult.Fail("n/a"));
        public Task<RequestStatusResult> GetStatusAsync(string requestId, string resolverBaseUrl, string accessToken, CancellationToken cancellationToken = default) => Task.FromResult(RequestStatusResult.Fail("n/a"));
        public Task<CancelResult> CancelRequestAsync(string requestId, string resolverBaseUrl, string accessToken, CancellationToken cancellationToken = default) => Task.FromResult(CancelResult.Fail("n/a"));
        public Task<VerificationResult> VerifyAttestationAsync(AttestationEnvelope envelope, string resolverBaseUrl, CancellationToken cancellationToken = default) => Task.FromResult(VerificationResult.Verified());
        public Task<ServiceMetadata?> DiscoverMetadataAsync(string resolverBaseUrl, CancellationToken cancellationToken = default) => Task.FromResult<ServiceMetadata?>(null);
    }

    [Fact]
    public async Task GetStatus_ReturnsAllDecisionShapes()
    {
        var metadataJson = OhppJsonSerialiser.Serialise(CreateMetadata());
        var handler = new MultiResponseHandler(new Dictionary<string, (string body, HttpStatusCode status)>
        {
            ["/.well-known/ohpp/metadata"] = (metadataJson, HttpStatusCode.OK),
            ["/api/participate/request-123/status"] = ("{\"status\":\"Resolved\",\"selectedOptions\":[\"email\",\"sms\"],\"value\":\"2026-07-31\"}", HttpStatusCode.OK)
        });
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri(ResolverBaseUrl) };
        var client = new OhppRequesterClient(httpClient, new EndpointDiscovery(httpClient));

        var result = await client.GetStatusAsync("request-123", ResolverBaseUrl, "app-token");

        result.Success.Should().BeTrue();
        result.Status.Should().Be(RequestStatus.Resolved);
        result.SelectedOption.Should().BeNull();
        result.SelectedOptions.Should().BeEquivalentTo(new[] { "email", "sms" });
        result.Value.Should().Be("2026-07-31");
    }

    [Fact]
    public async Task VerifyAttestation_ValidSignature_ReturnsTrue()
    {
        // Generate a real EC key pair
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var parameters = ecdsa.ExportParameters(false);

        var keyId = "test-key-1";
        var xBase64Url = Base64UrlEncode(parameters.Q.X!);
        var yBase64Url = Base64UrlEncode(parameters.Q.Y!);

        // Create an inner attestation and sign it with the key
        var innerAttestation = new ParticipationAttestation
        {
            Id = "att-123",
            RequestId = "req-456",
            Version = "1.0",
            Decision = new DecisionInfo
            {
                SelectedOption = "confirm",
                Timestamp = DateTimeOffset.UtcNow
            },
            Resolution = new ResolutionInfo
            {
                Method = ResolutionMethod.Direct,
                Endpoint = new EndpointInfo { Type = "device", Id = "dev-1" }
            },
            Signature = new SignatureInfo
            {
                Algorithm = SignatureAlgorithm.ES256,
                Value = "device-sig-placeholder",
                KeyId = "device-key-1"
            },
            IssuedAt = DateTimeOffset.UtcNow
        };

        // Produce the outer signature over the canonical inner attestation
        var payload = OhppJsonSerialiser.SerialiseCanonical(innerAttestation);
        var payloadBytes = Encoding.UTF8.GetBytes(payload);
        var signatureBytes = ecdsa.SignData(payloadBytes, HashAlgorithmName.SHA256);
        var signatureBase64Url = Base64UrlEncode(signatureBytes);

        var envelope = new AttestationEnvelope
        {
            InnerAttestation = innerAttestation,
            OuterSignature = new SignatureInfo
            {
                Algorithm = SignatureAlgorithm.ES256,
                Value = signatureBase64Url,
                KeyId = keyId
            },
            IssuedAt = DateTimeOffset.UtcNow
        };

        // Set up the fake HTTP responses: metadata + JWKS
        var metadataJson = OhppJsonSerialiser.Serialise(CreateMetadata());
        var jwks = new JwkSet
        {
            Keys = new[]
            {
                new Jwk
                {
                    Kty = "EC",
                    Kid = keyId,
                    Alg = "ES256",
                    Use = "sig",
                    Crv = "P-256",
                    X = xBase64Url,
                    Y = yBase64Url
                }
            }
        };
        var jwksJson = OhppJsonSerialiser.Serialise(jwks);

        var handler = new MultiResponseHandler(new Dictionary<string, (string body, HttpStatusCode status)>
        {
            ["/.well-known/ohpp/metadata"] = (metadataJson, HttpStatusCode.OK),
            ["/.well-known/ohpp/keys"] = (jwksJson, HttpStatusCode.OK)
        });
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri(ResolverBaseUrl) };
        var discovery = new EndpointDiscovery(httpClient);
        var client = new OhppRequesterClient(httpClient, discovery);

        var result = await client.VerifyAttestationAsync(envelope, ResolverBaseUrl);

        result.Valid.Should().BeTrue();
        result.Error.Should().BeNull();
    }

    [Fact]
    public async Task VerifyAttestation_InvalidSignature_ReturnsFalse()
    {
        // Generate a key pair but use a different key to sign (simulating tampering)
        using var signingKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var differentKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var differentParams = differentKey.ExportParameters(false);

        var keyId = "test-key-2";
        var xBase64Url = Base64UrlEncode(differentParams.Q.X!);
        var yBase64Url = Base64UrlEncode(differentParams.Q.Y!);

        var innerAttestation = new ParticipationAttestation
        {
            Id = "att-789",
            RequestId = "req-012",
            Version = "1.0",
            Decision = new DecisionInfo
            {
                SelectedOption = "deny",
                Timestamp = DateTimeOffset.UtcNow
            },
            Resolution = new ResolutionInfo
            {
                Method = ResolutionMethod.Direct,
                Endpoint = new EndpointInfo { Type = "device", Id = "dev-2" }
            },
            Signature = new SignatureInfo
            {
                Algorithm = SignatureAlgorithm.ES256,
                Value = "device-sig",
                KeyId = "device-key-2"
            },
            IssuedAt = DateTimeOffset.UtcNow
        };

        // Sign with the SIGNING key but publish the DIFFERENT key in JWKS
        var payload = OhppJsonSerialiser.SerialiseCanonical(innerAttestation);
        var payloadBytes = Encoding.UTF8.GetBytes(payload);
        var signatureBytes = signingKey.SignData(payloadBytes, HashAlgorithmName.SHA256);
        var signatureBase64Url = Base64UrlEncode(signatureBytes);

        var envelope = new AttestationEnvelope
        {
            InnerAttestation = innerAttestation,
            OuterSignature = new SignatureInfo
            {
                Algorithm = SignatureAlgorithm.ES256,
                Value = signatureBase64Url,
                KeyId = keyId
            },
            IssuedAt = DateTimeOffset.UtcNow
        };

        var metadataJson = OhppJsonSerialiser.Serialise(CreateMetadata());
        var jwks = new JwkSet
        {
            Keys = new[]
            {
                new Jwk
                {
                    Kty = "EC",
                    Kid = keyId,
                    Alg = "ES256",
                    Use = "sig",
                    Crv = "P-256",
                    X = xBase64Url,
                    Y = yBase64Url
                }
            }
        };
        var jwksJson = OhppJsonSerialiser.Serialise(jwks);

        var handler = new MultiResponseHandler(new Dictionary<string, (string body, HttpStatusCode status)>
        {
            ["/.well-known/ohpp/metadata"] = (metadataJson, HttpStatusCode.OK),
            ["/.well-known/ohpp/keys"] = (jwksJson, HttpStatusCode.OK)
        });
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri(ResolverBaseUrl) };
        var discovery = new EndpointDiscovery(httpClient);
        var client = new OhppRequesterClient(httpClient, discovery);

        var result = await client.VerifyAttestationAsync(envelope, ResolverBaseUrl);

        result.Valid.Should().BeFalse();
        result.Error.Should().Contain("verification failed");
    }

    [Fact]
    public async Task VerifyAttestation_UnknownKeyId_ReturnsFalse()
    {
        var innerAttestation = new ParticipationAttestation
        {
            Id = "att-999",
            RequestId = "req-999",
            Version = "1.0",
            Decision = new DecisionInfo { Timestamp = DateTimeOffset.UtcNow },
            Resolution = new ResolutionInfo
            {
                Method = ResolutionMethod.Direct,
                Endpoint = new EndpointInfo { Type = "device", Id = "dev-3" }
            },
            Signature = new SignatureInfo
            {
                Algorithm = SignatureAlgorithm.ES256,
                Value = "dev-sig",
                KeyId = "dev-key"
            },
            IssuedAt = DateTimeOffset.UtcNow
        };

        var envelope = new AttestationEnvelope
        {
            InnerAttestation = innerAttestation,
            OuterSignature = new SignatureInfo
            {
                Algorithm = SignatureAlgorithm.ES256,
                Value = "some-sig",
                KeyId = "unknown-key-id"
            },
            IssuedAt = DateTimeOffset.UtcNow
        };

        var metadataJson = OhppJsonSerialiser.Serialise(CreateMetadata());
        var jwks = new JwkSet { Keys = Array.Empty<Jwk>() }; // Empty JWKS — key not found
        var jwksJson = OhppJsonSerialiser.Serialise(jwks);

        var handler = new MultiResponseHandler(new Dictionary<string, (string body, HttpStatusCode status)>
        {
            ["/.well-known/ohpp/metadata"] = (metadataJson, HttpStatusCode.OK),
            ["/.well-known/ohpp/keys"] = (jwksJson, HttpStatusCode.OK)
        });
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri(ResolverBaseUrl) };
        var discovery = new EndpointDiscovery(httpClient);
        var client = new OhppRequesterClient(httpClient, discovery);

        var result = await client.VerifyAttestationAsync(envelope, ResolverBaseUrl);

        result.Valid.Should().BeFalse();
        result.Error.Should().Contain("unknown-key-id");
    }

    [Fact]
    public async Task VerifyAttestation_UnsupportedAlgorithm_ReturnsInvalid()
    {
        var envelope = CreateEnvelope("eddsa-key", SignatureAlgorithm.EdDSA);
        var jwks = OhppJsonSerialiser.Serialise(new JwkSet
        {
            Keys = [new Jwk { Kty = "OKP", Kid = "eddsa-key", Alg = "EdDSA", Use = "sig", Crv = "Ed25519", X = "unused" }]
        });
        var client = CreateClient(new Dictionary<string, (string body, HttpStatusCode status)>
        {
            ["/.well-known/ohpp/metadata"] = (OhppJsonSerialiser.Serialise(CreateMetadata()), HttpStatusCode.OK),
            ["/.well-known/ohpp/keys"] = (jwks, HttpStatusCode.OK)
        });

        var result = await client.VerifyAttestationAsync(envelope, ResolverBaseUrl);

        result.Valid.Should().BeFalse();
    }

    [Fact]
    public async Task VerifyAttestation_MalformedJwks_ReturnsInvalid()
    {
        var client = CreateClient(new Dictionary<string, (string body, HttpStatusCode status)>
        {
            ["/.well-known/ohpp/metadata"] = (OhppJsonSerialiser.Serialise(CreateMetadata()), HttpStatusCode.OK),
            ["/.well-known/ohpp/keys"] = ("{not-json", HttpStatusCode.OK)
        });

        var result = await client.VerifyAttestationAsync(CreateEnvelope("key-1"), ResolverBaseUrl);

        result.Valid.Should().BeFalse();
        result.Error.Should().Contain("JWKS");
    }

    [Theory]
    [InlineData("auto-approved", ResolutionMethod.AutoApproved)]
    [InlineData("autoApproved", ResolutionMethod.LegacyAutoApproved)]
    public async Task GetStatus_AutomatedMethod_RoundTripsAndVerifies(string wireMethod, ResolutionMethod expectedMethod)
    {
        var inner = HistoricalInner(expectedMethod);
        var signed = SignHistorical(inner, wireMethod);
        var envelopeJson = OhppJsonSerialiser.Serialise(signed.Envelope);
        envelopeJson.Should().Contain($"\"method\":\"{wireMethod}\"");
        var statusJson = "{\"status\":\"resolved\",\"attestation\":" + envelopeJson + "}";
        var client = HistoricalClient(
            signed.JwksJson,
            [("/api/participate/req-hist-1/status", statusJson)]);

        var status = await client.GetStatusAsync("req-hist-1", ResolverBaseUrl, "app-token");

        status.Success.Should().BeTrue();
        status.Attestation.Should().NotBeNull();
        status.Attestation!.InnerAttestation.Resolution.Method.Should().Be(expectedMethod);
        var roundTrippedJson = OhppJsonSerialiser.Serialise(status.Attestation);
        roundTrippedJson.Should().Be(envelopeJson);
        var roundTripped = OhppJsonSerialiser.Deserialise<AttestationEnvelope>(roundTrippedJson);

        var result = await client.VerifyAttestationAsync(roundTripped!, ResolverBaseUrl);
        result.Valid.Should().BeTrue();
        result.Error.Should().BeNull();
    }

    [Fact]
    public async Task VerifyAttestation_HistoricalSpellingWithCanonicalSignature_ReturnsFalseWithoutRewritingStoredRecord()
    {
        // The stored record keeps the historical spelling; a signature made
        // over the canonical spelling must not validate it. No alias retry,
        // no rewrite of the stored record to make it pass.
        var inner = HistoricalInner(ResolutionMethod.LegacyAutoApproved);
        var signed = SignHistorical(inner, "auto-approved");
        var storedJson = OhppJsonSerialiser.Serialise(signed.Envelope);
        storedJson.Should().Contain("\"method\":\"autoApproved\"");
        var client = HistoricalClient(signed.JwksJson);

        var result = await client.VerifyAttestationAsync(signed.Envelope, ResolverBaseUrl);

        result.Valid.Should().BeFalse();
        OhppJsonSerialiser.Serialise(signed.Envelope).Should().Be(storedJson);
        signed.Envelope.InnerAttestation.Resolution.Method
            .Should().Be(ResolutionMethod.LegacyAutoApproved);
    }

    private sealed record HistoricalSignedResult(AttestationEnvelope Envelope, string JwksJson);

    private static ParticipationAttestation HistoricalInner(ResolutionMethod method) => new()
    {
        Id = "att-hist-1",
        RequestId = "req-hist-1",
        Version = "1.0",
        Decision = new DecisionInfo
        {
            SelectedOption = "confirm",
            Timestamp = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)
        },
        Resolution = new ResolutionInfo
        {
            Method = method,
            Endpoint = new EndpointInfo { Type = "device", Id = "dev-hist-1" },
            AutoApproveRule = "test-rule"
        },
        Signature = new SignatureInfo
        {
            Algorithm = SignatureAlgorithm.ES256,
            Value = "device-sig-placeholder",
            KeyId = "device-key-hist"
        },
        IssuedAt = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)
    };

    // Signs the inner attestation exactly as a resolver producing the given
    // wire spelling of resolution.method would: canonical bytes with the
    // method value set literally, independent of the serializer under test.
    private static HistoricalSignedResult SignHistorical(ParticipationAttestation inner, string wireMethod)
    {
        var canonical = CanonicalWithWireMethod(inner, wireMethod);
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var parameters = ecdsa.ExportParameters(false);
        var signatureBytes = ecdsa.SignData(Encoding.UTF8.GetBytes(canonical), HashAlgorithmName.SHA256);
        var envelope = new AttestationEnvelope
        {
            InnerAttestation = inner,
            OuterSignature = new SignatureInfo
            {
                Algorithm = SignatureAlgorithm.ES256,
                Value = Base64UrlEncode(signatureBytes),
                KeyId = "test-key-hist"
            },
            IssuedAt = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)
        };
        var jwks = new JwkSet
        {
            Keys = new[]
            {
                new Jwk
                {
                    Kty = "EC",
                    Kid = "test-key-hist",
                    Alg = "ES256",
                    Use = "sig",
                    Crv = "P-256",
                    X = Base64UrlEncode(parameters.Q.X!),
                    Y = Base64UrlEncode(parameters.Q.Y!)
                }
            }
        };
        return new HistoricalSignedResult(envelope, OhppJsonSerialiser.Serialise(jwks));
    }

    private static string CanonicalWithWireMethod(ParticipationAttestation inner, string wireMethod)
    {
        var canonical = OhppJsonSerialiser.SerialiseCanonical(inner);
        var node = JsonNode.Parse(canonical)!.AsObject();
        node["resolution"]!.AsObject()["method"] = wireMethod;
        return node.ToJsonString(new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    private static OhppRequesterClient HistoricalClient(
        string jwksJson,
        IReadOnlyList<(string Path, string Body)>? extraResponses = null)
    {
        var responses = new Dictionary<string, (string body, HttpStatusCode status)>
        {
            ["/.well-known/ohpp/metadata"] = (OhppJsonSerialiser.Serialise(CreateMetadata()), HttpStatusCode.OK),
            ["/.well-known/ohpp/keys"] = (jwksJson, HttpStatusCode.OK)
        };
        if (extraResponses is not null)
        {
            foreach (var (path, body) in extraResponses)
                responses[path] = (body, HttpStatusCode.OK);
        }
        return CreateClient(responses);
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static ParticipationRequest CreateRequest(string version = ProtocolConstants.Version) => new()
    {
        Id = Guid.NewGuid().ToString(),
        Version = version,
        Validation = new ValidationInfo { UserId = "demo-user" },
        Requester = new RequesterInfo { AppId = "requester.test" },
        Action = new ActionInfo { Summary = "Test request" },
        Type = RequestType.Text,
        CreatedAt = DateTimeOffset.UtcNow
    };

    private static AttestationEnvelope CreateEnvelope(string keyId, SignatureAlgorithm algorithm = SignatureAlgorithm.ES256)
    {
        var inner = new ParticipationAttestation
        {
            Id = "att-test",
            RequestId = "request-test",
            Version = ProtocolConstants.Version,
            Decision = new DecisionInfo { Timestamp = DateTimeOffset.UtcNow },
            Resolution = new ResolutionInfo
            {
                Method = ResolutionMethod.Direct,
                Endpoint = new EndpointInfo { Type = "device", Id = "device-test" }
            },
            Signature = new SignatureInfo { Algorithm = SignatureAlgorithm.ES256, Value = "inner", KeyId = "device-key" },
            IssuedAt = DateTimeOffset.UtcNow
        };
        return new AttestationEnvelope
        {
            InnerAttestation = inner,
            OuterSignature = new SignatureInfo { Algorithm = algorithm, Value = "outer", KeyId = keyId },
            IssuedAt = DateTimeOffset.UtcNow
        };
    }

    private static OhppRequesterClient CreateClient(Dictionary<string, (string body, HttpStatusCode status)> responses)
    {
        var httpClient = new HttpClient(new MultiResponseHandler(responses)) { BaseAddress = new Uri(ResolverBaseUrl) };
        return new OhppRequesterClient(httpClient, new EndpointDiscovery(httpClient));
    }

    private sealed class MultiResponseHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, (string body, HttpStatusCode status)> _responses;
        private readonly List<HttpRequestMessage>? _capturedRequests;
        private readonly List<string>? _capturedBodies;

        public MultiResponseHandler(Dictionary<string, (string body, HttpStatusCode status)> responses)
        {
            _responses = responses;
        }

        public MultiResponseHandler(
            Dictionary<string, (string body, HttpStatusCode status)> responses,
            List<HttpRequestMessage> capturedRequests,
            List<string> capturedBodies)
        {
            _responses = responses;
            _capturedRequests = capturedRequests;
            _capturedBodies = capturedBodies;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (_capturedRequests is not null && _capturedBodies is not null)
            {
                _capturedRequests.Add(request);
                _capturedBodies.Add(request.Content is null
                    ? string.Empty
                    : await request.Content.ReadAsStringAsync(cancellationToken));
            }

            var path = request.RequestUri!.AbsolutePath;
            if (_responses.TryGetValue(path, out var response))
            {
                var body = response.body;
            if (request.Method == HttpMethod.Post && path == "/api/participate" && body.Contains("__echo__"))
            {
                var sent = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
                using var sentDoc = JsonDocument.Parse(sent);
                var rootEl = sentDoc.RootElement.TryGetProperty("payload", out var pl) && pl.ValueKind == JsonValueKind.String
                    ? JsonDocument.Parse(pl.GetString()!).RootElement.Clone()
                    : sentDoc.RootElement;
                var sentId = rootEl.GetProperty("id").GetString();
                body = "{\"requestId\":\"" + sentId + "\"}";
            }
            return new HttpResponseMessage(response.status)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }
}
