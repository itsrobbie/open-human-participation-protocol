using System.Globalization;

namespace OHPP.Protocol.Validation;

/// <summary>
/// Checks whether a version is within a canonical advertised OHPP 1.x range.
/// </summary>
public static class ProtocolVersionCompatibility
{
    public static bool IsSupported(string? version, string? min, string? max) =>
        TryGetSupportedMinor(version, out var requested)
        && TryGetSupportedMinor(min, out var minimum)
        && TryGetSupportedMinor(max, out var maximum)
        && minimum <= requested
        && requested <= maximum;

    private static bool TryGetSupportedMinor(string? version, out int minor)
    {
        minor = 0;
        // Canonical spelling of the supported major is exactly "1".
        if (version is null || !version.StartsWith("1.", StringComparison.Ordinal))
            return false;

        var text = version.AsSpan(2);
        if (text.IsEmpty || (text.Length > 1 && text[0] == '0'))
            return false;
        foreach (var digit in text)
        {
            if (!char.IsAsciiDigit(digit))
                return false;
        }
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out minor);
    }
}
