<#
.SYNOPSIS
    Draws the TrayTra logo (two interlocked "T"s in mid blue on a white rounded tile) and writes:
      assets\icons\app.ico            exe, taskbar, Start menu / search, Settings window, notifications, setup
      assets\icons\logo.png           512 px, for the README
      assets\icons\wizard-small-*.bmp installer page header (one per display scale)
    Large sizes draw the letters with double lines; 16-32 px use filled letters so they stay sharp.
    The tray icon is drawn at runtime with the same geometry (src\TrayTra\Tray\TrayIconRenderer.cs).
    Run from the repo root with Windows PowerShell:  powershell -File tools\make-icons.ps1
#>
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

$iconDir = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\assets\icons'))
New-Item -ItemType Directory -Force -Path $iconDir | Out-Null

$Blue  = [System.Drawing.Color]::FromArgb(255, 0x2F, 0x6F, 0xE4)   # TrayTra mid blue
$White = [System.Drawing.Color]::White

function New-RoundRect([single]$x, [single]$y, [single]$w, [single]$h, [single]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath; $d = 2 * $r
    $p.AddArc($x, $y, $d, $d, 180, 90); $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90); $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure(); return ,$p
}

# One "T" as a closed outline: top bar (width bw, thickness st) and a centred stem, total height bh.
function New-T([single]$x, [single]$y, [single]$bw, [single]$bh, [single]$st) {
    $cx = $x + $bw / 2; $hs = $st / 2
    $pts = @(@($x, $y), @(($x + $bw), $y), @(($x + $bw), ($y + $st)), @(($cx + $hs), ($y + $st)),
             @(($cx + $hs), ($y + $bh)), @(($cx - $hs), ($y + $bh)), @(($cx - $hs), ($y + $st)), @($x, ($y + $st))) |
        ForEach-Object { New-Object System.Drawing.PointF $_[0], $_[1] }
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $p.AddPolygon([System.Drawing.PointF[]]$pts); return ,$p
}

function New-Logo([int]$S) {
    $bmp = New-Object System.Drawing.Bitmap $S, $S, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'; $g.PixelOffsetMode = 'HighQuality'
    $g.Clear([System.Drawing.Color]::Transparent)

    $inset = [Math]::Max(0.5, $S * 0.03)
    $g.FillPath((New-Object System.Drawing.SolidBrush $White), (New-RoundRect $inset $inset ($S - 2 * $inset) ($S - 2 * $inset) ($S * 0.22)))

    if ($S -gt 32) {
        # Two interlocked Ts, each outlined with two parallel lines.
        $p = New-Object System.Drawing.Drawing2D.GraphicsPath
        $p.AddPath((New-T (0.16 * $S) (0.20 * $S) (0.46 * $S) (0.50 * $S) (0.12 * $S)), $false)
        $p.AddPath((New-T (0.38 * $S) (0.32 * $S) (0.46 * $S) (0.50 * $S) (0.12 * $S)), $false)
        $pen = New-Object System.Drawing.Pen $Blue, ([Math]::Max($S * 0.05, 3.8))
        $pen.CompoundArray = [single[]](0, 0.32, 0.68, 1); $pen.LineJoin = 'Miter'
        $g.DrawPath($pen, $p)
    } else {
        # Small sizes: filled Ts; a thin white gap around the front T keeps both letters readable.
        $back  = New-T (0.08 * $S) (0.12 * $S) (0.54 * $S) (0.60 * $S) (0.18 * $S)
        $front = New-T (0.38 * $S) (0.28 * $S) (0.54 * $S) (0.60 * $S) (0.18 * $S)
        $g.FillPath((New-Object System.Drawing.SolidBrush $Blue), $back)
        $gap = New-Object System.Drawing.Pen $White, ([Math]::Max(1.6, $S * 0.10)); $gap.LineJoin = 'Miter'
        $g.DrawPath($gap, $front)
        $g.FillPath((New-Object System.Drawing.SolidBrush $Blue), $front)
    }
    $g.Dispose()
    return $bmp
}

function Get-PngBytes($bmp) {
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    return ,$ms.ToArray()
}

# 1) app.ico: ICO container with PNG-compressed entries (supported since Windows Vista).
$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$images = foreach ($s in $sizes) { $b = New-Logo $s; ,(Get-PngBytes $b); $b.Dispose() }
$fs = [System.IO.File]::Create((Join-Path $iconDir 'app.ico'))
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

# 2) logo.png for the README.
$b = New-Logo 512
$b.Save((Join-Path $iconDir 'logo.png'), [System.Drawing.Imaging.ImageFormat]::Png); $b.Dispose()

# 3) Installer header images (Inno Setup WizardSmallImageFile): 24-bit BMP on white,
#    55 px at 100 % display scale up to 138 px at 250 %.
foreach ($s in 55, 69, 83, 110, 138) {
    $logo = New-Logo $s
    $bmp = New-Object System.Drawing.Bitmap $s, $s, ([System.Drawing.Imaging.PixelFormat]::Format24bppRgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.Clear($White); $g.DrawImageUnscaled($logo, 0, 0); $g.Dispose(); $logo.Dispose()
    $bmp.Save((Join-Path $iconDir "wizard-small-$s.bmp"), [System.Drawing.Imaging.ImageFormat]::Bmp); $bmp.Dispose()
}

Write-Host "Wrote app.ico, logo.png and wizard-small-*.bmp to $iconDir"
