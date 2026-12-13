using System.IO;
using System.Text;

namespace NETFORGE;

/// <summary>Everything the clean uninstall removes. Folders are deleted with their content, Files one by one.</summary>
public sealed record UninstallPlan(IReadOnlyList<string> Folders, IReadOnlyList<string> Files, string TempDir);

/// <summary>
/// Decides what the clean uninstall deletes and writes the PowerShell that does it after NETFORGE has exited
/// (a running program cannot delete its own EXE). Pure code, unit tested. Every path is built here from a fixed
/// set of well-known folders and must end in NETFORGE; nothing a user typed ever ends up in the script.
/// </summary>
public static class UninstallPlanner
{
    public static UninstallPlan Build(string? exePath, string localAppData, string startMenuPrograms, string desktop, string tempDir)
    {
        var folders = new List<string>
        {
            Path.Combine(localAppData, "NETFORGE"),                    // settings, backups, logs
            Path.Combine(localAppData, "Programs", "NETFORGE"),        // where install.ps1 puts the program
            Path.Combine(tempDir, ".net", "NETFORGE"),                 // files a single-file EXE unpacks at start
        };
        var files = new List<string>
        {
            Path.Combine(startMenuPrograms, "NETFORGE.lnk"),
            Path.Combine(desktop, "NETFORGE.lnk"),
        };

        // A portable EXE (not in the install folder) is removed on its own. Never "dotnet.exe" when run from source.
        if (IsNetforgeExe(exePath))
        {
            string full = Path.GetFullPath(exePath!);
            string? dir = Path.GetDirectoryName(full);
            bool inside = folders.Any(f => dir != null && SamePath(dir, f));
            if (!inside) files.Add(full);
        }

        return new UninstallPlan(folders.Select(Path.GetFullPath).ToList(), files, tempDir);
    }

    /// <summary>True for "NETFORGE.exe" (or a renamed copy such as "NETFORGE-1.3.0.exe"), false for anything else, for example dotnet.exe.</summary>
    public static bool IsNetforgeExe(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string name = Path.GetFileName(path);
        return name.StartsWith("NETFORGE", StringComparison.OrdinalIgnoreCase) &&
               name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
    }

    public static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    /// <summary>True when <paramref name="path"/> is the folder <paramref name="folder"/> or lies inside it.</summary>
    public static bool IsInside(string path, string folder)
    {
        string p = Path.GetFullPath(path).TrimEnd('\\', '/');
        string f = Path.GetFullPath(folder).TrimEnd('\\', '/');
        return p.Equals(f, StringComparison.OrdinalIgnoreCase) ||
               p.StartsWith(f + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static string Lit(string s)
    {
        var sb = new StringBuilder("'");
        foreach (char c in s)
        {
            sb.Append(c);
            if (c is '\'' or '‘' or '’' or '‚' or '‛') sb.Append(c);   // PowerShell treats curly quotes as quotes too
        }
        return sb.Append('\'').ToString();
    }

    private static string PsArray(IEnumerable<string> items) => string.Join(",", items.Select(Lit));

    /// <summary>
    /// The cleanup script. It waits until the NETFORGE process (matched by id AND start time, so a reused id is not
    /// mistaken for it) has exited, then deletes everything in the plan, retrying for up to 15 seconds because
    /// Windows can hold a file for a moment after a program exits. If NETFORGE is somehow still running after
    /// 60 seconds it deletes nothing.
    /// </summary>
    public static string BuildScript(UninstallPlan plan, int processId, long startTicksUtc)
    {
        var sb = new StringBuilder();
        sb.AppendLine("$ErrorActionPreference = 'SilentlyContinue'");
        sb.AppendLine("$appPid = " + processId);
        sb.AppendLine("$appTicks = " + startTicksUtc);
        sb.AppendLine("function Alive { try { $x = Get-Process -Id $appPid; return ($null -ne $x -and $x.StartTime.ToUniversalTime().Ticks -eq $appTicks) } catch { return $false } }");
        sb.AppendLine("$deadline = (Get-Date).AddSeconds(60)");
        sb.AppendLine("while ((Alive) -and ((Get-Date) -lt $deadline)) { Start-Sleep -Milliseconds 300 }");
        sb.AppendLine("if (Alive) { exit 1 }");
        sb.AppendLine("Start-Sleep -Milliseconds 700");
        sb.AppendLine("$folders = @(" + PsArray(plan.Folders) + ")");
        sb.AppendLine("$files = @(" + PsArray(plan.Files) + ")");
        sb.AppendLine("$tmp = " + Lit(plan.TempDir));
        sb.AppendLine("for ($i = 0; $i -lt 15; $i++) {");
        sb.AppendLine("  foreach ($d in $folders) { if (Test-Path -LiteralPath $d) { Remove-Item -LiteralPath $d -Recurse -Force } }");
        sb.AppendLine("  foreach ($f in $files) { if (Test-Path -LiteralPath $f) { Remove-Item -LiteralPath $f -Force } }");
        sb.AppendLine("  Get-ChildItem -LiteralPath $tmp -Filter 'netforge_*' -File | Remove-Item -Force");
        sb.AppendLine("  $left = @(($folders + $files) | Where-Object { Test-Path -LiteralPath $_ })");
        sb.AppendLine("  if ($left.Count -eq 0) { break }");
        sb.AppendLine("  Start-Sleep -Seconds 1");
        sb.AppendLine("}");
        return sb.ToString();
    }
}
