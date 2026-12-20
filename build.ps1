$ErrorActionPreference = "Stop"
$project = Join-Path $PSScriptRoot "NetForge\NETFORGE.csproj"
$out = Join-Path $PSScriptRoot "dist"
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw ".NET 10 SDK not found. Install it from https://dotnet.microsoft.com/download/dotnet/10.0"
}
# A running NETFORGE.exe locks dist\NETFORGE.exe and breaks the build, so close it first.
$running = Get-Process -Name NETFORGE -ErrorAction SilentlyContinue
if ($running) {
    Write-Host "Closing the running NETFORGE so it can be rebuilt..." -ForegroundColor Yellow
    $running | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 1
    if (Get-Process -Name NETFORGE -ErrorAction SilentlyContinue) {
        # A copy started with 'Run as administrator' cannot be closed from a normal PowerShell window.
        Write-Warning "NETFORGE is still running (if it was started as administrator, close it yourself or run this from an administrator PowerShell). Building into a new folder meanwhile."
    }
}

# Clean old output. Retry because OneDrive/antivirus can briefly lock a just-deleted folder.
# dotnet publish creates the output folder itself, so we do not create it here.
for ($i = 0; $i -lt 5 -and (Test-Path -LiteralPath $out); $i++) {
    try { Remove-Item -LiteralPath $out -Recurse -Force -ErrorAction Stop }
    catch { Start-Sleep -Milliseconds 500 }
}
if (Test-Path -LiteralPath $out) {
    # Something (an administrator copy of NETFORGE, antivirus, Explorer preview...) still holds files in dist.
    # Don't fight it: build into a fresh folder instead.
    $out = Join-Path $PSScriptRoot ("dist_" + (Get-Date -Format "yyyyMMdd_HHmmss"))
    Write-Warning "The 'dist' folder is locked by another program, so building into '$out' instead."
}
dotnet publish $project -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true -p:DebugType=none -o $out
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed (exit code $LASTEXITCODE)." }
Write-Host "`nBuild complete: $out\NETFORGE.exe" -ForegroundColor Green
