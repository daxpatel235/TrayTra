<#
.SYNOPSIS
    Phase 1 model setup for TrayTra: downloads the English model (NVIDIA Parakeet TDT 0.6B v2, int8,
    sherpa-onnx export) and Silero VAD from the official sherpa-onnx GitHub releases, verifies the
    SHA-256 of each download, and installs them into C:\ProgramData\TrayTra\models\.

.NOTES
    Temporary until the in-app model manager (Phase 4) replaces it.
    Re-running is safe: finished models are skipped, interrupted downloads resume.
    Uses only tools built into Windows 10 1803+: curl.exe and tar.exe (bsdtar, handles .tar.bz2).

    Licenses: Parakeet TDT 0.6B v2 is CC-BY-4.0 (NVIDIA); attribution is shown in the app's About page.
              Silero VAD is MIT.
#>
[CmdletBinding()]
param(
    [string]$ModelsRoot = (Join-Path $env:ProgramData 'TrayTra\models')
)

$ErrorActionPreference = 'Stop'

$base = 'https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models'

# SHA-256 values come from the GitHub release asset digests (verified 2026-11-20).
$models = @(
    @{
        Id      = 'silero-vad'
        Url     = "$base/silero_vad.onnx"
        Sha256  = '9e2449e1087496d8d4caba907f23e0bd3f78d91fa552479bb9c23ac09cbb1fd6'
        Archive = $false
        Check   = 'silero_vad.onnx'
    },
    @{
        Id      = 'parakeet-v2-en'
        Url     = "$base/sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8.tar.bz2"
        Sha256  = '6fc4426b54aa549a0019b8a75b8dea59164e71790a37ac56a045ad57f915f714'
        Archive = $true
        Check   = 'tokens.txt'
    }
)

$downloadDir = Join-Path $ModelsRoot '.downloads'
New-Item -ItemType Directory -Force -Path $downloadDir | Out-Null

foreach ($m in $models) {
    $target = Join-Path $ModelsRoot $m.Id
    if (Test-Path (Join-Path $target $m.Check)) {
        Write-Host "[$($m.Id)] already installed in $target - skipping."
        continue
    }

    $fileName = Split-Path $m.Url -Leaf
    $dl = Join-Path $downloadDir $fileName

    Write-Host "[$($m.Id)] downloading $fileName ..."
    # -L follow redirects, -C - resume, --fail on HTTP errors, --retry for flaky networks.
    & curl.exe -L --fail --retry 5 --retry-delay 3 -C - -o $dl $m.Url
    if ($LASTEXITCODE -ne 0) { throw "[$($m.Id)] download failed (curl exit $LASTEXITCODE). Re-run to resume." }

    Write-Host "[$($m.Id)] verifying SHA-256 ..."
    $hash = (Get-FileHash -Algorithm SHA256 -Path $dl).Hash.ToLowerInvariant()
    if ($hash -ne $m.Sha256) {
        Remove-Item $dl -Force
        throw "[$($m.Id)] SHA-256 mismatch (got $hash). The file was deleted; re-run to download again."
    }

    New-Item -ItemType Directory -Force -Path $target | Out-Null
    if ($m.Archive) {
        Write-Host "[$($m.Id)] extracting ..."
        # The archive has one top-level folder; strip it so files land directly in $target.
        & tar.exe -xjf $dl -C $target --strip-components=1
        if ($LASTEXITCODE -ne 0) { throw "[$($m.Id)] extraction failed (tar exit $LASTEXITCODE)." }
        # Sample WAVs and READMEs inside the archive aren't needed at runtime.
        Remove-Item (Join-Path $target 'test_wavs') -Recurse -Force -ErrorAction SilentlyContinue
    } else {
        Copy-Item $dl (Join-Path $target $fileName) -Force
    }
    Remove-Item $dl -Force
    Write-Host "[$($m.Id)] installed in $target"
}

Remove-Item $downloadDir -Recurse -Force -ErrorAction SilentlyContinue
Write-Host "Done. Models are in $ModelsRoot"
