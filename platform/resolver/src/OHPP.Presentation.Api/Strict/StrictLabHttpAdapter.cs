using Microsoft.AspNetCore.Http.Features;
using OHPP.Protocol.Strict;
using OHPP.Protocol.StrictCrypto;

namespace OHPP.Presentation.Api.Strict;

/// <summary>
/// Optional, child-listener-only handler for one independently admitted lab pair.
/// The injected clock supplies trusted nondecreasing Unix seconds or throws.
/// All exchange state is request-local.
/// </summary>
public sealed class StrictLabHttpAdapter
{
    private readonly StrictLabHttpAdmission _admission;
    private readonly IStrictLabResponseSigner _signer;
    private readonly IStrictLabBackend _backend;
    private readonly Func<long> _now;

    public StrictLabHttpAdapter(StrictLabHttpAdmission admission, IStrictLabResponseSigner signer,
        IStrictLabBackend backend, Func<long> now)
    {
        _admission = admission with
        {
            Request = admission.Request with { RawPublicKey = admission.Request.RawPublicKey.ToArray() },
            Response = admission.Response with { RawPublicKey = admission.Response.RawPublicKey.ToArray() }
        };
        _signer = signer;
        _backend = backend;
        _now = now;
    }

    public async Task HandleAsync(HttpContext context, string listenerHost)
    {
        var response = context.Response;
        try
        {
            var target = context.Features.Get<IHttpRequestFeature>()?.RawTarget;
            var refusal = StrictLabIntake.Check(context.Request, listenerHost, target);
            if (refusal != 0 || target is null)
            {
                Empty(response, refusal == 0 ? 404 : refusal);
                return;
            }

            if (!StrictLabAdmission.IsAdmittedOrigin(listenerHost) ||
                _admission.Origin != "https://" + listenerHost ||
                string.IsNullOrWhiteSpace(_admission.Principal) ||
                _admission.Response is not { Intent: WriteIntents.Response, Purpose: "response-signature", RawPublicKey.Length: 32 } ||
                _admission.Request.RawPublicKey.AsSpan().SequenceEqual(_admission.Response.RawPublicKey))
            {
                Empty(response, 503);
                return;
            }

            var (error, body) = await StrictLabIntake.ReadAsync(context);
            if (error != 0)
            {
                Empty(response, error);
                return;
            }
            var receipt = _now();
            var proof = StrictLabIntake.Verify(context.Request, _admission.Origin + target,
                body, _admission.Request, receipt);
            if (proof is null)
            {
                Empty(response, 401);
                return;
            }

            // Fields.Body is an exposed array. Preserve a private copy from the
            // verified original before control crosses the backend boundary.
            var related = proof.Fields with { Body = proof.DetachedBodyCopy() };
            var token = context.RequestAborted;
            token.ThrowIfCancellationRequested();
            var reply = await ExecuteAsync(proof, target, token);
            token.ThrowIfCancellationRequested();
            if (reply is null)
            {
                Empty(response, 401);
                return;
            }
            await SendAsync(response, related, receipt, reply, token);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            context.Abort();
        }
        catch (Exception ex) when (!response.HasStarted)
        {
            // Do not expose parser, clock, credential or signing exceptions.
            response.Headers.Clear();
            Empty(response, ex switch
            {
                Microsoft.AspNetCore.Http.BadHttpRequestException { StatusCode: 413 } => 413,
                Microsoft.AspNetCore.Http.BadHttpRequestException => 400,
                _ => 503
            });
        }
    }

    private async Task<StrictLabReply?> ExecuteAsync(StrictInboundVerifiedRequest proof, string target,
        CancellationToken cancellationToken)
    {
        if (StrictLabIntake.SchemaError(proof, target) is { } error)
            return StrictLabReply.Error(error);
        try
        {
            var result = await _backend.ExecuteAsync(proof, _admission.Principal, cancellationToken);
            return result.Outcome == "E02" ? null : StrictLabReply.From(result, target);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // An unknown commit cannot be retried within this exchange.
            return StrictLabReply.Error("E09");
        }
    }

    private async Task SendAsync(HttpResponse response, CapturedSignedRequest related, long receipt,
        StrictLabReply reply, CancellationToken token)
    {
        var key = _admission.Response;
        var created = _now();
        // A second boundary during signing invalidates that candidate. Allow
        // one fresh signature on the same snapshot or on E09, never a new read.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (created >= related.Expires)
            {
                Empty(response, 401);
                return;
            }
            if (created < receipt || created < key.ValidFromSeconds || created >= key.ValidUntilSeconds)
                break;
            if (created < reply.Earliest || reply.PendingUntil is long until && created >= until)
                reply = StrictLabReply.Error("E09");

            var candidate = new CapturedSignedResponse(reply.Status, reply.Body, "application/json",
                StrictSigningBase.ContentDigest(reply.Body), "no-store", key.KeyId, created, related.Expires,
                StrictSigningBase.ResponseSignatureInput(created, related.Expires, key.KeyId));
            if (!StrictSigningBase.TryBuildInboundResponseBase(related, candidate, out var basis))
                break;

            token.ThrowIfCancellationRequested();
            // Hashing and building the related base can also cross a deadline.
            var beforeSign = _now();
            if (beforeSign < created) break;
            if (beforeSign != created)
            {
                created = beforeSign;
                continue;
            }
            var signature = _signer.Sign(basis);
            var completed = _now();
            if (completed < created || signature is not { Length: 64 }) break;
            if (completed != created)
            {
                created = completed;
                continue;
            }
            var owned = signature.ToArray();
            if (!StrictEd25519.Verify(key.RawPublicKey, basis, owned)) break;

            token.ThrowIfCancellationRequested();
            response.StatusCode = candidate.Status;
            response.ContentType = candidate.ContentType;
            response.ContentLength = candidate.Body.Length;
            response.Headers.CacheControl = candidate.CacheControl;
            response.Headers["Content-Digest"] = candidate.ContentDigestField;
            response.Headers["Signature-Input"] = candidate.SignatureInput;
            response.Headers["Signature"] = "ohpp=:" + Convert.ToBase64String(owned) + ":";
            await response.Body.WriteAsync(candidate.Body, token);
            return;
        }
        Empty(response, 503);
    }

    private static void Empty(HttpResponse response, int status)
    {
        response.StatusCode = status;
        response.ContentLength = 0;
        if (status == 405) response.Headers.Allow = "POST";
    }
}
