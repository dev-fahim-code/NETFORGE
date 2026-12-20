using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace NETFORGE;

/// <summary>How far a backup file can be trusted.</summary>
public enum BackupTrustState
{
    /// <summary>NETFORGE recorded this file's fingerprint when it made the backup and it still matches.</summary>
    Verified,
    /// <summary>No record: made by an older version or another PC. Only restorable after an explicit warning.</summary>
    Unknown,
    /// <summary>A record exists but the file no longer matches it: it was changed. Never restored.</summary>
    Modified
}

/// <summary>Where NETFORGE looks up the fingerprint it recorded for a backup file name.</summary>
public interface IBackupLedger
{
    string? GetFingerprint(string fileName);
}

/// <summary>File-level rules for backup files: names, link/UNC rejection and fingerprints.</summary>
public static class BackupFiles
{
    public static readonly Regex NetshNameRx = new(
        @"^NETFORGE_(?<kind>netsh|prerestore)_(?<stamp>\d{8}_\d{6}(?:_\d{3})?)\.txt\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>Every file name NETFORGE gives its own backups (dump, safety dump, adapter settings).</summary>
    public static readonly Regex AnyBackupNameRx = new(
        @"^NETFORGE_(?:(?:netsh|prerestore)_\d{8}_\d{6}(?:_\d{3})?\.txt|adapter_properties_\d{8}_\d{6}(?:_\d{3})?\.csv)\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static string CsvNameFor(string stamp) => $"NETFORGE_adapter_properties_{stamp}.csv";

    /// <summary>Lower-case hex SHA-256, the same format the elevated backup step writes to the ledger.</summary>
    public static string Fingerprint(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    public static BackupTrustState Evaluate(string fileName, byte[] bytes, IBackupLedger ledger)
    {
        string? recorded;
        try { recorded = ledger.GetFingerprint(fileName); } catch { recorded = null; }
        if (string.IsNullOrWhiteSpace(recorded)) return BackupTrustState.Unknown;
        return string.Equals(recorded.Trim(), Fingerprint(bytes), StringComparison.OrdinalIgnoreCase)
            ? BackupTrustState.Verified
            : BackupTrustState.Modified;
    }

    /// <summary>
    /// Checks a path the user (or the "latest backup" search) gave us and returns its full path. Accepts only a
    /// local, regular file with an exact NETFORGE backup name; anything else is refused with a plain message.
    /// </summary>
    public static string RequireUsableFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Any(char.IsControl))
            throw Refuse("the backup path is empty or contains invalid characters.");
        if (IsNetworkOrDevicePath(path))
            throw Refuse("backups on network shares or device paths are not accepted. Copy the file to this PC first.");

        string full;
        try { full = Path.GetFullPath(path); }
        catch { throw Refuse("the backup path is not valid."); }
        if (IsNetworkOrDevicePath(full))
            throw Refuse("backups on network shares or device paths are not accepted. Copy the file to this PC first.");

        string name = Path.GetFileName(full);
        if (!NetshNameRx.IsMatch(name))
            throw Refuse($"'{name}' is not a NETFORGE backup file name (expected NETFORGE_netsh_YYYYMMDD_HHMMSS_mmm.txt).");

        RequireRegularFile(full);
        return full;
    }

    /// <summary>The file must exist and be a plain file: not a folder, symbolic link or junction.</summary>
    public static void RequireRegularFile(string fullPath)
    {
        var fi = new FileInfo(fullPath);
        if (!fi.Exists) throw new FileNotFoundException("Backup file not found.", fullPath);
        if (!IsRegularFile(fi))
            throw Refuse($"'{fi.Name}' is a link or folder, not a regular file.");
    }

    public static bool IsRegularFile(FileInfo fi)
    {
        try
        {
            if ((fi.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0) return false;
            return fi.LinkTarget == null;
        }
        catch { return false; }
    }

    private static bool IsNetworkOrDevicePath(string p) =>
        p.StartsWith(@"\\", StringComparison.Ordinal) || p.StartsWith("//", StringComparison.Ordinal);

    private static InvalidOperationException Refuse(string why) =>
        new($"Restore cancelled: {why} Nothing was changed.");
}
