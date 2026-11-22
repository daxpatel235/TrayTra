<#
.SYNOPSIS
  Freezes the Python worker into a self-contained folder with PyInstaller.

.DESCRIPTION
  Output: artifacts\app\<Configuration>\worker\TrayTra.Worker.exe (+ _internal\ with Python, numpy,
  sherpa-onnx and onnxruntime). Users need no Python installed. Release builds of TrayTra.exe use
  this folder; Debug builds prefer running the worker from source (.venv) when available.

  Run tools\setup-dev.ps1 once first.

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File tools\build-worker.ps1 -Configuration Release
#>
param([ValidateSet('Debug', 'Release')][string]$Configuration = 'Release')

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$py = Join-Path $root '.venv\Scripts\python.exe'
if (-not (Test-Path $py)) { throw 'Missing .venv. Run tools\setup-dev.ps1 first.' }

$src = Join-Path $root 'src\TrayTra.Worker'
$work = Join-Path $root 'artifacts\pyinstaller'
$dist = Join-Path $work 'dist'
$target = Join-Path $root "artifacts\app\$Configuration\worker"

# Version resource so the exe shows a proper version in Explorer.
# The path is passed as an argument, not pasted into the code (a ' in the path would break it).
$version = (& $py -c "import sys; sys.path.insert(0, sys.argv[1]); import traytra_worker; print(traytra_worker.__version__)" $src).Trim()
$parts = ($version.Split('.') + @('0', '0', '0', '0'))[0..3] -join ', '
New-Item -ItemType Directory -Force $work | Out-Null
$versionFile = Join-Path $work 'version.txt'
@"
VSVersionInfo(
  ffi=FixedFileInfo(filevers=($parts), prodvers=($parts)),
  kids=[
    StringFileInfo([StringTable('040904B0', [
      StringStruct('CompanyName', 'TrayTra'),
      StringStruct('FileDescription', 'TrayTra transcription worker'),
      StringStruct('FileVersion', '$version'),
      StringStruct('ProductName', 'TrayTra'),
      StringStruct('ProductVersion', '$version'),
      StringStruct('OriginalFilename', 'TrayTra.Worker.exe')])]),
    VarFileInfo([VarStruct('Translation', [1033, 1200])])
  ]
)
"@ | Set-Content -Encoding utf8 $versionFile

& $py -m PyInstaller --noconfirm --clean --onedir --console `
    --name TrayTra.Worker `
    --icon (Join-Path $root 'assets\icons\app.ico') `
    --version-file $versionFile `
    --paths $src `
    --collect-binaries sherpa_onnx `
    --collect-binaries sherpa_onnx_core `
    --exclude-module tkinter --exclude-module unittest --exclude-module pytest `
    --distpath $dist --workpath (Join-Path $work 'build') --specpath $work `
    (Join-Path $src 'worker_entry.py')
if ($LASTEXITCODE -ne 0) { throw 'PyInstaller failed' }

if (Test-Path $target) { Remove-Item -Recurse -Force $target }
New-Item -ItemType Directory -Force (Split-Path $target) | Out-Null
Move-Item (Join-Path $dist 'TrayTra.Worker') $target

$size = (Get-ChildItem -Recurse $target | Measure-Object Length -Sum).Sum / 1MB
Write-Host ("Worker built: {0}\TrayTra.Worker.exe ({1:N0} MB)" -f $target, $size)
