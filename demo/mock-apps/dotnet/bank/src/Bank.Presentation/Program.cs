using System.Text.Json.Serialization;
using Bank.Presentation;
using Bank.Domain;
using Bank.Infrastructure;
using Bank.Services;
using OHPP.Protocol.Models;
using OHPP.Protocol.Serialisation;
using OHPP.Sdk;
using OHPP.Lab.PostgreSql;
using Npgsql;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.OpenApi.Any;
using Microsoft.OpenApi.Models;
using System.Security.Claims;

var builder = WebApplication.CreateBuilder(args);

// --- Observability (OpenTelemetry -> OTel Collector; fail-open when unset) ---
builder.AddBankObservability("ohpp.bank");

var authAuthority = builder.Configuration["Auth:Keycloak:Authority"] ?? "http://keycloak:8080/realms/ohpp-bank";
var authAudience = builder.Configuration["Auth:Keycloak:Audience"] ?? "ohpp-bank-app";
// The browser-facing authority is where end users obtain their tokens; the token's
// issuer claim reflects that host. The internal authority (above) may differ during
// the HTTPS migration (e.g. https://keycloak:8443 for the server-to-server metadata
// fetch while the browser still uses http://localhost:8080), so accept both issuers.
var authPublicAuthority = builder.Configuration["Auth:PublicAuthority"] ?? "http://localhost:8080/realms/ohpp-bank";
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        // Fetch OIDC metadata (JWKS) over the internal authority; trust the dev root
        // via SSL_CERT_FILE so the HTTPS metadata call validates.
        options.Authority = authAuthority;
        options.MetadataAddress = $"{authAuthority.TrimEnd('/')}/.well-known/openid-configuration";
        options.Audience = authAudience;
        options.RequireHttpsMetadata = false;
        options.TokenValidationParameters.ValidateAudience = true;
        // Accept tokens issued by either the internal or the browser-facing authority.
        options.TokenValidationParameters.ValidateIssuer = true;
        options.TokenValidationParameters.ValidIssuers = new[] { authAuthority, authPublicAuthority };
    });
const string agentClient = "ohpp-world-agent";
const string bankClient = "ohpp-bank-app";
var origins = builder.Configuration.GetSection("Bank:ResolverOrigins").Get<string[]>() ?? [];
foreach (var origin in origins)
{
    if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
        uri.UserInfo.Length != 0 || origin != uri.GetLeftPart(UriPartial.Authority))
        throw new InvalidOperationException("Bank requires exact HTTPS Resolver origins.");
}
builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("BankUser", policy => policy.RequireAuthenticatedUser()
        .RequireClaim("ohpp_user_id").RequireClaim("azp", bankClient));
    options.AddPolicy("BankTransfer", policy => policy.RequireAuthenticatedUser()
        .RequireClaim("ohpp_user_id").RequireAssertion(ctx =>
            ctx.User.HasClaim("azp", bankClient) || (origins.Length > 0 && IsAgent(ctx.User))));
});

// --- JSON serialization: enums as strings ---
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});

// --- Swagger ---
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SupportNonNullableReferenceTypes();
    options.NonNullableReferenceTypesAsRequired();
    options.SchemaFilter<StringEnumSchemaFilter>();
    options.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "Demo Bank API",
        Version = "v1",
        Description = "OHPP-enabled mock bank application for demonstrating the Open Human Participation Protocol."
    });
});

// --- DI ---
var worldDatabaseConnectionString = builder.Configuration.GetConnectionString("WorldDatabase")
    ?? builder.Configuration["WorldDatabase:ConnectionString"]
    ?? "Host=postgres;Port=5432;Database=ohpp;Username=ohpp;Password=ohpp";
builder.Services.AddSingleton(new NpgsqlDataSourceBuilder(worldDatabaseConnectionString).Build());
// DEV 1 lab storage (default-off): dedicated lab data source, separate
// from the base world data source. No lab routes in this slice.
builder.Services.AddOhppLabStorage(builder.Configuration, LabStorageDefaults.BankRole);
builder.Services.AddSingleton<WorldDatabaseInitializer>();
builder.Services.AddSingleton<IAccountStore, PostgresAccountStore>();
builder.Services.AddSingleton<ITransactionStore, PostgresTransactionStore>();
builder.Services.AddSingleton<IClock, SystemClock>();
builder.Services.AddScoped<AccountService>();
builder.Services.AddScoped<TransferService>();

// OHPP SDK (Requester)
var appId = builder.Configuration["Bank:AppId"] ?? "bank.demo.test";
var bankBaseUrl = builder.Configuration["Bank:BaseUrl"] ?? "http://localhost:5010";
var resolverInternalUrl = builder.Configuration["Bank:ResolverInternalUrl"];

builder.Services.AddOhppRequester(options =>
{
    options.AppId = appId;
    options.AppName = "Demo Bank";
    options.CallbackPath = "/ohpp/callback";
    options.BaseUrl = bankBaseUrl;
});

if (origins.Length > 0)
{
    foreach (var name in new[] { nameof(EndpointDiscovery), nameof(IOhppRequesterClient) })
        builder.Services.AddHttpClient(name)
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
}

builder.Services.AddScoped<IParticipationClient>(sp =>
{
    var requesterClient = sp.GetRequiredService<IOhppRequesterClient>();
    return new OhppParticipationClient(requesterClient, appId, origins);
});
builder.Services.AddScoped(sp => new BankProtocolScenarioClient(
    sp.GetRequiredService<IOhppRequesterClient>(),
    appId));

// The concrete store binds registration challenges to the originating app user.
builder.Services.AddSingleton<PostgresRegistrationStore>();
builder.Services.AddSingleton<IBankRegistrationStore>(serviceProvider =>
    serviceProvider.GetRequiredService<PostgresRegistrationStore>());
builder.Services.AddSingleton<IRegistrationStore>(serviceProvider =>
    serviceProvider.GetRequiredService<IBankRegistrationStore>());

var app = builder.Build();

if (!string.Equals(builder.Configuration["WorldDatabase:RunBootstrap"], "false", StringComparison.OrdinalIgnoreCase))
    await app.Services.GetRequiredService<WorldDatabaseInitializer>().InitializeAsync();

// --- Swagger UI ---
app.UseSwagger();
app.UseSwaggerUI();
app.UseAuthentication();
app.UseAuthorization();

// --- Static files (HTML UI) ---
app.UseDefaultFiles();
app.UseStaticFiles();

// --- Health ---
app.MapGet("/health", () => Results.Ok(new { status = "healthy", app = "Demo Bank" }));
app.MapGet("/.well-known/ohpp/auth-config", () => Results.Ok(new BankAuthConfigResponse(
    builder.Configuration["Auth:PublicAuthority"] ?? "http://localhost:8080/realms/ohpp-bank",
    bankClient)))
    .Produces<BankAuthConfigResponse>();

// One Bank process owns the local demo. Keep the link stable from the first
// account read through the provider call and the final ledger or account write.
var linkGate = new SemaphoreSlim(1, 1);
var operations = app.MapGroup("").AddEndpointFilter(async (context, next) =>
{
    await linkGate.WaitAsync(context.HttpContext.RequestAborted);
    try { return await next(context); }
    finally { linkGate.Release(); }
});

// --- Account endpoints ---
app.MapGet("/api/accounts", async (ClaimsPrincipal principal, AccountService accounts) =>
{
    var all = await accounts.GetAllAccountsAsync();
    return Results.Ok(all.Where(account => account.OwnerUserId == RequireUserId(principal))
        .Select(account => BankAccountResponse.From(account, IsAgent(principal))));
}).RequireAuthorization("BankTransfer")
    .WithSummary("List owned accounts and existing payees. Agent access excludes balances and bank details.")
    .Produces<IReadOnlyList<BankAccountResponse>>();

app.MapGet("/api/accounts/{id}", async (string id, ClaimsPrincipal principal, AccountService accounts) =>
{
    var account = await accounts.GetAccountAsync(id);
    return account is not null && account.OwnerUserId == RequireUserId(principal)
        ? Results.Ok(BankAccountResponse.From(account, false))
        : Results.NotFound();
}).RequireAuthorization("BankUser")
    .WithSummary("Read the customer account and its current provider.")
    .Produces<BankAccountResponse>()
    .Produces(StatusCodes.Status404NotFound);

// --- Transfer endpoints ---
operations.MapPost("/api/transfers", async (TransferRequest request, ClaimsPrincipal principal, AccountService accounts, TransferService transfers) =>
{
    if (!await OwnsAccountAsync(request.FromAccountId, principal, accounts))
        return Results.NotFound();
    var result = await transfers.InitiateTransferAsync(request, IsAgent(principal));
    return result.Success
        ? Results.Ok(result)
        : Results.BadRequest(result);
}).RequireAuthorization("BankTransfer")
    .WithSummary("Request a transfer to an existing payee. Agent transfers require immediate execution and a linked provider.")
    .Produces<TransferResult>()
    .Produces<TransferResult>(StatusCodes.Status400BadRequest)
    .Produces(StatusCodes.Status404NotFound);

operations.MapGet("/api/transfers/{requestId}/status", async (string requestId, string accountId, ClaimsPrincipal principal, AccountService accounts, TransferService transfers) =>
{
    if (!await OwnsAccountAsync(accountId, principal, accounts))
        return Results.NotFound();
    var result = await transfers.CompleteTransferAsync(accountId, requestId, IsAgent(principal));
    return Results.Ok(result);
}).RequireAuthorization("BankTransfer")
    .WithSummary("Check an owned transfer under the verification policy set at submission.")
    .Produces<TransferResult>()
    .Produces(StatusCodes.Status404NotFound);

operations.MapGet("/api/transactions", async (string accountId, ClaimsPrincipal principal, AccountService accounts, TransferService transfers) =>
{
    if (!await OwnsAccountAsync(accountId, principal, accounts))
        return Results.NotFound();
    return Results.Ok(await transfers.GetHistoryAsync(accountId));
}).RequireAuthorization("BankUser")
    .WithSummary("Refresh transfer history with the original provider and verified method.")
    .Produces<IReadOnlyList<TransactionRecord>>()
    .Produces(StatusCodes.Status404NotFound);

// --- Payee endpoints ---
operations.MapPost("/api/payees", async (AddPayeeRequest request, ClaimsPrincipal principal, AccountService accounts) =>
{
    if (!await OwnsAccountAsync(request.AccountId, principal, accounts))
        return Results.NotFound();
    var success = await accounts.AddPayeeAsync(request);
    return success ? Results.Created() : Results.BadRequest();
}).RequireAuthorization("BankUser")
    .Produces(StatusCodes.Status201Created)
    .Produces(StatusCodes.Status400BadRequest)
    .Produces(StatusCodes.Status404NotFound);

operations.MapDelete("/api/ohpp/disconnect", async (string accountId, ClaimsPrincipal principal, AccountService accounts, ITransactionStore transactions) =>
{
    var account = await accounts.GetAccountAsync(accountId);
    if (account is null || account.OwnerUserId != RequireUserId(principal)) return Results.NotFound();
    if ((await transactions.GetByAccountIdAsync(accountId)).Any(t => t.Status == TransferStatus.PendingApproval))
        return Results.Conflict();
    account.OhppRegistration = null;
    await accounts.SaveAccountAsync(account);
    return Results.Ok(new { status = "disconnected" });
}).RequireAuthorization("BankUser")
    .WithSummary("Disconnect a provider when no transfers are pending.")
    .Produces(StatusCodes.Status200OK)
    .Produces(StatusCodes.Status409Conflict)
    .Produces(StatusCodes.Status404NotFound);

operations.MapPost("/api/ohpp/scenarios/{scenario}", async (
    BankProtocolScenario scenario,
    BankScenarioRequest request,
    ClaimsPrincipal principal,
    AccountService accounts,
    BankProtocolScenarioClient scenarios,
    CancellationToken cancellationToken) =>
{
    var account = await accounts.GetAccountAsync(request.AccountId);
    if (account is null || account.OwnerUserId != RequireUserId(principal))
        return Results.NotFound();
    if (account.OhppRegistration is null || !AdmittedOrigin(account.OhppRegistration.ResolverUrl))
        return Results.BadRequest(new BankProtocolScenarioResult(false, Error: "Connect OHPP before creating a scenario."));
    var result = await scenarios.CreateAsync(account.OhppRegistration, scenario, cancellationToken);
    return result.Success ? Results.Ok(result) : Results.BadRequest(result);
}).RequireAuthorization("BankUser")
    .Produces<BankProtocolScenarioResult>()
    .Produces<BankProtocolScenarioResult>(StatusCodes.Status400BadRequest)
    .Produces(StatusCodes.Status404NotFound);

operations.MapGet("/api/ohpp/scenarios/{requestId}/status", async (
    string requestId,
    string accountId,
    ClaimsPrincipal principal,
    AccountService accounts,
    BankProtocolScenarioClient scenarios,
    CancellationToken cancellationToken) =>
{
    var account = await accounts.GetAccountAsync(accountId);
    if (account is null || account.OwnerUserId != RequireUserId(principal))
        return Results.NotFound();
    if (account.OhppRegistration is null || !AdmittedOrigin(account.OhppRegistration.ResolverUrl))
        return Results.BadRequest();
    return Results.Ok(await scenarios.GetStatusAsync(account.OhppRegistration, requestId, cancellationToken));
}).RequireAuthorization("BankUser")
    .Produces<BankProtocolScenarioStatus>()
    .Produces(StatusCodes.Status400BadRequest)
    .Produces(StatusCodes.Status404NotFound);

operations.MapPost("/api/ohpp/generate-challenge", async (
    GenerateBankChallengeRequest request,
    ChallengeGenerator challengeGen,
    ClaimsPrincipal principal,
    AccountService accounts,
    IBankRegistrationStore registrations,
    IClock clock,
    CancellationToken cancellationToken) =>
{
    var appUserId = RequireUserId(principal);
    var account = await accounts.GetAccountAsync(request.AccountId);
    if (account is null || account.OwnerUserId != appUserId)
        return Results.NotFound();
    if (account.OhppRegistration is not null)
        return Results.Conflict();
    var challenge = challengeGen.CreateChallenge(TimeSpan.FromMinutes(10));
    await registrations.RecordChallengeAsync(
        challenge.ChallengeId,
        request.AccountId,
        appUserId,
        clock.UtcNow,
        cancellationToken);
    var uri = ChallengeGenerator.BuildChallengeUri(challenge);
    return Results.Ok(new BankChallengeResponse(uri, challenge.ChallengeId, challenge.ExpiresAt));
}).RequireAuthorization("BankUser")
    .WithSummary("Start a new connection for an unlinked account.")
    .Produces<BankChallengeResponse>()
    .Produces(StatusCodes.Status409Conflict)
    .Produces(StatusCodes.Status404NotFound);

// --- OHPP Callback (registration ceremony) ---
operations.MapPost("/ohpp/callback", async (
    HttpContext context,
    CallbackHandler handler,
    AccountService accounts,
    IBankRegistrationStore registrations,
    IClock clock) =>
{
    if (IsAgent(context.User)) return Results.Forbid();
    using var reader = new StreamReader(context.Request.Body);
    var body = await reader.ReadToEndAsync();
    try
    {
        // The SDK handler stores credentials, so admit the origin and account first.
        var callback = OhppJsonSerialiser.Deserialise<RegistrationResponse>(body);
        if (callback is null || string.IsNullOrWhiteSpace(callback.ChallengeId) ||
            string.IsNullOrWhiteSpace(callback.RegistrationId) || string.IsNullOrWhiteSpace(callback.ResolverBaseUrl) ||
            !AdmittedOrigin(callback.ResolverBaseUrl))
            return Results.BadRequest();
        var target = await registrations.GetChallengeAsync(callback.ChallengeId);
        if (target is null || target.CreatedAt.AddMinutes(10) <= clock.UtcNow)
            return Results.BadRequest();
        var account = await accounts.GetAccountAsync(target.AccountId);
        if (account is null || account.OwnerUserId != target.AppUserId || account.OhppRegistration is not null)
            return Results.BadRequest();

        var result = await handler.HandleCallbackAsync(body);
        if (result is null || await registrations.ConsumeChallengeAsync(result.ChallengeId) != target)
            return Results.BadRequest();

        account.OhppRegistration = new OhppRegistration
        {
            ChallengeId = result.ChallengeId,
            ResolverUrl = origins.Length > 0 ? result.ResolverBaseUrl : resolverInternalUrl ?? result.ResolverBaseUrl,
            AccessToken = result.AccessToken,
            UserId = result.UserId
        };
        await accounts.SaveAccountAsync(account);
    }
    catch (System.Text.Json.JsonException)
    {
        return Results.BadRequest();
    }
    catch (InvalidOperationException)
    {
        return Results.BadRequest();
    }

    return Results.Ok();
});

// --- App Metadata (required by protocol) ---
app.MapGet("/.well-known/ohpp/app-metadata", () => Results.Ok(new
{
    appId,
    name = "Demo Bank",
    icon = (string?)null,
    version = "1.0",
    endpoints = new { registrationCallback = "/ohpp/callback" }
}));

app.Run();

bool AdmittedOrigin(string origin) => origins.Length == 0 || origins.Contains(origin, StringComparer.Ordinal);

static bool IsAgent(ClaimsPrincipal principal) => principal.HasClaim("azp", agentClient);

static string RequireUserId(ClaimsPrincipal principal) =>
    principal.FindFirstValue("ohpp_user_id")
    ?? throw new UnauthorizedAccessException("The access token has no ohpp_user_id claim.");

static async Task<bool> OwnsAccountAsync(string accountId, ClaimsPrincipal principal, AccountService accounts)
{
    var account = await accounts.GetAccountAsync(accountId);
    return account is not null && account.OwnerUserId == RequireUserId(principal);
}

public sealed record BankAccountResponse(
    string Id, string Name, IReadOnlyList<BankPayeeResponse> Payees, BankLinkResponse? OhppRegistration,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? Balance)
{
    public static BankAccountResponse From(Account account, bool agent) => new(
        account.Id, account.Name,
        account.Payees.Select(p => new BankPayeeResponse(p.Id, p.Name,
            agent ? null : p.AccountNumber, agent ? null : p.SortCode)).ToArray(),
        account.OhppRegistration is { } link ? new BankLinkResponse(link.ResolverUrl) : null,
        agent ? null : account.Balance);
}

public sealed record BankPayeeResponse(string Id, string Name,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AccountNumber,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SortCode);

public sealed record BankLinkResponse(string ResolverUrl);

// --- Request DTOs ---
public sealed record GenerateBankChallengeRequest(string AccountId);

public sealed record BankScenarioRequest(string AccountId);

public sealed record BankChallengeResponse(string ChallengeUri, string ChallengeId, DateTimeOffset ExpiresAt);

public sealed record BankAuthConfigResponse(string Authority, string ClientId);

public sealed class StringEnumSchemaFilter : Swashbuckle.AspNetCore.SwaggerGen.ISchemaFilter
{
    public void Apply(OpenApiSchema schema, Swashbuckle.AspNetCore.SwaggerGen.SchemaFilterContext context)
    {
        if (!context.Type.IsEnum)
            return;

        schema.Type = "string";
        schema.Format = null;
        schema.Enum.Clear();
        foreach (var name in Enum.GetNames(context.Type))
            schema.Enum.Add(new OpenApiString(name));
    }
}

public partial class Program { }
