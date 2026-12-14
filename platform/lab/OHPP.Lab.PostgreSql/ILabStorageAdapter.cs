namespace OHPP.Lab.PostgreSql;

/// <summary>
/// DEV 1 scoped lab storage surface (contract section 5, posting
/// disabled). Both real hosts resolve this adapter; it is unavailable
/// (and write-refusing) unless explicitly enabled and validated against
/// the dedicated lab database for the host's own role.
/// </summary>
public interface ILabStorageAdapter
{
    bool IsAvailable { get; }
    string? EffectiveRole { get; }
    long? ObservedGeneration { get; }
    Task EnsureValidatedAsync(CancellationToken ct = default);
    Task PublishResolverRevisionAsync(long generation, long newRevision, string detail, CancellationToken ct = default);
    Task CommitSentinelBootstrapAsync(string operationId, LabCheckpoint checkpoint, CancellationToken ct = default);
}

public sealed record LabCheckpoint(long Generation, long Tick, long AuthorityRevision, long ResolverRevision, string JournalHash);
