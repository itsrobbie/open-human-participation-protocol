namespace OHPP.Protocol.Models;

public sealed record EvidenceId
{
    public EvidenceId(string id, int version)
    {
        ArgumentNullException.ThrowIfNull(id);
        ValidateId(id, nameof(id));
        if (version <= 0)
            throw new ArgumentOutOfRangeException(nameof(version), version, "Version must be positive.");

        Id = id;
        Version = version;
    }

    public string Id { get; }

    public int Version { get; }

    internal static void ValidateId(string id, string paramName)
    {
        if (id.Length is 0 or > 128)
            throw new ArgumentException("Evidence ID must be 1 to 128 characters.", paramName);

        if (id[0] is < 'a' or > 'z')
            throw new ArgumentException("Evidence ID must match [a-z][a-z0-9.-]*.", paramName);

        for (var i = 1; i < id.Length; i++)
        {
            var c = id[i];
            if (c is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '.' or '-'))
                throw new ArgumentException("Evidence ID must match [a-z][a-z0-9.-]*.", paramName);
        }
    }
}

public sealed record EvidenceMethodDescriptor
{
    public EvidenceMethodDescriptor(EvidenceId profile, EvidenceId method)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(method);

        Profile = profile;
        Method = method;
    }

    public EvidenceId Profile { get; }

    public EvidenceId Method { get; }
}

public sealed class EvidenceRequirement
{
    private const int MaxEntries = 64;

    public EvidenceRequirement(
        EvidenceId policy,
        EvidenceId profile,
        IReadOnlyList<EvidenceId> allowedMethods,
        IReadOnlyList<string> requiredClaims)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(allowedMethods);
        ArgumentNullException.ThrowIfNull(requiredClaims);

        var methodCount = allowedMethods.Count;
        var claimCount = requiredClaims.Count;
        if (methodCount is 0 or > MaxEntries)
            throw new ArgumentException("AllowedMethods must contain 1 to 64 entries.", nameof(allowedMethods));
        if (claimCount is 0 or > MaxEntries)
            throw new ArgumentException("RequiredClaims must contain 1 to 64 entries.", nameof(requiredClaims));

        var methods = new EvidenceId[methodCount];
        var seenMethods = new HashSet<EvidenceId>();
        for (var i = 0; i < methodCount; i++)
        {
            var method = allowedMethods[i];
            if (method is null)
                throw new ArgumentException("AllowedMethods must not contain null entries.", nameof(allowedMethods));
            if (!seenMethods.Add(method))
                throw new ArgumentException("AllowedMethods must not contain duplicates.", nameof(allowedMethods));
            methods[i] = method;
        }

        var claims = new string[claimCount];
        var seenClaims = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < claimCount; i++)
        {
            var claim = requiredClaims[i];
            if (claim is null)
                throw new ArgumentException("RequiredClaims must not contain null entries.", nameof(requiredClaims));
            EvidenceId.ValidateId(claim, nameof(requiredClaims));
            if (!seenClaims.Add(claim))
                throw new ArgumentException("RequiredClaims must not contain duplicates.", nameof(requiredClaims));
            claims[i] = claim;
        }

        Policy = policy;
        Profile = profile;
        AllowedMethods = Array.AsReadOnly(methods);
        RequiredClaims = Array.AsReadOnly(claims);
    }

    public EvidenceId Policy { get; }

    public EvidenceId Profile { get; }

    public IReadOnlyList<EvidenceId> AllowedMethods { get; }

    public IReadOnlyList<string> RequiredClaims { get; }
}

public sealed record VerifiedEvidenceClaim
{
    private const int MaxFieldLength = 256;

    public VerifiedEvidenceClaim(string id, string source, string limits)
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(limits);

        EvidenceId.ValidateId(id, nameof(id));
        ValidateField(source, nameof(source));
        ValidateField(limits, nameof(limits));

        Id = id;
        Source = source;
        Limits = limits;
    }

    public string Id { get; }

    public string Source { get; }

    public string Limits { get; }

    private static void ValidateField(string value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaxFieldLength)
            throw new ArgumentException("Field must be nonempty and at most 256 characters.", paramName);
    }
}
