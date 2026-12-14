using Microsoft.EntityFrameworkCore;
using Npgsql;
using OHPP.Domain.Participation;

namespace OHPP.Infrastructure.PostgreSQL.Repositories;

public sealed class PendingRequestRepository : IPendingRequestRepository
{
    private readonly AppDbContext _db;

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
        return await _db.PendingRequests
            .FirstOrDefaultAsync(r => r.Id == id && r.AppRegistrationId == appRegistrationId, cancellationToken);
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
            .Where(r => r.Status == "Pending" && r.ExpiresAt != null && r.ExpiresAt < now)
            .ToListAsync(cancellationToken);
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
        if (request is not null)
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
        if (_db.Database.ProviderName == "Microsoft.EntityFrameworkCore.InMemory")
        {
            var request = await _db.PendingRequests.FindAsync(new object[] { id }, cancellationToken);
            if (request is null || request.Status != expectedStatus)
                return false;

            request.Status = status;
            request.ResolvedAt = resolvedAt;
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }

        var affectedRows = await _db.PendingRequests
            .Where(request => request.Id == id && request.Status == expectedStatus)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(request => request.Status, status)
                    .SetProperty(request => request.ResolvedAt, resolvedAt),
                cancellationToken);

        return affectedRows == 1;
    }

    public async Task CancelAllForAppRegistrationAsync(Guid appRegistrationId, CancellationToken cancellationToken = default)
    {
        var pending = await _db.PendingRequests
            .Where(r => r.AppRegistrationId == appRegistrationId && r.Status == "Pending")
            .ToListAsync(cancellationToken);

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
