using System.IO;

namespace NETFORGE;

/// <summary>Decides whether NETFORGE may relaunch ITSELF with administrator rights.</summary>
public static class ElevationPolicy
{
    /// <summary>
    /// True only when the program file sits under one of the given roots (Program Files, Windows), whose default
    /// permissions stop ordinary users from replacing files. NETFORGE normally lives in a per-user folder that any
    /// program running as that user can write to; elevating an exe from there would run whatever replaced it as
    /// administrator after one UAC click, so "Restart as administrator" is not offered for such a copy.
    /// </summary>
    public static bool IsProtectedLocation(string? exePath, IEnumerable<string?> protectedRoots)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return false;
        string full;
        try { full = Path.GetFullPath(exePath); } catch { return false; }

        foreach (var root in protectedRoots)
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            string r;
            try { r = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
            catch { continue; }
            if (r.Length < 4) continue; // never treat a drive root as "protected"
            if (full.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
}
