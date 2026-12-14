using Bank.Domain.PhoneReview;
using static Bank.Services.PhoneReview.PhoneCommand;
using static Bank.Services.PhoneReview.PhoneReviewService;
using static Bank.Services.PhoneReview.PhoneWire;

namespace Bank.Services.PhoneReview;

/// <summary>This path cannot create an outcome or access a signing service.</summary>
public sealed class PhoneOutcomeReader(IPhoneOutcomeSource? source)
{
    public async Task<PhoneReply> ReadAsync(PhoneClient client, PhoneExchange request, CancellationToken ct = default)
    {
        try
        {
            var scope = client.Scope;
            if (client.Purpose != PhonePurpose.Reader || client.Pin.Length != 32 || !Id(client.Principal)
                || !Id(client.Resource) || request.Method != "GET" || request.Body.Length != 0
                || string.IsNullOrEmpty(request.Id) || request.Target != scope.BankOrigin + "/ohpp-strict/payment/v1/operations/" + client.Resource)
                return Failure("not-found");
            Check(source != null);
            var row = await source.ReadAsync(client, request, ct);
            if (row == null) return Failure("not-found");
            var grant = row.Channel;
            if (grant.Scope != scope || grant.Principal != client.Principal || grant.Resource != client.Resource
                || grant.Purpose != "outcome" || grant.Original.Id != request.Id || grant.Original.Method != "GET"
                || grant.Original.Target != request.Target || grant.Original.Body.Length != 0)
                return Failure("not-found");
            Check(Id(row.BankClockId) && !row.BankClockId.StartsWith("lab-clock-", StringComparison.Ordinal));
            Clock(row.Read.Clock, row.BankClockId);
            Clock(grant.Received, row.BankClockId);
            Check(row.Read.Order is > 0 and <= Max && grant.Received.Lo <= row.Read.Clock.Hi);
            if (!Covers(grant.Grant, grant.Received) || !Covers(grant.Grant, row.Read.Clock)) return Failure("not-found");

            Check(scope.Environment == "demo-isolated" && Origin(scope.BankOrigin) && Origin(scope.ResolverOrigin)
                && scope.BankOrigin != scope.ResolverOrigin && scope.BankId != scope.ResolverId
                && new[] { scope.BankId, scope.ResolverId, scope.TenantId, scope.SubjectId, scope.RegistrationId }.All(Id)
                && row.Scope == scope && row.OperationId == client.Resource && row.Revision is > 0 and <= Max);
            D32(row.InitiationDigest);
            if (row.Status is "open" or "unknown")
            {
                Check(row.Terminal == null);
                return new(null, Json(new { v = 1, row.OperationId, row.Status }), request);
            }

            var terminal = row.Terminal;
            Check(row.Status == "terminal" && terminal != null);
            var marker = terminal.Marker;
            var effective = marker.Effective;
            Clock(effective.Clock, row.BankClockId);
            Check(marker.Scope == scope && marker.OperationId == row.OperationId && marker.Revision == row.Revision
                && marker.InitiationDigest == row.InitiationDigest && Id(marker.TransitionId) && Id(marker.ReceiptId)
                && effective.Order > 0 && effective.Order < row.Read.Order && effective.Clock.Lo <= row.Read.Clock.Hi);
            var digest = terminal.Tombstone.Digest;
            D32(digest);
            Check(terminal.Tombstone == new PhoneTombstone(scope, row.OperationId, row.Revision, row.InitiationDigest,
                marker.TransitionId, marker.ReceiptId, effective.Order, digest));
            var expected = Payload(marker);
            if (terminal.VerifiedPurge is { } purge)
            {
                Check(Id(purge.Id) && terminal.Original == null);
                D32(purge.Digest);
                return Failure("outcome-purged");
            }

            var key = terminal.HistoricalKey;
            var outcome = terminal.Original;
            Check(key != null && key.Scope == scope && key.Purpose == "bank-outcome" && Id(key.Kid)
                && key.Issuer == scope.BankId && Covers(key.Validity, effective.Clock)
                && outcome is { Length: > 0 and <= 24576 } && C("bank-outcome", outcome) == digest);
            Equal(Json(Verify(outcome, key.Kid, key.Point, "bank-outcome")), expected);
            return new(null, Json(new { v = 1, row.OperationId, row.Status, outcome }), request, outcome, digest);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return Failure("unavailable"); }
    }

    private static object Payload(PhoneTransition marker)
    {
        var fields = new Dictionary<string, object>
        {
            ["v"] = 1, ["scope"] = marker.Scope, ["operationId"] = marker.OperationId,
            ["revision"] = marker.Revision, ["initiationDigest"] = marker.InitiationDigest,
            ["transitionId"] = marker.TransitionId, ["receiptId"] = marker.ReceiptId,
            ["order"] = marker.Effective.Order, ["effective"] = marker.Effective.Clock,
            ["effectiveAt"] = marker.Effective.Clock.Lo / 1000, ["outcome"] = marker.Outcome
        };
        if (marker.Outcome == "posted")
        {
            var links = marker.Posting;
            Check(links != null && Id(links.RequestId) && Id(links.PostingId) && links.Total is > 0 and <= 1234);
            fields.Add("requestId", links.RequestId);
            fields.Add("postingId", links.PostingId);
            fields.Add("currency", "GBP");
            fields.Add("total", links.Total);
            foreach (var (name, digest) in new[] { ("intentDigest", links.IntentDigest), ("decisionDigest", links.DecisionDigest),
                ("receiptDigest", links.ReceiptDigest), ("evidenceRecordDigest", links.EvidenceRecordDigest) })
            {
                D32(digest);
                fields.Add(name, digest);
            }
        }
        else
        {
            Check(marker.Posting == null && marker.Outcome is "cancelled" or "closed-no-effect");
            fields.Add("reason", marker.Outcome == "cancelled" ? "authorized-cancel" : "reconciled-no-effect");
        }
        return fields;
    }
}
