# GameSqueeze icon, in the style of the shared icon set:
# 512-unit tile with rx=104, one bold flat symbol with a soft drop shadow.
# Symbol: a violet data block (three layers) squeezed by two amber arrows, on a dark plum tile.
# Writes <Out>\gamesqueeze.svg, gamesqueeze-<n>.png for the set's sizes, and gamesqueeze.ico.
# Usage: powershell -File make-icon.ps1 -Out ..\icon
param([string]$Out = "$PSScriptRoot\..\icon")
Add-Type -AssemblyName System.Drawing
New-Item -ItemType Directory -Force $Out | Out-Null

# ---- geometry, in 512 units (shared by the SVG and the raster) ----
$tileA = '#2E2647'; $tileB = '#120F19'; $violetA = '#C3B8FF'; $violetB = '#7A63F2'; $amber = '#FFB547'
$block = @{ x = 186; y = 132; w = 140; h = 248; r = 30 }
$layers = 196, 256, 316                     # white layer bars (y centres)
$leftArrow  = @(@(52, 228), @(112, 228), @(112, 186), @(176, 256), @(112, 326), @(112, 284), @(52, 284))
$rightArrow = $leftArrow | ForEach-Object { ,@((512 - $_[0]), $_[1]) }

function Pts($a) { ($a | ForEach-Object { "$($_[0]),$($_[1])" }) -join ' ' }
$svg = @"
<svg xmlns="http://www.w3.org/2000/svg" width="512" height="512" viewBox="0 0 512 512"><defs><linearGradient id="g" x1="0" y1="0" x2="1" y2="1"><stop offset="0" stop-color="$tileA"/><stop offset="1" stop-color="$tileB"/></linearGradient><linearGradient id="v" x1="0" y1="0" x2="0" y2="1"><stop offset="0" stop-color="$violetA"/><stop offset="1" stop-color="$violetB"/></linearGradient><filter id="s" x="-20%" y="-20%" width="140%" height="140%"><feDropShadow dx="0" dy="10" stdDeviation="11" flood-color="#000" flood-opacity=".35"/></filter></defs><rect width="512" height="512" rx="104" fill="url(#g)"/><g filter="url(#s)"><rect x="$($block.x)" y="$($block.y)" width="$($block.w)" height="$($block.h)" rx="$($block.r)" fill="url(#v)"/>$(($layers | ForEach-Object { "<rect x=""216"" y=""$($_ - 9)"" width=""80"" height=""18"" rx=""9"" fill=""#fff"" opacity="".9""/>" }) -join '')<polygon points="$(Pts $leftArrow)" fill="$amber" stroke="$amber" stroke-width="14" stroke-linejoin="round"/><polygon points="$(Pts $rightArrow)" fill="$amber" stroke="$amber" stroke-width="14" stroke-linejoin="round"/></g></svg>
"@
Set-Content -Path (Join-Path $Out 'gamesqueeze.svg') -Value $svg -Encoding ASCII

# ---- raster at 1024, then downscale ----
function C($hex, $a = 255) { [System.Drawing.Color]::FromArgb($a, [Convert]::ToInt32($hex.Substring(1, 2), 16), [Convert]::ToInt32($hex.Substring(3, 2), 16), [Convert]::ToInt32($hex.Substring(5, 2), 16)) }
function RoundRect($x, $y, $w, $h, $r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $p.AddArc($x, $y, 2 * $r, 2 * $r, 180, 90); $p.AddArc($x + $w - 2 * $r, $y, 2 * $r, 2 * $r, 270, 90)
    $p.AddArc($x + $w - 2 * $r, $y + $h - 2 * $r, 2 * $r, 2 * $r, 0, 90); $p.AddArc($x, $y + $h - 2 * $r, 2 * $r, 2 * $r, 90, 90)
    $p.CloseFigure(); $p
}
function Poly($a, $dy = 0) { [System.Drawing.PointF[]]($a | ForEach-Object { New-Object System.Drawing.PointF $_[0], ($_[1] + $dy) }) }

$S = 1024
$big = New-Object System.Drawing.Bitmap $S, $S
$g = [System.Drawing.Graphics]::FromImage($big)
$g.SmoothingMode = 'AntiAlias'; $g.Clear([System.Drawing.Color]::Transparent)
$g.ScaleTransform($S / 512, $S / 512)

$tile = RoundRect 0 0 512 512 104
$g.FillPath((New-Object System.Drawing.Drawing2D.LinearGradientBrush (New-Object System.Drawing.RectangleF 0, 0, 512, 512), (C $tileA), (C $tileB), 45), $tile)

function Symbol($dy, $shadowAlpha) {
    $blockPath = RoundRect $block.x ($block.y + $dy) $block.w $block.h $block.r
    $arrowPen = New-Object System.Drawing.Pen ([System.Drawing.Color]::Black), 14; $arrowPen.LineJoin = 'Round'
    if ($shadowAlpha) {
        $b = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb($shadowAlpha, 0, 0, 0)); $arrowPen.Color = $b.Color
        $g.FillPath($b, $blockPath)
        foreach ($a in $leftArrow, $rightArrow) { $g.FillPolygon($b, (Poly $a $dy)); $g.DrawPolygon($arrowPen, (Poly $a $dy)) }
        return
    }
    $vb = New-Object System.Drawing.Drawing2D.LinearGradientBrush (New-Object System.Drawing.RectangleF $block.x, $block.y, $block.w, $block.h), (C $violetA), (C $violetB), 90
    $g.FillPath($vb, $blockPath)
    $white = New-Object System.Drawing.SolidBrush (C '#FFFFFF' 230)
    foreach ($y in $layers) { $g.FillPath($white, (RoundRect 216 ($y - 9) 80 18 9)) }
    $ab = New-Object System.Drawing.SolidBrush (C $amber); $arrowPen.Color = (C $amber)
    foreach ($a in $leftArrow, $rightArrow) { $g.FillPolygon($ab, (Poly $a)); $g.DrawPolygon($arrowPen, (Poly $a)) }
}
# soft shadow: a few stacked offsets approximate the SVG's blurred drop shadow
foreach ($d in @(@(16, 18), @(12, 26), @(8, 34))) { Symbol $d[0] $d[1] }
Symbol 0 0
$g.Dispose()

$sizes = 1024, 512, 256, 128, 96, 64, 48, 40, 32, 24, 20, 16
$pngs = @{}
foreach ($n in $sizes) {
    $bmp = New-Object System.Drawing.Bitmap $n, $n
    $gg = [System.Drawing.Graphics]::FromImage($bmp)
    $gg.InterpolationMode = 'HighQualityBicubic'; $gg.PixelOffsetMode = 'HighQuality'; $gg.SmoothingMode = 'AntiAlias'
    $gg.DrawImage($big, 0, 0, $n, $n); $gg.Dispose()
    $file = Join-Path $Out "gamesqueeze-$n.png"
    $bmp.Save($file, [System.Drawing.Imaging.ImageFormat]::Png)
    $pngs[$n] = $bmp
}

# ---- ICO: 256 as PNG, smaller sizes as 32-bit DIBs (readable everywhere) ----
$icoSizes = 256, 128, 96, 64, 48, 40, 32, 24, 20, 16
$entries = foreach ($n in $icoSizes) {
    $ms = New-Object System.IO.MemoryStream
    if ($n -ge 256) { $pngs[$n].Save($ms, [System.Drawing.Imaging.ImageFormat]::Png) }
    else {
        $bw = New-Object System.IO.BinaryWriter $ms
        $maskStride = [int]([Math]::Ceiling($n / 32.0) * 4)
        $bw.Write([uint32]40); $bw.Write([int32]$n); $bw.Write([int32]($n * 2)); $bw.Write([uint16]1); $bw.Write([uint16]32)
        $bw.Write([uint32]0); $bw.Write([uint32]($n * $n * 4 + $maskStride * $n)); $bw.Write([int32]0); $bw.Write([int32]0); $bw.Write([uint32]0); $bw.Write([uint32]0)
        for ($y = $n - 1; $y -ge 0; $y--) { for ($x = 0; $x -lt $n; $x++) { $c = $pngs[$n].GetPixel($x, $y); $bw.Write([byte]$c.B); $bw.Write([byte]$c.G); $bw.Write([byte]$c.R); $bw.Write([byte]$c.A) } }
        $bw.Write((New-Object byte[] ($maskStride * $n))); $bw.Flush()
    }
    ,$ms.ToArray()
}
$ico = Join-Path $Out 'gamesqueeze.ico'
$fs = [System.IO.File]::Create($ico); $w = New-Object System.IO.BinaryWriter $fs
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$icoSizes.Count)
$offset = 6 + 16 * $icoSizes.Count
for ($i = 0; $i -lt $icoSizes.Count; $i++) {
    $d = if ($icoSizes[$i] -ge 256) { 0 } else { $icoSizes[$i] }
    $w.Write([byte]$d); $w.Write([byte]$d); $w.Write([byte]0); $w.Write([byte]0); $w.Write([uint16]1); $w.Write([uint16]32)
    $w.Write([uint32]$entries[$i].Length); $w.Write([uint32]$offset); $offset += $entries[$i].Length
}
foreach ($e in $entries) { $w.Write($e) }
$w.Close()
"wrote $Out (svg, $($sizes.Count) png, ico)"
