namespace Bank.Domain;

public interface IClock
{
    DateTimeOffset UtcNow { get; }
}

public interface IAccountStore
{
    Task<Account?> GetByIdAsync(string accountId, CancellationToken cancellationToken = default);
    Task SaveAsync(Account account, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Account>> GetAllAsync(CancellationToken cancellationToken = default);
}

public interface IParticipationClient
{
    /// <summary>
    /// Sends a participation request to the user's Resolver. Returns the request ID.
    /// </summary>
    Task<string?> RequestParticipationAsync(
        OhppRegistration registration,
        string summary,
        string description,
        decimal amount,
        string payeeName,
        bool requireDevice = false,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks the status of a participation request.
    /// </summary>
    Task<TransferDecision> CheckStatusAsync(
        OhppRegistration registration,
        string requestId,
        bool requireDevice = false,
        CancellationToken cancellationToken = default);
}


public interface ITransactionStore
{
    Task RecordAsync(TransactionRecord record, CancellationToken cancellationToken = default);
    Task<bool> TryResolveAsync(
        string id,
        TransferStatus status,
        DateTimeOffset resolvedAt,
        string? verifiedMethod = null,
        CancellationToken cancellationToken = default);
    Task<TransactionRecord?> GetByParticipationRequestIdAsync(string requestId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<TransactionRecord>> GetByAccountIdAsync(string accountId, CancellationToken cancellationToken = default);
    Task<int> ExecuteDueScheduledAsync(
        string accountId,
        DateTimeOffset now,
        CancellationToken cancellationToken = default);
}
