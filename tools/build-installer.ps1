<#
.SYNOPSIS
  Builds the TrayTra setup program: artifacts\installer\TrayTra-Setup-<version>.exe

.DESCRIPTION
  1. Publishes TrayTra.exe self-contained for win-x64 (includes the .NET runtime, so users need
     nothing pre-installed) into artifacts\publish\app.
  2. Freezes the Python worker with PyInstaller (tools\build-worker.ps1) into
     artifacts\publish\app\worker.
  3. Compiles installer\TrayTra.iss with Inno Setup 6.

  The version comes from <Version> in Directory.Build.props.

  Requirements: .NET 10 SDK, the .venv from tools\setup-dev.ps1, Inno Setup 6
  (winget install JRSoftware.InnoSetup).

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File tools\build-installer.ps1
#>
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent

# Version
[xml]$props = Get-Content (Join-Path $root 'Directory.Build.props')
$version = ($props.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ } | Select-Object -First 1)
if (-not $version) { throw 'No <Version> in Directory.Build.props' }
Write-Host "TrayTra $version"

# Inno Setup compiler
$iscc = @(
    (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
    (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'),
    (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe')
) | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { throw 'Inno Setup 6 not found. Install it: winget install JRSoftware.InnoSetup' }

$publish = Join-Path $root 'artifacts\publish\app'
if (Test-Path $publish) { Remove-Item -Recurse -Force $publish }

# 1. Tray app, self-contained
Write-Host '== Publishing TrayTra.exe (self-contained, win-x64)'
& dotnet publish (Join-Path $root 'src\TrayTra\TrayTra.csproj') -c Release -r win-x64 --self-contained true `
    -p:DebugType=none -p:GenerateDocumentationFile=false -o $publish -v q -nologo
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed' }

# 2. Python worker, frozen
Write-Host '== Building the transcription worker'
& powershell -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'build-worker.ps1') -Configuration Release
if ($LASTEXITCODE -ne 0) { throw 'build-worker.ps1 failed' }
Copy-Item -Recurse (Join-Path $root 'artifacts\app\Release\worker') (Join-Path $publish 'worker')

# Sanity check: the installed layout WorkerLocator expects.
foreach ($f in 'TrayTra.exe', 'worker\TrayTra.Worker.exe') {
    if (-not (Test-Path (Join-Path $publish $f))) { throw "Missing $f in $publish" }
}
$mb = (Get-ChildItem -Recurse $publish | Measure-Object Length -Sum).Sum / 1MB
Write-Host ("   app folder: {0:N0} MB" -f $mb)

# 3. Installer
Write-Host '== Compiling installer'
& $iscc /Q "/DAppVersion=$version" "/DPublishDir=$publish" (Join-Path $root 'installer\TrayTra.iss')
if ($LASTEXITCODE -ne 0) { throw 'Inno Setup compile failed' }

$setup = Join-Path $root "artifacts\installer\TrayTra-Setup-$version.exe"
Write-Host ("Setup built: {0} ({1:N0} MB)" -f $setup, ((Get-Item $setup).Length / 1MB))
