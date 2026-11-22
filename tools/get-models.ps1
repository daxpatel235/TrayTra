<#
.SYNOPSIS
    Developer helper: installs models from the app's catalog (src\TrayTra.Core\Models\models.json)
    into C:\ProgramData\TrayTra\models\, so the worker tests and a Debug build have models to use.

.DESCRIPTION
    Uses the same files, sizes and SHA-256 values as the app and the installer, so there is only one
    list to keep up to date. By default it installs the English model and Silero VAD; pass -Ids for
    others (indicconformer-hi, hinglish-apex, whisper-turbo).
    Re-running is safe: files that are already complete are skipped, interrupted downloads resume.
    Uses curl.exe, which ships with Windows 10 1803+.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File tools\get-models.ps1
    powershell -ExecutionPolicy Bypass -File tools\get-models.ps1 -Ids silero-vad,indicconformer-hi
#>
[CmdletBinding()]
param(
    [string[]]$Ids = @('silero-vad', 'parakeet-v2-en'),
    [string]$ModelsRoot = (Join-Path $env:ProgramData 'TrayTra\models')
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$catalog = Get-Content -Raw -Encoding utf8 (Join-Path $root 'src\TrayTra.Core\Models\models.json') | ConvertFrom-Json

foreach ($id in $Ids) {
    $model = $catalog.Models | Where-Object { $_.Id -eq $id }
    if (-not $model) { throw "Unknown model id '$id'. Known: $(($catalog.Models | ForEach-Object Id) -join ', ')" }

    $target = Join-Path $ModelsRoot $id
    New-Item -ItemType Directory -Force -Path $target | Out-Null
    foreach ($f in $model.Files) {
        $dest = Join-Path $target $f.Name
        if ((Test-Path $dest) -and (Get-Item $dest).Length -eq $f.Size) {
            Write-Host "[$id] $($f.Name) already installed - skipping."
            continue
        }
        $part = "$dest.part"
        Write-Host ("[{0}] downloading {1} ({2:N0} MB) ..." -f $id, $f.Name, ($f.Size / 1MB))
        # -L follow redirects, -C - resume, --fail on HTTP errors, --retry for flaky networks.
        & curl.exe -L --fail --retry 5 --retry-delay 3 -C - -o $part $f.Url
        if ($LASTEXITCODE -ne 0) { throw "[$id] $($f.Name): download failed (curl exit $LASTEXITCODE). Re-run to resume." }

        $hash = (Get-FileHash -Algorithm SHA256 -Path $part).Hash.ToLowerInvariant()
        if ($hash -ne $f.Sha256.ToLowerInvariant()) {
            Remove-Item $part -Force
            throw "[$id] $($f.Name): SHA-256 mismatch (got $hash). The file was deleted; re-run to download again."
        }
        Move-Item -Force $part $dest
        Write-Host "[$id] $($f.Name) installed."
    }
}
Write-Host "Done. Models are in $ModelsRoot"
