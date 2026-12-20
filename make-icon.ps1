# Draws the W4Volume icon at several sizes and packs them into W4Volume.ico (PNG-in-ICO).
Add-Type -AssemblyName System.Drawing
$sizes = 16, 20, 24, 32, 40, 48, 64, 256
$pngs = @()
foreach ($s in $sizes) {
    $bmp = New-Object System.Drawing.Bitmap $s, $s
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'; $g.PixelOffsetMode = 'HighQuality'
    $k = $s / 256.0

    # rounded-square background, deep teal gradient
    $r = 56 * $k; $m = 8 * $k; $w = $s - 2 * $m
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $path.AddArc($m, $m, 2*$r, 2*$r, 180, 90)
    $path.AddArc($m + $w - 2*$r, $m, 2*$r, 2*$r, 270, 90)
    $path.AddArc($m + $w - 2*$r, $m + $w - 2*$r, 2*$r, 2*$r, 0, 90)
    $path.AddArc($m, $m + $w - 2*$r, 2*$r, 2*$r, 90, 90)
    $path.CloseFigure()
    $bg = New-Object System.Drawing.Drawing2D.LinearGradientBrush (New-Object System.Drawing.PointF 0, 0), (New-Object System.Drawing.PointF $s, $s), ([System.Drawing.Color]::FromArgb(255, 32, 178, 170)), ([System.Drawing.Color]::FromArgb(255, 14, 74, 96))
    $g.FillPath($bg, $path)

    # speaker body
    $white = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::White)
    $pts = @(
        (New-Object System.Drawing.PointF (56*$k), (100*$k)),
        (New-Object System.Drawing.PointF (92*$k), (100*$k)),
        (New-Object System.Drawing.PointF (136*$k), (60*$k)),
        (New-Object System.Drawing.PointF (136*$k), (196*$k)),
        (New-Object System.Drawing.PointF (92*$k), (156*$k)),
        (New-Object System.Drawing.PointF (56*$k), (156*$k)))
    $g.FillPolygon($white, [System.Drawing.PointF[]]$pts)

    # sound waves (fewer at small sizes so it stays legible)
    $pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::White), ([Math]::Max(1.5, 16 * $k))
    $pen.StartCap = 'Round'; $pen.EndCap = 'Round'
    $waves = if ($s -le 20) { @(40) } else { @(36, 76) }
    foreach ($rad in $waves) {
        $rr = $rad * $k; $cx = 140 * $k; $cy = 128 * $k
        $g.DrawArc($pen, $cx - $rr, $cy - $rr, 2*$rr, 2*$rr, -48, 96)
    }
    $g.Dispose()
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $pngs += ,$ms.ToArray()
    if ($s -eq 256) { $bmp.Save((Join-Path $PSScriptRoot 'icon-preview.png'), [System.Drawing.Imaging.ImageFormat]::Png) }
    $bmp.Dispose()
}

$out = New-Object System.IO.MemoryStream
$bw = New-Object System.IO.BinaryWriter $out
$bw.Write([UInt16]0); $bw.Write([UInt16]1); $bw.Write([UInt16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]; $d = if ($s -ge 256) { 0 } else { $s }
    $bw.Write([byte]$d); $bw.Write([byte]$d); $bw.Write([byte]0); $bw.Write([byte]0)
    $bw.Write([UInt16]1); $bw.Write([UInt16]32)
    $bw.Write([UInt32]$pngs[$i].Length); $bw.Write([UInt32]$offset)
    $offset += $pngs[$i].Length
}
foreach ($p in $pngs) { $bw.Write($p) }
[System.IO.File]::WriteAllBytes((Join-Path $PSScriptRoot 'W4Volume.ico'), $out.ToArray())
