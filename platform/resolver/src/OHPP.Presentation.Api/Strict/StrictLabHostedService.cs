using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace OHPP.Presentation.Api.Strict;

/// <summary>
/// Separate hosted Kestrel strict listener. Starts ONLY after the base
/// ApplicationStarted event (base bind priority preserved), binds
/// exactly its one configured loopback endpoint (no ambient URLs /
/// base settings loaded into the child), and fails safe: any bind or
/// TLS failure leaves strict unavailable with a coarse diagnostic and
/// NEVER drops or delays base startup. Disabled by default; cert must
/// actually load with private key.
/// </summary>
public sealed class StrictLabHostedService(Microsoft.Extensions.Hosting.IHostApplicationLifetime lifetime, StrictLabOptions options,
    ILogger<StrictLabHostedService> logger, StrictLabHttpAdapter? http = null) : IHostedService
{
    private WebApplication? _strictApp;
    private CancellationTokenSource? _stopCts;

    internal static bool TryLoadCertificate(StrictLabOptions options, out X509Certificate2? cert)
    {
        cert = null;
        if (!StrictLabAdmission.IsConfigured(options)) return false;
        try
        {
            cert = X509Certificate2.CreateFromPemFile(options.StrictTlsCertPath, options.StrictTlsKeyPath);
            return cert.HasPrivateKey;
        }
        catch
        {
            cert?.Dispose();
            cert = null;
            return false;
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!options.StrictLabResolver) return Task.CompletedTask;
        lifetime.ApplicationStarted.Register(() => _ = StartStrictAfterBaseAsync());
        return Task.CompletedTask;
    }

    private async Task StartStrictAfterBaseAsync()
    {
        if (!TryLoadCertificate(options, out var cert) || cert is null)
        {
            logger.LogWarning("strict-lab unavailable: identity or TLS material unavailable");
            return;
        }
        _stopCts = new CancellationTokenSource();
        try
        {
            // Isolated child configuration: cleared sources so ambient
            // ASPNETCORE_URLS / Kestrel declarative endpoints from the base
            // host CANNOT be loaded into the child. Exactly one endpoint
            // is then bound explicitly below.
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                ApplicationName = "OHPP.StrictLab",
                ContentRootPath = AppContext.BaseDirectory,
            });
            builder.Configuration.Sources.Clear();
            builder.Logging.ClearProviders();
            // Exactly one endpoint; ambient ASPNETCORE_URLS / base settings
            // are not inherited (child builder has no host configuration).
            builder.WebHost.ConfigureKestrel(kestrel =>
            {
                kestrel.Listen(IPAddress.Loopback, options.StrictListenPort, listen =>
                {
                    listen.Protocols = HttpProtocols.Http1;
                    listen.UseHttps(httpsOptions =>
                    {
                        httpsOptions.ServerCertificate = cert;
                        httpsOptions.SslProtocols = SslProtocols.Tls13;
                    });
                });
            });
            var app = builder.Build();
            // No handler is registered in the default or inert smoke composition.
            if (http is null)
                StrictLabDispatcher.MapStrictHandler(app, options);
            else
            {
                var listenerHost = options.StrictOrigin;
                app.Run(context => http.HandleAsync(context, listenerHost));
            }
            app.Run(async context =>
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                context.Response.ContentLength = 0;
                await Task.CompletedTask;
            });
            _strictApp = app;
            await app.StartAsync(_stopCts.Token);
            logger.LogInformation("strict-lab listener bound loopback port {Port}", options.StrictListenPort);
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or System.IO.IOException or InvalidOperationException)
        {
            // Base/occupied-port conflict: strict stays unavailable, base unaffected.
            logger.LogWarning("strict-lab unavailable: bind conflict ({Kind})", ex.GetType().Name);
            if (_strictApp is not null) { try { await _strictApp.DisposeAsync(); } catch { } _strictApp = null; }
        }
        catch (Exception ex)
        {
            logger.LogWarning("strict-lab unavailable: start failure ({Kind})", ex.GetType().Name);
            if (_strictApp is not null) { try { await _strictApp.DisposeAsync(); } catch { } _strictApp = null; }
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _stopCts?.Cancel();
        if (_strictApp is not null)
        {
            await _strictApp.StopAsync(cancellationToken);
            await _strictApp.DisposeAsync();
            _strictApp = null;
        }
        _stopCts?.Dispose();
    }
}
