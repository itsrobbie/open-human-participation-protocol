using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using OHPP.Domain.Auth;
using OHPP.Infrastructure.Keycloak;
using Xunit;

namespace OHPP.Tests.Unit.Auth;

/// <summary>
/// Unit tests for the Keycloak identity broker. A stub HttpMessageHandler stands
/// in for Keycloak so we assert the broker's behaviour (which endpoints it calls,
/// how it maps provider responses to Results) without a live server.
/// </summary>
public sealed class KeycloakIdentityBrokerTests
{
    private static KeycloakOptions Options() => new()
    {
        Authority = "http://kc:8080/realms/ohpp",
        ServerBaseUrl = "http://kc:8080",
        Realm = "ohpp",
        TokenClientId = "ohpp-portal",
        AdminUsername = "admin",
        AdminPassword = "admin",
    };

    // A minimal unsigned JWT with the given sub, for the broker's sub extraction.
    private static string JwtWithSub(string sub)
    {
        static string B64Url(string s)
        {
            var b = Convert.ToBase64String(Encoding.UTF8.GetBytes(s));
            return b.TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }
        return $"{B64Url("{\"alg\":\"none\"}")}.{B64Url($"{{\"sub\":\"{sub}\"}}")}.";
    }

    private static HttpClient Client(Func<HttpRequestMessage, string, HttpResponseMessage> handler)
        => new(new StubHandler(handler));

    [Fact]
    public async Task Register_creates_user_then_returns_tokens()
    {
        var usernames = new HashSet<string>();
        var opts = Options();
        var client = Client((req, body) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/token") && req.RequestUri.AbsolutePath.Contains("/master/"))
                return Json(HttpStatusCode.OK, "{\"access_token\":\"admin-token\"}");
            // User create: the broker reads the new user's id from the Location
            // header (Keycloak returns it there), then sets the password.
            if (path.EndsWith("/users") && req.Method == HttpMethod.Post)
            {
                var user = JsonSerializer.Deserialize<JsonElement>(body);
                var username = user.GetProperty("username").GetString()!;
                Guid.TryParseExact(username, "N", out _).Should().BeTrue();
                usernames.Add(username).Should().BeTrue();
                user.GetProperty("email").GetString().Should().Be("alice+test@example.com");
                user.GetProperty("firstName").GetString().Should().Be("OHPP");
                user.GetProperty("lastName").GetString().Should().Be("User");
                user.TryGetProperty("emailVerified", out _).Should().BeFalse();

                var resp = new HttpResponseMessage(HttpStatusCode.Created);
                resp.Headers.Location = new Uri(
                    "http://kc:8080/admin/realms/ohpp/users/user-123");
                return resp;
            }
            // Password set via the dedicated reset-password endpoint.
            if (path.EndsWith("/reset-password") && req.Method == HttpMethod.Put)
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            if (path.EndsWith("/token"))
            {
                body.Split('&').Should().Contain("username=alice%2Btest%40example.com");
                return Json(HttpStatusCode.OK,
                    $"{{\"access_token\":\"{JwtWithSub("user-123")}\",\"refresh_token\":\"r\",\"expires_in\":300}}");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var broker = new KeycloakIdentityBroker(opts, client);

        var request = new RegisterRequest("alice+test@example.com", "pw12345");
        var result = await broker.RegisterAsync(request);
        result.Value.Should().Be(new BrokeredAuth(JwtWithSub("user-123"), "r", 300, "user-123"));

        await broker.RegisterAsync(request);
        usernames.Should().HaveCount(2);
    }

    [Fact]
    public async Task Register_maps_keycloak_conflict_to_Conflict()
    {
        var opts = Options();
        var client = Client((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.Contains("/master/") && path.EndsWith("/token"))
                return Json(HttpStatusCode.OK, "{\"access_token\":\"admin-token\"}");
            if (path.EndsWith("/users"))
                return new HttpResponseMessage(HttpStatusCode.Conflict);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var broker = new KeycloakIdentityBroker(opts, client);

        var result = await broker.RegisterAsync(
            new RegisterRequest("bob@example.com", "pw12345"));

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("CONFLICT");
    }

    [Fact]
    public async Task Authenticate_maps_bad_credentials_to_Unauthorized()
    {
        var opts = Options();
        var client = Client((_, _) => Json(HttpStatusCode.Unauthorized, "{\"error\":\"invalid_grant\"}"));
        var broker = new KeycloakIdentityBroker(opts, client);

        var result = await broker.AuthenticateAsync(new AuthenticateRequest("x@example.com", "wrong"));

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("UNAUTHORIZED");
    }

    [Theory]
    [InlineData("alice", "password")]
    [InlineData("@example.com", "password")]
    [InlineData("alice@example..com", "password")]
    [InlineData("alice@example.com\n", "password")]
    [InlineData("a@@example.com", "password")]
    [InlineData("Alice <alice@example.com>", "password")]
    [InlineData("alice @example.com", "password")]
    [InlineData("alice@example.com", "   ")]
    [InlineData("", "")]
    public async Task Invalid_credentials_are_rejected_without_contacting_Keycloak(string email, string password)
    {
        var client = Client((_, _) => throw new InvalidOperationException("Unexpected provider call"));
        var broker = new KeycloakIdentityBroker(Options(), client);

        var registration = await broker.RegisterAsync(new RegisterRequest(email, password));
        var login = await broker.AuthenticateAsync(new AuthenticateRequest(email, password));

        registration.Error!.Code.Should().Be("VALIDATION_ERROR");
        login.Error!.Code.Should().Be("VALIDATION_ERROR");
    }

    [Theory]
    [InlineData("opaque")]
    [InlineData("e30.e30.")]
    [InlineData("e30.eyJzdWIiOiIgIn0.")]
    public async Task Login_and_refresh_fail_without_a_nonblank_subject(string token)
    {
        var client = Client((_, _) => Json(HttpStatusCode.OK, JsonSerializer.Serialize(new { access_token = token })));
        var broker = new KeycloakIdentityBroker(Options(), client);

        var login = await broker.AuthenticateAsync(new AuthenticateRequest("a@example.com", "pw"));
        var refresh = await broker.RefreshAsync("refresh");

        login.Error!.Code.Should().Be("UNAUTHORIZED");
        refresh.Error!.Code.Should().Be("UNAUTHORIZED");
    }

    private static HttpResponseMessage Json(HttpStatusCode code, string body)
        => new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string, HttpResponseMessage> _handler;
        public StubHandler(Func<HttpRequestMessage, string, HttpResponseMessage> handler) => _handler = handler;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => _handler(request, await request.Content!.ReadAsStringAsync(cancellationToken));
    }
}
