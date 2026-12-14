using FluentAssertions;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OHPP.Cli.Domain;
using OHPP.Cli.Infrastructure;
using OHPP.Cli.Presentation;
using OHPP.Cli.Services;
using OHPP.Protocol.Models;
using OHPP.Sdk;
using Xunit;

namespace OHPP.Cli.Tests.Unit;

public sealed class ChooseModeTests
{
    private static readonly Uri ProviderA = new("https://alternate.test:8443");
    private static readonly Uri ProviderB = new("https://resolver.test:8443");

    [Fact]
    public void ProviderList_ParsesCommaSeparatedHttpsOrigins()
    {
        var providers = ProviderList.Parse(" https://alternate.test:8443/, https://resolver.test:8443 ,https://alternate.test:8443");

        providers.Select(p => p.ToString()).Should().Equal(
            "https://alternate.test:8443/", "https://resolver.test:8443/");
    }

    [Fact]
    public void ProviderList_RejectsNonHttpsOrInvalid()
    {
        Action parse = () => ProviderList.Parse("http://insecure.test");
        parse.Should().Throw<ArgumentException>();
        foreach (var invalid in new[] { "https://host/path", "https://host?query", "https://host/#fragment" })
        {
            Action configure = () => ProviderList.Parse(invalid);
            configure.Should().Throw<ArgumentException>();
        }
        ProviderList.Parse("").Should().BeEmpty();
        ProviderList.Parse(null).Should().BeEmpty();
    }

    [Fact]
    public async Task ChooseTurn_LoginEnrollChallengePollSelectSignSubmit_ThenQuit()
    {
        var transport = new FakeTransport();
        var device = new FakeDeviceClient();
        var old = SelectRequest("service.test", "select");
        device.PendingQueue.Enqueue([old]);
        device.PendingQueue.Enqueue([old, SelectRequest("other.test"), SelectRequest(type: "multiselect")]);
        device.PendingQueue.Enqueue(new[] { SelectRequest() });
        var session = CreateSession(transport, device);
        using var input = new StringReader(string.Join("\n",
            "1", "demo-user", "cli-device", ValidChallengeUri(), "2", "q"));
        var output = new StringWriter();

        await session.RunAsync(new[] { ProviderA, ProviderB }, input, output,
            () => Task.FromResult<string?>("secret-pass"));

        var text = output.ToString();
        text.Should().Contain("1. https://alternate.test:8443/");
        text.Should().Contain("Choose provider (number, or q to quit): ");
        text.Should().Contain("Username: ");
        text.Should().Contain("Password: ");
        text.Should().Contain("Device name [cli]: ");
        text.Should().Contain("Paste registration URI: ");
        text.Should().Contain("[2] Decline");
        text.Should().Contain("Select option (number): ");
        text.Should().NotContain("secret-pass");
        text.Should().NotContain("access-token-123");
        text.Should().NotContain("device-token-456");

        transport.LoginUser.Should().Be("demo-user");
        transport.LoginPassword.Should().Be("secret-pass");
        transport.EnsureUserToken.Should().Be("access-token-123");
        transport.CreatedDeviceName.Should().Be("cli-device");
        transport.ProcessedChallengePayload.Should().NotBeNullOrWhiteSpace();
        transport.ProcessedChallengePayload.Should().NotContain("ohpp://");

        device.RegisteredPublicKey.Should().NotBeNull();
        device.SubmittedRequestId.Should().Be(SelectRequestId);
        using var submitted = JsonDocument.Parse(device.SubmittedPayload!);
        submitted.RootElement.GetProperty("decision").GetProperty("selectedOption").GetString().Should().Be("decline");
        submitted.RootElement.GetProperty("resolution").GetProperty("endpoint").GetProperty("id")
            .GetString().Should().Be(FakeTransport.EnrolledDeviceId.ToString());
    }

    [Fact]
    public async Task AmbiguousNewSelectRequestsRequireAnotherTurn()
    {
        var device = new FakeDeviceClient();
        device.PendingQueue.Enqueue([]);
        device.PendingQueue.Enqueue([SelectRequest(), SelectRequest(type: "select")]);
        using var input = new StringReader(string.Join("\n", "1", "user", "", ValidChallengeUri(), "1", "q"));
        await CreateSession(new FakeTransport(), device).RunAsync([ProviderA], input,
            TextWriter.Null, () => Task.FromResult<string?>("pw"));
        device.SubmittedPayload.Should().BeNull();
    }

    [Fact]
    public async Task ChooseTurn_InvalidChallenge_AbortsBeforeProcessChallenge()
    {
        var transport = new FakeTransport();
        var device = new FakeDeviceClient();
        var session = CreateSession(transport, device);
        using var input = new StringReader(string.Join("\n", "2", "u", "", "not-a-challenge", "q"));
        var output = new StringWriter();

        await session.RunAsync(new[] { ProviderA, ProviderB }, input, output,
            () => Task.FromResult<string?>("pw"));

        transport.LoginOrigin.Should().Be(ProviderB);
        transport.ProcessedChallengePayload.Should().BeNull();
        device.SubmittedPayload.Should().BeNull();
        output.ToString().Should().Contain("Challenge not accepted");
    }

    [Fact]
    public async Task ChooseMode_InvalidProviderChoiceReprompts_AndEofExits()
    {
        var transport = new FakeTransport();
        var session = CreateSession(transport, new FakeDeviceClient());
        using var input = new StringReader("9\nq\n");
        var output = new StringWriter();

        await session.RunAsync(new[] { ProviderA }, input, output,
            () => Task.FromResult<string?>("pw"));

        output.ToString().Should().Contain("Invalid provider choice");
        transport.LoginUser.Should().BeNull();

        using var eofInput = new StringReader("1\n");
        var eofOutput = new StringWriter();
        await session.RunAsync(new[] { ProviderA }, eofInput, eofOutput,
            () => Task.FromResult<string?>("pw"));
        eofOutput.ToString().Should().Contain("Username: ");
    }

    [Fact]
    public async Task RefusedKeyDoesNotLinkTheRequester()
    {
        var transport = new FakeTransport();
        var device = new FakeDeviceClient { AcceptKey = false };
        var session = CreateSession(transport, device);
        using var input = new StringReader(string.Join("\n", "1", "demo", "", ValidChallengeUri(), "q"));
        await session.RunAsync([ProviderA], input, TextWriter.Null, () => Task.FromResult<string?>("pw"));
        device.RegisteredPublicKey.Should().NotBeNull();
        transport.ProcessedChallengePayload.Should().BeNull();
    }

    private static readonly Guid SelectRequestId = Guid.NewGuid();


    private static void VerifyDirectSelectPayload(
        string attestationPayload, string deviceSignature, string publicKeyPem, Guid enrolledDeviceId, string expectedOption = "decline", Guid? expectedRequestId = null)
    {
        // attestationPayload must be the RAW JSON STRING (provider builds signedInner).
        attestationPayload.TrimStart().Should().StartWith("{");
        using var doc = JsonDocument.Parse(attestationPayload);
        var root = doc.RootElement;
        root.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(
            new[] { "id", "requestId", "version", "decision", "resolution", "issuedAt" },
            "exactly the six resolver-required fields, no signature/signedInner");
        var id = root.GetProperty("id").GetString()!;
        Guid.TryParseExact(id, "D", out _).Should().BeTrue();
        id[14].Should().Be('4', "UUID v4 version nibble (DeviceProofInput)");
        "89ab".Should().Contain(id[19].ToString().ToLowerInvariant(), "UUID variant nibble");
        root.GetProperty("requestId").GetString().Should().Be((expectedRequestId ?? SelectRequestId).ToString("D"));
        root.GetProperty("version").GetString().Should().Be("1.0");
        var decision = root.GetProperty("decision");
        decision.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(new[] { "selectedOption", "timestamp" });
        decision.GetProperty("selectedOption").GetString().Should().Be(expectedOption);
        decision.GetProperty("timestamp").GetString().Should().Be(root.GetProperty("issuedAt").GetString(),
            "issuedAt and decision.timestamp are the same instant string");
        var resolution = root.GetProperty("resolution");
        resolution.GetProperty("method").GetString().Should().Be("direct");
        resolution.GetProperty("endpoint").GetProperty("type").GetString().Should().Be("device");
        resolution.GetProperty("endpoint").GetProperty("id").GetString()
            .Should().Be(enrolledDeviceId.ToString("D"), "actual enrolled device id from POST /api/devices");

        // Signature exactly over the raw string's UTF-8 bytes, ES256 IEEE1363 (resolver DeviceProofInput).
        deviceSignature.Should().HaveLength(86, "64-byte base64url signature");
        var signatureBytes = Base64UrlDecode(deviceSignature);
        signatureBytes.Should().HaveCount(64);
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportFromPem(publicKeyPem);
        ecdsa.VerifyData(Encoding.UTF8.GetBytes(attestationPayload), signatureBytes, HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation)
            .Should().BeTrue("submitted signature verifies over exact payload bytes with registered key");
    }

    private static byte[] Base64UrlDecode(string encoded)
    {
        var base64 = encoded.Replace('-', '+').Replace('_', '/');
        switch (base64.Length % 4) { case 2: base64 += "=="; break; case 3: base64 += "="; break; }
        return Convert.FromBase64String(base64);
    }

    [Fact]
    public void DirectBuilder_RawJsonSameMillisInstant_AndVerifiableSignature()
    {
        var generator = new Es256KeyPairGenerator();
        var (publicKey, privateKey) = generator.Generate();
        var requestId = Guid.NewGuid();
        var deviceId = Guid.Parse("44444444-4444-4444-8444-444444444444");
        var now = new DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.Zero).AddTicks(1234567);
        var builder = new DirectSelectAttestationBuilder();

        var (payload, signature) = builder.Build(requestId, deviceId, "approve", privateKey, now: now);

        // truncated to millisecond precision, still one shared instant
        using var doc = JsonDocument.Parse(payload);
        doc.RootElement.GetProperty("issuedAt").GetString().Should().Be("2026-12-01T09:30:00.123Z");
        doc.RootElement.GetProperty("decision").GetProperty("timestamp").GetString().Should().Be("2026-12-01T09:30:00.123Z");
        VerifyDirectSelectPayload(payload, signature, publicKey, deviceId, expectedOption: "approve", expectedRequestId: requestId);
    }

    private static IncomingRequest SelectRequest(string appId = "service.test", string type = "Select") => new()
    {
        RequestId = appId == "service.test" && type == "Select" ? SelectRequestId : Guid.NewGuid(),
        AppId = appId,
        Summary = "Choose a response",
        Type = type,
        Options = new[]
        {
            new OHPP.Cli.Domain.RequestOption { Key = "approve", Label = "Approve" },
            new OHPP.Cli.Domain.RequestOption { Key = "decline", Label = "Decline" }
        }
    };

    private static string ValidChallengeUri()
    {
        var challenge = new RegistrationChallenge
        {
            ChallengeId = Guid.NewGuid().ToString("N"),
            RequesterAppId = "service.test",
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
            CreatedAt = DateTimeOffset.UtcNow
        };
        return ChallengeGenerator.BuildChallengeUri(challenge);
    }

    private static ChooseSession CreateSession(FakeTransport transport, FakeDeviceClient device) => new(
        transport,
        _ => device,
        new Es256KeyPairGenerator(),
        new DirectSelectAttestationBuilder(),
        new ChallengeProcessor(),
        maxPolls: 3,
        pollDelay: TimeSpan.Zero);

    private sealed class FakeTransport : IChooseTransport
    {
        public Uri? LoginOrigin { get; private set; }
        public string? LoginUser { get; private set; }
        public string? LoginPassword { get; private set; }
        public string? EnsureUserToken { get; private set; }
        public string? CreatedDeviceName { get; private set; }
        public string? ProcessedChallengePayload { get; private set; }

        public Task<string?> LoginAsync(Uri origin, string username, string password, CancellationToken ct = default)
        {
            LoginOrigin = origin; LoginUser = username; LoginPassword = password;
            return Task.FromResult<string?>("access-token-123");
        }

        public Task<bool> EnsureUserAsync(Uri origin, string accessToken, CancellationToken ct = default)
        {
            EnsureUserToken = accessToken;
            return Task.FromResult(true);
        }

        public static readonly Guid EnrolledDeviceId = Guid.Parse("44444444-4444-4444-8444-444444444444");

        public Task<(string? DeviceToken, Guid DeviceId)> CreateDeviceAsync(Uri origin, string accessToken, string name, CancellationToken ct = default)
        {
            CreatedDeviceName = name;
            return Task.FromResult<(string?, Guid)>(("device-token-456", EnrolledDeviceId));
        }

        public Task<bool> ProcessChallengeAsync(Uri origin, string accessToken, string challengePayload, CancellationToken ct = default)
        {
            ProcessedChallengePayload = challengePayload;
            return Task.FromResult(true);
        }
    }

    private sealed class FakeDeviceClient : IResolverClient
    {
        public Queue<IReadOnlyList<IncomingRequest>> PendingQueue { get; } = new();
        public bool AcceptKey { get; init; } = true;
        public string? RegisteredPublicKey { get; private set; }
        public Guid? SubmittedRequestId { get; private set; }
        public string? SubmittedPayload { get; private set; }
        public string? SubmittedSignature { get; private set; }

        public Task<bool> RegisterPublicKeyAsync(string publicKeyPem, string algorithm, CancellationToken ct = default)
        {
            RegisteredPublicKey = publicKeyPem;
            return Task.FromResult(AcceptKey);
        }

        public Task<IReadOnlyList<IncomingRequest>?> GetPendingRequestsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<IncomingRequest>?>(
                PendingQueue.Count > 0 ? PendingQueue.Dequeue() : Array.Empty<IncomingRequest>());

        public Task<bool> SubmitAttestationAsync(Guid requestId, string attestationPayload, string signature, CancellationToken ct = default)
        {
            SubmittedRequestId = requestId; SubmittedPayload = attestationPayload; SubmittedSignature = signature;
            return Task.FromResult(true);
        }
    }
}
