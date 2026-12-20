using System.Runtime.Versioning;
using Microsoft.Win32;

namespace NETFORGE;

/// <summary>
/// Reads the fingerprints the elevated backup step records in HKLM\SOFTWARE\NETFORGE\Backups. Ordinary
/// users can read that key but cannot write it, so a backup file that was edited, replaced or planted later
/// no longer matches (or has no entry) and is not treated as one NETFORGE made on this PC.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class RegistryBackupLedger : IBackupLedger
{
    public const string KeyPath = @"SOFTWARE\NETFORGE\Backups";

    public string? GetFingerprint(string fileName)
    {
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = hklm.OpenSubKey(KeyPath, writable: false);
            return key?.GetValue(fileName) as string;
        }
        catch { return null; }
    }
}
