using FluentAssertions;
using System.Net;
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
            "1", "alex@example.test", "cli-device", ValidChallengeUri(), "2", "q"));
        var output = new StringWriter();

        await session.RunAsync(new[] { ProviderA, ProviderB }, input, output,
            () => Task.FromResult<string?>("secret-pass"));

        var text = output.ToString();
        text.Should().Contain("1. https://alternate.test:8443/");
        text.Should().Contain("Choose provider (number, or q to quit): ");
        text.Should().Contain("Email: ");
        text.Should().Contain("Password: ");
        text.Should().Contain("Device name [cli]: ");
        text.Should().Contain("Paste registration URI: ");
        text.Should().Contain("[2] Decline");
        text.Should().Contain("Select option (number): ");
        text.Should().NotContain("secret-pass");
        text.Should().NotContain("access-token-123");
        text.Should().NotContain("device-token-456");

        transport.Logins.Should().Equal((ProviderA, "alex@example.test", "secret-pass"));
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
    public async Task World_ReusesOnlyTheChosenProvidersEnrollmentAcrossServices()
    {
        var transport = new FakeTransport();
        var first = new FakeDeviceClient();
        var second = new FakeDeviceClient();
        var stale = SelectRequest("other.test");
        var fresh = SelectRequest("other.test");
        first.PendingQueue.Enqueue([]);
        first.PendingQueue.Enqueue([SelectRequest()]);
        first.PendingQueue.Enqueue([stale]);
        first.PendingQueue.Enqueue([stale, fresh]);
        second.PendingQueue.Enqueue([]);
        second.PendingQueue.Enqueue([SelectRequest()]);
        var session = new ChooseSession(transport,
            config => (config.ResolverUrl, config.DeviceToken) switch
            {
                (var url, "device-token-456") when url == ProviderA.ToString() => first,
                (var url, "device-b") when url == ProviderB.ToString() => second,
                _ => throw new InvalidOperationException("Unexpected provider or device token.")
            },
            new Es256KeyPairGenerator(), new DirectSelectAttestationBuilder(), new ChallengeProcessor(),
            pollDelay: TimeSpan.Zero);
        using var input = new StringReader(string.Join("\n",
            "1", " guest@example.test ", "device-a", ValidChallengeUri(), "1",
            "2", "demo@ohpp.dev", "device-b", ValidChallengeUri(), "2",
            "1", ValidChallengeUri("other.test"), "2", "q"));
        var output = new StringWriter();

        var passwords = new Queue<string>(["guest", "demo"]);
        await session.RunAsync([ProviderA, ProviderB], input, output,
            () => Task.FromResult<string?>(passwords.Dequeue()), world: true);

        transport.Logins.Should().Equal((ProviderA, "guest@example.test", "guest"), (ProviderB, "demo@ohpp.dev", "demo"));
        transport.Enrollments.Should().Equal(ProviderA, ProviderB);
        transport.Challenges.Should().Equal((ProviderA, "access-token-123"), (ProviderB, "access-b"),
            (ProviderA, "access-token-123"));
        first.KeyRegistrations.Should().Be(1);
        second.KeyRegistrations.Should().Be(1);
        first.RegisteredPublicKey.Should().NotBe(second.RegisteredPublicKey);
        first.Submissions.Should().Equal(SelectRequestId, fresh.RequestId);
        VerifyDirectSelectPayload(first.SubmittedPayload!, first.SubmittedSignature!, first.RegisteredPublicKey!,
            FakeTransport.EnrolledDeviceId, "decline", fresh.RequestId);
        VerifyDirectSelectPayload(second.SubmittedPayload!, second.SubmittedSignature!, second.RegisteredPublicKey!,
            FakeTransport.OtherDeviceId);
        output.ToString().Should().Contain($"Signed in as guest@example.test at {ProviderA}", Exactly.Twice())
            .And.Contain($"Signed in as demo@ohpp.dev at {ProviderB}");
    }

    [Fact]
    public async Task World_ExpiredLoginRetainsDeviceAndRequiresAnotherExplicitLinkAndDecision()
    {
        var provider = new IdentityProvider(HttpStatusCode.OK, HttpStatusCode.Unauthorized, HttpStatusCode.OK);
        var device = new FakeDeviceClient();
        var stale = SelectRequest("other.test");
        var fresh = SelectRequest("other.test");
        device.PendingQueue.Enqueue([]);
        device.PendingQueue.Enqueue([SelectRequest()]);
        device.PendingQueue.Enqueue([]);
        device.PendingQueue.Enqueue([stale]);
        device.PendingQueue.Enqueue([stale, fresh]);
        var replacement = ValidChallengeUri("other.test");
        using var input = new StringReader(string.Join("\n",
            "2", "sam@example.test", "", ValidChallengeUri(), "1",
            "2", ValidChallengeUri("other.test"),
            "2", replacement, "2", "q"));
        var output = new StringWriter();
        var passwords = new Queue<string>(["first-pass", "fresh-pass"]);

        await CreateSession(provider.Transport, device).RunAsync([ProviderA, ProviderB], input, output,
            () => Task.FromResult<string?>(passwords.Dequeue()), world: true);

        provider.Logins.Should().Equal(("sam@example.test", "first-pass"), ("sam@example.test", "fresh-pass"));
        provider.Enrollments.Should().Be(1);
        provider.ChallengeTokens.Should().Equal("identity-1", "identity-1", "identity-2");
        provider.LastPayload.Should().Be(replacement.Split("challenge=")[1]);
        device.KeyRegistrations.Should().Be(1);
        device.Submissions.Should().Equal(SelectRequestId, fresh.RequestId);
        VerifyDirectSelectPayload(device.SubmittedPayload!, device.SubmittedSignature!, device.RegisteredPublicKey!,
            FakeTransport.OtherDeviceId, "decline", fresh.RequestId);
        output.ToString().Should().Contain($"Sign in again as sam@example.test at {ProviderB}")
            .And.NotContain("fresh-pass").And.NotContain("identity-2");
    }

    [Theory]
    [InlineData(true, HttpStatusCode.Forbidden)]
    [InlineData(true, HttpStatusCode.ServiceUnavailable)]
    [InlineData(false, HttpStatusCode.Unauthorized)]
    public async Task ChallengeFailure_DoesNotRenewOrReplay(bool world, HttpStatusCode status)
    {
        var provider = new IdentityProvider(status);
        var device = new FakeDeviceClient();
        using var input = new StringReader(string.Join("\n", "1", "sam@example.test", "", ValidChallengeUri(), "q"));
        var output = new StringWriter();

        await CreateSession(provider.Transport, device).RunAsync([ProviderB], input, output,
            () => Task.FromResult<string?>("pw"), world: world);

        output.ToString().Should().Contain("Challenge processing failed").And.Contain("Password: ", Exactly.Once());
        provider.Logins.Should().ContainSingle();
        provider.ChallengeTokens.Should().ContainSingle();
        device.Submissions.Should().BeEmpty();
    }

    [Fact]
    public async Task World_FailedReauthenticationCannotUseTheExpiredTokenOrReplaceTheAccount()
    {
        var provider = new IdentityProvider(HttpStatusCode.Unauthorized, HttpStatusCode.OK);
        var device = new FakeDeviceClient();
        device.PendingQueue.Enqueue([]);
        device.PendingQueue.Enqueue([]);
        device.PendingQueue.Enqueue([SelectRequest()]);
        using var input = new StringReader(string.Join("\n", "1", "sam@example.test", "", ValidChallengeUri(),
            "1", ValidChallengeUri()));
        var output = new StringWriter();
        var passwords = new Queue<string>(["first", "wrong", "correct"]);

        await CreateSession(provider.Transport, device).RunAsync([ProviderB], input, output,
            () => Task.FromResult<string?>(passwords.Dequeue()), world: true);

        output.ToString().Should().Contain("Sign-in failed").And.EndWith("Select option (number): ");
        provider.Logins.Should().Equal(("sam@example.test", "first"), ("sam@example.test", "wrong"), ("sam@example.test", "correct"));
        provider.ChallengeTokens.Should().Equal("identity-1", "identity-3");
        provider.Enrollments.Should().Be(1);
        device.KeyRegistrations.Should().Be(1);
        device.Submissions.Should().BeEmpty();
    }

    [Fact]
    public async Task World_InvalidFirstLinkKeepsTheSignedInDeviceForTheCorrectedLink()
    {
        var transport = new FakeTransport();
        var device = new FakeDeviceClient();
        using var input = new StringReader(string.Join("\n",
            "1", "alex@example.test", "", "invalid", "1", ValidChallengeUri(), "q"));
        var output = new StringWriter();

        await CreateSession(transport, device).RunAsync([ProviderA], input, output,
            () => Task.FromResult<string?>("pw"), world: true);

        output.ToString().Should().Contain("Challenge not accepted");
        transport.Enrollments.Should().ContainSingle();
        transport.Challenges.Should().ContainSingle();
    }

    [Fact]
    public async Task ChooseWithoutWorld_StartsFreshOnTheSameProvider()
    {
        var transport = new FakeTransport();
        var device = new FakeDeviceClient();
        using var input = new StringReader(string.Join("\n",
            "1", "alex@example.test", "", ValidChallengeUri(), "1", "sam@example.test", "", ValidChallengeUri(), "q"));

        await CreateSession(transport, device).RunAsync([ProviderA], input, TextWriter.Null,
            () => Task.FromResult<string?>("pw"));

        transport.Logins.Last().Email.Should().Be("sam@example.test");
        transport.Enrollments.Should().Equal(ProviderA, ProviderA);
        device.KeyRegistrations.Should().Be(2);
    }

    [Fact]
    public async Task AmbiguousNewSelectRequestsRequireAnotherTurn()
    {
        var device = new FakeDeviceClient();
        device.PendingQueue.Enqueue([]);
        device.PendingQueue.Enqueue([SelectRequest(), SelectRequest(type: "select")]);
        using var input = new StringReader(string.Join("\n", "1", "user@example.test", "", ValidChallengeUri(), "1", "q"));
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
        using var input = new StringReader(string.Join("\n", "2", "u@example.test", "", "not-a-challenge", "q"));
        var output = new StringWriter();

        await session.RunAsync(new[] { ProviderA, ProviderB }, input, output,
            () => Task.FromResult<string?>("pw"));

        transport.Logins.Single().Origin.Should().Be(ProviderB);
        transport.ProcessedChallengePayload.Should().BeNull();
        device.SubmittedPayload.Should().BeNull();
        output.ToString().Should().Contain("Challenge not accepted");
    }

    [Theory]
    [InlineData("demo")]
    [InlineData(" ")]
    public async Task SignIn_RequiresEmailBeforeAskingForPassword(string invalidEmail)
    {
        var transport = new FakeTransport();
        using var input = new StringReader($"1\n{invalidEmail}\nq\n");
        var output = new StringWriter();

        await CreateSession(transport, new FakeDeviceClient()).RunAsync([ProviderB], input, output,
            () => Task.FromResult<string?>("pw"));

        output.ToString().Should().Contain("Email: ").And.NotContain("Password: ").And.NotContain("Username");
        transport.Logins.Should().BeEmpty();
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
        transport.Logins.Should().BeEmpty();

        using var eofInput = new StringReader("1\n");
        var eofOutput = new StringWriter();
        await session.RunAsync(new[] { ProviderA }, eofInput, eofOutput,
            () => Task.FromResult<string?>("pw"));
        eofOutput.ToString().Should().Contain("Email: ");
    }

    [Fact]
    public async Task RefusedKeyDoesNotLinkTheRequester()
    {
        var transport = new FakeTransport();
        var device = new FakeDeviceClient { AcceptKey = false };
        var session = CreateSession(transport, device);
        using var input = new StringReader(string.Join("\n", "1", "guest@example.test", "", ValidChallengeUri(), "q"));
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

    private static string ValidChallengeUri(string appId = "service.test")
    {
        var challenge = new RegistrationChallenge
        {
            ChallengeId = Guid.NewGuid().ToString("N"),
            RequesterAppId = appId,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
            CreatedAt = DateTimeOffset.UtcNow
        };
        return ChallengeGenerator.BuildChallengeUri(challenge);
    }

    private static ChooseSession CreateSession(IChooseTransport transport, FakeDeviceClient device) => new(
        transport,
        _ => device,
        new Es256KeyPairGenerator(),
        new DirectSelectAttestationBuilder(),
        new ChallengeProcessor(),
        maxPolls: 3,
        pollDelay: TimeSpan.Zero);

    private sealed class IdentityProvider(params HttpStatusCode[] results)
    {
        public HttpChooseTransport Transport => new(() => new Handler(this));
        public List<(string Email, string Password)> Logins { get; } = [];
        public int Enrollments { get; private set; }
        public List<string?> ChallengeTokens { get; } = [];
        public string? LastPayload { get; private set; }

        private async Task<HttpResponseMessage> RespondAsync(HttpRequestMessage request, CancellationToken ct)
        {
            request.RequestUri!.GetLeftPart(UriPartial.Authority).Should().Be(ProviderB.GetLeftPart(UriPartial.Authority));
            switch (request.RequestUri.AbsolutePath)
            {
                case "/api/auth/login":
                    using (var login = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)))
                    {
                        request.Method.Should().Be(HttpMethod.Post);
                        login.RootElement.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("email", "password");
                        var email = login.RootElement.GetProperty("email").GetString()!;
                        var password = login.RootElement.GetProperty("password").GetString()!;
                        Logins.Add((email, password));
                        if (password == "wrong") return new(HttpStatusCode.Unauthorized);
                        return Json(new { accessToken = $"identity-{Logins.Count}" });
                    }
                case "/api/users/me":
                    return new(HttpStatusCode.OK);
                case "/api/devices":
                    Enrollments++;
                    return Json(new { deviceToken = "device-b", id = FakeTransport.OtherDeviceId });
                case "/api/registrations/process-challenge":
                    using (var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)))
                        LastPayload = body.RootElement.GetProperty("challengePayload").GetString();
                    ChallengeTokens.Add(request.Headers.Authorization?.Parameter);
                    return new(results[ChallengeTokens.Count - 1]);
                default:
                    throw new InvalidOperationException("Unexpected provider call.");
            }
        }

        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(value))
        };

        private sealed class Handler(IdentityProvider provider) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
                provider.RespondAsync(request, ct);
        }
    }

    private sealed class FakeTransport : IChooseTransport
    {
        public List<(Uri Origin, string Email, string Password)> Logins { get; } = [];
        public List<Uri> Enrollments { get; } = [];
        public List<(Uri, string)> Challenges { get; } = [];
        public static readonly Guid OtherDeviceId = Guid.NewGuid();
        public string? EnsureUserToken { get; private set; }
        public string? CreatedDeviceName { get; private set; }
        public string? ProcessedChallengePayload { get; private set; }

        public Task<string?> LoginAsync(Uri origin, string email, string password, CancellationToken ct = default)
        {
            Logins.Add((origin, email, password));
            return Task.FromResult<string?>(origin == ProviderA ? "access-token-123" : "access-b");
        }

        public Task<bool> EnsureUserAsync(Uri origin, string accessToken, CancellationToken ct = default)
        {
            EnsureUserToken = accessToken;
            return Task.FromResult(true);
        }

        public static readonly Guid EnrolledDeviceId = Guid.Parse("44444444-4444-4444-8444-444444444444");

        public Task<(string? DeviceToken, Guid DeviceId)> CreateDeviceAsync(Uri origin, string accessToken, string name, CancellationToken ct = default)
        {
            Enrollments.Add(origin);
            CreatedDeviceName = name;
            if (origin == ProviderB) return Task.FromResult<(string?, Guid)>(("device-b", OtherDeviceId));
            return Task.FromResult<(string?, Guid)>(("device-token-456", EnrolledDeviceId));
        }

        public Task<IdentityOperationResult> ProcessChallengeAsync(Uri origin, string accessToken, string challengePayload, CancellationToken ct = default)
        {
            Challenges.Add((origin, accessToken));
            ProcessedChallengePayload = challengePayload;
            return Task.FromResult(IdentityOperationResult.Succeeded);
        }
    }

    private sealed class FakeDeviceClient : IResolverClient
    {
        public Queue<IReadOnlyList<IncomingRequest>> PendingQueue { get; } = new();
        public int KeyRegistrations { get; private set; }
        public List<Guid> Submissions { get; } = [];
        public bool AcceptKey { get; init; } = true;
        public string? RegisteredPublicKey { get; private set; }
        public Guid? SubmittedRequestId { get; private set; }
        public string? SubmittedPayload { get; private set; }
        public string? SubmittedSignature { get; private set; }

        public Task<bool> RegisterPublicKeyAsync(string publicKeyPem, string algorithm, CancellationToken ct = default)
        {
            KeyRegistrations++;
            RegisteredPublicKey = publicKeyPem;
            return Task.FromResult(AcceptKey);
        }

        public Task<IReadOnlyList<IncomingRequest>?> GetPendingRequestsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<IncomingRequest>?>(
                PendingQueue.Count > 0 ? PendingQueue.Dequeue() : Array.Empty<IncomingRequest>());

        public Task<bool> SubmitAttestationAsync(Guid requestId, string attestationPayload, string signature, CancellationToken ct = default)
        {
            Submissions.Add(requestId);
            SubmittedRequestId = requestId; SubmittedPayload = attestationPayload; SubmittedSignature = signature;
            return Task.FromResult(true);
        }
    }
}
