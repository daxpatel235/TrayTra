<#
.SYNOPSIS
    Generates assets\icons\app.ico (the TrayTra.exe / notification icon) at all standard sizes.
    The design matches the runtime tray icons drawn by src\TrayTra\Tray\TrayIconRenderer.cs:
    a filled circle with three rounded "sound bars".
    Run once from the repo root with Windows PowerShell:  powershell -File tools\make-icons.ps1
#>
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

$out = Join-Path $PSScriptRoot '..\assets\icons\app.ico'
New-Item -ItemType Directory -Force -Path (Split-Path $out) | Out-Null

function New-IconPng([int]$s) {
    $bmp = New-Object System.Drawing.Bitmap $s, $s, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.Clear([System.Drawing.Color]::Transparent)

    $inset = [Math]::Max(0.5, $s * 0.04)
    $brush = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 0x3F, 0x51, 0xB5)) # indigo
    $g.FillEllipse($brush, $inset, $inset, $s - 2 * $inset, $s - 2 * $inset)

    $w = [Math]::Max(1.5, $s * 0.12); $gap = $s * 0.08
    $pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::White), $w
    $pen.StartCap = 'Round'; $pen.EndCap = 'Round'
    $c = $s / 2.0
    $bars = @(@(-($w + $gap), 0.30), @(0, 0.52), @(($w + $gap), 0.30))
    foreach ($b in $bars) {
        $x = $c + $b[0]; $h = ($s * $b[1] - $w) / 2
        $g.DrawLine($pen, [single]$x, [single]($c - $h), [single]$x, [single]($c + $h))
    }
    $g.Dispose()
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    return ,$ms.ToArray()
}

# ICO container with PNG-compressed entries (supported since Windows Vista).
$sizes = 16, 20, 24, 32, 40, 48, 64, 256
$images = foreach ($s in $sizes) { ,(New-IconPng $s) }

$fs = [System.IO.File]::Create($out)
$bw = New-Object System.IO.BinaryWriter $fs
$bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]; $len = $images[$i].Length
    $bw.Write([byte]($s % 256)); $bw.Write([byte]($s % 256))   # 256 is stored as 0
    $bw.Write([byte]0); $bw.Write([byte]0)
    $bw.Write([uint16]1); $bw.Write([uint16]32)
    $bw.Write([uint32]$len); $bw.Write([uint32]$offset)
    $offset += $len
}
foreach ($img in $images) { $bw.Write($img) }
$bw.Dispose()
Write-Host "Wrote $out"
