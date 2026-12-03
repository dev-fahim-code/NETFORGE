# Installs the built NETFORGE.exe for the current user: copies it to
# %LOCALAPPDATA%\Programs\NETFORGE and adds Start menu + Desktop shortcuts.
# No administrator rights needed. Run .\build.ps1 first.
$ErrorActionPreference = 'Stop'

$src = Join-Path $PSScriptRoot 'dist\NETFORGE.exe'
if (-not (Test-Path -LiteralPath $src)) { throw "dist\NETFORGE.exe not found. Run .\build.ps1 first." }

$dest = Join-Path $env:LOCALAPPDATA 'Programs\NETFORGE'
New-Item -ItemType Directory -Force -Path $dest | Out-Null
$exe = Join-Path $dest 'NETFORGE.exe'
Copy-Item -LiteralPath $src -Destination $exe -Force
Write-Host "Installed: $exe" -ForegroundColor Green

$shell = New-Object -ComObject WScript.Shell
$links = @(
    (Join-Path ([Environment]::GetFolderPath('Programs')) 'NETFORGE.lnk'),
    (Join-Path ([Environment]::GetFolderPath('Desktop')) 'NETFORGE.lnk')
)
foreach ($l in $links) {
    try {
        $s = $shell.CreateShortcut($l)
        $s.TargetPath = $exe
        $s.WorkingDirectory = $dest
        $s.IconLocation = $exe
        $s.Description = 'NETFORGE network control center'
        $s.Save()
        Write-Host "Shortcut: $l"
    }
    catch {
        Write-Warning "Could not create shortcut $l ($($_.Exception.Message)). You can still run $exe directly."
    }
}
Write-Host "`nDone. Search for NETFORGE in the Start menu." -ForegroundColor Green
