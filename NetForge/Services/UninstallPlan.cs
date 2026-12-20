using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace NETFORGE;

/// <summary>Everything the clean uninstall removes. Folders are deleted with their content, Files one by one.</summary>
public sealed record UninstallPlan(IReadOnlyList<string> Folders, IReadOnlyList<string> Files, string TempDir)
{
    /// <summary>
    /// Folders that exist only to hold NETFORGE's own folder (Programs, .net). If one of these has been replaced by a
    /// junction or symbolic link, the folder inside it is somewhere else and is not deleted.
    /// </summary>
    public IReadOnlyList<string> LinkFreeParents { get; init; } = Array.Empty<string>();
}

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

        return new UninstallPlan(folders.Select(Path.GetFullPath).ToList(), files, tempDir)
        {
            LinkFreeParents = new[]
            {
                Path.GetFullPath(Path.Combine(localAppData, "Programs")),
                Path.GetFullPath(Path.Combine(tempDir, ".net")),
            }
        };
    }

    private static readonly Regex DriveRootRx = new(@"^[A-Za-z]:[\\/]", RegexOptions.Compiled);

    private static string Leaf(string path) =>
        path.TrimEnd('\\', '/').Split('\\', '/').LastOrDefault() ?? "";

    /// <summary>
    /// A folder may only be deleted when it is a local, rooted path whose last part is exactly "NETFORGE". Drive
    /// roots, network paths and any other folder name fail, so a wrong plan can never point the deletion elsewhere.
    /// </summary>
    public static bool IsSafeFolderTarget(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Any(char.IsControl)) return false;
        if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal)) return false;
        if (!Path.IsPathRooted(path) && !DriveRootRx.IsMatch(path)) return false;
        return string.Equals(Leaf(path), "NETFORGE", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A file may only be deleted when it is a NETFORGE.lnk shortcut or a NETFORGE*.exe program file.</summary>
    public static bool IsSafeFileTarget(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Any(char.IsControl)) return false;
        if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal)) return false;
        if (!Path.IsPathRooted(path) && !DriveRootRx.IsMatch(path)) return false;
        string name = Leaf(path);
        return string.Equals(name, "NETFORGE.lnk", StringComparison.OrdinalIgnoreCase) || IsNetforgeExe(name);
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
    /// PowerShell helpers shared (as identical text) with uninstall.ps1; a unit test keeps the two copies in sync.
    /// Windows PowerShell 5.1's Remove-Item -Recurse can follow a junction or directory symlink found inside the tree and
    /// delete what it points to. These helpers never do: a link is removed as a link (RemoveDirectory/DeleteFile act on
    /// the link itself) and is never entered, so its target is left alone.
    /// </summary>
    public const string SafeDeleteFunctions = @"function Test-NfExists([string]$p) { try { [void][IO.File]::GetAttributes($p); return $true } catch { return $false } }
function Test-NfLink([string]$p) {
  try { $i = Get-Item -LiteralPath $p -Force -ErrorAction Stop } catch { return $false }
  return ((($i.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) -and (-not [string]::IsNullOrEmpty([string]$i.LinkType)))
}
function Remove-NfTree([string]$p) {
  try { $a = [IO.File]::GetAttributes($p) } catch { return }
  $link = (($a -band [IO.FileAttributes]::ReparsePoint) -ne 0)
  $dir = (($a -band [IO.FileAttributes]::Directory) -ne 0)
  if ($dir -and -not $link) { foreach ($c in @([IO.Directory]::GetFileSystemEntries($p))) { Remove-NfTree $c } }
  try {
    if ((-not $link) -and (($a -band [IO.FileAttributes]::ReadOnly) -ne 0)) { [IO.File]::SetAttributes($p, [IO.FileAttributes]::Normal) }
    if ($dir) { [IO.Directory]::Delete($p, $false) } else { [IO.File]::Delete($p) }
  } catch { }
}";

    /// <summary>
    /// The cleanup script. It waits until the NETFORGE process (matched by id AND start time, so a reused id is not
    /// mistaken for it) has exited, then deletes everything in the plan, retrying for up to 15 seconds because
    /// Windows can hold a file for a moment after a program exits. If NETFORGE is somehow still running after
    /// 60 seconds it deletes nothing. Every target is checked first (see <see cref="IsSafeFolderTarget"/>) and links
    /// are never followed (see <see cref="SafeDeleteFunctions"/>).
    /// </summary>
    public static string BuildScript(UninstallPlan plan, int processId, long startTicksUtc)
    {
        foreach (var f in plan.Folders)
            if (!IsSafeFolderTarget(f)) throw new InvalidOperationException("Refusing to delete a folder that is not a NETFORGE folder: " + f);
        foreach (var f in plan.Files)
            if (!IsSafeFileTarget(f)) throw new InvalidOperationException("Refusing to delete a file that is not a NETFORGE file: " + f);

        var sb = new StringBuilder();
        sb.AppendLine("$ErrorActionPreference = 'SilentlyContinue'");
        sb.AppendLine("$appPid = " + processId);
        sb.AppendLine("$appTicks = " + startTicksUtc);
        sb.AppendLine(SafeDeleteFunctions);
        sb.AppendLine("function Alive { try { $x = Get-Process -Id $appPid; return ($null -ne $x -and $x.StartTime.ToUniversalTime().Ticks -eq $appTicks) } catch { return $false } }");
        sb.AppendLine("$deadline = (Get-Date).AddSeconds(60)");
        sb.AppendLine("while ((Alive) -and ((Get-Date) -lt $deadline)) { Start-Sleep -Milliseconds 300 }");
        sb.AppendLine("if (Alive) { exit 1 }");
        sb.AppendLine("Start-Sleep -Milliseconds 700");
        sb.AppendLine("$linkFreeParents = @(" + PsArray(plan.LinkFreeParents) + ")");
        sb.AppendLine("$folders = @(" + PsArray(plan.Folders) + ")");
        sb.AppendLine("$files = @(" + PsArray(plan.Files) + ")");
        sb.AppendLine("$tmp = " + Lit(plan.TempDir));
        // A folder whose parent was turned into a link lives somewhere else: leave it alone.
        sb.AppendLine("$folders = @($folders | Where-Object { $parent = [IO.Path]::GetDirectoryName($_); -not (($linkFreeParents -contains $parent) -and (Test-NfLink $parent)) })");
        sb.AppendLine("for ($i = 0; $i -lt 15; $i++) {");
        sb.AppendLine("  foreach ($d in $folders) { Remove-NfTree $d }");
        sb.AppendLine("  foreach ($f in $files) { try { [IO.File]::Delete($f) } catch { } }");
        sb.AppendLine("  try { foreach ($t in @([IO.Directory]::GetFiles($tmp, 'netforge_*'))) { if ([IO.Path]::GetFileName($t) -match '^netforge_[0-9a-f]{32}\\.(ps1|out)$') { try { [IO.File]::Delete($t) } catch { } } } } catch { }");
        sb.AppendLine("  $left = @(($folders + $files) | Where-Object { Test-NfExists $_ })");
        sb.AppendLine("  if ($left.Count -eq 0) { break }");
        sb.AppendLine("  Start-Sleep -Seconds 1");
        sb.AppendLine("}");
        return sb.ToString();
    }
}
