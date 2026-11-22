<#
.SYNOPSIS
    Draws the TrayTra logo and writes:
      assets\icons\app.ico            exe, taskbar, Start menu / search, Settings window, notifications, setup
      assets\icons\logo.png           512 px, for the README
      assets\icons\wizard-small-*.bmp installer page header (one per display scale)

.DESCRIPTION
    The logo: two "T"s in mid blue on a white rounded tile. The front T's bar passes in front of the
    back T's stem with an even gap on both sides; the back stem continues below it.

    Every letter edge lies exactly on the pixel grid (only the tile's rounded corners are smoothed),
    so the icon is sharp at every size. Each size uses the most detailed form that still fits:
      16-40 px  two filled Ts, stepped diagonally (crossing strokes turn into blobs this small)
      41-63 px  filled interlocked Ts
      64+ px    interlocked Ts, each outlined with two parallel lines

    The tray icon is drawn at runtime with the same rules (src\TrayTra\Tray\TrayIconRenderer.cs);
    keep the two in sync.
    Run from the repo root with Windows PowerShell:  powershell -File tools\make-icons.ps1
#>
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

$iconDir = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\assets\icons'))
New-Item -ItemType Directory -Force -Path $iconDir | Out-Null

$Blue  = [System.Drawing.Color]::FromArgb(255, 0x2F, 0x6F, 0xE4)   # TrayTra mid blue
$White = [System.Drawing.Color]::White

function Round([double]$v) { return [int][Math]::Round($v) }

function New-RoundSquare([single]$x, [single]$size, [single]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath; $d = 2 * $r
    $p.AddArc($x, $x, $d, $d, 180, 90); $p.AddArc($x + $size - $d, $x, $d, $d, 270, 90)
    $p.AddArc($x + $size - $d, $x + $size - $d, $d, $d, 0, 90); $p.AddArc($x, $x + $size - $d, $d, $d, 90, 90)
    $p.CloseFigure(); return ,$p
}

# One T in whole pixels: bar (x, y, width bw, thickness st) and a centred stem; total height bh.
# Inset d shrinks the outline on every side (negative d grows it); the stem stays centred.
function Get-TPoints($t, [int]$d) {
    $x = $t.x + $d; $y = $t.y + $d; $bw = $t.bw - 2 * $d; $bh = $t.bh - 2 * $d; $st = $t.st - 2 * $d
    $sx = $t.x + ($t.bw - $t.st) / 2 + $d
    return [System.Drawing.Point[]]@(
        [System.Drawing.Point]::new($x, $y), [System.Drawing.Point]::new($x + $bw, $y),
        [System.Drawing.Point]::new($x + $bw, $y + $st), [System.Drawing.Point]::new($sx + $st, $y + $st),
        [System.Drawing.Point]::new($sx + $st, $y + $bh), [System.Drawing.Point]::new($sx, $y + $bh),
        [System.Drawing.Point]::new($sx, $y + $st), [System.Drawing.Point]::new($x, $y + $st))
}
function Fill-T($g, $t, [int]$d, $color) { $g.FillPolygon((New-Object System.Drawing.SolidBrush $color), (Get-TPoints $t $d)) }
function Fill-Ring($g, $t, [int]$d0, [int]$d1, $color) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath ([System.Drawing.Drawing2D.FillMode]::Alternate)
    $p.AddPolygon((Get-TPoints $t $d0)); $p.AddPolygon((Get-TPoints $t $d1))
    $g.FillPath((New-Object System.Drawing.SolidBrush $color), $p)
}
function New-T($x, $y, $bw, $bh, $st) { return @{ x = [int]$x; y = [int]$y; bw = [int]$bw; bh = [int]$bh; st = [int]$st } }

# Stepped layout (16-40 px): front T just right of the back stem and just below the back bar.
function Get-Stepped([int]$S) {
    $st = [Math]::Max(2, (Round ($S * 0.14)))
    # sized so every corner stays inside the tile's rounded corners
    $bw = Round ($S * 0.44); if ((($bw - $st) % 2) -ne 0) { $bw++ }
    $bh = Round ($S * 0.54)
    $gap = [Math]::Max(1, (Round ($S * 0.05)))
    $dx = ($bw + $st) / 2 + $gap; $dy = $st + $gap
    $x0 = [Math]::Floor(($S - ($dx + $bw)) / 2); $y0 = [Math]::Floor(($S - ($dy + $bh)) / 2)
    return @{ back = (New-T $x0 $y0 $bw $bh $st); front = (New-T ($x0 + $dx) ($y0 + $dy) $bw $bh $st); gap = $gap }
}

# Interlocked layout: the front bar starts left of the back stem and the front stem starts right of
# it, each by at least the gap (so the bar must be wider than 3 x stroke + 4 x gap).
function Get-Interlocked([int]$S, [int]$minSt) {
    $st = [Math]::Max($minSt, (Round ($S * 0.13)))
    $gap = [Math]::Max(2, (Round ($S * 0.035)))
    $bw = [Math]::Max((Round ($S * 0.58)), 3 * $st + 4 * $gap + 2); if ((($bw - $st) % 2) -ne 0) { $bw++ }
    $half = ($bw - $st) / 2
    $dx = Round ((($st + $gap) + ($half - $gap)) / 2)
    $dy = $st + (Round ($S * 0.11))
    $bhFront = Round ($S * 0.50); $bhBack = Round ($S * 0.66)
    $x0 = [Math]::Floor(($S - ($dx + $bw)) / 2); $y0 = [Math]::Floor(($S - [Math]::Max($bhBack, $dy + $bhFront)) / 2)
    return @{ back = (New-T $x0 $y0 $bw $bhBack $st); front = (New-T ($x0 + $dx) ($y0 + $dy) $bw $bhFront $st); gap = $gap }
}

function New-Logo([int]$S) {
    $bmp = New-Object System.Drawing.Bitmap $S, $S, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.Clear([System.Drawing.Color]::Transparent)
    $g.SmoothingMode = 'AntiAlias'; $g.PixelOffsetMode = 'Half'
    $inset = if ($S -le 24) { 0 } else { Round ($S * 0.03) }
    $g.FillPath((New-Object System.Drawing.SolidBrush $White), (New-RoundSquare $inset ($S - 2 * $inset) ([Math]::Max(2.5, $S * 0.2))))

    $g.SmoothingMode = 'None'   # letters: exact pixels
    if ($S -ge 64) {
        $lw = [Math]::Max(1, (Round ($S * 0.014))); $gp = [Math]::Max(1, (Round ($S * 0.016)))
        $L = Get-Interlocked $S (2 * (2 * $lw + $gp) + 2)
        Fill-Ring $g $L.back 0 $lw $Blue; Fill-Ring $g $L.back ($lw + $gp) (2 * $lw + $gp) $Blue
        Fill-T $g $L.front (-$L.gap) $White                  # gap around the front T hides the back T there
        Fill-Ring $g $L.front 0 $lw $Blue; Fill-Ring $g $L.front ($lw + $gp) (2 * $lw + $gp) $Blue
    } else {
        $L = if ($S -gt 40) { Get-Interlocked $S 2 } else { Get-Stepped $S }
        Fill-T $g $L.back 0 $Blue
        Fill-T $g $L.front (-$L.gap) $White
        Fill-T $g $L.front 0 $Blue
    }
    $g.Dispose()
    return $bmp
}

function Get-PngBytes($bmp) {
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    return ,$ms.ToArray()
}

# 1) app.ico with every size Windows asks for at 100-300 % display scale, so it never stretches one.
#    PNG-compressed entries (supported since Windows Vista).
$sizes = 16, 20, 24, 30, 32, 36, 40, 48, 60, 64, 72, 80, 96, 128, 256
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

Write-Host "Wrote app.ico ($($sizes.Count) sizes), logo.png and wizard-small-*.bmp to $iconDir"
