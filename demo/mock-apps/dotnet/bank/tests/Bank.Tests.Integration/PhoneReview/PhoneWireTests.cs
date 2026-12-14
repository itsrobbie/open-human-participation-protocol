using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Bank.Domain.PhoneReview;
using Bank.Presentation.PhoneReview;
using Bank.Tests.Unit.PhoneReview;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Bank.Tests.Integration.PhoneReview;

public sealed class PhoneWireTests
{
    [Fact]
    public async Task Phone_wire_over_mutual_tls()
    {
        using var host = new PhoneHost();
        await host.Open();
        using var server = Certificate("bank.example.test", true);
        using var enrollment = Certificate("enrollment", false);
        using var review = Certificate("review", false);
        using var reader = Certificate("reader", false);
        using var other = Certificate("other", false);
        PhoneClient Client(X509Certificate2 cert, string resource, PhonePurpose purpose) =>
            new(cert.GetCertHash(HashAlgorithmName.SHA256), host.Profile.Scope,
                purpose == PhonePurpose.Reader ? "reader" : "attester", resource, purpose);
        var adapter = new PhoneBankAdapter([Client(enrollment, "enroll", PhonePurpose.Enrollment),
            Client(review, "request", PhonePurpose.Review), Client(reader, "op", PhonePurpose.Reader)], (client, request, purpose, ct) =>
            {
                host.Bind(request);
                return ValueTask.FromResult<IPhoneTransaction?>(host);
            }, host, host);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, l => adapter.Configure(l, server)));
        await using var app = builder.Build();
        app.Run(adapter.HandleAsync);
        await app.StartAsync();
        var port = new Uri(app.Urls.Single()).Port;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = stop.Token;

        async Task<byte[]> Call(PhoneExchange exchange, X509Certificate2 client, string status = "200 OK",
            string extra = "", string authority = "bank.example.test")
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, port, ct);
            await using var ssl = new SslStream(tcp.GetStream(), false, (_, cert, _, error) =>
                cert != null && cert.GetRawCertData().AsSpan().SequenceEqual(server.RawData)
                    && !error.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch));
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "bank.example.test", EnabledSslProtocols = SslProtocols.Tls13, AllowTlsResume = false,
                ApplicationProtocols = [SslApplicationProtocol.Http11], ClientCertificates = new X509CertificateCollection { client }
            }, ct);
            var target = exchange.Target[PhoneHost.Origin.Length..];
            var headers = $"{exchange.Method} {target} HTTP/1.1\r\nHost: {authority}\r\nAccept: application/json\r\nConnection: close\r\n" + extra;
            if (exchange.Method == "POST")
                headers += $"Content-Type: application/json\r\nContent-Length: {exchange.Body.Length}\r\n";
            await ssl.WriteAsync(Encoding.ASCII.GetBytes(headers + "\r\n"), ct);
            if (exchange.Body.Length > 0) await ssl.WriteAsync(exchange.Body, ct);
            using var output = new MemoryStream();
            await ssl.CopyToAsync(output, ct);
            var bytes = output.ToArray();
            var split = bytes.AsSpan().IndexOf("\r\n\r\n"u8);
            if (split < 0) throw new IOException("No HTTP response");
            var lines = Encoding.ASCII.GetString(bytes, 0, split).Split("\r\n");
            Assert.Equal("HTTP/1.1 " + status, lines[0]);
            var fields = lines.Skip(1).Select(line => line.Split(':', 2))
                .ToDictionary(pair => pair[0], pair => pair[1].Trim(), StringComparer.OrdinalIgnoreCase);
            Assert.Equal("application/json", fields["Content-Type"]);
            Assert.Equal("no-store", fields["Cache-Control"]);
            var body = bytes[(split + 4)..];
            Assert.Equal(body.Length.ToString(), fields["Content-Length"]);
            Assert.DoesNotContain("Transfer-Encoding", fields.Keys);
            return body;
        }

        async Task<string> Original(PhoneExchange exchange, X509Certificate2 client, string field)
        {
            var bytes = await Call(exchange, client);
            var root = JsonSerializer.Deserialize<JsonElement>(bytes);
            Assert.Equal(2, root.EnumerateObject().Count());
            return root.GetProperty(field).GetString()!;
        }

        var refused = await Record.ExceptionAsync(() => Call(host.GetStart, other));
        Assert.True(refused is IOException or AuthenticationException);
        await Call(host.GetStart, review, "404 Not Found", "X-Client-Cert: enrollment\r\n");
        await Call(host.GetStart with { Target = host.GetStart.Target + "?alias" }, enrollment, "404 Not Found");
        await Call(host.GetStart, enrollment, "404 Not Found", authority: "bank.example.test:443");
        await Call(host.Operation, review, "404 Not Found");
        await Call(host.GetStart, reader, "404 Not Found");
        var open = await Call(host.Operation, reader);
        Assert.Equal("""{"operationId":"op","status":"open","v":1}""", Encoding.ASCII.GetString(open));
        host.Fault = "changed-caller";
        await Call(host.GetStart, enrollment, "404 Not Found");
        host.Fault = "";
        var start = await Original(host.GetStart, enrollment, "start");
        host.At(3);
        var grant = await Original(host.Finish(start), enrollment, "grant");
        Assert.Equal(host.State.Admission!.Grant, grant);
        host.HoldAttempt();
        var begin = await Original(host.Begin, review, "review");
        host.At(18);
        var confirm = await Original(host.Confirm(PhoneHost.Digest("review-admission", begin)), review, "review");
        Assert.Equal(host.State.Confirm!.Token, confirm);
        host.At(19);
        var notice = await Call(host.Abandon, review);
        Assert.Equal("{\"requestId\":\"request\",\"status\":\"notice-recorded\",\"v\":1}", Encoding.ASCII.GetString(notice));
        host.Retain("cancelled");
        var outcome = await Call(host.Operation, reader);
        var frame = JsonSerializer.Deserialize<JsonElement>(outcome);
        Assert.Equal(4, frame.EnumerateObject().Count());
        Assert.Equal("terminal", frame.GetProperty("status").GetString());
        Assert.Equal("op", frame.GetProperty("operationId").GetString());
        Assert.Equal(host.Stored!.Original, frame.GetProperty("outcome").GetString());
    }

    private static X509Certificate2 Certificate(string name, bool server)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var builder = new CertificateRequest("CN=" + name, key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(name);
        builder.CertificateExtensions.Add(names.Build());
        builder.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        builder.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid(server ? "1.3.6.1.5.5.7.3.1" : "1.3.6.1.5.5.7.3.2") }, true));
        return builder.CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1));
    }
}
