using OHPP.Domain.Shared;

namespace OHPP.Domain.Participation;

public interface IPendingRequestRepository
{
    Task<PendingRequest?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);
    Task<PendingRequest?> GetByIdForAppAsync(Guid id, Guid appRegistrationId, CancellationToken cancellationToken = default);
    Task<IReadOnlyDictionary<Guid, PendingRequest>> GetHistoryRequestsAsync(Guid userId, Guid[] ids, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PendingRequest>> GetPendingByUserIdAsync(Guid userId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PendingRequest>> GetExpiredPendingAsync(DateTimeOffset now, CancellationToken cancellationToken = default);
    Task<PendingRequest> CreateAsync(PendingRequest request, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PendingRequest>> GetDelegatedPendingAsync(Guid delegateUserId, DateTimeOffset now, CancellationToken cancellationToken = default);
    Task<bool> TryDelegateAsync(Guid requestId, Guid ownerId, Guid delegateUserId, DateTimeOffset now, CancellationToken cancellationToken = default);
    // Commit the terminal state and record together, provided the pending request and its grant still match.
    Task<bool> TryCompleteAsync(ParticipationRecord record, Guid? expectedDelegateUserId, DateTimeOffset now, CancellationToken cancellationToken = default);
    Task UpdateStatusAsync(Guid id, string status, DateTimeOffset? resolvedAt, CancellationToken cancellationToken = default);
    Task<bool> TryUpdateStatusAsync(Guid id, string expectedStatus, string status, DateTimeOffset? resolvedAt, CancellationToken cancellationToken = default);
    Task CancelAllForAppRegistrationAsync(Guid appRegistrationId, CancellationToken cancellationToken = default);
    Task<int> CountPendingByUserIdAsync(Guid userId, CancellationToken cancellationToken = default);
}

public sealed class DuplicateRequestException : Exception
{
    public DuplicateRequestException(Guid requestId)
        : base($"A request with id '{requestId}' already exists.") => RequestId = requestId;

    public Guid RequestId { get; }
}
