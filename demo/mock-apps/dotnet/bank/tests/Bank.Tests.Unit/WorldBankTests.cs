using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Bank.Domain;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using OHPP.Protocol;
using OHPP.Protocol.Models;
using OHPP.Sdk;
using Xunit;

namespace Bank.Tests.Unit;

public sealed partial class BankApiTests
{
    private const string Agent = "ohpp-world-agent";
    private const string Reference = "https://resolver.test";
    private const string Alternate = "https://alternate.test";
    private const string Disconnect = "/api/ohpp/disconnect?accountId=demo-account";
    private const string Status = "/api/transfers/req-123/status?accountId=demo-account";
    private static readonly object Transfer = new { fromAccountId = "demo-account", toPayeeId = "payee-landlord", amount = 10 };

    private static async Task<string> Challenge(HttpClient client)
    {
        var response = await client.PostAsJsonAsync("/api/ohpp/generate-challenge", new { accountId = "demo-account" });
        return (await response.Content.ReadFromJsonAsync<BankChallengeResponse>())!.ChallengeId;
    }

    private static Task<HttpResponseMessage> Link(HttpClient client, string challenge, string origin) =>
        client.PostAsJsonAsync("/ohpp/callback", new RegistrationResponse
        {
            ChallengeId = challenge, ResolverBaseUrl = origin, UserId = "same-user",
            AccessToken = "synthetic", RegistrationId = challenge, CreatedAt = DateTimeOffset.UtcNow
        });

    [Theory]
    [InlineData("https://resolver.test.evil")]
    [InlineData("https://alternate.test/path")]
    [InlineData("http://resolver.test")]
    [InlineData("https://user@resolver.test")]
    public async Task World_OutsideCallbackCannotStoreOrConsume(string origin)
    {
        using var owner = ClientFor();
        var challenge = await Challenge(owner);
        Assert.Equal(HttpStatusCode.BadRequest, (await Link(owner, challenge, origin)).StatusCode);
        Assert.Null(_factory.Registrations.Stored);
        (await Link(owner, challenge, Alternate)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task World_OnlyCurrentChallengeCanLinkAndDisconnectIsExplicit()
    {
        using var owner = ClientFor();
        var stale = await Challenge(owner);
        var current = await Challenge(owner);
        Assert.Equal(HttpStatusCode.BadRequest, (await Link(owner, stale, Reference)).StatusCode);
        (await Link(owner, current, Alternate)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await owner.PostAsJsonAsync("/api/ohpp/generate-challenge",
            new { accountId = "demo-account" })).StatusCode);
        (await owner.DeleteAsync(Disconnect)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.BadRequest, (await Link(owner, current, Reference)).StatusCode);
    }

    [Theory]
    [InlineData("GET", "/api/accounts/demo-account")]
    [InlineData("GET", "/api/transactions?accountId=demo-account")]
    [InlineData("POST", "/api/payees")]
    [InlineData("POST", "/api/ohpp/generate-challenge")]
    [InlineData("DELETE", Disconnect)]
    [InlineData("POST", "/api/ohpp/scenarios/TransferDecision")]
    [InlineData("GET", "/api/ohpp/scenarios/id/status?accountId=demo-account")]
    [InlineData("POST", "/ohpp/callback")]
    public async Task World_AgentCannotManageAccountOrLinks(string method, string path)
    {
        using var agent = ClientFor(clientId: Agent);
        var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST")
            request.Content = JsonContent.Create(new { accountId = "demo-account" });
        var response = await agent.SendAsync(request);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task World_AgentNeedsLinkAndImmediateExistingPayee()
    {
        using var agent = ClientFor(clientId: Agent);
        using var owner = ClientFor();
        Assert.Equal(HttpStatusCode.BadRequest, (await agent.PostAsJsonAsync("/api/transfers", Transfer)).StatusCode);
        (await Link(owner, await Challenge(owner), Reference)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.BadRequest, (await agent.PostAsJsonAsync("/api/transfers",
            new { fromAccountId = "demo-account", toPayeeId = "payee-landlord", amount = 0.001m })).StatusCode);
        var account = Assert.Single((await agent.GetFromJsonAsync<JsonElement[]>("/api/accounts"))!);
        Assert.Equal(["id", "name", "ohppRegistration", "payees"], account.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal("resolverUrl", Assert.Single(account.GetProperty("ohppRegistration").EnumerateObject()).Name);
        Assert.Equal(["id", "name"], account.GetProperty("payees")[0].EnumerateObject().Select(p => p.Name).Order());
        foreach (var request in new[]
        {
            new { fromAccountId = "demo-account", toPayeeId = "unknown", amount = 10, scheduledFor = (DateTimeOffset?)null },
            new { fromAccountId = "demo-account", toPayeeId = "payee-landlord", amount = 10, scheduledFor = (DateTimeOffset?)DateTimeOffset.UtcNow.AddDays(1) }
        })
            Assert.Equal(HttpStatusCode.BadRequest, (await agent.PostAsJsonAsync("/api/transfers", request)).StatusCode);
        Assert.Empty(_factory.Sdk.ReceivedCalls());
    }

    [Fact]
    public async Task World_PersistedLinkOutsideCurrentOriginsCannotSend()
    {
        using var agent = ClientFor(clientId: Agent);
        var account = await _factory.Services.GetRequiredService<IAccountStore>().GetByIdAsync("demo-account");
        account!.OhppRegistration = new OhppRegistration
        {
            ResolverUrl = "https://retired.test", UserId = "same-user", AccessToken = "synthetic", ChallengeId = "old"
        };
        Assert.Equal(HttpStatusCode.BadRequest, (await agent.PostAsJsonAsync("/api/transfers", Transfer)).StatusCode);
        Assert.Empty(_factory.Sdk.ReceivedCalls());
    }

    [Fact]
    public async Task World_ExpiredChallengeCannotStoreCredentials()
    {
        using var owner = ClientFor();
        await _factory.Registrations.RecordChallengeAsync("old", "demo-account", "demo-user", DateTimeOffset.UtcNow.AddHours(-1));
        Assert.Equal(HttpStatusCode.BadRequest, (await Link(owner, "old", Reference)).StatusCode);
        Assert.Null(_factory.Registrations.Stored);
    }

    [Theory]
    [InlineData("legacy-request")]
    [InlineData(null)]
    public async Task Recovery_HistoryRetiresUnboundPendingWithoutUsingCurrentLink(string? requestId)
    {
        using var owner = ClientFor();
        (await Link(owner, await Challenge(owner), Reference)).EnsureSuccessStatusCode();
        var store = _factory.Services.GetRequiredService<ITransactionStore>();
        await store.RecordAsync(new TransactionRecord
        {
            Id = "old", AccountId = "demo-account", PayeeName = "Legacy", Amount = 10,
            Status = TransferStatus.PendingApproval, CreatedAt = DateTimeOffset.UtcNow,
            ParticipationRequestId = requestId
        });

        var history = await owner.GetFromJsonAsync<JsonElement[]>("/api/transactions?accountId=demo-account");

        var entry = Assert.Single(history!);
        Assert.Equal("Failed", entry.GetProperty("status").GetString());
        Assert.Null(entry.GetProperty("verifiedMethod").GetString());
        Assert.Empty(_factory.Sdk.ReceivedCalls());
        (await owner.DeleteAsync(Disconnect)).EnsureSuccessStatusCode();
        Assert.Equal(5000m, (await _factory.Services.GetRequiredService<IAccountStore>().GetByIdAsync("demo-account"))!.Balance);
    }

    [Fact]
    public async Task Recovery_RegistrationRejectedAllowsExplicitRelinkWithoutDebit()
    {
        using var owner = ClientFor();
        (await Link(owner, await Challenge(owner), Alternate)).EnsureSuccessStatusCode();
        var sdk = _factory.Sdk;
        sdk.SendRequestAsync(Arg.Any<ParticipationRequest>(), Alternate, "synthetic", Arg.Any<CancellationToken>())
            .Returns(ParticipationResult.Ok("req-123"));
        sdk.GetStatusAsync("req-123", Alternate, "synthetic", Arg.Any<CancellationToken>())
            .Returns(RequestStatusResult.Fail("Registration lost", 401));
        (await owner.PostAsJsonAsync("/api/transfers", Transfer)).EnsureSuccessStatusCode();

        Assert.Equal("Failed", (await owner.GetFromJsonAsync<JsonElement>(Status)).GetProperty("status").GetString());
        (await owner.DeleteAsync(Disconnect)).EnsureSuccessStatusCode();
        (await Link(owner, await Challenge(owner), Reference)).EnsureSuccessStatusCode();
        Assert.Equal("Failed", (await owner.GetFromJsonAsync<JsonElement>(Status)).GetProperty("status").GetString());
        await sdk.Received(1).GetStatusAsync("req-123", Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        Assert.Equal(5000m, (await _factory.Services.GetRequiredService<IAccountStore>().GetByIdAsync("demo-account"))!.Balance);
    }

    [Fact]
    public async Task Recovery_KeyFetchOutageRetriesDeviceVerificationThenDebitsOnce()
    {
        using var agent = ClientFor(clientId: Agent);
        using var owner = ClientFor();
        (await Link(owner, await Challenge(owner), Alternate)).EnsureSuccessStatusCode();
        var sdk = _factory.Sdk;
        var proof = OhppParticipationClientTests.CreateAttestation();
        sdk.SendRequestAsync(Arg.Any<ParticipationRequest>(), Alternate, "synthetic", Arg.Any<CancellationToken>())
            .Returns(ParticipationResult.Ok("req-123"));
        sdk.GetStatusAsync("req-123", Alternate, "synthetic", Arg.Any<CancellationToken>())
            .Returns(RequestStatusResult.Ok(RequestStatus.Resolved, proof));
        sdk.VerifyDirectDeviceAttestationAsync(proof, "req-123", Alternate, Arg.Any<CancellationToken>())
            .Returns(VerificationResult.Invalid("Could not fetch Resolver JWKS"), VerificationResult.Verified());
        (await agent.PostAsJsonAsync("/api/transfers", Transfer)).EnsureSuccessStatusCode();
        var accounts = _factory.Services.GetRequiredService<IAccountStore>();

        Assert.Equal("PendingApproval", (await owner.GetFromJsonAsync<JsonElement>(Status)).GetProperty("status").GetString());
        Assert.Equal(5000m, (await accounts.GetByIdAsync("demo-account"))!.Balance);
        Assert.Equal("Completed", (await agent.GetFromJsonAsync<JsonElement>(Status)).GetProperty("status").GetString());
        Assert.Equal("Completed", (await owner.GetFromJsonAsync<JsonElement>(Status)).GetProperty("status").GetString());
        await sdk.Received(2).VerifyDirectDeviceAttestationAsync(proof, "req-123", Alternate, Arg.Any<CancellationToken>());
        Assert.Equal(4990m, (await accounts.GetByIdAsync("demo-account"))!.Balance);
    }

    [Theory]
    [InlineData(true, false, "approve", "Failed", 5000)]
    [InlineData(true, true, "deny", "Denied", 5000)]
    [InlineData(true, true, "approve", "Completed", 4990)]
    [InlineData(false, false, "approve", "Completed", 4990)]
    public async Task World_TransferKeepsPolicyAndHistoryAcrossCustomerPollAndRelink(
        bool byAgent, bool device, string option, string expected, int balance)
    {
        using var agent = ClientFor(clientId: Agent);
        using var owner = ClientFor();
        var challenge = await Challenge(owner);
        (await Link(owner, challenge, Alternate)).EnsureSuccessStatusCode();
        var sdk = _factory.Sdk;
        sdk.SendRequestAsync(Arg.Is<ParticipationRequest>(r => r.Action.Category == (byAgent ? "agent-transfer" : "transfer")),
            Alternate, "synthetic", Arg.Any<CancellationToken>()).Returns(ParticipationResult.Ok("req-123"));
        var proof = OhppParticipationClientTests.CreateAttestation(option);
        sdk.GetStatusAsync("req-123", Alternate, "synthetic", Arg.Any<CancellationToken>())
            .Returns(RequestStatusResult.Ok(RequestStatus.Resolved, proof, selectedOption: "approve"));
        sdk.VerifyDirectAttestationAsync(proof, "req-123", Alternate, Arg.Any<CancellationToken>())
            .Returns(VerificationResult.Verified());
        sdk.VerifyDirectDeviceAttestationAsync(proof, "req-123", Alternate, Arg.Any<CancellationToken>())
            .Returns(device ? VerificationResult.Verified() : VerificationResult.Invalid("No device proof"));

        (await (byAgent ? agent : owner).PostAsJsonAsync("/api/transfers", Transfer)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await owner.DeleteAsync(Disconnect)).StatusCode);
        if (!byAgent)
            Assert.Equal("Failed", (await agent.GetFromJsonAsync<JsonElement>(Status)).GetProperty("status").GetString());
        Assert.Equal(expected, (await owner.GetFromJsonAsync<JsonElement>(Status)).GetProperty("status").GetString());
        (await owner.DeleteAsync(Disconnect)).EnsureSuccessStatusCode();
        (await Link(owner, await Challenge(owner), Reference)).EnsureSuccessStatusCode();

        var poller = byAgent ? agent : owner;
        Assert.Equal(expected, (await poller.GetFromJsonAsync<JsonElement>(Status)).GetProperty("status").GetString());
        await sdk.Received(1).GetStatusAsync("req-123", Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        var history = await owner.GetFromJsonAsync<JsonElement[]>("/api/transactions?accountId=demo-account");
        var entry = Assert.Single(history!);
        Assert.Equal(Alternate, entry.GetProperty("resolverUrl").GetString());
        Assert.Equal(expected == "Failed" ? null : "direct", entry.GetProperty("verifiedMethod").GetString());
        var account = await _factory.Services.GetRequiredService<IAccountStore>().GetByIdAsync("demo-account");
        Assert.Equal(Reference, account!.OhppRegistration!.ResolverUrl);
        Assert.Equal(balance, account.Balance);
    }
}
