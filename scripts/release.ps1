<#
.SYNOPSIS
  Builds, packages and publishes a SensorBridge release from this PC (same result as the GitHub Actions workflow).

.EXAMPLE
  ./scripts/release.ps1 -Version 2.0.1
  ./scripts/release.ps1 -Version 2.1.0-beta.1 -Prerelease

  Needs the .NET 10 SDK, the Velopack CLI (dotnet tool install -g vpk), Inno Setup 6 (winget install JRSoftware.InnoSetup)
  and the GitHub CLI (gh auth login).
  Commit and push first: the release is created from the current main branch.
#>
param(
    [Parameter(Mandatory)][string]$Version,
    [switch]$Prerelease
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
Set-Location $root

# Native tools report failure through exit codes; their stderr output is not an error by itself.
function Run([string]$exe, [string[]]$arguments) {
    $ErrorActionPreference = 'Continue'
    & $exe @arguments
    if ($LASTEXITCODE -ne 0) { throw "$exe $($arguments -join ' ') failed with exit code $LASTEXITCODE" }
}

if (git status --porcelain) { throw 'Commit or stash your changes first.' }

Run dotnet @('test', 'SensorBridge.slnx', '-c', 'Release')

Remove-Item publish, releases -Recurse -Force -ErrorAction SilentlyContinue
Run dotnet @('publish', 'src/SensorBridge.App', '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true', '-o', 'publish', "-p:Version=$Version")

# The previous release's package lets Velopack build a small delta update.
New-Item -ItemType Directory releases | Out-Null
$ErrorActionPreference = 'Continue'
& gh release download --pattern '*-full.nupkg' --pattern 'releases.win.json' --pattern 'assets.win.json' --pattern 'RELEASES' --dir releases 2>$null
if ($LASTEXITCODE -ne 0) { Write-Host 'No previous release found; building a full package only.' }
$ErrorActionPreference = 'Stop'

Run vpk @('pack', '--packId', 'SensorBridge', '--packVersion', $Version, '--packDir', 'publish', '--mainExe', 'SensorBridge.exe',
    '--packTitle', 'SensorBridge', '--packAuthors', 'Nalin Mahi', '--icon', 'assets/icon.ico', '--outputDir', 'releases')

# The installer wizard (install folder, Start with Windows, PawnIO) around Velopack's Setup.exe.
& "$root/installer/build-installer.ps1" -Version $Version -ReleasesDir releases

# Upload only this version's files (plus the updated feed files).
$files = Get-ChildItem releases -File | Where-Object {
    $_.Name -like "*$Version*" -or $_.Name -in @('RELEASES', 'releases.win.json', 'assets.win.json', 'SensorBridge-Setup.exe', 'SensorBridge-win-Setup.exe', 'SensorBridge-win-Portable.zip')
}
$ghArgs = @('release', 'create', "v$Version") + $files.FullName + @('--title', "SensorBridge $Version", '--target', 'main', '--generate-notes')
if ($Prerelease) { $ghArgs += '--prerelease' }
Run gh $ghArgs
Write-Host "Published v$Version"
