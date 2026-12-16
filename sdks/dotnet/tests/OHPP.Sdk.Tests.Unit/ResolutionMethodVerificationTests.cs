using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using OHPP.Protocol;
using OHPP.Protocol.Models;
using OHPP.Protocol.Serialisation;
using Xunit;

namespace OHPP.Sdk.Tests.Unit;

public sealed class ResolutionMethodVerificationTests
{
    private static readonly string ResolverBaseUrl = "https://resolver.test";
    private static readonly DateTimeOffset Ts = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    // Shared with Node: the two decision instants differ by one 100ns tick,
    // below a millisecond, so they must still be rejected as mismatched.
    private static readonly DateTimeOffset DotTickOuterTs =
        DateTimeOffset.Parse("2026-07-27T11:00:00.1234567Z", CultureInfo.InvariantCulture);
    private static readonly DateTimeOffset DotTickNestedTs =
        DateTimeOffset.Parse("2026-07-27T11:00:00.1234568Z", CultureInfo.InvariantCulture);
    private const string Req = "req-1";
    private const string ResolverKid = "resolver-key-1";
    private const string OtherKid = "resolver-key-2";

    private static SignatureInfo Sig(string value, string keyId = ResolverKid) => new()
    {
        Algorithm = SignatureAlgorithm.ES256,
        Value = value,
        KeyId = keyId
    };

    private static ParticipationAttestation NestedDirect(
        string requestId = Req,
        string endpointId = "web:delegate-1",
        string? selectedOption = "confirm",
        DateTimeOffset? timestamp = null,
        ResolutionMethod method = ResolutionMethod.Direct,
        string? autoApproveRule = null,
        string endpointType = "browser",
        string version = "1.0") => new()
    {
        Id = "att-nested",
        RequestId = requestId,
        Version = version,
        Decision = new DecisionInfo { SelectedOption = selectedOption, Timestamp = timestamp ?? Ts },
        Resolution = new ResolutionInfo
        {
            Method = method,
            AutoApproveRule = autoApproveRule,
            Endpoint = new EndpointInfo { Type = endpointType, Id = endpointId }
        },
        Signature = Sig("nested-marker", "web:delegate-1"),
        IssuedAt = Ts
    };

    private static string Sign(ECDsa key, ParticipationAttestation inner) =>
        Base64UrlEncode(key.SignData(
            Encoding.UTF8.GetBytes(OhppJsonSerialiser.SerialiseCanonical(inner)),
            HashAlgorithmName.SHA256));

    private sealed record Minted(
        AttestationEnvelope Envelope,
        string JwksJson,
        ECDsa ResolverKey,
        ECDsa OtherKey,
        string ResolverKid,
        string OtherKid);

    private static Minted MintDelegated(
        ParticipationAttestation? nested = null,
        bool omitDelegatedSignature = false,
        bool nestSignedByOther = false,
        bool outerKeyIsOther = false,
        Func<string, string>? delegatedValueTransform = null,
        bool requireUrlSafeCharacter = false,
        DateTimeOffset? outerTimestamp = null)
    {
        var resolverKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var otherKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var nestedAtt = nested ?? NestedDirect();
        var nestedBytes = Encoding.UTF8.GetBytes(OhppJsonSerialiser.SerialiseCanonical(nestedAtt));
        var signingKey = nestSignedByOther ? otherKey : resolverKey;
        var delegatedSig = Base64UrlEncode(signingKey.SignData(nestedBytes, HashAlgorithmName.SHA256));
        if (requireUrlSafeCharacter)
        {
            // The standard-alphabet variant is only meaningful when the
            // canonical form actually contains '-' or '_'; re-sign (ECDSA
            // signing is randomised) until one appears.
            var attempts = 0;
            while (!delegatedSig.Contains('-') && !delegatedSig.Contains('_') && attempts++ < 200)
                delegatedSig = Base64UrlEncode(signingKey.SignData(nestedBytes, HashAlgorithmName.SHA256));
        }
        if (delegatedValueTransform is not null)
            delegatedSig = delegatedValueTransform(delegatedSig);

        var inner = new ParticipationAttestation
        {
            Id = "att-outer",
            RequestId = Req,
            Version = "1.0",
            Decision = new DecisionInfo { SelectedOption = "confirm", Timestamp = outerTimestamp ?? Ts },
            Resolution = new ResolutionInfo
            {
                Method = ResolutionMethod.Delegated,
                Endpoint = new EndpointInfo { Type = "browser", Id = "web:owner-1" },
                DelegatedTo = "delegate-1",
                DelegatedAttestation = nestedAtt,
                DelegatedSignature = omitDelegatedSignature
                    ? null
                    : new SignatureInfo
                    {
                        Algorithm = SignatureAlgorithm.ES256,
                        Value = delegatedSig,
                        KeyId = nestSignedByOther ? OtherKid : ResolverKid
                    }
            },
            Signature = Sig("browser-marker", "web:owner-1"),
            IssuedAt = Ts
        };
        var outerKey = outerKeyIsOther ? otherKey : resolverKey;
        var envelope = new AttestationEnvelope
        {
            InnerAttestation = inner,
            OuterSignature = Sig(Sign(outerKey, inner), outerKeyIsOther ? OtherKid : ResolverKid),
            IssuedAt = Ts
        };
        var resolverParams = resolverKey.ExportParameters(false);
        var otherParams = otherKey.ExportParameters(false);
        var jwks = new JwkSet
        {
            Keys =
            [
                new Jwk { Kty = "EC", Kid = ResolverKid, Alg = "ES256", Use = "sig", Crv = "P-256", X = Base64UrlEncode(resolverParams.Q.X!), Y = Base64UrlEncode(resolverParams.Q.Y!) },
                new Jwk { Kty = "EC", Kid = OtherKid, Alg = "ES256", Use = "sig", Crv = "P-256", X = Base64UrlEncode(otherParams.Q.X!), Y = Base64UrlEncode(otherParams.Q.Y!) }
            ]
        };
        return new Minted(envelope, OhppJsonSerialiser.Serialise(jwks), resolverKey, otherKey, ResolverKid, OtherKid);
    }

    private static Minted MintDirectWithDelegationField(bool includeDelegatedSignature)
    {
        var resolverKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var inner = new ParticipationAttestation
        {
            Id = "att-direct",
            RequestId = Req,
            Version = "1.0",
            Decision = new DecisionInfo { SelectedOption = "confirm", Timestamp = Ts },
            Resolution = new ResolutionInfo
            {
                Method = ResolutionMethod.Direct,
                Endpoint = new EndpointInfo { Type = "device", Id = "dev-1" },
                DelegatedSignature = includeDelegatedSignature ? Sig("bogus") : null
            },
            Signature = Sig("device-marker", "dev-1"),
            IssuedAt = Ts
        };
        var envelope = new AttestationEnvelope
        {
            InnerAttestation = inner,
            OuterSignature = Sig(Sign(resolverKey, inner)),
            IssuedAt = Ts
        };
        var p = resolverKey.ExportParameters(false);
        var jwks = new JwkSet
        {
            Keys = [new Jwk { Kty = "EC", Kid = ResolverKid, Alg = "ES256", Use = "sig", Crv = "P-256", X = Base64UrlEncode(p.Q.X!), Y = Base64UrlEncode(p.Q.Y!) }]
        };
        return new Minted(envelope, OhppJsonSerialiser.Serialise(jwks), resolverKey, resolverKey, ResolverKid, OtherKid);
    }

    private static Minted MintAutomated(string? rule)
    {
        var resolverKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var inner = new ParticipationAttestation
        {
            Id = "att-auto",
            RequestId = Req,
            Version = "1.0",
            Decision = new DecisionInfo { SelectedOption = "confirm", Timestamp = Ts },
            Resolution = new ResolutionInfo
            {
                Method = ResolutionMethod.AutoApproved,
                Endpoint = new EndpointInfo { Type = "device", Id = "dev-1" },
                AutoApproveRule = rule
            },
            Signature = Sig("marker", "dev-1"),
            IssuedAt = Ts
        };
        var envelope = new AttestationEnvelope
        {
            InnerAttestation = inner,
            OuterSignature = Sig(Sign(resolverKey, inner)),
            IssuedAt = Ts
        };
        var p = resolverKey.ExportParameters(false);
        var jwks = new JwkSet
        {
            Keys = [new Jwk { Kty = "EC", Kid = ResolverKid, Alg = "ES256", Use = "sig", Crv = "P-256", X = Base64UrlEncode(p.Q.X!), Y = Base64UrlEncode(p.Q.Y!) }]
        };
        return new Minted(envelope, OhppJsonSerialiser.Serialise(jwks), resolverKey, resolverKey, ResolverKid, OtherKid);
    }

    private static Minted MintDirect()
    {
        var resolverKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var inner = new ParticipationAttestation
        {
            Id = "att-direct",
            RequestId = Req,
            Version = "1.0",
            Decision = new DecisionInfo { SelectedOption = "confirm", Timestamp = Ts },
            Resolution = new ResolutionInfo
            {
                Method = ResolutionMethod.Direct,
                Endpoint = new EndpointInfo { Type = "browser", Id = "web:user-1" }
            },
            Signature = Sig("browser-marker", "web:user-1"),
            IssuedAt = Ts
        };
        var envelope = new AttestationEnvelope
        {
            InnerAttestation = inner,
            OuterSignature = Sig(Sign(resolverKey, inner)),
            IssuedAt = Ts
        };
        var p = resolverKey.ExportParameters(false);
        var jwks = new JwkSet
        {
            Keys = [new Jwk { Kty = "EC", Kid = ResolverKid, Alg = "ES256", Use = "sig", Crv = "P-256", X = Base64UrlEncode(p.Q.X!), Y = Base64UrlEncode(p.Q.Y!) }]
        };
        return new Minted(envelope, OhppJsonSerialiser.Serialise(jwks), resolverKey, resolverKey, ResolverKid, OtherKid);
    }

    private static OhppRequesterClient CreateClient(string jwksJson)
    {
        var metadata = new ServiceMetadata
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
        var handler = new MultiResponseHandler(new Dictionary<string, (string body, HttpStatusCode status)>
        {
            ["/.well-known/ohpp/metadata"] = (OhppJsonSerialiser.Serialise(metadata), HttpStatusCode.OK),
            ["/.well-known/ohpp/keys"] = (jwksJson, HttpStatusCode.OK)
        });
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri(ResolverBaseUrl) };
        return new OhppRequesterClient(httpClient, new EndpointDiscovery(httpClient));
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    // 64 signature bytes encode to 86 unpadded chars; the last char carries
    // 2 data bits, so its low 4 bits must be zero in canonical form.
    // Flipping a low bit keeps the decoded bytes identical (permissive
    // decoders ignore the trailing bits) but is not canonical: re-encoding
    // the bytes yields a different last character.
    private static string NonCanonicalTrailingBits(string value)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
        var index = alphabet.IndexOf(value[^1]);
        Assert.Equal(0, index % 16);
        return value[..^1] + alphabet[index + 1];
    }

    [Fact]
    public async Task VerifyAttestation_DelegatedValidSameIssuerNestedSignature_Verifies()
    {
        var minted = MintDelegated();
        try
        {
            var roundTripped = OhppJsonSerialiser.Deserialise<AttestationEnvelope>(
                OhppJsonSerialiser.Serialise(minted.Envelope));
            var result = await CreateClient(minted.JwksJson)
                .VerifyAttestationAsync(roundTripped!, ResolverBaseUrl);
            result.Valid.Should().BeTrue(result.Error);
        }
        finally { minted.ResolverKey.Dispose(); minted.OtherKey.Dispose(); }
    }

    // Issue 3 parity: Node's strictBase64urlDecode accepts only canonical
    // unpadded base64url. Each variant below decodes to the same valid
    // ES256 bytes under permissive decoding (and the outer signature is
    // re-signed over the mutated value), so only strict canonical
    // rejection can fail verification.
    [Theory]
    [InlineData("padded")]
    [InlineData("standard")]
    [InlineData("whitespace")]
    [InlineData("trailing-bits")]
    public async Task VerifyAttestation_DelegatedSignatureNonCanonicalBase64Url_Rejected(string variant)
    {
        Func<string, string> transform = variant switch
        {
            "padded" => value => value + "==",
            "standard" => value => value.Replace('-', '+').Replace('_', '/'),
            "whitespace" => value => value[..10] + " " + value[10..],
            "trailing-bits" => NonCanonicalTrailingBits,
            _ => throw new ArgumentOutOfRangeException(nameof(variant), variant, null)
        };
        var minted = MintDelegated(
            delegatedValueTransform: transform,
            requireUrlSafeCharacter: variant == "standard");
        try
        {
            if (variant == "standard")
            {
                var value = minted.Envelope.InnerAttestation.Resolution.DelegatedSignature!.Value;
                (value.Contains('+') || value.Contains('/')).Should().BeTrue(
                    "the standard-alphabet variant must differ from canonical");
            }
            var result = await CreateClient(minted.JwksJson)
                .VerifyAttestationAsync(minted.Envelope, ResolverBaseUrl);
            result.Valid.Should().BeFalse();
        }
        finally { minted.ResolverKey.Dispose(); minted.OtherKey.Dispose(); }
    }

    [Fact]
    public async Task VerifyAttestation_DelegatedMissingSignatureOrNested_Rejected()
    {
        var missingSig = MintDelegated(omitDelegatedSignature: true);
        var result1 = await CreateClient(missingSig.JwksJson)
            .VerifyAttestationAsync(missingSig.Envelope, ResolverBaseUrl);
        result1.Valid.Should().BeFalse();
        missingSig.ResolverKey.Dispose(); missingSig.OtherKey.Dispose();

        var minted = MintDelegated();
        var noNested = new AttestationEnvelope
        {
            InnerAttestation = new ParticipationAttestation
            {
                Id = minted.Envelope.InnerAttestation.Id,
                RequestId = Req,
                Version = "1.0",
                Decision = new DecisionInfo { SelectedOption = "confirm", Timestamp = Ts },
                Resolution = new ResolutionInfo
                {
                    Method = ResolutionMethod.Delegated,
                    Endpoint = new EndpointInfo { Type = "browser", Id = "web:owner-1" },
                    DelegatedTo = "delegate-1",
                    DelegatedSignature = minted.Envelope.InnerAttestation.Resolution.DelegatedSignature
                },
                Signature = minted.Envelope.InnerAttestation.Signature,
                IssuedAt = Ts
            },
            OuterSignature = minted.Envelope.OuterSignature,
            IssuedAt = Ts
        };
        // Re-sign outer over the altered inner so only the shape/proof is wrong.
        noNested = new AttestationEnvelope
        {
            InnerAttestation = noNested.InnerAttestation,
            OuterSignature = Sig(Sign(minted.ResolverKey, noNested.InnerAttestation)),
            IssuedAt = Ts
        };
        var result2 = await CreateClient(minted.JwksJson)
            .VerifyAttestationAsync(noNested, ResolverBaseUrl);
        result2.Valid.Should().BeFalse();
        minted.ResolverKey.Dispose(); minted.OtherKey.Dispose();
    }

    [Fact]
    public async Task VerifyAttestation_DelegatedNestedWrongIssuer_Rejected()
    {
        // Delegated signature made by a different (also-trusted) issuer key,
        // while the outer signature uses the primary issuer. Must fail:
        // nested proof is verified only against the outer issuer.
        var minted = MintDelegated(nestSignedByOther: true);
        try
        {
            var result = await CreateClient(minted.JwksJson)
                .VerifyAttestationAsync(minted.Envelope, ResolverBaseUrl);
            result.Valid.Should().BeFalse();
        }
        finally { minted.ResolverKey.Dispose(); minted.OtherKey.Dispose(); }
    }

    [Fact]
    public async Task VerifyAttestation_DelegatedOuterSignedByOtherIssuerButNestedMatchesOuter_Verifies()
    {
        // Same-issuer property is relative to the outer signer: when the
        // envelope's outer issuer is the other key and the delegated
        // signature is by that same key, verification passes.
        var minted = MintDelegated(nestSignedByOther: true, outerKeyIsOther: true);
        try
        {
            var result = await CreateClient(minted.JwksJson)
                .VerifyAttestationAsync(minted.Envelope, ResolverBaseUrl);
            result.Valid.Should().BeTrue(result.Error);
        }
        finally { minted.ResolverKey.Dispose(); minted.OtherKey.Dispose(); }
    }

    [Fact]
    public async Task VerifyAttestation_DelegatedNestedBindingMismatch_Rejected()
    {
        var mintedRequest = MintDelegated(nested: NestedDirect(requestId: "req-other"));
        var r1 = await CreateClient(mintedRequest.JwksJson)
            .VerifyAttestationAsync(mintedRequest.Envelope, ResolverBaseUrl);
        r1.Valid.Should().BeFalse();
        mintedRequest.ResolverKey.Dispose(); mintedRequest.OtherKey.Dispose();

        var mintedDecision = MintDelegated(nested: NestedDirect(selectedOption: "deny"));
        var r2 = await CreateClient(mintedDecision.JwksJson)
            .VerifyAttestationAsync(mintedDecision.Envelope, ResolverBaseUrl);
        r2.Valid.Should().BeFalse();
        mintedDecision.ResolverKey.Dispose(); mintedDecision.OtherKey.Dispose();

        var mintedAutomated = MintDelegated(
            nested: NestedDirect(method: ResolutionMethod.AutoApproved, autoApproveRule: "r"));
        var r3 = await CreateClient(mintedAutomated.JwksJson)
            .VerifyAttestationAsync(mintedAutomated.Envelope, ResolverBaseUrl);
        r3.Valid.Should().BeFalse();
        mintedAutomated.ResolverKey.Dispose(); mintedAutomated.OtherKey.Dispose();

        // Both signatures are freshly minted and valid; only the decision
        // timestamps differ, by one tick (...4567Z outer vs ...4568Z nested).
        var mintedTimestamp = MintDelegated(
            nested: NestedDirect(timestamp: DotTickNestedTs),
            outerTimestamp: DotTickOuterTs);
        var r4 = await CreateClient(mintedTimestamp.JwksJson)
            .VerifyAttestationAsync(mintedTimestamp.Envelope, ResolverBaseUrl);
        r4.Valid.Should().BeFalse();
        mintedTimestamp.ResolverKey.Dispose(); mintedTimestamp.OtherKey.Dispose();
    }

    [Fact]
    public async Task VerifyAttestation_DirectWithDelegatedSignature_RejectedEvenThoughOuterValid()
    {
        var minted = MintDirectWithDelegationField(includeDelegatedSignature: true);
        try
        {
            var result = await CreateClient(minted.JwksJson)
                .VerifyAttestationAsync(minted.Envelope, ResolverBaseUrl);
            result.Valid.Should().BeFalse();
        }
        finally { minted.ResolverKey.Dispose(); }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task VerifyAttestation_AutomatedWithoutRule_Rejected(string? rule)
    {
        var minted = MintAutomated(rule);
        try
        {
            var result = await CreateClient(minted.JwksJson)
                .VerifyAttestationAsync(minted.Envelope, ResolverBaseUrl);
            result.Valid.Should().BeFalse();
        }
        finally { minted.ResolverKey.Dispose(); }
    }

    [Fact]
    public async Task VerifyAttestation_AutomatedWithRule_VerifiesGeneric()
    {
        var minted = MintAutomated("user rule");
        try
        {
            var result = await CreateClient(minted.JwksJson)
                .VerifyAttestationAsync(minted.Envelope, ResolverBaseUrl);
            result.Valid.Should().BeTrue(result.Error);
        }
        finally { minted.ResolverKey.Dispose(); }
    }

    [Fact]
    public async Task VerifyDirectDevice_DelegatedResult_WrongRequestId_Rejected()
    {
        var minted = MintDelegated();
        try
        {
            var result = await CreateClient(minted.JwksJson)
                .VerifyDirectDeviceAttestationAsync(
                    minted.Envelope, "req-other", ResolverBaseUrl);
            result.Valid.Should().BeFalse();
        }
        finally { minted.ResolverKey.Dispose(); minted.OtherKey.Dispose(); }
    }

    [Fact]
    public async Task VerifyDirect_BrowserDirectWithoutDeviceProof_Verifies()
    {
        var minted = MintDirect();
        try
        {
            var result = await CreateClient(minted.JwksJson)
                .VerifyDirectAttestationAsync(minted.Envelope, Req, ResolverBaseUrl);
            result.Valid.Should().BeTrue(result.Error);
        }
        finally { minted.ResolverKey.Dispose(); }
    }

    [Fact]
    public async Task VerifyDirect_AutomatedResult_Rejected()
    {
        var minted = MintAutomated("user rule");
        try
        {
            var result = await CreateClient(minted.JwksJson)
                .VerifyDirectAttestationAsync(minted.Envelope, Req, ResolverBaseUrl);
            result.Valid.Should().BeFalse();
        }
        finally { minted.ResolverKey.Dispose(); }
    }

    [Fact]
    public async Task VerifyDirect_DelegatedResult_Rejected()
    {
        var minted = MintDelegated();
        try
        {
            var result = await CreateClient(minted.JwksJson)
                .VerifyDirectAttestationAsync(minted.Envelope, Req, ResolverBaseUrl);
            result.Valid.Should().BeFalse();
        }
        finally { minted.ResolverKey.Dispose(); minted.OtherKey.Dispose(); }
    }

    [Fact]
    public async Task VerifyDirect_MismatchedRequestId_Rejected()
    {
        var minted = MintDirect();
        try
        {
            var result = await CreateClient(minted.JwksJson)
                .VerifyDirectAttestationAsync(minted.Envelope, "req-other", ResolverBaseUrl);
            result.Valid.Should().BeFalse();
        }
        finally { minted.ResolverKey.Dispose(); }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task VerifyDirect_BlankExpectedRequestId_Rejected(string? expectedRequestId)
    {
        var minted = MintDirect();
        try
        {
            var result = await CreateClient(minted.JwksJson)
                .VerifyDirectAttestationAsync(minted.Envelope, expectedRequestId!, ResolverBaseUrl);
            result.Valid.Should().BeFalse();
        }
        finally { minted.ResolverKey.Dispose(); }
    }

    [Fact]
    public async Task VerifyDirect_SuppliedInvalidDeviceProof_Rejected()
    {
        var minted = MintDirect();
        try
        {
            var withBadDevice = new AttestationEnvelope
            {
                InnerAttestation = minted.Envelope.InnerAttestation,
                OuterSignature = minted.Envelope.OuterSignature,
                IssuedAt = Ts,
                DeviceAttestation = new DeviceAttestation
                {
                    SignedInner = "!!!not-base64url!!!",
                    OuterSignature = Sig("bogus")
                }
            };
            var result = await CreateClient(minted.JwksJson)
                .VerifyDirectAttestationAsync(withBadDevice, Req, ResolverBaseUrl);
            result.Valid.Should().BeFalse();
        }
        finally { minted.ResolverKey.Dispose(); }
    }

    private sealed class MultiResponseHandler(
        Dictionary<string, (string body, HttpStatusCode status)> responses) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (responses.TryGetValue(path, out var response))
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
