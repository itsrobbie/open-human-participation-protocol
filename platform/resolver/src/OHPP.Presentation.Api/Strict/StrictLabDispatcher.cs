using Microsoft.AspNetCore.Http.Features;

namespace OHPP.Presentation.Api.Strict;

/// <summary>
/// DEV2D structural split (QA residuals 1-2):
/// - MapBaseGuard: refusal-ONLY guard for the BASE Program pipeline.
///   It is incapable of treating any base request as strict — it has no
///   port/scheme/host logic at all and never returns strict shapes
///   (405/503). Reserved strict namespace -> empty 404; everything else
///   passes through untouched. Safe even if a base HTTPS endpoint shares
///   the configured strict port.
/// - MapStrictHandler: mounted ONLY inside the child strict Kestrel app.
///   Validates exact Host + raw target + ordinal POST; inert 503.
/// Both share ONLY the pure reserved-path predicate below.
/// </summary>
public static class StrictLabDispatcher
{
    public static readonly string[] StrictPaths =
        ["/ohpp/strict/1/offer", "/ohpp/strict/1/open", "/ohpp/strict/1/read", "/ohpp/strict/1/cancel"];

    private const string StrictPrefix = "/ohpp/strict/1/";

    /// <summary>Pure reserved-namespace predicate (shared, no state).</summary>
    internal static bool IsReservedStrictTarget(string? rawTarget)
    {
        if (rawTarget is null) return false;
        foreach (var p in StrictPaths)
        {
            if (string.Equals(rawTarget, p, StringComparison.Ordinal)) return true;
            if (rawTarget.StartsWith(p + "?", StringComparison.Ordinal)) return true;
        }
        return rawTarget.StartsWith(StrictPrefix, StringComparison.Ordinal);
    }

    internal static bool IsStrictPath(string? rawTarget)
        => rawTarget is not null && StrictPaths.Contains(rawTarget, StringComparer.Ordinal);

    /// <summary>BASE Program guard: refusal-only, ahead of Swagger/auth/rate-limit.</summary>
    public static void MapBaseGuard(WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            var rawTarget = context.Features.Get<IHttpRequestFeature>()?.RawTarget;
            if (IsReservedStrictTarget(rawTarget))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                context.Response.ContentLength = 0;
                return;
            }
            await next();
        });
    }

    /// <summary>STRICT CHILD dispatcher: exact Host + raw target + POST only.</summary>
    public static void MapStrictHandler(WebApplication app, StrictLabOptions options)
    {
        RequestDelegate handler = async context =>
        {
            var rawTarget = context.Features.Get<IHttpRequestFeature>()?.RawTarget;
            var hostValues = context.Request.Headers.Host;
            var hostOk = hostValues.Count == 1
                         && string.Equals(hostValues[0], options.StrictOrigin, StringComparison.Ordinal);
            if (!hostOk || !IsStrictPath(rawTarget))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                context.Response.ContentLength = 0;
                return;
            }
            if (!string.Equals(context.Request.Method, "POST", StringComparison.Ordinal))
            {
                context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
                context.Response.Headers.Allow = "POST";
                context.Response.ContentLength = 0;
                return;
            }
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            context.Response.ContentLength = 0;
            await Task.CompletedTask;
        };
        app.Use(_ => handler);

    }
}
