using System.Buffers;
using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Http.Features;
using OHPP.Protocol.Strict;
using OHPP.Protocol.StrictCrypto;

namespace OHPP.Presentation.Api.Strict;

/// <summary>HTTP/1.1 only. Kestrel owns framing and TLS on the isolated child endpoint.</summary>
internal static class StrictLabIntake
{
    internal const string Offer = "/ohpp/strict/1/offer";
    internal const string Open = "/ohpp/strict/1/open";
    internal const string Read = "/ohpp/strict/1/read";
    private const int Cap = StrictCanonicalJson.MaxBodyBytes;
    private static readonly string[] Single =
        ["Host", "Content-Length", "Content-Type", "Content-Digest", "Signature-Input", "Signature", "Ohpp-Exchange"];
    private static readonly string[] Forbidden =
        ["Authorization", "Proxy-Authorization", "Cookie", "X-Api-Key", "X-HTTP-Method-Override",
         "X-HTTP-Method", "X-Method-Override", "Trailer", "X-Content-Length"];

    internal static int Check(HttpRequest request, string host, string? target)
    {
        var headers = request.Headers;
        foreach (var name in Single)
            if (headers.TryGetValue(name, out var values) &&
                (values.Count != 1 || values[0] is null || values[0]!.Contains(',')))
                return 400;

        // Kestrel may preserve a removed Content-Length as X-Content-Length.
        if (Forbidden.Any(headers.ContainsKey) ||
            headers.TryGetValue("Transfer-Encoding", out var coding) &&
            (headers.ContainsKey("Content-Length") || coding.Count != 1 ||
             !string.Equals(coding[0], "chunked", StringComparison.OrdinalIgnoreCase)))
            return 400;
        if (headers.ContainsKey("Content-Length") && request.ContentLength is null or < 0)
            return 400;
        if (!request.IsHttps || request.Protocol != "HTTP/1.1" || headers.Host.Count != 1 ||
            headers.Host[0] != host || target is not (Offer or Open or Read))
            return 404;
        if (request.Method != "POST") return 405;
        if (request.ContentLength > Cap || !WithinHeaderLimits(headers)) return 413;
        return 0;
    }

    private static bool WithinHeaderLimits(IHeaderDictionary headers)
    {
        int count = 0, total = 0;
        foreach (var (name, values) in headers)
        {
            if (name.Length > 16384) return false;
            var overhead = Encoding.UTF8.GetByteCount(name) + 4;
            foreach (var value in values)
            {
                if (++count > 64 || value is null || value.Length > 4096) return false;
                var bytes = Encoding.UTF8.GetByteCount(value);
                if (bytes > 4096 || (total += overhead + bytes) > 16384) return false;
            }
        }
        return true;
    }

    internal static async Task<(int Error, byte[] Body)> ReadAsync(HttpContext context)
    {
        var request = context.Request;
        var buffer = ArrayPool<byte>.Shared.Rent(Cap + 1);
        try
        {
            var size = 0;
            while (size <= Cap)
            {
                var read = await request.Body.ReadAsync(buffer.AsMemory(size, Cap + 1 - size), context.RequestAborted);
                if (read == 0) break;
                size += read;
            }
            if (size > Cap) return (413, []);
            if (request.ContentLength is long length && length != size ||
                context.Features.Get<IHttpRequestTrailersFeature>() is { Available: true, Trailers.Count: > 0 })
                return (400, []);
            if (request.Headers.ContainsKey("Content-Encoding") || request.ContentType != "application/json")
                return (415, []);
            return (0, buffer.AsSpan(0, size).ToArray());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    internal static StrictInboundVerifiedRequest? Verify(HttpRequest request, string targetUri, byte[] body,
        StrictCredentialExpectation credential, long receipt)
    {
        var headers = request.Headers;
        var input = headers["Signature-Input"].ToString();
        // Extract only the window. The generic verifier checks the entire literal
        // input, including keyid against this origin's one admitted requester.
        var fields = input.Split(';', 4);
        if (fields.Length != 4 || !Second(fields[1], "created=", out var created) ||
            !Second(fields[2], "expires=", out var expires))
            return null;

        var captured = new CapturedSignedRequest(request.Method, targetUri, body,
            headers.ContentType.ToString(), headers["Content-Digest"].ToString(),
            headers["Ohpp-Exchange"].ToString(), credential.KeyId, created, expires,
            input, headers["Signature"].ToString());
        return StrictTransportAuth.VerifyRequestInbound(captured,
            credential with { ReceiptSeconds = receipt }, targetUri);
    }

    private static bool Second(string field, string prefix, out long value)
    {
        value = 0;
        return field.StartsWith(prefix, StringComparison.Ordinal) &&
            long.TryParse(field.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    internal static string? SchemaError(StrictInboundVerifiedRequest request, string target)
    {
        if (!StrictCanonicalJson.TryIntake(request.VerifiedBody, out var intake) || intake is null)
            return "E03";
        var parsed = target switch
        {
            Offer => StrictInboundParser.ParseOffer(intake),
            Open => StrictInboundParser.ParseOpen(intake),
            Read => StrictInboundParser.ParseRead(intake),
            _ => throw new InvalidOperationException()
        };
        return parsed.Failure switch
        {
            StrictInboundParser.Failure.None => null,
            StrictInboundParser.Failure.UnsupportedVersion => "E04",
            _ => "E03"
        };
    }
}
