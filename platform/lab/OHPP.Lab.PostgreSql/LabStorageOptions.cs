namespace OHPP.Lab.PostgreSql;

/// <summary>
/// DEV 1 scoped lab storage options (contract section 5, posting disabled).
/// Default-off. Role and admitted target are NOT freely configurable
/// expectations: the role is bound immutably at each host's Program
/// invocation, and the admitted disposable target (loopback host/port +
/// database) is validated from the DSN text BEFORE any pool is opened.
/// Generation readiness requires <see cref="ExpectedCheckpoint"/> to match
/// via clock.checked_reopen under the fence; missing/mismatched stays
/// unavailable. No credential literals live here.
/// </summary>
public sealed class LabStorageOptions
{
    public const string SectionName = "LabStorage";

    public bool Enabled { get; set; }
    public string Database { get; set; } = LabStorageDefaults.DatabaseName;
    public long ExpectedGeneration { get; set; } = LabStorageDefaults.ExpectedGeneration;
    public string? ConnectionString { get; set; }

    /// <summary>Mandatory admitted disposable endpoint port (1..65535, loopback only). Absent/invalid refuses before pool creation.</summary>
    public int? ExpectedPort { get; set; }
    /// <summary>Admitted disposable endpoint host (loopback only).</summary>
    public string ExpectedHost { get; set; } = "127.0.0.1";

    /// <summary>Independently held expected checkpoint (generation readiness).</summary>
    public LabCheckpoint? ExpectedCheckpoint { get; set; }
}

public static class LabStorageDefaults
{
    public const string DatabaseName = "ohpp_lab_fence";
    public const long ExpectedGeneration = 1;
    public const string ResolverRole = "lab_resolver";
    public const string BankRole = "lab_bank";
    public const string ObserverRole = "lab_observer";
}

/// <summary>Stable diagnostic codes (no driver/server text appended).</summary>
public static class LabDiagnostics
{
    public const string Disabled = "disabled";
    public const string NoDataSource = "no-data-source";
    public const string TargetNotAdmitted = "target-not-admitted";
    public const string DatabaseMismatch = "database-mismatch";
    public const string RoleMismatch = "role-mismatch";
    public const string GenerationUnproved = "generation-unproved";
    public const string GenerationMismatch = "generation-mismatch";
    public const string ConnectionFailed = "connection-failed";
    public const string Ready = "ready";
}
