using Microsoft.AspNetCore.Http.Features;
using static OHPP.Presentation.Api.Strict.Phone.PhoneWire;

namespace OHPP.Presentation.Api.Strict.Phone;

// Host component only. No registration, listener, default credentials or outbound transport.
// The mutually authenticated host supplies a trusted exchange handle, never a request header.
public sealed class PhoneDecisionAdapter(PhoneDecisionMethod method)
{
    private const string Prefix = "/ohpp-strict/payment/v1/requests/";
    private const string Suffix = "/decision";

    public async Task HandleAsync(HttpContext context, string exchange)
    {
        var ct = context.RequestAborted;
        byte[] bytes;
        int status;
        try
        {
            var request = context.Request;
            Require(!string.IsNullOrWhiteSpace(exchange), 401);
            var target = context.Features.Get<IHttpRequestFeature>()?.RawTarget;
            Require(request.IsHttps && request.Protocol == "HTTP/1.1" && request.Method == "POST"
                && request.Headers.Host.Count == 1 && "https://" + request.Headers.Host[0] == method.Origin
                && target != null && target.StartsWith(Prefix, StringComparison.Ordinal)
                && target.EndsWith(Suffix, StringComparison.Ordinal) && target.Length > Prefix.Length + Suffix.Length, 404);
            var id = target[Prefix.Length..^Suffix.Length];
            Require(Id(id), 404);
            bytes = await method.SubmitAsync(exchange, id, async () =>
            {
                Require(request.Headers.ContentType.Count == 1 && request.ContentType == "application/json"
                    && !request.Headers.ContainsKey("Content-Encoding"), 415);
                Require(!request.Headers.ContainsKey("Transfer-Encoding") && !request.Headers.ContainsKey("X-Content-Length")
                    && !request.Headers.ContainsKey("Trailer") && request.Headers.ContentLength.HasValue
                    && request.ContentLength is > 0);
                Require(request.ContentLength <= 384 * 1024, 413);
                var buffer = new byte[(int)request.ContentLength.Value];
                await request.Body.ReadExactlyAsync(buffer, ct);
                Require(await request.Body.ReadAsync(new byte[1], ct) == 0);
                return buffer;
            }, ct);
            status = 200;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception e)
        {
            status = e switch { PhoneFailure f => f.Status, EndOfStreamException => 400, _ => 503 };
            var error = status switch
            {
                400 => "invalid", 401 => "unauthenticated", 404 => "not-found", 409 => "not-current",
                413 => "too-large", 415 => "wrong-content-type", 422 => "unsupported", _ => "unavailable"
            };
            bytes = Json(new { error, v = 1 });
        }
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        context.Response.Headers.CacheControl = "no-store";
        context.Response.ContentLength = bytes.Length;
        await context.Response.Body.WriteAsync(bytes, ct);
    }
}
