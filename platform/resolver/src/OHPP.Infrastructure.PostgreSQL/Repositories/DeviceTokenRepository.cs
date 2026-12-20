using Microsoft.EntityFrameworkCore;
using OHPP.Domain.Auth;

namespace OHPP.Infrastructure.PostgreSQL.Repositories;

public sealed class DeviceTokenRepository : IDeviceTokenRepository
{
    private readonly AppDbContext _db;

    public DeviceTokenRepository(AppDbContext db)
    {
        _db = db;
    }

    public async Task<Device?> GetByIdAsync(Guid deviceId, CancellationToken cancellationToken = default)
    {
        return await _db.Devices.FindAsync(new object[] { deviceId }, cancellationToken);
    }

    public async Task<Device?> GetByTokenAsync(string deviceToken, CancellationToken cancellationToken = default)
    {
        return await _db.Devices
            .FirstOrDefaultAsync(d => d.DeviceToken == deviceToken, cancellationToken);
    }

    public async Task<Device?> GetByUserAndDeviceIdentifierAsync(Guid userId, string deviceIdentifier, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(deviceIdentifier))
            return null;

        return await _db.Devices
            .FirstOrDefaultAsync(
                d => d.UserId == userId && d.DeviceIdentifier == deviceIdentifier,
                cancellationToken);
    }

    public async Task<IReadOnlyList<Device>> GetActiveByUserIdAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        return await _db.Devices
            .Where(d => d.UserId == userId && d.IsActive)
            .ToListAsync(cancellationToken);
    }

    public async Task<Device> CreateAsync(Device device, CancellationToken cancellationToken = default)
    {
        _db.Devices.Add(device);
        await _db.SaveChangesAsync(cancellationToken);
        return device;
    }

    public async Task<bool> TryRotateTokenAsync(Device expected, string token, CancellationToken cancellationToken = default)
    {
        var updated = await _db.Devices
            .Where(d => d.Id == expected.Id && d.UserId == expected.UserId && d.IsActive &&
                d.DeviceIdentifier == expected.DeviceIdentifier && d.PublicKey == expected.PublicKey &&
                d.KeyAlgorithm == expected.KeyAlgorithm && d.DeviceToken == expected.DeviceToken)
            .ExecuteUpdateAsync(setters => setters.SetProperty(d => d.DeviceToken, token), cancellationToken);
        return updated == 1;
    }

    public async Task<bool> TryPublishKeyAsync(Guid id, string token, string publicKey, string algorithm, CancellationToken cancellationToken = default)
    {
        // Revocation or token rotation may have happened after authentication.
        var updated = await _db.Devices
            .Where(d => d.Id == id && d.IsActive && d.DeviceToken == token)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(d => d.PublicKey, publicKey)
                .SetProperty(d => d.KeyAlgorithm, algorithm), cancellationToken);
        return updated == 1;
    }

    public async Task UpdateAsync(Device device, CancellationToken cancellationToken = default)
    {
        // All callers load through this scope. A full-row update can resurrect
        // a revoked device or roll back a newer session during push cleanup.
        if (_db.Entry(device).State == EntityState.Detached)
            throw new InvalidOperationException("A tracked device is required.");
        await _db.SaveChangesAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<Device>> GetByUserIdAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        return await _db.Devices
            .Where(d => d.UserId == userId)
            .ToListAsync(cancellationToken);
    }
}
