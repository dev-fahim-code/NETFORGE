# Removes NETFORGE (program and shortcuts) for the current user.
# Your backups, log and settings in %LOCALAPPDATA%\NETFORGE are kept unless you run:  .\uninstall.ps1 -RemoveData
param([switch]$RemoveData)
$ErrorActionPreference = 'Continue'

Get-Process -Name NETFORGE -ErrorAction SilentlyContinue | ForEach-Object {
    Write-Warning "NETFORGE is running. Close it first, then run this again."
    exit 1
}

$dest = Join-Path $env:LOCALAPPDATA 'Programs\NETFORGE'
if (Test-Path -LiteralPath $dest) { Remove-Item -LiteralPath $dest -Recurse -Force; Write-Host "Removed $dest" }

foreach ($l in @(
    (Join-Path ([Environment]::GetFolderPath('Programs')) 'NETFORGE.lnk'),
    (Join-Path ([Environment]::GetFolderPath('Desktop')) 'NETFORGE.lnk'))) {
    if (Test-Path -LiteralPath $l) { Remove-Item -LiteralPath $l -Force; Write-Host "Removed $l" }
}

if ($RemoveData) {
    $data = Join-Path $env:LOCALAPPDATA 'NETFORGE'
    if (Test-Path -LiteralPath $data) { Remove-Item -LiteralPath $data -Recurse -Force; Write-Host "Removed $data (backups, log, settings)" }
} else {
    Write-Host "Kept your backups, log and settings in $env:LOCALAPPDATA\NETFORGE (use -RemoveData to delete them)."
}
Write-Host "Done." -ForegroundColor Green
