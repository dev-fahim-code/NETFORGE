# Removes NETFORGE (program and shortcuts) for the current user.
# Your backups, log and settings in %LOCALAPPDATA%\NETFORGE are kept unless you run:  .\uninstall.ps1 -RemoveData
param([switch]$RemoveData)
$ErrorActionPreference = 'Continue'

Get-Process -Name NETFORGE -ErrorAction SilentlyContinue | ForEach-Object {
    Write-Warning "NETFORGE is running. Close it first, then run this again."
    exit 1
}

# --- begin shared delete helpers (identical to UninstallPlanner.SafeDeleteFunctions in the app) ---
function Test-NfExists([string]$p) { try { [void][IO.File]::GetAttributes($p); return $true } catch { return $false } }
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
}
# --- end shared delete helpers ---
# A plain recursive delete in Windows PowerShell 5.1 can follow a junction or symbolic link inside a folder and delete what
# it points to. Everything below uses these helpers instead: a link is removed as a link and never entered.

$dest = Join-Path $env:LOCALAPPDATA 'Programs\NETFORGE'
if ((Split-Path -Leaf $dest) -ne 'NETFORGE') { throw "Unexpected install folder: $dest" }
if (Test-NfLink (Split-Path -Parent $dest)) {
    Write-Warning "$(Split-Path -Parent $dest) is a link, so $dest is not touched."
} elseif (Test-NfExists $dest) {
    Remove-NfTree $dest
    if (Test-NfExists $dest) { Write-Warning "Could not remove everything in $dest. Close programs that use it and run this again." }
    else { Write-Host "Removed $dest" }
}

foreach ($l in @(
    (Join-Path ([Environment]::GetFolderPath('Programs')) 'NETFORGE.lnk'),
    (Join-Path ([Environment]::GetFolderPath('Desktop')) 'NETFORGE.lnk'))) {
    if (Test-NfExists $l) {
        try { [IO.File]::Delete($l); Write-Host "Removed $l" } catch { Write-Warning "Could not remove ${l}: $($_.Exception.Message)" }
    }
}

if ($RemoveData) {
    $data = Join-Path $env:LOCALAPPDATA 'NETFORGE'
    if ((Split-Path -Leaf $data) -ne 'NETFORGE') { throw "Unexpected data folder: $data" }
    if (Test-NfExists $data) {
        Remove-NfTree $data
        if (Test-NfExists $data) { Write-Warning "Could not remove everything in $data." }
        else { Write-Host "Removed $data (backups, log, settings)" }
    }
} else {
    Write-Host "Kept your backups, log and settings in $env:LOCALAPPDATA\NETFORGE (use -RemoveData to delete them)."
}
Write-Host "Done." -ForegroundColor Green
