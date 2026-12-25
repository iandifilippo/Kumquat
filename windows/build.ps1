# Builds Kumquat for Windows into windows\out. Needs the .NET 10 SDK, Rust, and Inno Setup for the installer.
#   windows\build.ps1 -Version 1.1.0            → out\app (ready to run) and the portable zip
#   windows\build.ps1 -Version 1.1.0 -Installer → also the installer
param([string]$Version = "1.1.0", [switch]$Installer)
$ErrorActionPreference = "Stop"
$PSNativeCommandUseErrorActionPreference = $true
Set-Location $PSScriptRoot
if (Test-Path out) { Remove-Item out -Recurse -Force }

# Self-contained: people don't need to install .NET.
foreach ($project in "Kumquat.App", "Kumquat.Cli") {
    dotnet publish $project -c Release -r win-x64 --self-contained true -p:KumquatVersion=$Version -p:DebugType=none -o out\app
}
Push-Location ..\turbo
cargo build --release --locked
Pop-Location
Copy-Item ..\turbo\target\release\kumquat-turbo.exe out\app
Copy-Item ..\LICENSE out\app\LICENSE.txt
Compress-Archive out\app\* "out\Kumquat-$Version-Windows-Portable.zip"

if ($Installer) {
    $iscc = Get-Command iscc -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source
    if (-not $iscc) { $iscc = "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe" }
    & $iscc /Qp "/DVersion=$Version" installer\kumquat.iss
}
Get-ChildItem out -File | ForEach-Object { "{0}  {1:N1} MB" -f $_.Name, ($_.Length / 1MB) }
