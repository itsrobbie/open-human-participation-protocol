namespace OHPP.Presentation.Api.Strict;

/// <summary>
/// DEV2 startup+isolation options. Default-off: unless Features:StrictLabResolver
/// is true AND the complete strict listener identity below validates
/// (loopback bind, TLS cert+key present, admitted DNS origin), Program
/// registers NO strict listener and the strict dispatcher is inert
/// (empty refusals only, ahead of base middleware, never falling through).
/// No Offer/Open/pending state exists in this sub-slice.
/// </summary>
public sealed class StrictLabOptions
{
    public const string SectionName = "Features";

    /// <summary>Master switch (default false).</summary>
    public bool StrictLabResolver { get; set; }

    /// <summary>Loopback bind port for the dedicated listener (0 = test-assigned ephemeral via Kestrel Options).</summary>
    public int StrictListenPort { get; set; }

    /// <summary>Admitted logical DNS origin name (A-label, implicit 443).</summary>
    public string StrictOrigin { get; set; } = "";

    /// <summary>PEM cert chain + key (ephemeral test material in tests).</summary>
    public string StrictTlsCertPath { get; set; } = "";
    public string StrictTlsKeyPath { get; set; } = "";
}

public static class StrictLabAdmission
{
    /// <summary>Stable refusal codes for strict dispatcher isolation.</summary>
    public static class Code { public const string E01 = "E01"; }

    public static bool IsAdmittedOrigin(string? origin)
    {
        if (string.IsNullOrEmpty(origin)) return false;
        if (origin.EndsWith(".", StringComparison.Ordinal)) return false;
        if (origin.Contains(":") || origin.Contains("/") || origin.Contains("\\")
            || origin.Contains("@") || origin.Contains("%") || origin.Contains("?")
            || origin.Contains("#") || origin.Contains(" ")) return false;
        // ASCII lowercase DNS labels [a-z0-9-], no leading/trailing hyphen per label.
        foreach (var label in origin.Split("."))
        {
            if (label.Length is 0 or > 63) return false;
            if (label[0] == '-' || label[^1] == '-') return false;
            foreach (var c in label)
                if (!(c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-')) return false;
        }
        return true;
    }

    public static bool IsConfigured(StrictLabOptions o)
        => o.StrictLabResolver
           && o.StrictListenPort is >= 1 and <= 65535
           && IsAdmittedOrigin(o.StrictOrigin)
           && !string.IsNullOrWhiteSpace(o.StrictTlsCertPath)
           && !string.IsNullOrWhiteSpace(o.StrictTlsKeyPath)
           && File.Exists(o.StrictTlsCertPath) && File.Exists(o.StrictTlsKeyPath);
}
