<#
.SYNOPSIS
  One-time developer setup for the Python transcription worker.

.DESCRIPTION
  Creates .venv in the repo root with Python 3.12 and installs the worker's pinned dependencies
  (src/TrayTra.Worker/pyproject.toml, including the dev extras pytest + PyInstaller).
  Debug builds of TrayTra.exe find this .venv automatically and run the worker from source.

  Requires Python 3.12 for the PC's CPU: x64, or ARM64 on Windows on ARM
  (https://www.python.org/downloads/ or `winget install Python.Python.3.12`).

.PARAMETER Python
  Python 3.12 interpreter to create the venv with. Default: the "py -3.12" launcher.
  CI passes the interpreter installed by actions/setup-python.
#>
param([string]$Python)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$venv = Join-Path $root '.venv'

if (-not (Test-Path (Join-Path $venv 'Scripts\python.exe'))) {
    Write-Host 'Creating .venv with Python 3.12...'
    if ($Python) { & $Python -m venv $venv } else { & py -3.12 -m venv $venv }
    if ($LASTEXITCODE -ne 0) { throw 'Python 3.12 not found. Install it: winget install Python.Python.3.12' }
}

$py = Join-Path $venv 'Scripts\python.exe'
$version = (& $py -c "import sys; print('%d.%d' % sys.version_info[:2])").Trim()
if ($version -ne '3.12') { throw ".venv uses Python $version; the worker needs 3.12. Delete .venv and run again." }

& $py -m pip install --disable-pip-version-check --upgrade pip | Out-Null
& $py -m pip install --disable-pip-version-check -e "$root\src\TrayTra.Worker[dev]"
if ($LASTEXITCODE -ne 0) { throw 'pip install failed' }

Write-Host ''
Write-Host 'Worker environment ready. Run the worker tests with:'
Write-Host '  cd src\TrayTra.Worker; ..\..\.venv\Scripts\python.exe -m pytest'
