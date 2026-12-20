using System.IO;
using System.Text;

namespace NETFORGE;

/// <summary>Small local log file (%LOCALAPPDATA%\NETFORGE\Logs\netforge.log). Never throws.</summary>
public static class AppLog
{
    private static readonly object Sync = new();

    /// <summary>Set by unit tests so they never write to the real log.</summary>
    internal static string? LogDirOverride;

    public static string LogDir => LogDirOverride ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NETFORGE", "Logs");

    public static string LogFile => Path.Combine(LogDir, "netforge.log");

    public static void Write(string level, string message)
    {
        try
        {
            string text = (message ?? "").Replace("\r", "").Replace("\n", " | ");
            if (text.Length > 800) text = text.Substring(0, 800) + " ...";
            lock (Sync)
            {
                Directory.CreateDirectory(LogDir);
                var fi = new FileInfo(LogFile);
                if (fi.Exists && fi.Length > 1_000_000)
                {
                    string old = LogFile + ".old";
                    if (File.Exists(old)) File.Delete(old);
                    File.Move(LogFile, old);
                }
                File.AppendAllText(LogFile,
                    $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{level}] {text}{Environment.NewLine}", Encoding.UTF8);
            }
        }
        catch { /* logging must never crash the app */ }
    }

    public static void Info(string message) => Write("INFO", message);
    public static void Error(string message) => Write("ERROR", message);
}
