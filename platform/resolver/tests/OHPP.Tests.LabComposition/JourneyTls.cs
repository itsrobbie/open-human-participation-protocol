extern alias ResolverHost;

using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;
using OHPP.Protocol.Strict;
using StrictLabHttpAdapter = ResolverHost::OHPP.Presentation.Api.Strict.StrictLabHttpAdapter;

namespace OHPP.Tests.LabComposition;

internal sealed class JourneyTls : IAsyncDisposable
{
    private const string Host = "lab-resolver.invalid";
    private const string Prefix = "https://" + Host + "/ohpp/strict/1/";
    private readonly WebApplication app;
    private readonly X509Certificate2 certificate;
    private readonly IPEndPoint endpoint;
    private readonly ConcurrentDictionary<string, byte> exchanges = new(StringComparer.Ordinal);

    private JourneyTls(WebApplication app, X509Certificate2 certificate, int port)
    {
        this.app = app;
        this.certificate = certificate;
        endpoint = new IPEndPoint(IPAddress.Loopback, port);
    }

    public static async Task<JourneyTls> StartAsync(StrictLabHttpAdapter adapter)
    {
        ArgumentNullException.ThrowIfNull(adapter);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=" + Host, key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(Host);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
        var now = DateTimeOffset.UtcNow;
        var cert = request.CreateSelfSigned(now.AddMinutes(-1), now.AddHours(1));
        WebApplication? server = null;
        try
        {
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
            {
                ContentRootPath = AppContext.BaseDirectory
            });
            builder.Configuration.Sources.Clear();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options =>
            {
                options.AddServerHeader = false;
                options.Listen(IPAddress.Loopback, 0, listener =>
                {
                    listener.Protocols = HttpProtocols.Http1;
                    listener.UseHttps(https =>
                    {
                        https.ServerCertificate = cert;
                        https.SslProtocols = SslProtocols.Tls13;
                    });
                });
            });
            server = builder.Build();
            server.Run(context => adapter.HandleAsync(context, Host));
            await server.StartAsync();
            var address = new Uri(server.Urls.Single());
            if (address.Scheme != "https" || address.Host != IPAddress.Loopback.ToString() || address.Port <= 0)
                throw new InvalidOperationException("Expected one loopback HTTPS listener.");
            return new JourneyTls(server, cert, address.Port);
        }
        catch
        {
            try { if (server != null) await server.DisposeAsync(); }
            finally { cert.Dispose(); }
            throw;
        }
    }

    private SocketsHttpHandler SingleConnection()
    {
        var pin = certificate.RawData;
        int attempts = 0;
        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            ActivityHeadersPropagator = null,
            SslOptions = new SslClientAuthenticationOptions
            {
                EnabledSslProtocols = SslProtocols.Tls13,
                AllowTlsResume = false,
                CertificateChainPolicy = new X509ChainPolicy
                {
                    DisableCertificateDownloads = true,
                    RevocationMode = X509RevocationMode.NoCheck,
                    TrustMode = X509ChainTrustMode.CustomRootTrust,
                    CustomTrustStore = { certificate }
                },
                RemoteCertificateValidationCallback = (_, peer, _, errors) =>
                    errors == SslPolicyErrors.None && peer != null && peer.GetRawCertData().AsSpan().SequenceEqual(pin)
            },
            ConnectCallback = async (context, ct) =>
            {
                if (context.DnsEndPoint.Host != Host || context.DnsEndPoint.Port != 443 ||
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

    public async Task<CapturedSignedResponse> SendAsync(CapturedSignedRequest request)
    {
        if (request.Method != "POST" || request.TargetUri is not
            (Prefix + "offer" or Prefix + "open" or Prefix + "read") ||
            request.Body.Length > StrictCanonicalJson.MaxBodyBytes)
            throw new InvalidDataException("Unexpected strict journey request.");

        using var message = new HttpRequestMessage(HttpMethod.Post, request.TargetUri)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new ByteArrayContent(request.Body.ToArray())
        };
        message.Headers.Host = Host;
        message.Content.Headers.Add("Content-Type", request.ContentType);
        message.Content.Headers.Add("Content-Digest", request.ContentDigestField);
        message.Headers.Add("Ohpp-Exchange", request.ExchangeId);
        message.Headers.Add("Signature-Input", request.SignatureInput);
        message.Headers.Add("Signature", request.Signature);

        // Consume an exchange even on a lost reply. A fresh handler also excludes pooled retries.
        if (!exchanges.TryAdd(request.ExchangeId, 0))
            throw new InvalidOperationException("Exchange already attempted.");
        using var client = new HttpClient(SingleConnection())
        {
            Timeout = TimeSpan.FromSeconds(30),
            MaxResponseContentBufferSize = StrictCanonicalJson.MaxBodyBytes
        };
        using var response = await client.SendAsync(message, HttpCompletionOption.ResponseContentRead);
        if (response.Version != HttpVersion.Version11 || response.TrailingHeaders.Any() ||
            response.Content.Headers.ContentEncoding.Count != 0 || response.Headers.TransferEncoding.Count != 0)
            throw new InvalidDataException("Unexpected strict response framing.");

        // Capture the actual field strings before any typed header normalization.
        string One(string name)
        {
            var values = response.Headers.NonValidated.Concat(response.Content.Headers.NonValidated)
                .Where(h => h.Key.Equals(name, StringComparison.OrdinalIgnoreCase))
                .SelectMany(h => h.Value).ToArray();
            if (values.Length != 1 || values[0].Length is 0 or > 4096 || values[0].Contains(','))
                throw new InvalidDataException($"HTTP {(int)response.StatusCode} requires one {name} field.");
            return values[0];
        }

        var input = One("Signature-Input");
        var (kid, created, expires) = ReadParameters(input);
        var body = await response.Content.ReadAsByteArrayAsync();
        if (One("Content-Length") != body.Length.ToString(CultureInfo.InvariantCulture))
            throw new InvalidDataException("Response length mismatch.");
        return new CapturedSignedResponse((int)response.StatusCode, body, One("Content-Type"),
            One("Content-Digest"), One("Cache-Control"), kid, created, expires, input)
        {
            Signature = One("Signature")
        };
    }

    private static (string KeyId, long Created, long Expires) ReadParameters(string input)
    {
        // The covered component list itself contains ;req parameters.
        var fields = input[(input.IndexOf(')') + 1)..].Split(';');
        if (fields.Length != 6 || !fields[1].StartsWith("created=", StringComparison.Ordinal) ||
            !fields[2].StartsWith("expires=", StringComparison.Ordinal) ||
            !fields[3].StartsWith("keyid=\"", StringComparison.Ordinal) || fields[3].Length < 9 ||
            !fields[3].EndsWith('"') ||
            !long.TryParse(fields[1].AsSpan(8), NumberStyles.None, CultureInfo.InvariantCulture, out var created) ||
            !long.TryParse(fields[2].AsSpan(8), NumberStyles.None, CultureInfo.InvariantCulture, out var expires))
            throw new InvalidDataException("Missing response signature parameters.");
        var kid = fields[3][7..^1];
        if (input != StrictSigningBase.ResponseSignatureInput(created, expires, kid))
            throw new InvalidDataException("Unexpected response signature input.");
        return (kid, created, expires);
    }

    public async ValueTask DisposeAsync()
    {
        try { await app.StopAsync(); }
        finally
        {
            try { await app.DisposeAsync(); }
            finally { certificate.Dispose(); }
        }
    }
}
