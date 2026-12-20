using System.Diagnostics;
using System.Text;
using NETFORGE;

namespace NetForge.Tests;

/// <summary>A throw-away folder under the system temp folder; the test log is redirected there too.</summary>
public sealed class TempFolder : IDisposable
{
    public string Path { get; }

    public TempFolder()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nf_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
        AppLog.LogDirOverride = System.IO.Path.Combine(Path, "_log");   // refusals are logged; never touch the real log
    }

    public string Sub(params string[] parts) => System.IO.Path.Combine(new[] { Path }.Concat(parts).ToArray());

    public void Dispose()
    {
        AppLog.LogDirOverride = null;
        try { DeleteTree(Path); } catch { }
    }

    /// <summary>Deletes without following links (test cleanup must never touch a link target either).</summary>
    private static void DeleteTree(string p)
    {
        var info = new FileInfo(p);
        bool isLink = (info.Attributes & FileAttributes.ReparsePoint) != 0;
        if (Directory.Exists(p) && !isLink)
            foreach (var c in Directory.GetFileSystemEntries(p)) DeleteTree(c);
        try
        {
            if (Directory.Exists(p)) Directory.Delete(p, false);
            else File.Delete(p);
        }
        catch { }
    }
}

/// <summary>An in-memory stand-in for the HKLM ledger.</summary>
public sealed class FakeLedger : IBackupLedger
{
    public Dictionary<string, string> Entries { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string? GetFingerprint(string fileName) => Entries.TryGetValue(fileName, out var v) ? v : null;
    public void Record(string path) => Entries[System.IO.Path.GetFileName(path)] = BackupFiles.Fingerprint(File.ReadAllBytes(path));
}

/// <summary>Finds a PowerShell to run generated scripts with: Windows PowerShell 5.1 on Windows, otherwise pwsh (or NETFORGE_TEST_PWSH).</summary>
public static class TestPowerShell
{
    public static string? Find()
    {
        if (OperatingSystem.IsWindows())
        {
            string ps = System.IO.Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            return File.Exists(ps) ? ps : null;
        }
        string? fromEnv = Environment.GetEnvironmentVariable("NETFORGE_TEST_PWSH");
        if (!string.IsNullOrEmpty(fromEnv) && File.Exists(fromEnv)) return fromEnv;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(System.IO.Path.PathSeparator))
        {
            string c = System.IO.Path.Combine(dir, "pwsh");
            if (File.Exists(c)) return c;
        }
        return null;
    }

    public static (int ExitCode, string Output) Run(string exe, string arguments, int timeoutMs = 120_000)
    {
        var psi = new ProcessStartInfo(exe, arguments)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        using var p = Process.Start(psi)!;
        var so = p.StandardOutput.ReadToEndAsync();
        var se = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(timeoutMs)) { try { p.Kill(true); } catch { } throw new TimeoutException("PowerShell timed out."); }
        Task.WaitAll(so, se);
        return (p.ExitCode, so.Result + se.Result);
    }

    public static (int ExitCode, string Output) RunScript(string exe, string script)
    {
        string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        return Run(exe, "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + encoded);
    }

    /// <summary>Make a directory link: a junction on Windows (no privilege needed), a symbolic link elsewhere. False if impossible here.</summary>
    public static bool TryCreateDirectoryLink(string linkPath, string target)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linkPath}\" \"{target}\"")
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                using var p = Process.Start(psi)!;
                p.StandardOutput.ReadToEnd(); p.StandardError.ReadToEnd();
                p.WaitForExit();
                return p.ExitCode == 0 && Directory.Exists(linkPath);
            }
            Directory.CreateSymbolicLink(linkPath, target);
            return Directory.Exists(linkPath);
        }
        catch { return false; }
    }

    public static bool TryCreateFileLink(string linkPath, string target)
    {
        try { File.CreateSymbolicLink(linkPath, target); return File.Exists(linkPath); }
        catch { return false; }
    }
}
