namespace OHPP.Protocol;

public enum RequestType
{
    Select,
    Multiselect,
    Text,
    Number,
    Date,
    DateTime,
    Signature
}

public enum RequestStatus
{
    Pending,
    Resolved,
    Expired,
    Cancelled
}

public enum ResolutionMethod
{
    Direct,
    AutoApproved,
    Delegated,

    /// <summary>
    /// Historical wire spelling <c>autoApproved</c> emitted by earlier .NET
    /// SDK versions. Kept distinct from <see cref="AutoApproved"/> (wire
    /// <c>auto-approved</c>) so a payload signed with the historical spelling
    /// re-serialises to its original signed bytes and can still verify --
    /// it is never rewritten or mapped onto the canonical value. Appended
    /// after the existing values to preserve their ordinals.
    /// </summary>
    LegacyAutoApproved
}

public enum SignatureAlgorithm
{
    ES256,
    EdDSA
}
