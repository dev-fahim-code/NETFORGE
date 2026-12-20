using System.IO;
using System.IO.Compression;
using System.Text;

namespace NETFORGE;

public sealed record ExportResult(int Files, long Bytes);

/// <summary>
/// Packs the restore points (%LOCALAPPDATA%\NETFORGE\Backups) and settings.json into one zip, so they survive an
/// uninstall or a move to another PC. Used by Settings and by the uninstall window.
/// </summary>
public static class BackupExporter
{
    /// <summary>
    /// Only regular files with exactly the names NETFORGE gives its backups. A link or an unrelated file that happens to
    /// sit in the folder is never read into the zip (a link could point at any file the user can read).
    /// </summary>
    private static IEnumerable<FileInfo> BackupFilesToExport() =>
        Directory.Exists(NetOps.BackupDir)
            ? new DirectoryInfo(NetOps.BackupDir).GetFiles("NETFORGE_*")
                .Where(f => BackupFiles.AnyBackupNameRx.IsMatch(f.Name) && BackupFiles.IsRegularFile(f))
            : Enumerable.Empty<FileInfo>();

    private static FileInfo? SettingsFileToExport()
    {
        var f = new FileInfo(AppInfo.SettingsFile);
        return f.Exists && BackupFiles.IsRegularFile(f) ? f : null;
    }

    public static string SuggestedName() => $"NETFORGE_export_{DateTime.Now:yyyyMMdd_HHmmss}.zip";

    /// <summary>How many restore point files and how many bytes there are right now.</summary>
    public static ExportResult Count()
    {
        int files = 0;
        long bytes = 0;
        try
        {
            if (Directory.Exists(NetOps.BackupDir))
                foreach (var f in BackupFilesToExport()) { files++; bytes += f.Length; }
            if (SettingsFileToExport() is { } sf) { files++; bytes += sf.Length; }
        }
        catch (Exception ex) { AppLog.Error("Count backups: " + ex.Message); }
        return new ExportResult(files, bytes);
    }

    /// <summary>Writes the zip. The file is written under a temporary name and renamed at the end, so a failed export never leaves a broken zip.</summary>
    public static ExportResult Export(string zipPath)
    {
        string temp = zipPath + ".tmp";
        int files = 0;
        long bytes = 0;
        try
        {
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write))
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                if (Directory.Exists(NetOps.BackupDir))
                {
                    foreach (var f in BackupFilesToExport())
                    {
                        zip.CreateEntryFromFile(f.FullName, "Backups/" + f.Name, CompressionLevel.Optimal);
                        files++;
                        bytes += f.Length;
                    }
                }
                if (SettingsFileToExport() is { } settings)
                {
                    zip.CreateEntryFromFile(settings.FullName, "settings.json", CompressionLevel.Optimal);
                    files++;
                    bytes += settings.Length;
                }

                var readme = zip.CreateEntry("README.txt");
                using (var writer = new StreamWriter(readme.Open(), new UTF8Encoding(false)))
                {
                    writer.Write(
                        $"NETFORGE export, made {DateTime.Now:yyyy-MM-dd HH:mm} by NETFORGE {AppInfo.Version}\r\n\r\n" +
                        "Backups\\       Network restore points: NETFORGE_netsh_*.txt (network configuration) and\r\n" +
                        "               NETFORGE_adapter_properties_*.csv (adapter driver settings).\r\n" +
                        "settings.json  Your saved NETFORGE options.\r\n\r\n" +
                        "To use a restore point again: unzip, open NETFORGE > Backup & Restore > \"Restore backup file...\"\r\n" +
                        "and pick the NETFORGE_netsh_*.txt file. Keep the matching .csv next to it. NETFORGE checks the file\r\n" +
                        "before it restores anything. On another PC, or for a file from an older NETFORGE, it cannot\r\n" +
                        "confirm that it made the file, so it shows a warning first.\r\n" +
                        "To bring the options back: close NETFORGE, then copy settings.json to %LOCALAPPDATA%\\NETFORGE\\.\r\n");
                }
            }
            File.Move(temp, zipPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            throw;
        }
        return new ExportResult(files, bytes);
    }

    public static string FormatSize(long bytes) =>
        bytes < 1024 ? bytes + " bytes"
        : bytes < 1024 * 1024 ? $"{bytes / 1024.0:0.#} KB"
        : $"{bytes / 1024.0 / 1024.0:0.#} MB";
}
