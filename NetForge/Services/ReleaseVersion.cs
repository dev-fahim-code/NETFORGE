namespace NETFORGE;

/// <summary>Reads release tags such as "v1.4.0" and compares them with the running version. Pure code, unit tested.</summary>
public static class ReleaseVersion
{
    /// <summary>
    /// "v1.4.0", "1.4", "1.4.0-beta.1" and "V2.0.1+build5" all give a version (major.minor.build).
    /// Anything that is not a dotted number returns false.
    /// </summary>
    public static bool TryParse(string? text, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(text)) return false;

        string s = text.Trim();
        if (s.Length > 0 && (s[0] == 'v' || s[0] == 'V')) s = s[1..];
        int cut = s.IndexOfAny(new[] { '-', '+', ' ' });   // drop a pre-release or build suffix
        if (cut >= 0) s = s[..cut];

        if (!Version.TryParse(s, out Version? parsed) || parsed is null) return false;
        version = new Version(parsed.Major, parsed.Minor, Math.Max(0, parsed.Build));
        return true;
    }

    /// <summary>
    /// True when the latest tag is a higher version than the current one, false when it is the same or lower.
    /// Null when either text is not a version number.
    /// </summary>
    public static bool? IsNewer(string? latestTag, string? currentVersion)
    {
        if (!TryParse(latestTag, out Version latest) || !TryParse(currentVersion, out Version current)) return null;
        return latest.CompareTo(current) > 0;
    }
}
