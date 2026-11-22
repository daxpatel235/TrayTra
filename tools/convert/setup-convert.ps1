<#
.SYNOPSIS
  Creates .venv-convert (Python 3.12) with the pinned tools for the one-time model conversions in
  tools\convert\. Separate from .venv (the worker) because these tools are large (PyTorch, NeMo).

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File tools\convert\setup-convert.ps1
#>
param([string]$Python)

$ErrorActionPreference = 'Stop'
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$venv = Join-Path $root '.venv-convert'

if (-not (Test-Path (Join-Path $venv 'Scripts\python.exe'))) {
    Write-Host 'Creating .venv-convert with Python 3.12...'
    if ($Python) { & $Python -m venv $venv } else { & py -3.12 -m venv $venv }
    if ($LASTEXITCODE -ne 0) { throw 'Python 3.12 not found. Install it: winget install Python.Python.3.12' }
}
$py = Join-Path $venv 'Scripts\python.exe'
& $py -m pip install --disable-pip-version-check --upgrade pip | Out-Null
& $py -m pip install --disable-pip-version-check -r (Join-Path $PSScriptRoot 'requirements.txt')
if ($LASTEXITCODE -ne 0) { throw 'pip install failed' }
Write-Host "Conversion tools ready: $py"
