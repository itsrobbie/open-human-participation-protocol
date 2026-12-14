using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.Logging;

namespace OHPP.Tests.LabComposition;

/// <summary>One disposable mTLS client identity and one isolated lab listener.
/// The service owns canonical JSON, route grants and durable retry semantics.</summary>
internal sealed class JourneyChannel : IAsyncDisposable
{
    private const string Resolver = "lab-resolver.invalid", Bank = "lab-bank.invalid";
    private const int ReplyLimit = 65536;
    private readonly string host;
    private readonly WebApplication app;
    private readonly X509Certificate2 server, client;
    private readonly IPEndPoint endpoint;

    private JourneyChannel(string host, WebApplication app, X509Certificate2 server, X509Certificate2 client, int port)
    {
        this.host = host;
        this.app = app;
        this.server = server;
        this.client = client;
        endpoint = new IPEndPoint(IPAddress.Loopback, port);
    }

    private static int Limit(string host, string? path) => (host, path) switch
    {
        (Resolver, "/lab/v1/provider/stage") => 65536,
        (Resolver, "/lab/v1/provider/stage-read") => 4096,
        (Resolver, "/lab/v1/provider/submit") => 98304,
        (Bank, "/lab/v1/attempts/lab-request/intake") => 65536,
        _ => 0
    };

    private static X509Certificate2 Identity(string? dnsName)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=" + (dnsName ?? "journey-client"), key, HashAlgorithmName.SHA256);
        if (dnsName != null)
        {
            var san = new SubjectAlternativeNameBuilder();
            san.AddDnsName(dnsName);
            request.CertificateExtensions.Add(san.Build());
        }
        var purpose = dnsName == null ? "1.3.6.1.5.5.7.3.2" : "1.3.6.1.5.5.7.3.1";
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid(purpose) }, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        var now = DateTimeOffset.UtcNow;
        return request.CreateSelfSigned(now.AddMinutes(-1), now.AddHours(1));
    }

    private static X509ChainPolicy TrustOnly(X509Certificate2 peer) => new()
    {
        TrustMode = X509ChainTrustMode.CustomRootTrust,
        CustomTrustStore = { peer },
        DisableCertificateDownloads = true,
        RevocationMode = X509RevocationMode.NoCheck
    };

    private static bool Matches(X509Certificate? peer, X509Certificate2 pin) =>
        peer != null && peer.GetRawCertData().AsSpan().SequenceEqual(pin.RawDataMemory.Span);

    public static async Task<JourneyChannel> StartAsync(string host, string principal,
        Func<string, string, byte[], Task<byte[]>> handler)
    {
        if (host is not (Resolver or Bank)) throw new ArgumentException("Unknown journey host.", nameof(host));
        ArgumentException.ThrowIfNullOrWhiteSpace(principal);
        ArgumentNullException.ThrowIfNull(handler);
        var server = Identity(host);
        X509Certificate2? client = null;
        WebApplication? app = null;
        try
        {
            client = Identity(null);
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
            {
                ContentRootPath = AppContext.BaseDirectory
            });
            builder.Configuration.Sources.Clear();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options =>
            {
                options.AddServerHeader = false;
                options.Limits.MaxRequestHeadersTotalSize = 16384;
                options.Limits.MaxRequestHeaderCount = 8;
                options.Limits.MaxRequestBodySize = 98304;
                options.Listen(IPAddress.Loopback, 0, listener =>
                {
                    listener.Protocols = HttpProtocols.Http1;
                    listener.UseHttps(tls =>
                    {
                        tls.ServerCertificate = server;
                        tls.SslProtocols = SslProtocols.Tls13;
                        tls.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
                        tls.CheckCertificateRevocation = false;
                        tls.ClientCertificateValidation = (peer, _, errors) =>
                            errors == SslPolicyErrors.None && Matches(peer, client);
                        tls.OnAuthenticate = (_, ssl) =>
                        {
                            ssl.AllowTlsResume = false;
                            ssl.CertificateChainPolicy = TrustOnly(client);
                        };
                    });
                });
            });
            app = builder.Build();
            app.Run(context => ReceiveAsync(context, host, client, principal, handler));
            await app.StartAsync();
            var address = new Uri(app.Urls.Single());
            if (address.Scheme != "https" || address.Host != IPAddress.Loopback.ToString() || address.Port <= 0)
                throw new InvalidOperationException("Expected one loopback HTTPS listener.");
            return new JourneyChannel(host, app, server, client, address.Port);
        }
        catch
        {
            try { if (app != null) await app.DisposeAsync(); }
            finally { client?.Dispose(); server.Dispose(); }
            throw;
        }
    }

    private static async Task ReceiveAsync(HttpContext context, string host, X509Certificate2 pin,
        string principal, Func<string, string, byte[], Task<byte[]>> handler)
    {
        var request = context.Request;
        var response = context.Response;
        response.ContentLength = 0;
        if (!request.IsHttps || context.Features.Get<ITlsHandshakeFeature>()?.Protocol != SslProtocols.Tls13 ||
            !Matches(context.Connection.ClientCertificate, pin))
        {
            response.StatusCode = 403;
            return;
        }

        var path = context.Features.Get<IHttpRequestFeature>()?.RawTarget;
        var limit = Limit(host, path);
        if (path == null || limit == 0 || request.Method != "POST" || request.Protocol != "HTTP/1.1" ||
            request.Headers.Host.Count != 1 || request.Headers.Host[0] != host)
        {
            response.StatusCode = 404;
            return;
        }

        // Only Host, Content-Type and a single canonical Content-Length are allowed.
        // This also excludes credentials, alternate framing, encodings and overrides.
        if (request.Headers.Count != 3 || request.Headers.ContentType.Count != 1 ||
            request.Headers.ContentType[0] != "application/json" || request.Headers.ContentLength == null ||
            request.ContentLength is not long length || length <= 0 ||
            request.Headers["Content-Length"].Count != 1 ||
            request.Headers["Content-Length"][0] != length.ToString(CultureInfo.InvariantCulture))
        {
            response.StatusCode = 400;
            return;
        }
        if (length > limit)
        {
            response.StatusCode = 413;
            return;
        }
        var body = new byte[(int)length];
        await request.Body.ReadExactlyAsync(body.AsMemory(), context.RequestAborted);
        if (context.Features.Get<IHttpRequestTrailersFeature>() is { Available: true, Trailers.Count: > 0 })
        {
            response.StatusCode = 400;
            return;
        }
        context.RequestAborted.ThrowIfCancellationRequested();
        // The pinned certificate has exactly one preassigned principal on this listener.
        var result = await handler(principal, path, body);
        if (result is not { Length: > 0 and <= ReplyLimit })
        {
            response.StatusCode = 500;
            return;
        }
        response.ContentType = "application/json";
        response.Headers.CacheControl = "no-store";
        response.ContentLength = result.Length;
        await response.Body.WriteAsync(result, context.RequestAborted);
    }

    private SocketsHttpHandler SingleConnection()
    {
        int attempts = 0;
        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            ActivityHeadersPropagator = null,
            AutomaticDecompression = DecompressionMethods.None,
            SslOptions = new SslClientAuthenticationOptions
            {
                EnabledSslProtocols = SslProtocols.Tls13,
                AllowTlsResume = false,
                ClientCertificates = new X509CertificateCollection { client },
                LocalCertificateSelectionCallback = (_, _, _, _, _) => client,
                CertificateChainPolicy = TrustOnly(server),
                RemoteCertificateValidationCallback = (_, peer, _, errors) =>
                    errors == SslPolicyErrors.None && Matches(peer, server)
            },
            ConnectCallback = async (context, ct) =>
            {
                if (context.DnsEndPoint.Host != host || context.DnsEndPoint.Port != 443 ||
                    Interlocked.Increment(ref attempts) != 1)
                    throw new IOException("Unexpected authority or transport retry.");
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    await socket.ConnectAsync(endpoint, ct);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        };
    }

    public async Task<byte[]> PostAsync(string path, byte[] body)
    {
        var limit = Limit(host, path);
        if (limit == 0 || body is not { Length: > 0 } || body.Length > limit)
            throw new InvalidDataException("Invalid journey route or request length.");
        using var message = new HttpRequestMessage(HttpMethod.Post, "https://" + host + path)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new ByteArrayContent(body.ToArray())
        };
        message.Headers.Host = host;
        message.Content.Headers.ContentType = new("application/json");
        message.Content.Headers.ContentLength = body.Length;
        using var http = new HttpClient(SingleConnection())
        {
            Timeout = TimeSpan.FromSeconds(30),
            MaxResponseContentBufferSize = ReplyLimit
        };
        using var response = await http.SendAsync(message, HttpCompletionOption.ResponseContentRead);
        if (response.StatusCode != HttpStatusCode.OK || response.Version != HttpVersion.Version11 ||
            response.Headers.TransferEncoding.Count != 0 || response.TrailingHeaders.Any() ||
            response.Content.Headers.ContentEncoding.Count != 0 || response.Headers.Contains("Set-Cookie") ||
            response.Content.Headers.NonValidated["Content-Type"].Single() != "application/json" ||
            response.Headers.NonValidated["Cache-Control"].Single() != "no-store")
            throw new InvalidDataException($"Unexpected journey response (HTTP {(int)response.StatusCode}).");
        var bytes = await response.Content.ReadAsByteArrayAsync();
        if (bytes.Length is < 1 or > ReplyLimit ||
            response.Content.Headers.NonValidated["Content-Length"].Single() != bytes.Length.ToString(CultureInfo.InvariantCulture))
            throw new InvalidDataException("Invalid journey response length.");
        return bytes;
    }

    public async ValueTask DisposeAsync()
    {
        try { await app.StopAsync(); }
        finally
        {
            try { await app.DisposeAsync(); }
            finally { client.Dispose(); server.Dispose(); }
        }
    }
}
