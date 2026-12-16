using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OHPP.Protocol;
using OHPP.Protocol.Models;
using OHPP.Protocol.Serialisation;
using Xunit;

namespace OHPP.Sdk.Tests.Unit;

public sealed class ConformanceBundleTests
{
    private const string Resolver = "https://synthetic-resolver.test";
    private const string Token = "synthetic-conformance-token";
    private const string ParticipatePath = "/conformance/participate";
    private const string KeysPath = "/conformance/keys";

    private static readonly Dictionary<string, ExpectedCase> Expectations = new(StringComparer.Ordinal)
    {
        ["direct-select"] = new(RequestType.Select, ResolutionMethod.Direct, Choice: "blue"),
        ["direct-multiselect"] = new(RequestType.Multiselect, ResolutionMethod.Direct, Choices: ["blue", "green"]),
        ["direct-text"] = new(RequestType.Text, ResolutionMethod.Direct, Value: "café"),
        ["automatic-select"] = new(RequestType.Select, ResolutionMethod.AutoApproved, Choice: "green"),
        ["delegated-select"] = new(RequestType.Select, ResolutionMethod.Delegated, Choice: "blue")
    };

    [Fact]
    public async Task Bundle_ResolvesThroughPublicSdkAndVerifiesSignedDecisions()
    {
        await VerifyBundle(BundlePath());
        var supplied = Environment.GetEnvironmentVariable("OHPP_CONFORMANCE_BUNDLE");
        if (!string.IsNullOrWhiteSpace(supplied))
            await VerifyBundle(supplied);
    }

    private static async Task VerifyBundle(string path)
    {
        using var bundle = JsonDocument.Parse(File.ReadAllText(path));
        var root = bundle.RootElement;
        var cases = root.GetProperty("cases").EnumerateArray().ToDictionary(
            item => item.GetProperty("name").GetString()!, StringComparer.Ordinal);
        Assert.Equal(Expectations.Keys.Order(StringComparer.Ordinal), cases.Keys.Order(StringComparer.Ordinal));

        using var handler = new BundleResolver(root.GetProperty("jwks"), cases.Values);
        using var http = new HttpClient(handler);
        IOhppRequesterClient client = new OhppRequesterClient(http, new EndpointDiscovery(http));
        var verified = new Dictionary<string, AttestationEnvelope>(StringComparer.Ordinal);

        foreach (var (name, expected) in Expectations)
        {
            var request = Read<ParticipationRequest>(cases[name].GetProperty("request"));
            Assert.Equal("1.0", request.Version);
            Assert.Equal(expected.Type, request.Type);
            if (expected.Type is RequestType.Select or RequestType.Multiselect)
            {
                Assert.Contains(request.Options!, option => option.Key == "blue");
                Assert.Contains(request.Options!, option => option.Key == "green");
            }

            var submitted = await client.SendRequestAsync(request, Resolver, Token);
            Assert.True(submitted.Success, $"{name}: {submitted.Error}");
            var expectedId = Guid.Parse(request.Id).ToString();
            Assert.Equal(expectedId, submitted.RequestId);
            var status = await client.GetStatusAsync(expectedId, Resolver, Token);
            Assert.True(status.Success, $"{name}: {status.Error}");
            Assert.Equal(RequestStatus.Resolved, status.Status);
            var envelope = Assert.IsType<AttestationEnvelope>(status.Attestation);
            var result = await client.VerifyRequestAttestationAsync(envelope, expectedId, Resolver);
            Assert.True(result.Valid, $"{name}: {result.Error}");
            verified.Add(name, envelope);

            // GetStatusAsync returns transport projections. Read the decision only from verified evidence.
            var signed = envelope.InnerAttestation;
            Assert.Equal(request.Version, signed.Version);
            Assert.Equal(expected.Method, signed.Resolution.Method);
            Assert.Equal(expected.Choice, signed.Decision.SelectedOption);
            Assert.Equal(expected.Choices, signed.Decision.SelectedOptions);
            Assert.Equal(expected.Value, signed.Decision.Value);

            if (expected.Method == ResolutionMethod.Direct)
            {
                var device = await client.VerifyDirectDeviceAttestationAsync(envelope, expectedId, Resolver);
                Assert.True(device.Valid, $"{name}: {device.Error}");
            }
            else
            {
                Assert.Null(envelope.DeviceAttestation);
                Assert.False((await client.VerifyDirectAttestationAsync(envelope, expectedId, Resolver)).Valid);
                Assert.False((await client.VerifyDirectDeviceAttestationAsync(envelope, expectedId, Resolver)).Valid);
            }

            if (expected.Method == ResolutionMethod.AutoApproved)
            {
                Assert.False(string.IsNullOrWhiteSpace(signed.Resolution.AutoApproveRule));
            }
            if (expected.Method == ResolutionMethod.Delegated)
            {
                var nested = Assert.IsType<ParticipationAttestation>(signed.Resolution.DelegatedAttestation);
                Assert.Equal(ResolutionMethod.Direct, nested.Resolution.Method);
            }
        }

        // Reuse a known-good signature with the ID of a different submitted request.
        var direct = verified["direct-select"];
        var otherId = Read<ParticipationRequest>(cases["direct-text"].GetProperty("request")).Id;
        var mismatch = await client.VerifyRequestAttestationAsync(direct, otherId, Resolver);
        Assert.False(mismatch.Valid);
        Assert.False((await client.VerifyRequestAttestationAsync(direct, " ", Resolver)).Valid);

        // The Resolver's model signature stays valid while the supplied proof declares an unsupported algorithm.
        var statusJson = JsonNode.Parse(cases["direct-select"].GetProperty("status").GetRawText())!;
        var envelopeJson = statusJson["attestation"]!;
        envelopeJson["deviceAttestation"]!["outerSignature"]!["algorithm"] = "EdDSA";
        var unsupported = OhppJsonSerialiser.Deserialise<AttestationEnvelope>(envelopeJson.ToJsonString())!;
        var unsupportedResult = await client.VerifyRequestAttestationAsync(unsupported, direct.InnerAttestation.RequestId, Resolver);
        Assert.False(unsupportedResult.Valid);
        Assert.Contains("countersignature algorithm", unsupportedResult.Error);
    }

    private static string BundlePath()
    {
        const string relative = "docs/04-specification/examples/conformance.json";
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName, relative);
            if (File.Exists(path))
                return path;
        }
        throw new FileNotFoundException($"Missing conformance bundle {relative}.");
    }

    private static T Read<T>(JsonElement json) where T : class =>
        Assert.IsType<T>(OhppJsonSerialiser.Deserialise<T>(json.GetRawText()));

    private sealed record ExpectedCase(
        RequestType Type, ResolutionMethod Method, string? Choice = null, string[]? Choices = null, string? Value = null);

    // No sockets. The real SDK discovers the routes, submits each request and reads that request's status and keys.
    private sealed class BundleResolver(JsonElement jwks, IEnumerable<JsonElement> cases) : HttpMessageHandler
    {
        private readonly Dictionary<Guid, JsonElement> _cases = cases.ToDictionary(
            item => item.GetProperty("request").GetProperty("id").GetGuid());
        private readonly HashSet<Guid> _submitted = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken cancellationToken)
        {
            var uri = message.RequestUri!;
            Assert.Equal(Resolver, uri.GetLeftPart(UriPartial.Authority));
            if (message.Method == HttpMethod.Get && uri.AbsolutePath == "/.well-known/ohpp/metadata")
                return Json(HttpStatusCode.OK, OhppJsonSerialiser.Serialise(new ServiceMetadata
                {
                    Name = "Synthetic Conformance Resolver",
                    ProtocolVersion = new ProtocolVersionRange { Min = "1.0", Max = "1.0" },
                    Endpoints = new ServiceEndpoints
                    {
                        Participate = ParticipatePath,
                        ParticipateStatus = ParticipatePath + "/{requestId}/status",
                        Keys = KeysPath
                    }
                }));

            if (message.Method == HttpMethod.Get && uri.AbsolutePath == KeysPath)
                return Json(HttpStatusCode.OK, jwks.GetRawText());

            Assert.Equal("Bearer", message.Headers.Authorization?.Scheme);
            Assert.Equal(Token, message.Headers.Authorization?.Parameter);
            if (message.Method == HttpMethod.Post && uri.AbsolutePath == ParticipatePath)
            {
                using var wrapper = JsonDocument.Parse(await message.Content!.ReadAsStringAsync(cancellationToken));
                using var payload = JsonDocument.Parse(wrapper.RootElement.GetProperty("payload").GetString()!);
                var id = payload.RootElement.GetProperty("id").GetGuid();
                var request = _cases[id].GetProperty("request");
                Assert.Equal(request.GetProperty("version").GetString(), payload.RootElement.GetProperty("version").GetString());
                Assert.Equal(request.GetProperty("type").GetString(), payload.RootElement.GetProperty("type").GetString());
                Assert.True(_submitted.Add(id), $"Request {id} was submitted twice.");
                return Json(HttpStatusCode.Created, JsonSerializer.Serialize(new { requestId = id, status = "pending" }));
            }

            Assert.Equal(HttpMethod.Get, message.Method);
            var idText = Assert.Single(_submitted.Where(id => uri.AbsolutePath == $"{ParticipatePath}/{id}/status"));
            var status = _cases[idText].GetProperty("status");
            if (status.TryGetProperty("requestId", out var echoedId))
                Assert.Equal(idText, echoedId.GetGuid());
            return Json(HttpStatusCode.OK, status.GetRawText());
        }

        private static HttpResponseMessage Json(HttpStatusCode code, string body) => new(code)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
    }
}
