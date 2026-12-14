using System.Data.Common;

namespace Bank.Domain.StrictLab;

/// <summary>Verdict-free result of one custody step. Hold means authority
/// or custody is unknown/stale/inconsistent/unavailable: no bytes are
/// committed and no identity is consumed. Conflict means the authenticated
/// caller presented different bytes for an existing original.</summary>
public enum StrictLabOutcome
{
    Committed,
    RecoveredOriginal,
    Conflict,
    Hold,
    Unauthorized
}

/// <summary>Typed completion outcome. Only ConfirmedCommitted may
/// release bytes; RolledBack and Uncertain hold. A participant that
/// cannot complete must fail closed, never report success.</summary>
public enum StrictLabCommitOutcome
{
    ConfirmedCommitted,
    RolledBack,
    Uncertain
}

/// <summary>Result of RecordInitiation. OperationId is empty unless the
/// caller was scoped-authorized (unauthorized callers learn no ID).</summary>
public sealed record StrictLabInitiationResult(StrictLabOutcome Outcome, string OperationId, string InitiationDigest);

/// <summary>Result of Select. Carries the exact selected tuple.</summary>
public sealed record StrictLabSelectionResult(
    StrictLabOutcome Outcome,
    string CapabilitiesDigest,
    TypedRef? SelectedSelection,
    TypedRef? SelectedEnrollment);

/// <summary>Result of IssueIntent. Token is present only on Committed or
/// on a custody-proved RecoveredOriginal.</summary>
public sealed record StrictLabIntentResult(
    StrictLabOutcome Outcome,
    string? IntentToken,
    string? IntentDigest,
    string? RequestId,
    string? Challenge);

/// <summary>
/// The single durable boundary for the first Bank slice. Implementations
/// run inside the host-supplied transaction: they read provenance through
/// this contract, never open an alternative pool, own no clock/generation/
/// commit path, and never accept request-body trust material or a
/// caller-provided eligibility verdict. The host supplies a checked
/// scoped fence, tick/order, and independently owned authority reads
/// after acquisition; applicability is held through commit.
/// Causality is enforced by ordering inside one transaction.
/// </summary>
public interface IStrictLabTransaction : IAsyncDisposable
{
    /// <summary>Completes the host transaction: commits when the
    /// command succeeded, rolls back on hold/conflict leaves bytes
    /// uncommitted. The participant itself never commits.</summary>
    Task<StrictLabCommitOutcome> CompleteAsync(bool commit, CancellationToken cancellationToken = default);
    /// <summary>The host transaction connection. All custody work uses it.</summary>
    DbConnection Connection { get; }

    /// <summary>The host transaction. The participant never commits.</summary>
    DbTransaction Transaction { get; }

    /// <summary>Checked scoped fence acquired by the host before reads.</summary>
    StrictLabFence Fence { get; }

    /// <summary>Read the held Bank snapshot after fence acquisition.
    /// Returns null when authority is unavailable (hold).</summary>
    Task<StrictLabHeldSnapshot?> ReadHeldSnapshotAsync(CancellationToken cancellationToken = default);

    /// <summary>Load the durable initiation original for the exact key.
    /// Null means none exists yet.</summary>
    Task<StrictLabInitiationRecord?> LoadInitiationAsync(
        string environment, string bankId, string tenantId, string subjectId, string requestId,
        string originatorNamespace, string initiationId,
        CancellationToken cancellationToken = default);

    /// <summary>Insert the initiation original. Caller must have loaded
    /// null under the same fence; a unique violation surfaces as an
    /// exception the orchestrator maps to Conflict/Hold.</summary>
    Task InsertInitiationAsync(StrictLabInitiationRecord record, CancellationToken cancellationToken = default);

    /// <summary>Load the durable initiation original by its stable
    /// operation id under the same fence. Null means none exists.</summary>
    Task<StrictLabInitiationRecord?> LoadInitiationByOperationAsync(
        string operationId, string environment, string bankId, string tenantId, string subjectId, string requestId, string originatorNamespace,
        CancellationToken cancellationToken = default);

    /// <summary>Load the durable selection for the operation.</summary>
    Task<StrictLabSelectionRecord?> LoadSelectionAsync(string operationId, CancellationToken cancellationToken = default);

    /// <summary>Insert the selection original (Capabilities + tuple).</summary>
    Task InsertSelectionAsync(StrictLabSelectionRecord record, CancellationToken cancellationToken = default);

    /// <summary>Load the durable Intent original for (operation, revision).</summary>
    Task<StrictLabIntentRecord?> LoadIntentAsync(string operationId, long revision, CancellationToken cancellationToken = default);

    /// <summary>Insert the Intent original in the same commit as the
    /// request-ID/challenge reservation.</summary>
    Task InsertIntentAsync(StrictLabIntentRecord record, CancellationToken cancellationToken = default);

    /// <summary>Load the minted-expectation marker written atomically
    /// with Selection. Null = no issuance expected yet.</summary>
    Task<StrictLabExpectedIntent?> LoadExpectedIntentAsync(string operationId, CancellationToken cancellationToken = default);

    /// <summary>Write the expectation marker (same commit as Selection).</summary>
    Task InsertExpectedIntentAsync(StrictLabExpectedIntent expectation, CancellationToken cancellationToken = default);

    /// <summary>Mark the expectation minted (same commit as the Intent).</summary>
    Task MarkIntentMintedAsync(string operationId, CancellationToken cancellationToken = default);
    Task MarkIntentMintedAsync(string operationId, string? issuedDigest, string? capabilitiesDigest, string? floorDigest, string? grantRef, CancellationToken cancellationToken = default);

    /// <summary>True when the exact token's custody chain verifies:
    /// stored token bytes equal the presented original, digests match,
    /// and predecessor refs resolve. False holds the caller.</summary>
    Task<bool> VerifyIntentCustodyAsync(string operationId, long revision, string token, string expectedDigest, CancellationToken cancellationToken = default);
}

/// <summary>Factory for the host transaction. The sealed runtime adapter
/// supplies the real shared primary; tests supply a disposable runner.
/// The participant itself opens no pool and owns no commit path.</summary>
public interface IStrictLabTransactionFactory
{
    Task<IStrictLabTransaction> BeginAsync(CancellationToken cancellationToken = default);
}

/// <summary>P-256 ES256 signer for the synthetic Bank Intent key.
/// Production implementations hold the private key outside the custody
/// writer; tests inject purpose-scoped synthetic keys.</summary>
public interface IStrictLabIntentSigner : IStrictLabSigner { }

public interface IStrictLabSigner
{
    string Kid { get; }
    /// <summary>Sign the exact compact signing input; returns raw 64-byte
    /// IEEE P1363 signature. Throws when unavailable (hold).</summary>
    byte[] Sign(string signingInputAscii);
}
