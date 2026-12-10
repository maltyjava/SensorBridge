<#
.SYNOPSIS
  Builds SensorBridge-Setup.exe, the installer wizard around Velopack's Setup.exe (see SensorBridge.iss).

.EXAMPLE
  ./installer/build-installer.ps1 -Version 2.1.0 -ReleasesDir releases

  Run after "vpk pack": it wraps <ReleasesDir>\SensorBridge-win-Setup.exe and writes <ReleasesDir>\SensorBridge-Setup.exe.
  Needs Inno Setup 6 (winget install JRSoftware.InnoSetup; GitHub's Windows runners have it).
#>
param(
    [Parameter(Mandatory)][string]$Version,
    [string]$ReleasesDir = 'releases'
)
$ErrorActionPreference = 'Stop'

# The PawnIO driver setup bundled into the installer. Keep in step with src/SensorBridge.Core/Platform/HardwareAccess.Windows.cs (which the app uses
# when PawnIO is missing): same version, same SHA-256 (GitHub shows it on the release asset).
$PawnIOVersion = '2.2.0'
$PawnIOSha256 = '1f519a22e47187f70a1379a48ca604981c4fcf694f4e65b734aaa74a9fba3032'

$root = Split-Path $PSScriptRoot -Parent
$releases = if ([IO.Path]::IsPathRooted($ReleasesDir)) { $ReleasesDir } else { Join-Path $root $ReleasesDir }
$releases = (Resolve-Path $releases).Path
$velopackSetup = Join-Path $releases 'SensorBridge-win-Setup.exe'
if (-not (Test-Path $velopackSetup)) { throw "$velopackSetup not found; run vpk pack first." }

$iscc = @(
    (Get-Command iscc -ErrorAction SilentlyContinue).Source,
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
) | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
if (-not $iscc) { throw 'Inno Setup 6 not found. Install it with: winget install JRSoftware.InnoSetup' }

$work = Join-Path ([IO.Path]::GetTempPath()) "SensorBridge-installer-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory $work | Out-Null
try {
    $pawnio = Join-Path $work 'PawnIO_setup.exe'
    Invoke-WebRequest "https://github.com/namazso/PawnIO.Setup/releases/download/$PawnIOVersion/PawnIO_setup.exe" -OutFile $pawnio -UseBasicParsing
    $hash = (Get-FileHash $pawnio -Algorithm SHA256).Hash
    if ($hash -ne $PawnIOSha256) { throw "PawnIO_setup.exe SHA-256 is $hash, expected $PawnIOSha256" }

    & $iscc /Q "/DAppVersion=$Version" "/DVelopackSetup=$velopackSetup" "/DPawnIOSetup=$pawnio" "/O$releases" (Join-Path $PSScriptRoot 'SensorBridge.iss')
    if ($LASTEXITCODE -ne 0) { throw "ISCC failed with exit code $LASTEXITCODE" }
    Write-Host "Built $(Join-Path $releases 'SensorBridge-Setup.exe')"
}
finally {
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
}
