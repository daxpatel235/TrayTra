<#
.SYNOPSIS
  Builds the Windows setup program for one CPU architecture:
  artifacts\installer\TrayTra-Setup-<version>-<arch>.exe (x64 or arm64).

.DESCRIPTION
  1. Publishes TrayTra.exe self-contained for win-<arch> (includes the .NET runtime, so users need
     nothing pre-installed) into artifacts\publish\app-<arch>. .NET can cross-publish, so an x64 PC
     can build the ARM64 app.
  2. Adds the frozen Python worker: the folder given with -WorkerDir, or else builds it with
     tools\build-worker.ps1. PyInstaller cannot cross-compile, so building the worker needs a .venv
     with Python for the same architecture (CI builds the ARM64 worker on an ARM runner).
  3. Checks both executables are native code for the chosen CPU.
  4. Generates the setup's language list from src\TrayTra.Core\Models\models.json (every model with
     published files) and compiles installer\TrayTra.iss with Inno Setup 6.

  The version comes from <Version> in Directory.Build.props.

  Requirements: .NET 10 SDK, Inno Setup 6 (winget install JRSoftware.InnoSetup), and the .venv from
  tools\setup-dev.ps1 unless -WorkerDir is given.

.PARAMETER Arch
  x64 or arm64. Default: this PC's architecture.

.PARAMETER WorkerDir
  A ready worker folder (containing TrayTra.Worker.exe) for the same architecture.

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File tools\build-installer.ps1
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File tools\build-installer.ps1 -Arch arm64 -WorkerDir C:\path\worker-arm64
#>
param(
    [ValidateSet('x64', 'arm64')][string]$Arch,
    [string]$WorkerDir
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent

if (-not $Arch) {
    $Arch = if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64' -or $env:PROCESSOR_ARCHITEW6432 -eq 'ARM64') { 'arm64' } else { 'x64' }
}

# Version
[xml]$props = Get-Content (Join-Path $root 'Directory.Build.props')
$version = ($props.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ } | Select-Object -First 1)
if (-not $version) { throw 'No <Version> in Directory.Build.props' }
Write-Host "TrayTra $version ($Arch)"

# Inno Setup compiler
$iscc = @(
    (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
    (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'),
    (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe')
) | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { throw 'Inno Setup 6 not found. Install it: winget install JRSoftware.InnoSetup' }

$publish = Join-Path $root "artifacts\publish\app-$Arch"
if (Test-Path $publish) { Remove-Item -Recurse -Force $publish }

# 1. Tray app, self-contained. Its own build output, so cross-building never overwrites
#    artifacts\app\Release (the dev build).
Write-Host "== Publishing TrayTra.exe (self-contained, win-$Arch)"
& dotnet publish (Join-Path $root 'src\TrayTra\TrayTra.csproj') -c Release -r "win-$Arch" --self-contained true `
    "-p:TrayTraArch=$Arch" "-p:TrayTraAppOutput=$(Join-Path $root "artifacts\build\app-$Arch")" `
    -p:DebugType=none -p:GenerateDocumentationFile=false -o $publish -v q -nologo
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed' }

# 2. Python worker, frozen
if (-not $WorkerDir) {
    $py = Join-Path $root '.venv\Scripts\python.exe'
    if (-not (Test-Path $py)) { throw 'Missing .venv. Run tools\setup-dev.ps1 first, or pass -WorkerDir.' }
    $pyArch = (& $py -c "import platform; print(platform.machine())").Trim().ToLowerInvariant()
    $want = @{ x64 = 'amd64'; arm64 = 'arm64' }[$Arch]
    if ($pyArch -ne $want) {
        throw "The .venv Python is $pyArch, but the $Arch worker needs $want Python. Build the worker on a $Arch PC and pass -WorkerDir."
    }
    Write-Host '== Building the transcription worker'
    & powershell -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'build-worker.ps1') -Configuration Release
    if ($LASTEXITCODE -ne 0) { throw 'build-worker.ps1 failed' }
    $WorkerDir = Join-Path $root 'artifacts\app\Release\worker'
}
if (-not (Test-Path (Join-Path $WorkerDir 'TrayTra.Worker.exe'))) { throw "No TrayTra.Worker.exe in $WorkerDir" }
Copy-Item -Recurse $WorkerDir (Join-Path $publish 'worker')

# Both executables must be native code for the target CPU (PE machine type: x64 8664, ARM64 AA64).
$machine = @{ x64 = 0x8664; arm64 = 0xAA64 }[$Arch]
foreach ($f in 'TrayTra.exe', 'worker\TrayTra.Worker.exe') {
    $path = Join-Path $publish $f
    if (-not (Test-Path $path)) { throw "Missing $f in $publish" }
    $bytes = [System.IO.File]::ReadAllBytes($path)
    $actual = [BitConverter]::ToUInt16($bytes, [BitConverter]::ToInt32($bytes, 0x3C) + 4)
    if ($actual -ne $machine) { throw ("{0} is built for machine type 0x{1:X4}, not {2}" -f $f, $actual, $Arch) }
}
$mb = (Get-ChildItem -Recurse $publish | Measure-Object Length -Sum).Sum / 1MB
Write-Host ("   app folder: {0:N0} MB" -f $mb)

# 3. The setup's language list, from the app's model catalog (the one source of model files).
#    Models without published files ("coming soon" in the app) are left out.
$catalog = Get-Content -Raw -Encoding UTF8 (Join-Path $root 'src\TrayTra.Core\Models\models.json') | ConvertFrom-Json
$gen = Join-Path $root "artifacts\build\installer-$Arch"
New-Item -ItemType Directory -Force $gen | Out-Null
$note = 'Generated by tools\build-installer.ps1 from src\TrayTra.Core\Models\models.json. Do not edit.'
$components = @("; $note")
$code = @("// $note", 'procedure RegisterCatalog();', 'begin')
function Quote([string]$s) { "'" + $s.Replace("'", "''") + "'" }
foreach ($m in $catalog.Models) {
    if (-not $m.Files -or $m.Files.Count -eq 0) { Write-Host "   (not in setup yet: $($m.Id), no published files)"; continue }
    $bytes = ($m.Files | Measure-Object Size -Sum).Sum
    if ($m.Kind -eq 'Vad') {
        $code += "  AddModel($(Quote $m.Id), '', 'voice detection');"
    } else {
        $lang = (@($m.Languages) | ForEach-Object { if ($_ -eq 'Auto') { 'Auto-detect' } else { $_ } }) -join ', '
        # Same naming as the app's menus: "Parakeet (English)"; Auto-detect stays plain.
        $short = if ($m.ShortName) { $m.ShortName } else { $m.DisplayName }
        $label = if ($lang -eq 'Auto-detect') { $lang } else { "$short ($lang)" }
        $name = $m.Id -replace '[^A-Za-z0-9]', '_'
        $title = $m.Title -replace '\s*\(int8\)$', ''
        $mb = [math]::Max(10, [math]::Round($bytes / 1MB / 10) * 10)
        $types = if (@($m.Languages) -contains 'English') { '; Types: full' } else { '' }
        $components += ('Name: "{0}"; Description: "{1}: {2} (about {3} MB download)"{4}; ExtraDiskSpaceRequired: {5}' -f
            $name, $label, $title.Replace('"', '""'), $mb, $types, $bytes)
        $code += "  AddModel($(Quote $m.Id), $(Quote $name), $(Quote $lang));"
    }
    foreach ($f in $m.Files) { $code += "  AddModelFile($(Quote $f.Name), $(Quote $f.Url), $(Quote $f.Sha256), $($f.Size));" }
}
$code += 'end;'
$utf8 = New-Object System.Text.UTF8Encoding($true)  # with BOM: Inno Setup reads it as UTF-8
[IO.File]::WriteAllLines((Join-Path $gen 'models-components.iss'), [string[]]$components, $utf8)
[IO.File]::WriteAllLines((Join-Path $gen 'models-code.iss'), [string[]]$code, $utf8)

# 4. Installer
Write-Host '== Compiling installer'
& $iscc /Q "/DAppVersion=$version" "/DArch=$Arch" "/DPublishDir=$publish" "/DModelsDir=$gen" (Join-Path $root 'installer\TrayTra.iss')
if ($LASTEXITCODE -ne 0) { throw 'Inno Setup compile failed' }

$setup = Join-Path $root "artifacts\installer\TrayTra-Setup-$version-$Arch.exe"
if (-not (Test-Path $setup)) { throw "Expected $setup" }
Write-Host ("Setup built: {0} ({1:N0} MB)" -f $setup, ((Get-Item $setup).Length / 1MB))
