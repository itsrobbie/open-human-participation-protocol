using Microsoft.EntityFrameworkCore;
using Npgsql;
using OHPP.Domain.Participation;

namespace OHPP.Infrastructure.PostgreSQL.Repositories;

public sealed class PendingRequestRepository : IPendingRequestRepository
{
    private readonly AppDbContext _db;
    private bool IsInMemory => _db.Database.ProviderName == "Microsoft.EntityFrameworkCore.InMemory";

    public PendingRequestRepository(AppDbContext db)
    {
        _db = db;
    }

    public async Task<PendingRequest?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        return await _db.PendingRequests.FindAsync(new object[] { id }, cancellationToken);
    }

    public async Task<PendingRequest?> GetByIdForAppAsync(Guid id, Guid appRegistrationId, CancellationToken cancellationToken = default)
    {
        return await _db.PendingRequests.AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == id && r.AppRegistrationId == appRegistrationId, cancellationToken);
    }

    public async Task<IReadOnlyDictionary<Guid, PendingRequest>> GetHistoryRequestsAsync(
        Guid userId, Guid[] ids, CancellationToken cancellationToken = default)
    {
        return await _db.PendingRequests.AsNoTracking()
            .Where(r => r.UserId == userId && !r.RequiresDevice && ids.Contains(r.Id))
            .ToDictionaryAsync(r => r.Id, cancellationToken);
    }

    public async Task<IReadOnlyList<PendingRequest>> GetPendingByUserIdAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        return await _db.PendingRequests
            .Where(r => r.UserId == userId && r.Status == "Pending")
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<PendingRequest>> GetExpiredPendingAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        return await _db.PendingRequests
            .Where(r => r.Status == "Pending" && r.ExpiresAt != null && r.ExpiresAt <= now)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<PendingRequest>> GetDelegatedPendingAsync(
        Guid delegateUserId, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        return await _db.PendingRequests.AsNoTracking()
            .Where(r => !r.RequiresDevice && r.DelegatedToUserId == delegateUserId && r.Status == "Pending"
                && (r.ExpiresAt == null || r.ExpiresAt > now))
            .ToListAsync(cancellationToken);
    }

    public async Task<bool> TryDelegateAsync(Guid requestId, Guid ownerId, Guid delegateUserId, DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var pending = _db.PendingRequests.Where(r => r.Id == requestId && r.UserId == ownerId
            && !r.RequiresDevice && r.DelegatedToUserId == null && r.Status == "Pending"
            && (r.ExpiresAt == null || r.ExpiresAt > now));

        if (IsInMemory)
        {
            var request = await pending.SingleOrDefaultAsync(cancellationToken);
            if (request is null)
                return false;

            request.DelegatedToUserId = delegateUserId;
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }

        return await pending.ExecuteUpdateAsync(
            setters => setters.SetProperty(r => r.DelegatedToUserId, delegateUserId), cancellationToken) == 1;
    }

    public async Task<bool> TryCompleteAsync(ParticipationRecord record, Guid? expectedDelegateUserId,
        DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var pending = _db.PendingRequests.Where(r => r.Id == record.RequestId && r.UserId == record.UserId
            && r.AppRegistrationId == record.AppRegistrationId && r.Status == "Pending"
            && r.DelegatedToUserId == expectedDelegateUserId);
        pending = record.Status == "Expired"
            ? pending.Where(r => r.ExpiresAt != null && r.ExpiresAt <= now)
            : pending.Where(r => r.ExpiresAt == null || r.ExpiresAt > now);

        if (record.Status == "Resolved")
        {
            pending = record is { ResolutionMethod: "Device", ResolvingDeviceId: { } deviceId }
                ? pending.Where(r => !r.RequiresDevice || (r.RequiredDeviceId == deviceId
                    && r.RequiredDevicePublicKey != null && _db.Devices.Any(device =>
                        device.Id == deviceId && device.UserId == r.UserId && device.IsActive
                        && (device.DeviceType == "ios" || device.DeviceType == "cli")
                        && device.DeviceType == (r.RequiredDeviceType ?? "ios")
                        && device.KeyAlgorithm == "ES256"
                        && device.PublicKey == r.RequiredDevicePublicKey)))
                : pending.Where(r => !r.RequiresDevice);
        }

        if (IsInMemory)
        {
            var request = await pending.SingleOrDefaultAsync(cancellationToken);
            if (request is null)
                return false;

            request.Status = record.Status;
            request.ResolvedAt = record.ResolvedAt;
            _db.ParticipationRecords.Add(record);
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }

        // Lock the pending row through the insert. If saving the record fails, the terminal update rolls back.
        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);
        var updated = await pending.ExecuteUpdateAsync(setters => setters
            .SetProperty(r => r.Status, record.Status)
            .SetProperty(r => r.ResolvedAt, record.ResolvedAt), cancellationToken);
        if (updated != 1)
            return false;

        _db.ParticipationRecords.Add(record);
        await _db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<PendingRequest> CreateAsync(PendingRequest request, CancellationToken cancellationToken = default)
    {
        _db.PendingRequests.Add(request);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (IsDuplicatePrimaryKey(ex))
        {
            _db.Entry(request).State = EntityState.Detached;
            throw new DuplicateRequestException(request.Id);
        }
        return request;
    }

    // True when the failure is a primary-key violation on pending_requests
    // (Postgres SQLSTATE 23505), i.e. a duplicate client-supplied request id.
    private static bool IsDuplicatePrimaryKey(DbUpdateException ex)
        => ex.InnerException is PostgresException { SqlState: "23505" } pg
           && pg.ConstraintName == "PK_pending_requests";

    public async Task UpdateStatusAsync(Guid id, string status, DateTimeOffset? resolvedAt, CancellationToken cancellationToken = default)
    {
        var request = await _db.PendingRequests.FindAsync(new object[] { id }, cancellationToken);
        if (request is not null && (status != "Resolved" || !request.RequiresDevice))
        {
            request.Status = status;
            request.ResolvedAt = resolvedAt;
            await _db.SaveChangesAsync(cancellationToken);
        }
    }

    public async Task<bool> TryUpdateStatusAsync(
        Guid id,
        string expectedStatus,
        string status,
        DateTimeOffset? resolvedAt,
        CancellationToken cancellationToken = default)
    {
        var candidates = _db.PendingRequests.Where(request => request.Id == id && request.Status == expectedStatus);
        // Direct device resolution can race with a browser delegation. The grant reserves the decision.
        if (status == "Resolved")
            candidates = candidates.Where(request => !request.RequiresDevice && request.DelegatedToUserId == null);

        if (IsInMemory)
        {
            var request = await candidates.SingleOrDefaultAsync(cancellationToken);
            if (request is null)
                return false;

            request.Status = status;
            request.ResolvedAt = resolvedAt;
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }

        var affectedRows = await candidates.ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(request => request.Status, status)
                    .SetProperty(request => request.ResolvedAt, resolvedAt),
                cancellationToken);

        return affectedRows == 1;
    }

    public async Task CancelAllForAppRegistrationAsync(Guid appRegistrationId, CancellationToken cancellationToken = default)
    {
        var pendingRequests = _db.PendingRequests
            .Where(r => r.AppRegistrationId == appRegistrationId && r.Status == "Pending");

        if (!IsInMemory)
        {
            await pendingRequests.ExecuteUpdateAsync(
                setters => setters.SetProperty(r => r.Status, "Cancelled"), cancellationToken);
            return;
        }

        var pending = await pendingRequests.ToListAsync(cancellationToken);

        foreach (var request in pending)
        {
            request.Status = "Cancelled";
        }

        await _db.SaveChangesAsync(cancellationToken);
    }

    public async Task<int> CountPendingByUserIdAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        return await _db.PendingRequests
            .CountAsync(r => r.UserId == userId && r.Status == "Pending", cancellationToken);
    }
}
