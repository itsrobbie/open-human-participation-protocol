using Bank.Domain;

namespace Bank.Services;

/// <summary>
/// Handles transfer logic. If the user has OHPP registered, sends a participation
/// request before executing the transfer. If not, proceeds directly.
/// </summary>
public sealed class TransferService
{
    private readonly IAccountStore _accountStore;
    private readonly IParticipationClient _participationClient;
    private readonly ITransactionStore _transactionStore;
    private readonly IClock _clock;

    public TransferService(
        IAccountStore accountStore,
        IParticipationClient participationClient,
        ITransactionStore transactionStore,
        IClock clock)
    {
        _accountStore = accountStore;
        _participationClient = participationClient;
        _transactionStore = transactionStore;
        _clock = clock;
    }

    public async Task<TransferResult> InitiateTransferAsync(TransferRequest request, bool byAgent = false, CancellationToken cancellationToken = default)
    {
        var account = await _accountStore.GetByIdAsync(request.FromAccountId, cancellationToken);
        if (account is null)
            return TransferResult.Failed("Account not found");

        if (account.OhppRegistration is { } link && string.IsNullOrWhiteSpace(link.ChallengeId))
            return TransferResult.Failed("Reconnect OHPP before requesting a transfer.");

        if (byAgent && (request.ScheduledFor is not null || account.OhppRegistration is null))
            return TransferResult.Failed("Agent transfers require a linked account and immediate payment.");

        if (request.Amount <= 0)
            return TransferResult.Failed("Amount must be greater than zero");

        if (byAgent && decimal.Round(request.Amount, 2) != request.Amount)
            return TransferResult.Failed("Agent transfers require whole pennies.");

        if (account.Balance < request.Amount)
            return TransferResult.Failed("Insufficient funds");

        var payee = account.Payees.FirstOrDefault(p => p.Id == request.ToPayeeId);
        if (payee is null)
            return TransferResult.Failed("Payee not found");

        var isFutureSchedule = request.ScheduledFor is { } scheduledFor && scheduledFor > _clock.UtcNow;

        // If user has OHPP registered, request participation before executing
        if (account.OhppRegistration is not null)
        {
            var createdAt = _clock.UtcNow;
            var requestId = await _participationClient.RequestParticipationAsync(
                account.OhppRegistration,
                $"Transfer £{request.Amount:F2} to {payee.Name}",
                $"Transfer **£{request.Amount:F2}** to **{payee.Name}** ({payee.SortCode} / {payee.AccountNumber})",
                request.Amount,
                payee.Name,
                byAgent,
                cancellationToken);

            if (string.IsNullOrWhiteSpace(requestId) ||
                await _transactionStore.GetByParticipationRequestIdAsync(requestId, cancellationToken) is not null)
                return TransferResult.Failed("Could not send participation request to Resolver");

            // Record the pending transaction
            await _transactionStore.RecordAsync(new TransactionRecord
            {
                Id = Guid.NewGuid().ToString(),
                AccountId = request.FromAccountId,
                PayeeName = payee.Name,
                Amount = request.Amount,
                Reference = request.Reference,
                Status = TransferStatus.PendingApproval,
                ParticipationRequestId = requestId,
                ResolverUrl = account.OhppRegistration.ResolverUrl,
                ChallengeId = account.OhppRegistration.ChallengeId,
                RequiresDevice = byAgent,
                CreatedAt = createdAt,
                ScheduledFor = request.ScheduledFor,
            }, cancellationToken);

            return TransferResult.PendingApproval(requestId);
        }

        if (isFutureSchedule)
        {
            await _transactionStore.RecordAsync(new TransactionRecord
            {
                Id = Guid.NewGuid().ToString(),
                AccountId = request.FromAccountId,
                PayeeName = payee.Name,
                Amount = request.Amount,
                Reference = request.Reference,
                Status = TransferStatus.Scheduled,
                CreatedAt = _clock.UtcNow,
                ScheduledFor = request.ScheduledFor,
            }, cancellationToken);
            return TransferResult.Scheduled();
        }

        // No OHPP and no future schedule: execute directly.
        account.Balance -= request.Amount;
        await _accountStore.SaveAsync(account, cancellationToken);

        // Record the immediate completion
        await _transactionStore.RecordAsync(new TransactionRecord
        {
            Id = Guid.NewGuid().ToString(),
            AccountId = request.FromAccountId,
            PayeeName = payee.Name,
            Amount = request.Amount,
            Reference = request.Reference,
            Status = TransferStatus.Completed,
            ParticipationRequestId = null,
            CreatedAt = _clock.UtcNow,
            ResolvedAt = _clock.UtcNow,
            ScheduledFor = request.ScheduledFor,
        }, cancellationToken);

        return TransferResult.Completed();
    }

    public async Task<TransferResult> CompleteTransferAsync(
        string accountId, string requestId, bool byAgent = false, CancellationToken cancellationToken = default)
    {
        var txn = await _transactionStore.GetByParticipationRequestIdAsync(requestId, cancellationToken);
        if (txn is null || txn.AccountId != accountId || (byAgent && !txn.RequiresDevice))
            return TransferResult.Failed("Participation request does not belong to this account or client");

        return await ResolveAsync(txn, cancellationToken);
    }

    public async Task<IReadOnlyList<TransactionRecord>> GetHistoryAsync(
        string accountId, CancellationToken cancellationToken = default)
    {
        await _transactionStore.ExecuteDueScheduledAsync(accountId, _clock.UtcNow, cancellationToken);
        var records = await _transactionStore.GetByAccountIdAsync(accountId, cancellationToken);
        // Reconcile by row so a missing legacy request ID cannot block disconnection.
        var pending = records.Where(t => t.AccountId == accountId && t.Status == TransferStatus.PendingApproval);
        var refreshed = false;
        foreach (var txn in pending)
        {
            await ResolveAsync(txn, cancellationToken);
            refreshed = true;
        }

        return refreshed ? await _transactionStore.GetByAccountIdAsync(accountId, cancellationToken) : records;
    }

    private async Task<TransferResult> ResolveAsync(TransactionRecord txn, CancellationToken cancellationToken)
    {
        // A terminal result belongs to the original link even after the customer changes providers.
        var status = txn.Status;
        if (status == TransferStatus.PendingApproval)
        {
            var decision = await CheckPendingAsync(txn, cancellationToken);
            var now = _clock.UtcNow;
            // Verification may have crossed the deadline while awaiting the provider.
            if (now - txn.CreatedAt >= TransactionRecord.ApprovalLifetime)
                decision = new(TransferStatus.Expired);

            status = decision.Status;
            if (status == TransferStatus.Completed && txn.ScheduledFor > now)
                status = TransferStatus.Scheduled;
            if (status != TransferStatus.PendingApproval &&
                !await _transactionStore.TryResolveAsync(txn.Id, status, now, decision.VerifiedMethod, cancellationToken))
                return TransferResult.Failed("Could not settle transfer");
        }

        return status switch
        {
            TransferStatus.Completed => TransferResult.Completed(),
            TransferStatus.PendingApproval => TransferResult.PendingApproval(txn.ParticipationRequestId!),
            TransferStatus.Denied => TransferResult.Denied("User denied the transfer"),
            TransferStatus.Expired => TransferResult.Failed("Participation request expired"),
            TransferStatus.Scheduled => TransferResult.Scheduled(),
            _ => TransferResult.Failed("Transfer evidence was insufficient")
        };
    }

    private async Task<TransferDecision> CheckPendingAsync(TransactionRecord txn, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(txn.ParticipationRequestId) ||
            string.IsNullOrWhiteSpace(txn.ResolverUrl) || string.IsNullOrWhiteSpace(txn.ChallengeId))
            return new(TransferStatus.Failed);

        var account = await _accountStore.GetByIdAsync(txn.AccountId, cancellationToken);
        if (account?.OhppRegistration is not { } registration || registration.ResolverUrl != txn.ResolverUrl ||
            registration.ChallengeId != txn.ChallengeId)
            return new(TransferStatus.Failed);

        if (_clock.UtcNow - txn.CreatedAt >= TransactionRecord.ApprovalLifetime)
            return new(TransferStatus.Expired);

        return await _participationClient.CheckStatusAsync(
            registration, txn.ParticipationRequestId, txn.RequiresDevice, cancellationToken);
    }
}
