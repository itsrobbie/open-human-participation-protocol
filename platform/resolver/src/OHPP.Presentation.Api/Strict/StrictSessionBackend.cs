using OHPP.Lab.PostgreSql;
using OHPP.Protocol.StrictCrypto;

namespace OHPP.Presentation.Api.Strict;

/// <summary>The lab controller holds the checkpoint independently of request data.</summary>
public interface ILabCheckpointSource
{
    ValueTask<LabCheckpoint> CurrentAsync(CancellationToken ct);
}

public sealed class StrictSessionBackend(StrictLabHttpAdmission admission, StrictSessionStore store,
    ILabCheckpointSource checkpoints) : IStrictLabBackend
{
    public async Task<StrictLabResult> ExecuteAsync(StrictInboundVerifiedRequest request, string principal,
        CancellationToken cancellationToken)
    {
        if (principal != admission.Principal) return new("E05");
        var checkpoint = await checkpoints.CurrentAsync(cancellationToken);
        var result = await store.DispatchAsync(new VerifiedOfferInput(request, admission.Origin, principal),
            checkpoint, cancellationToken);
        return new(result.Error ?? "ok", result.Body, result.PendingUntil);
    }
}
