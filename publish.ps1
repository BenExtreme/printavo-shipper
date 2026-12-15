<#
.SYNOPSIS
    Builds Printavo Shipper into a single, self-contained .exe that can be
    copied to any Windows 11 PC and run directly — no .NET install required
    on the target machine.

    The version comes from <Version> in PrintavoShipper.App.csproj. Raise it
    before every release, and tag the GitHub release with exactly that version
    ("v1.2.0" for 1.2.0) — installed copies compare the two to find updates.

.PARAMETER Version
    Builds with a different version, without editing the project file. Only for
    testing the in-app updater with a copy that thinks it's older than the
    newest release. Never release an exe built this way.

.EXAMPLE
    .\publish.ps1
    Produces "publish\Printavo Shipper.exe"

.EXAMPLE
    .\publish.ps1 -Version 1.0.9
    Same, but the exe believes it's version 1.0.9.
#>
param([string]$Version)

$ErrorActionPreference = "Stop"
$root = $PSScriptRoot
$project = Join-Path $root "src\PrintavoShipper.App\PrintavoShipper.App.csproj"
$output = Join-Path $root "publish"

if (Test-Path $output) {
    Remove-Item $output -Recurse -Force
}

$dotnet = "C:\Program Files\dotnet\dotnet.exe"
if (-not (Test-Path $dotnet)) {
    $dotnet = "dotnet"
}

$versionArgs = @()
if ($Version) {
    $versionArgs += "-p:Version=$Version"
}

& $dotnet publish $project @versionArgs `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -o $output `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:PublishReadyToRun=true `
    -p:DebugType=none

if ($LASTEXITCODE -ne 0) {
    throw "Publish failed (exit code $LASTEXITCODE)."
}

# Single-file publish still drops a couple of non-essential companion files
# (e.g. an empty .pdb placeholder some SDK versions still emit) — clean
# those up so the output folder really is just the one exe to hand off.
Get-ChildItem $output -File | Where-Object { $_.Extension -ne ".exe" } | Remove-Item -Force

# Staff-facing file name. Renamed after publishing rather than via
# AssemblyName, which XAML pack URIs depend on — a single-file bundle runs
# fine under any file name.
$exe = Join-Path $output "Printavo Shipper.exe"
Move-Item (Join-Path $output "PrintavoShipper.App.exe") $exe -Force
$builtVersion = (Get-Item $exe).VersionInfo.FileVersion -replace '^(\d+\.\d+\.\d+).*', '$1'
$sizeMb = [math]::Round((Get-Item $exe).Length / 1MB, 1)
Write-Host ""
Write-Host "Published: $exe ($sizeMb MB)" -ForegroundColor Green
if ($Version) {
    Write-Host "Version $builtVersion - TEST BUILD, don't release it." -ForegroundColor Yellow
} else {
    Write-Host "Version $builtVersion - release it on GitHub with the tag v$builtVersion"
}
Write-Host "Copy this single file to any Windows 11 (x64) PC and run it directly."
