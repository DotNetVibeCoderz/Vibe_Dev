# Builds dotcode-<rid>.msi from a folder holding dotcode.exe, README.md and LICENSE.
#   pwsh install/packaging/build-msi.ps1 -BinDir pkg -Rid win-x64 -Version 0.9.0 -OutDir dist
# Needs the WiX v5 .NET tool (installed on demand). MSI versions are numeric, so "-ci.N" suffixes are dropped.
param(
    [Parameter(Mandatory)] [string] $BinDir,
    [Parameter(Mandatory)] [ValidateSet('win-x64', 'win-arm64')] [string] $Rid,
    [Parameter(Mandatory)] [string] $Version,
    [string] $OutDir = 'dist'
)
$ErrorActionPreference = 'Stop'

$wixVersion = '5.0.2'
if (-not (Get-Command wix -ErrorAction SilentlyContinue)) {
    dotnet tool install --global wix --version $wixVersion | Out-Host
    $env:PATH = "$env:PATH$([IO.Path]::PathSeparator)$(Join-Path $HOME '.dotnet/tools')"
}

$msiVersion = ($Version -split '[-+]')[0]
$arch = if ($Rid -eq 'win-arm64') { 'arm64' } else { 'x64' }
New-Item -ItemType Directory -Force $OutDir | Out-Null
$out = Join-Path $OutDir "dotcode-$Rid.msi"
$wxs = Join-Path $PSScriptRoot 'dotcode.wxs'

wix build $wxs -arch $arch -d "Version=$msiVersion" -d "BinDir=$((Resolve-Path $BinDir).Path)" -o $out
if ($LASTEXITCODE -ne 0) { throw "wix build failed ($LASTEXITCODE)" }
Remove-Item (Join-Path $OutDir "dotcode-$Rid.wixpdb") -ErrorAction SilentlyContinue
Write-Host "Built $out (version $msiVersion, $arch)"
