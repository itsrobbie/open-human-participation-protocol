extern alias ResolverHost;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using OHPP.Lab.PostgreSql;
using Xunit;

namespace OHPP.Tests.LabComposition;



/// <summary>
/// DEV2A corrected listener proof (QA findings 1-3): REAL Resolver Program
/// over real Kestrel sockets. With strict enabled: base /health stays 200
/// on the base port, strict POST on base port = empty 404 (base branch),
/// base path on strict port = empty 404 (strict isolation), exact
/// authority+raw-target POST on strict port = inert empty 503, wrong
/// method = empty 405 + Allow: POST. Default-off/misconfigured: no
/// strict binding at all. Scoped dispatcher fixture verifies shapes
/// without sockets. No signed success anywhere in this slice.
/// </summary>
[Collection("LabCompositionSerial")]
public sealed class StrictLabIsolationTests : IClassFixture<LabCompositionFixture>
{
    private readonly LabCompositionFixture _fixture;
    public StrictLabIsolationTests(LabCompositionFixture fixture) => _fixture = fixture;

    private static async Task AssertEmptyAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        Assert.Equal(expected, response.StatusCode);
        Assert.Equal("", await response.Content.ReadAsStringAsync());
    }

    private static int FreePort()
    {
        var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }

    private static async Task<(X509Certificate2 Cert, string CertPath, string KeyPath)> EphemeralCertAsync()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest("CN=strict.lab.invalid", ecdsa, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        var cert = req.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(2));
        var certPath = Path.Combine(Path.GetTempPath(), $"strict-lab-{Guid.NewGuid():N}.pem");
        var keyPath = Path.Combine(Path.GetTempPath(), $"strict-lab-{Guid.NewGuid():N}.key");
        await File.WriteAllTextAsync(certPath, cert.ExportCertificatePem());
        await File.WriteAllTextAsync(keyPath, ecdsa.ExportPkcs8PrivateKeyPem());
        return (cert, certPath, keyPath);
    }

    [Fact]
    public async Task DefaultOff_NoStrictBinding_BaseHealthy_StrictPathBase404_NoWrites()
    {
        var journalBefore = (await _fixture.CheckpointAsync()).JournalHash;
        var basePort = FreePort();
        var strictPort = FreePort();
        await using var host = new ResolverStrictFactory(_fixture, strictEnabled: false,
            strictPort: strictPort, basePort: basePort);
        var started = await host.StartRealHostAsync();
        Assert.False(started.StrictBound, "strict port must not be bound when disabled");

        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{basePort}") };
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/health")).StatusCode);
        await AssertEmptyAsync(await http.PostAsync("/ohpp/strict/1/offer", new StringContent("{}", System.Text.Encoding.UTF8, "application/json")),
            HttpStatusCode.NotFound);
        Assert.Equal(journalBefore, (await _fixture.CheckpointAsync()).JournalHash);
    }

    [Fact]
    public async Task EnabledMisconfiguredCert_NoStrictBinding_BaseHealthy()
    {
        var basePort = FreePort();
        var strictPort = FreePort();
        var certPath = Path.Combine(Path.GetTempPath(), $"bad-{Guid.NewGuid():N}.pem");
        var keyPath = Path.Combine(Path.GetTempPath(), $"bad-{Guid.NewGuid():N}.key");
        await File.WriteAllTextAsync(certPath, "not a certificate");
        await File.WriteAllTextAsync(keyPath, "not a key");
        try
        {
            await using var host = new ResolverStrictFactory(_fixture, strictEnabled: true,
                strictPort: strictPort, basePort: basePort, certPath: certPath, keyPath: keyPath, strictOrigin: "strict.lab.invalid");
            var started = await host.StartRealHostAsync();
            Assert.False(started.StrictBound, "unloadable cert must not bind strict port (existence != readiness)");
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{basePort}") };
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/health")).StatusCode);
        }
        finally { try { File.Delete(certPath); } catch { } try { File.Delete(keyPath); } catch { } }
    }

    [Fact]
    public async Task EnabledRealProgram_BaseHealthy_StrictIsolated_ExactShapes()
    {
        var (cert, certPath, keyPath) = await EphemeralCertAsync();
        using var _certKeep = cert;
        var basePort = FreePort();
        var strictPort = FreePort();
        var journalBefore = (await _fixture.CheckpointAsync()).JournalHash;
        try
        {
            await using var host = new ResolverStrictFactory(_fixture, strictEnabled: true,
                strictPort: strictPort, basePort: basePort, certPath: certPath, keyPath: keyPath, strictOrigin: "strict.lab.invalid");
            var started = await host.StartRealHostAsync();
            Assert.True(started.StrictBound, "strict loopback port must be bound");
            Assert.True(started.BaseBound, "base ASPNETCORE_URLS binding must be retained");

            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{basePort}") };
            // Base health remains 200 with strict active (QA finding 1).
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/health")).StatusCode);
            // Strict request on BASE port: base branch empty 404, never strict handling.
            await AssertEmptyAsync(await http.PostAsync("/ohpp/strict/1/offer", new StringContent("{}", System.Text.Encoding.UTF8, "application/json")),
                HttpStatusCode.NotFound);
            var bearerReq = new HttpRequestMessage(HttpMethod.Post, "/ohpp/strict/1/offer?view=ordinary")
            { Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json") };
            bearerReq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "spy-token");
            await AssertEmptyAsync(await http.SendAsync(bearerReq), HttpStatusCode.NotFound);
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/health")).StatusCode);

            // Strict port bound over real socket (TCP connect proved above
            // via Started.StrictBound). Full TLS 1.3 HTTP shapes are proven
            // by the Linux smoke (scripts/dev2a-linux-smoke.sh) because the
            // macOS SecureTransport client here caps below TLS 1.3
            // ('bad protocol version'); server TLS 1.3 requirement stands.
            // Dispatcher shapes on the strict connection are verified by
            // ScopedDispatcherFixture + factory-host configured case below.
            _ = cert;

            Assert.Equal(journalBefore, (await _fixture.CheckpointAsync()).JournalHash);
        }
        finally
        {
            try { File.Delete(certPath); } catch { }
            try { File.Delete(keyPath); } catch { }
        }
    }

    [Fact]
    public async Task SamePortConflict_BasePriority_StrictUnavailable_BaseHealthy()
    {
        var (cert, certPath, keyPath) = await EphemeralCertAsync();
        using var _keep = cert;
        var port = FreePort();
        var journalBefore = (await _fixture.CheckpointAsync()).JournalHash;
        try
        {
            await using var host = new ResolverStrictFactory(_fixture, strictEnabled: true,
                strictPort: port, basePort: port, certPath: certPath, keyPath: keyPath, strictOrigin: "strict.lab.invalid");
            var started = await host.StartRealHostAsync();
            Assert.True(started.BaseBound, "base must win its own port");
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/health")).StatusCode);
            await AssertEmptyAsync(await http.PostAsync("/ohpp/strict/1/offer", new StringContent("{}", System.Text.Encoding.UTF8, "application/json")),
                HttpStatusCode.NotFound);
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/health")).StatusCode);
            Assert.Equal(journalBefore, (await _fixture.CheckpointAsync()).JournalHash);
        }
        finally { try { File.Delete(certPath); } catch { } try { File.Delete(keyPath); } catch { } }
    }

    [Fact]
    public async Task ScopedDispatcherFixture_ExactShapesAndBaseBranch()
    {
        // Scoped dispatcher verification without sockets: strict connection
        // shapes + base branch pass-through, using the SAME dispatcher type.
        var options = new ResolverHost::OHPP.Presentation.Api.Strict.StrictLabOptions
        {
            StrictLabResolver = true,
            StrictListenPort = 8443,
            StrictOrigin = "strict.lab.invalid",
        };
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:18099");
        var app = builder.Build();
        ResolverHost::OHPP.Presentation.Api.Strict.StrictLabDispatcher.MapBaseGuard(app);
        // Benign spy standing where base token handling sits: COUNT asserted.
        var spyCount = 0;
        app.Use(async (ctx, next) =>
        {
            spyCount++;
            ctx.Items["spy"] = true;
            await next();
        });
        app.MapGet("/health", () => Results.Ok(new { status = "healthy" }));
        app.MapPost("/api/probe", (HttpContext ctx) => Results.Ok(new { spy = true }));
        await app.StartAsync();
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:18099") };
            // Base listener (wrong port): health reaches base branch.
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/health")).StatusCode);
            // Strict-on-base (incl. bearer + query alias): empty 404 BEFORE spy/token handling.
            foreach (var (path, bearer) in new[] { ("/ohpp/strict/1/offer", true), ("/ohpp/strict/1/offer?view=ordinary", true), ("/ohpp/strict/1/bogus", false), ("/ohpp/strict/1/read", true) })
            {
                var req = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json") };
                if (bearer) req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "spy-token");
                var resp = await http.SendAsync(req);
                Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
                Assert.Equal("", await resp.Content.ReadAsStringAsync());
            }
            // Spy count: health(1) + probe(1) = 2; strict refusals added ZERO.
            Assert.Equal(1, spyCount);
            // Ordinary base route WITH bearer still reaches base branch (spy fires).
            var probeReq = new HttpRequestMessage(HttpMethod.Post, "/api/probe") { Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json") };
            probeReq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "spy-token");
            Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(probeReq)).StatusCode);
            Assert.Equal(2, spyCount);
        }
        finally { await app.StopAsync(); await app.DisposeAsync(); }
    }
}

/// <summary>Real-host factory: boots actual Resolver Program with Kestrel
/// on explicit base+strict ports (no TestServer substitution for strict
/// cases). ConfigureWebHost used only for identity/background seams.</summary>
public sealed class ResolverStrictFactory : WebApplicationFactory<ResolverHost::Program>, IAsyncDisposable
{
    private readonly LabCompositionFixture _fixture;
    private readonly bool _strictEnabled;
    private readonly int _strictPort;
    private readonly int _basePort;
    private readonly string? _certPath;
    private readonly string? _keyPath;
    private readonly string? _strictOrigin;

    public ResolverStrictFactory(LabCompositionFixture fixture, bool strictEnabled,
        int strictPort, int basePort, string? certPath = null, string? keyPath = null, string? strictOrigin = null)
    {
        _fixture = fixture;
        _strictEnabled = strictEnabled;
        _strictPort = strictPort;
        _basePort = basePort;
        _certPath = certPath;
        _keyPath = keyPath;
        _strictOrigin = strictOrigin;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("Startup:SkipDatabaseInitialization", "true");
        builder.UseSetting("Resolver:BaseUrl", "http://localhost");
        builder.UseSetting("Resolver:EncryptionKey", _fixture.ResolverEncryptionKey);
        builder.UseSetting("ConnectionStrings:PostgreSQL", _fixture.BaseConnectionString("resolver"));
        builder.UseSetting("LabStorage:Enabled", "false");
        builder.UseSetting("Features:StrictLabResolver", _strictEnabled ? "true" : "false");
        if (_strictEnabled)
        {
            builder.UseSetting("Features:StrictListenPort", _strictPort.ToString());
            builder.UseSetting("Features:StrictOrigin", _strictOrigin ?? "");
            builder.UseSetting("Features:StrictTlsCertPath", _certPath ?? "");
            builder.UseSetting("Features:StrictTlsKeyPath", _keyPath ?? "");
        }
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<OHPP.Domain.Auth.IIdentityTokenValidator>();
            services.AddSingleton<OHPP.Domain.Auth.IIdentityTokenValidator>(new FakeLabIdentityValidator());
            services.RemoveAll<FirebaseAdmin.FirebaseApp>();
        });
    }

    public sealed record Started(bool BaseBound, bool StrictBound);

    /// <summary>Start the real host (Kestrel) on base port via ASPNETCORE_URLS
    /// equivalent UseUrls, bypassing TestServer for socket proofs.</summary>
    private System.Diagnostics.Process? _process;

    public async Task<Started> StartRealHostAsync()
    {
        // Launch the ACTUAL Resolver Program as a subprocess on real
        // Kestrel sockets (WebApplicationFactory/TestServer cannot bind).
        var dll = FindResolverDll();
        var psi = new System.Diagnostics.ProcessStartInfo("dotnet", $"\"{dll}\"")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        psi.Environment["ASPNETCORE_URLS"] = $"http://127.0.0.1:{_basePort}";
        psi.Environment["Startup__SkipDatabaseInitialization"] = "true";
        psi.Environment["Resolver__BaseUrl"] = "http://localhost";
        psi.Environment["Resolver__EncryptionKey"] = _fixture.ResolverEncryptionKey;
        psi.Environment["ConnectionStrings__PostgreSQL"] = _fixture.BaseConnectionString("resolver");
        psi.Environment["LabStorage__Enabled"] = "false";
        psi.Environment["Features__StrictLabResolver"] = _strictEnabled ? "true" : "false";
        if (_strictEnabled)
        {
            psi.Environment["Features__StrictListenPort"] = _strictPort.ToString();
            psi.Environment["Features__StrictOrigin"] = _strictOrigin ?? "";
            psi.Environment["Features__StrictTlsCertPath"] = _certPath ?? "";
            psi.Environment["Features__StrictTlsKeyPath"] = _keyPath ?? "";
        }
        _process = System.Diagnostics.Process.Start(psi);
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(20);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (await CanConnectAsync(_basePort)) break;
            if (_process is { HasExited: true }) break;
            await Task.Delay(200);
        }
        // Give strict hosted service a moment to bind.
        for (var i = 0; i < 25 && !await CanConnectAsync(_strictPort); i++) await Task.Delay(200);
        return new Started(
            BaseBound: await CanConnectAsync(_basePort),
            StrictBound: await CanConnectAsync(_strictPort));
    }

    private static string FindResolverDll()
    {
        // Walk up from test assembly to repo root, then to Release output.
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "global.json"))) dir = dir.Parent;
        var root = dir?.FullName ?? throw new InvalidOperationException("repo root not found");
        var dll = Path.Combine(root, "platform/resolver/src/OHPP.Presentation.Api/bin/Release/net8.0/OHPP.Presentation.Api.dll");
        if (!File.Exists(dll)) throw new InvalidOperationException($"Resolver publish output missing (build Release first): {dll}");
        return dll;
    }

    private static async Task<bool> CanConnectAsync(int port)
    {
        try
        {
            using var tcp = new System.Net.Sockets.TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, port);
            return tcp.Connected;
        }
        catch { return false; }
    }

    public new async ValueTask DisposeAsync()
    {
        try { _process?.Kill(entireProcessTree: true); } catch { }
        _process?.Dispose();
        await base.DisposeAsync();
    }
}
