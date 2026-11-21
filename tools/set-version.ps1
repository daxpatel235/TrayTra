<#
.SYNOPSIS
  Sets the TrayTra version everywhere it is written, in one go.

.DESCRIPTION
  Updates:
    Directory.Build.props                       <Version>        (TrayTra.exe, TrayTra.Core)
    src\TrayTra.Worker\pyproject.toml           version = "..."  (Python worker package)
    src\TrayTra.Worker\traytra_worker\__init__.py  __version__   (worker hello / TrayTra.Worker.exe)
    installer\TrayTra.iss                       AppVersion default
  Files keep their encoding (UTF-8 without BOM) and line endings.
  The release workflow (.github\workflows\release.yml) checks that the git tag matches these.

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File tools\set-version.ps1 -Version 0.1.0
#>
param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string]$Version
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$utf8 = New-Object System.Text.UTF8Encoding($false)

$targets = @(
    @{ File = 'Directory.Build.props'; Pattern = '<Version>\d+\.\d+\.\d+</Version>'; Value = "<Version>$Version</Version>" },
    @{ File = 'src\TrayTra.Worker\pyproject.toml'; Pattern = '(?m)^version = "\d+\.\d+\.\d+"'; Value = "version = `"$Version`"" },
    @{ File = 'src\TrayTra.Worker\traytra_worker\__init__.py'; Pattern = '__version__ = "\d+\.\d+\.\d+"'; Value = "__version__ = `"$Version`"" },
    @{ File = 'installer\TrayTra.iss'; Pattern = '#define AppVersion "\d+\.\d+\.\d+"'; Value = "#define AppVersion `"$Version`"" }
)

foreach ($t in $targets) {
    $path = Join-Path $root $t.File
    $text = [IO.File]::ReadAllText($path)
    if ($text.Length -gt 0 -and $text[0] -eq [char]0xFEFF) { $text = $text.Substring(1) } # drop a BOM
    if ($text -notmatch $t.Pattern) { throw "No version found in $($t.File)" }
    $updated = [regex]::Replace($text, $t.Pattern, $t.Value, 1)
    [IO.File]::WriteAllText($path, $updated, $utf8)
    Write-Host ("{0,-48} {1}" -f $t.File, $Version)
}
Write-Host "Now add a '## [$Version]' section to CHANGELOG.md, commit, and tag: git tag v$Version"
