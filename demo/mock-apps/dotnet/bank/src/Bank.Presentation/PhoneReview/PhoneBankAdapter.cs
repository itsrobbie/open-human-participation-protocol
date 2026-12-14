using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Bank.Domain.PhoneReview;
using Bank.Services.PhoneReview;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;
using Microsoft.AspNetCore.Server.Kestrel.Https;

namespace Bank.Presentation.PhoneReview;

public delegate ValueTask<IPhoneTransaction?> AcquirePhoneTransaction(
    PhoneClient peer, PhoneExchange exchange, string purpose, CancellationToken ct);

/// <summary>Explicitly installed on a dedicated Kestrel listener only.
/// The default Bank does not register this adapter. Each leaf has just
/// one provisioned principal, audience, resource and role. The store must
/// independently resolve the current grant under its authority fence.</summary>
public sealed class PhoneBankAdapter
{
    private readonly Dictionary<string, PhoneClient> pins = new(StringComparer.Ordinal);
    private readonly AcquirePhoneTransaction acquire;
    private readonly IPhoneEvidenceVerifier? verifier;
    private readonly PhoneOutcomeReader reader;

    public PhoneBankAdapter(IEnumerable<PhoneClient> peers, AcquirePhoneTransaction acquire,
        IPhoneEvidenceVerifier? verifier, IPhoneOutcomeSource? outcomes)
    {
        this.acquire = acquire;
        this.verifier = verifier;
        reader = new(outcomes);
        foreach (var peer in peers)
        {
            if (peer.Pin.Length != 32 || peer.Purpose is not (PhonePurpose.Enrollment or PhonePurpose.Review or PhonePurpose.Reader)
                || !peer.Scope.BankOrigin.StartsWith("https://", StringComparison.Ordinal))
                throw new ArgumentException("Invalid phone provisioning.", nameof(peers));
            pins.Add(Convert.ToHexString(peer.Pin), peer with { Pin = peer.Pin.ToArray() });
        }
    }

    private PhoneClient? Resolve(X509Certificate2 cert)
    {
        var now = DateTime.UtcNow;
        if (!pins.TryGetValue(cert.GetCertHashString(HashAlgorithmName.SHA256), out var peer)
            || now < cert.NotBefore.ToUniversalTime() || now >= cert.NotAfter.ToUniversalTime()
            || cert.Extensions.OfType<X509KeyUsageExtension>().SingleOrDefault()?.KeyUsages.HasFlag(X509KeyUsageFlags.DigitalSignature) != true
            || cert.Extensions.OfType<X509EnhancedKeyUsageExtension>().SingleOrDefault()?.EnhancedKeyUsages
                .Cast<Oid>().Any(o => o.Value == "1.3.6.1.5.5.7.3.2") != true)
            return null;
        return peer with { Pin = peer.Pin.ToArray() };
    }

    public void Configure(ListenOptions listen, X509Certificate2 server)
    {
        listen.Protocols = HttpProtocols.Http1;
        listen.UseHttps(https =>
        {
            https.ServerCertificate = server;
            https.SslProtocols = SslProtocols.Tls13;
            https.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
            https.ClientCertificateValidation = (leaf, _, _) => Resolve(leaf) != null;
            https.OnAuthenticate = (_, options) =>
            {
                options.AllowTlsResume = false;
                options.AllowRenegotiation = false;
                options.ApplicationProtocols = [SslApplicationProtocol.Http11];
                options.CertificateChainPolicy = new X509ChainPolicy
                {
                    DisableCertificateDownloads = true, RevocationMode = X509RevocationMode.NoCheck
                };
            };
        });
    }

    private static string? Route(PhoneClient peer, string method, string? target)
    {
        const string root = "/ohpp-strict/payment/v1/";
        string enrollment = root + "enrollments/" + peer.Resource;
        string attempt = root + "attempts/" + peer.Resource;
        return (peer.Purpose, method) switch
        {
            (PhonePurpose.Enrollment, "GET") when target == enrollment + "/start" => "start",
            (PhonePurpose.Enrollment, "POST") when target == enrollment + "/finish" => "finish",
            (PhonePurpose.Review, "POST") when target == attempt + "/review/begin" => "begin",
            (PhonePurpose.Review, "POST") when target == attempt + "/review/confirm" => "confirm",
            (PhonePurpose.Review, "POST") when target == attempt + "/abandon" => "abandon",
            (PhonePurpose.Reader, "GET") when target == root + "operations/" + peer.Resource => "outcome",
            _ => null
        };
    }

    private sealed class BoundGate(PhoneClient peer, PhoneExchange exchange, string purpose,
        AcquirePhoneTransaction acquire) : IPhoneReviewGate
    {
        public async ValueTask<IPhoneTransaction?> AcquireAsync(string id, CancellationToken ct)
        {
            if (id != exchange.Id) return null;
            var tx = await acquire(peer, exchange, purpose, ct);
            if (tx == null) return null;
            try
            {
                var channel = tx.Channel;
                if (channel.Scope == peer.Scope && channel.Resource == peer.Resource
                    && channel.Principal == peer.Principal && channel.Purpose == purpose)
                    return tx;
            }
            catch
            {
                await tx.DisposeAsync();
                throw;
            }
            await tx.DisposeAsync();
            return null;
        }
    }

    private static PhoneReply Error(string error) => new(error, JsonSerializer.SerializeToUtf8Bytes(new { error, v = 1 }));

    private async Task<PhoneReply> DispatchAsync(HttpContext context)
    {
        var request = context.Request;
        var ssl = context.Features.Get<ISslStreamFeature>()?.SslStream;
        if (ssl is not { IsMutuallyAuthenticated: true, SslProtocol: SslProtocols.Tls13 }
            || ssl.NegotiatedApplicationProtocol != SslApplicationProtocol.Http11
            || ssl.RemoteCertificate is not X509Certificate2 leaf || Resolve(leaf) is not { } peer)
            return Error("unauthenticated");
        var host = peer.Scope.BankOrigin[8..];
        var target = context.Features.Get<IHttpRequestFeature>()?.RawTarget;
        var purpose = Route(peer, request.Method, target);
        var headers = request.Headers;
        if (purpose == null || request.Protocol != "HTTP/1.1" || headers.Host.ToString() != host
            || ssl.TargetHostName != host)
            return Error("not-found");
        if (headers.Accept.ToString() != "application/json" || headers.Connection.ToString() != "close"
            || headers.ContainsKey("Transfer-Encoding") || headers.ContainsKey("Content-Encoding")
            || headers.ContainsKey("Upgrade") || headers.ContainsKey("Trailer"))
            return Error("invalid");

        byte[] body = [];
        var ct = context.RequestAborted;
        if (request.Method == "POST")
        {
            if (headers.ContentType.ToString() != "application/json") return Error("wrong-content-type");
            if (request.ContentLength is not long count || count <= 0) return Error("invalid");
            if (count > (purpose == "finish" ? 98304 : 1024)) return Error("too-large");
            body = new byte[count];
            await request.Body.ReadExactlyAsync(body, ct);
        }
        else if (request.ContentLength != null || headers.ContainsKey("Content-Type")) return Error("invalid");

        var exchange = new PhoneExchange(Guid.NewGuid().ToString("N"), request.Method, peer.Scope.BankOrigin + target, body);
        if (purpose == "outcome") return await reader.ReadAsync(peer, exchange, ct);
        var gate = new BoundGate(peer, exchange, purpose, acquire);
        return await new PhoneReviewService(gate, verifier).HandleAsync(exchange, ct);
    }

    public async Task HandleAsync(HttpContext context)
    {
        PhoneReply reply;
        try { reply = await DispatchAsync(context); }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { return; }
        catch (Exception) { reply = Error("unavailable"); }
        var response = context.Response;
        response.StatusCode = reply.Error switch
        {
            null => 200, "unauthenticated" => 401, "not-found" => 404, "invalid" => 400, "too-large" => 413,
            "wrong-content-type" => 415, "conflict" or "not-current" => 409, "unsupported" => 422,
            "outcome-purged" => 410, _ => 503
        };
        response.ContentType = "application/json";
        response.Headers.CacheControl = "no-store";
        response.Headers.Connection = "close";
        response.ContentLength = reply.Body.Length;
        await response.Body.WriteAsync(reply.Body, context.RequestAborted);
    }
}
