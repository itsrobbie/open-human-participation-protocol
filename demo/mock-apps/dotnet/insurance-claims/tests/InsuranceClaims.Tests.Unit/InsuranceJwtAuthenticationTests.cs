using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Security.Claims;
using System.Text;
using InsuranceClaims.Domain;
using InsuranceClaims.Infrastructure;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace InsuranceClaims.Tests.Unit;

public sealed class InsuranceJwtAuthenticationTests : IClassFixture<InsuranceJwtApiFactory>
{
    private readonly InsuranceJwtApiFactory _factory;

    public InsuranceJwtAuthenticationTests(InsuranceJwtApiFactory factory) => _factory = factory;

    [Fact]
    public async Task InsuranceAuth_ValidInsuranceRealmToken_IsAccepted() =>
        Assert.Equal(HttpStatusCode.OK, (await GetClaimsAsync(_factory.CreateToken())).StatusCode);

    [Fact]
    public async Task InsuranceAuth_WrongIssuerToken_IsRejected() =>
        Assert.Equal(HttpStatusCode.Unauthorized, (await GetClaimsAsync(
            _factory.CreateToken(issuer: "https://issuer.test/realms/ohpp-bank"))).StatusCode);

    [Fact]
    public async Task InsuranceAuth_WrongAudienceToken_IsRejected() =>
        Assert.Equal(HttpStatusCode.Unauthorized, (await GetClaimsAsync(
            _factory.CreateToken(audience: "ohpp-bank-app"))).StatusCode);

    [Fact]
    public async Task InsuranceAuth_ExpiredToken_IsRejected() =>
        Assert.Equal(HttpStatusCode.Unauthorized, (await GetClaimsAsync(
            _factory.CreateToken(expiresAt: DateTime.UtcNow.AddMinutes(-1)))).StatusCode);

    [Theory]
    [InlineData(null)]
    [InlineData("unknown")]
    public async Task InsuranceAuth_RequiresKnownClient(string? clientId) =>
        Assert.Equal(HttpStatusCode.Forbidden, (await GetClaimsAsync(_factory.CreateToken(clientId: clientId))).StatusCode);

    [Fact]
    public async Task WithoutTrustedOrigins_OnlyCustomerCanRequestInsuranceParticipation()
    {
        using var customer = ClientFor(_factory, InsuranceJwtApiFactory.Audience);
        using var agent = ClientFor(_factory, "ohpp-world-agent");
        var request = new CreateClaimRequest(
            "policy-1", "Demo User", new DateOnly(2026, 1, 1), "Water damage", 100);
        var path = await SubmitClaim(customer, request);

        Assert.Equal(HttpStatusCode.Forbidden, (await agent.PostAsync(path + "?scenario=SelectDisposition", null)).StatusCode);
        (await customer.PostAsync(path + "?scenario=SelectDisposition", null)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.GetAsync(path + "/status")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.GetAsync("/api/policies")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.PostAsJsonAsync("/api/claims", request)).StatusCode);
    }

    [Fact]
    public async Task WorldAgent_CannotRefreshOtherScenarios()
    {
        using var world = WithTrustedOrigins();
        using var customer = ClientFor(world, InsuranceJwtApiFactory.Audience);
        var path = await SubmitClaim(customer, new CreateClaimRequest(
            "policy-1", "Demo User", new DateOnly(2026, 1, 1), "Water damage", 100));
        (await customer.PostAsync(path + "?scenario=ClaimantNote", null)).EnsureSuccessStatusCode();
        using var agent = ClientFor(world, "ohpp-world-agent");
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.GetAsync(path + "/status")).StatusCode);
    }

    [Theory]
    [InlineData("GET", "/api/claims")]
    [InlineData("POST", "/api/claims/drafts")]
    [InlineData("POST", "/api/claims/example/submit")]
    [InlineData("POST", "/api/claims/example/participation?scenario=ClaimantNote")]
    [InlineData("POST", "/api/ohpp/generate-challenge")]
    [InlineData("GET", "/api/ohpp/status")]
    [InlineData("DELETE", "/api/ohpp/disconnect")]
    public async Task WorldAgent_CannotManageClaimsOrLinks(string method, string path)
    {
        using var world = WithTrustedOrigins();
        using var client = ClientFor(world, "ohpp-world-agent");
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task WorldAgent_CanSubmitAndObserveRequestForMoreInformation()
    {
        using var world = WithTrustedOrigins();
        using var client = ClientFor(world, "ohpp-world-agent");
        var policies = await client.GetFromJsonAsync<JsonElement>("/api/policies");
        var path = await SubmitClaim(client, new CreateClaimRequest(
            policies[0].GetProperty("id").GetString()!, "Demo User", new DateOnly(2026, 1, 1), "Water damage", 100));
        (await client.PostAsync(path + "?scenario=SelectDisposition", null)).EnsureSuccessStatusCode();
        var result = await client.GetFromJsonAsync<JsonElement>(path + "/status");
        Assert.Equal("MoreInformationRequired", result.GetProperty("status").GetString());
        Assert.Equal("more-information", result.GetProperty("selectedOption").GetString());
    }

    private WebApplicationFactory<Program> WithTrustedOrigins() =>
        _factory.WithWebHostBuilder(builder => builder.UseSetting("Insurance:ResolverOrigins:0", "https://resolver.test"));

    private HttpClient ClientFor(WebApplicationFactory<Program> factory, string clientId)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            _factory.CreateToken(clientId: clientId));
        return client;
    }

    private static async Task<string> SubmitClaim(HttpClient client, CreateClaimRequest request)
    {
        var response = await client.PostAsJsonAsync("/api/claims", request);
        response.EnsureSuccessStatusCode();
        var claim = await response.Content.ReadFromJsonAsync<JsonElement>();
        return $"/api/claims/{claim.GetProperty("id").GetString()}/participation";
    }

    private async Task<HttpResponseMessage> GetClaimsAsync(string token)
    {
        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await client.GetAsync("/api/claims");
    }
}

public sealed class InsuranceJwtApiFactory : WebApplicationFactory<Program>
{
    internal const string Issuer = "https://issuer.test/realms/ohpp-insurance";
    internal const string Audience = "ohpp-insurance-app";
    private static readonly SymmetricSecurityKey SigningKey = new(
        Encoding.UTF8.GetBytes("insurance-jwt-test-signing-key-32bytes"));

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("WorldDatabase:RunBootstrap", "false");
        builder.ConfigureTestServices(services =>
        {
            services.AddDataProtection().UseEphemeralDataProtectionProvider();
            services.RemoveAll<IClaimRepository>();
            services.RemoveAll<IPolicyRepository>();
            services.RemoveAll<IParticipationClient>();
            services.RemoveAll<IClock>();
            services.RemoveAll<IInsuranceRegistrationStore>();
            services.AddSingleton<IInsuranceRegistrationStore>(new TestInsuranceRegistrationStore());
            services.AddSingleton<IClaimRepository>(new TestClaimRepository());
            services.AddSingleton<IPolicyRepository>(new TestPolicyRepository());
            services.AddSingleton<IParticipationClient>(new TestParticipationClient { Status = new(true, "more-information") });
            services.AddSingleton<IClock>(new FixedClock());
            services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
            {
                options.Configuration = new OpenIdConnectConfiguration { Issuer = Issuer };
                options.Configuration.SigningKeys.Add(SigningKey);
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuer = Issuer,
                    ValidateAudience = true,
                    ValidAudience = Audience,
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = SigningKey,
                    ValidateLifetime = true,
                    ClockSkew = TimeSpan.Zero
                };
            });
        });
    }

    public string CreateToken(
        string issuer = Issuer,
        string audience = Audience,
        DateTime? expiresAt = null,
        string? clientId = Audience)
    {
        List<Claim> claims = [new("ohpp_user_id", "demo-user")];
        if (clientId is not null) claims.Add(new Claim("azp", clientId));
        var token = new JwtSecurityToken(
            issuer,
            audience,
            claims,
            notBefore: DateTime.UtcNow.AddMinutes(-5),
            expires: expiresAt ?? DateTime.UtcNow.AddMinutes(5),
            signingCredentials: new SigningCredentials(SigningKey, SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}
