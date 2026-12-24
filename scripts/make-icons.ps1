# Generates the Task Pane / installer icons (original artwork: a cube with a chat tail).
# Output: assets/icons/pane_<size>.png and assets/icons/app.ico
param([string]$Out = (Join-Path $PSScriptRoot "..\assets\icons"))
Add-Type -AssemblyName System.Drawing
New-Item -ItemType Directory -Force $Out | Out-Null

function New-Icon([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.Clear([System.Drawing.Color]::Transparent)
    $g.ScaleTransform($size / 24.0, $size / 24.0)
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $path.AddArc(0,0,10,10,180,90)
    $path.AddArc(14,0,10,10,270,90)
    $path.AddArc(14,14,10,10,0,90)
    $path.AddArc(0,14,10,10,90,90)
    $path.CloseFigure()
    $brush = [System.Drawing.SolidBrush]::new([System.Drawing.ColorTranslator]::FromHtml('#103566'))
    $g.FillPath($brush,$path)
    $path.Dispose()
    $brush.Dispose()
    function Draw-CubeFace($color, $xy) {
        $paint = [System.Drawing.SolidBrush]::new([System.Drawing.ColorTranslator]::FromHtml($color))
        $points = for ($i=0; $i -lt $xy.Length; $i+=2) {
            [System.Drawing.PointF]::new($xy[$i], $xy[$i+1])
        }
        $g.FillPolygon($paint, [System.Drawing.PointF[]]$points)
        $paint.Dispose()
    }
    Draw-CubeFace '#FFFFFF' @(12,3, 20,7, 12,11, 4,7)
    Draw-CubeFace '#55DDEA' @(4,8.7, 11.2,12.3, 11.2,20.4, 8,18.8, 4,21, 4,8.7)
    Draw-CubeFace '#70ADFF' @(12.8,12.3, 20,8.7, 20,16.8, 12.8,20.4)
    $g.Dispose()
    return $bmp
}

foreach ($s in 20, 32, 40, 64, 96, 128) {
    $b = New-Icon $s
    $b.Save((Join-Path $Out "pane_$s.png"), [System.Drawing.Imaging.ImageFormat]::Png)
    $b.Dispose()
}

# Multi-size .ico (PNG-compressed entries) for the installer and Add/Remove Programs.
$sizes = 16, 32, 48, 256
$pngs = foreach ($s in $sizes) { $b = New-Icon $s; $ms = New-Object IO.MemoryStream; $b.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png); $b.Dispose(); , $ms.ToArray() }
$fs = [IO.File]::Create((Join-Path $Out "app.ico"))
$bw = New-Object IO.BinaryWriter $fs
$bw.Write([UInt16]0); $bw.Write([UInt16]1); $bw.Write([UInt16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]; $len = $pngs[$i].Length
    $bw.Write([byte]($(if ($s -ge 256) { 0 } else { $s }))); $bw.Write([byte]($(if ($s -ge 256) { 0 } else { $s })))
    $bw.Write([byte]0); $bw.Write([byte]0); $bw.Write([UInt16]1); $bw.Write([UInt16]32)
    $bw.Write([UInt32]$len); $bw.Write([UInt32]$offset); $offset += $len
}
foreach ($p in $pngs) { $bw.Write($p) }
$bw.Close()
Write-Host "Icons written to $Out"
