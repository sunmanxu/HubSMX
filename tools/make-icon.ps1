Add-Type -AssemblyName System.Drawing

function New-FanBitmap([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)

    $s = $size / 256.0
    $g.ScaleTransform($s, $s)

    # 圆角底板
    $bg = New-Object System.Drawing.Drawing2D.GraphicsPath
    $r = 54; $w = 256; $h = 256
    $bg.AddArc(2, 2, $r, $r, 180, 90)
    $bg.AddArc($w - $r - 2, 2, $r, $r, 270, 90)
    $bg.AddArc($w - $r - 2, $h - $r - 2, $r, $r, 0, 90)
    $bg.AddArc(2, $h - $r - 2, $r, $r, 90, 90)
    $bg.CloseFigure()
    $bgBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush ([System.Drawing.PointF]::new(0, 0)), ([System.Drawing.PointF]::new(0, 256)), ([System.Drawing.Color]::FromArgb(255, 27, 40, 60)), ([System.Drawing.Color]::FromArgb(255, 8, 12, 20))
    $g.FillPath($bgBrush, $bg)
    $borderPen = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(255, 58, 91, 138)), 5
    $g.DrawPath($borderPen, $bg)

    # 四片扇叶
    for ($i = 0; $i -lt 4; $i++) {
        $state = $g.Save()
        $g.TranslateTransform(128, 128)
        $g.RotateTransform(45 + $i * 90)
        $blade = New-Object System.Drawing.Drawing2D.GraphicsPath
        $blade.AddBezier(0, -8, 46, -34, 44, -104, 0, -112)
        $blade.AddBezier(0, -112, -34, -88, -30, -38, 0, -8)
        $blade.CloseFigure()
        $b1 = [System.Drawing.Color]::FromArgb(245, 122, 196, 255)
        $b2 = [System.Drawing.Color]::FromArgb(235, 52, 120, 246)
        $br = New-Object System.Drawing.Drawing2D.LinearGradientBrush ([System.Drawing.PointF]::new(0, -8)), ([System.Drawing.PointF]::new(0, -112)), $b1, $b2
        $g.FillPath($br, $blade)
        $br.Dispose(); $blade.Dispose()
        $g.Restore($state)
    }

    # 轮毂
    $hub = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 10, 16, 26))
    $g.FillEllipse($hub, 128 - 34, 128 - 34, 68, 68)
    $hubPen = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(255, 122, 196, 255)), 7
    $g.DrawEllipse($hubPen, 128 - 34, 128 - 34, 68, 68)
    $dot = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 122, 196, 255))
    $g.FillEllipse($dot, 128 - 10, 128 - 10, 20, 20)

    $hub.Dispose(); $hubPen.Dispose(); $dot.Dispose(); $bgBrush.Dispose(); $borderPen.Dispose(); $bg.Dispose()
    $g.Dispose()
    return $bmp
}

$outDir = 'E:\Projects\smx-fan\src\SMXFan\Assets'
New-Item -ItemType Directory -Force -Path $outDir | Out-Null

$master = New-FanBitmap 256
$master.Save((Join-Path $outDir 'smxfan.png'), [System.Drawing.Imaging.ImageFormat]::Png)

$sizes = 16, 24, 32, 48, 64, 128, 256
$pngs = @()
foreach ($sz in $sizes) {
    $bmp = New-Object System.Drawing.Bitmap $sz, $sz, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)
    $g.DrawImage($master, 0, 0, $sz, $sz)
    $g.Dispose()
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $pngs += , @{ size = $sz; bytes = $ms.ToArray() }
    $ms.Dispose(); $bmp.Dispose()
    if ($sz -eq 64) { }
}
$master.Save((Join-Path $outDir 'smxfan-64.png'), [System.Drawing.Imaging.ImageFormat]::Png)

$fs = [System.IO.File]::Create((Join-Path $outDir 'smxfan.ico'))
$bw = New-Object System.IO.BinaryWriter $fs
$bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$pngs.Count)
$offset = 6 + 16 * $pngs.Count
foreach ($p in $pngs) {
    $sz = $p.size
    $bw.Write([byte]($(if ($sz -ge 256) { 0 } else { $sz })))
    $bw.Write([byte]($(if ($sz -ge 256) { 0 } else { $sz })))
    $bw.Write([byte]0); $bw.Write([byte]0)
    $bw.Write([uint16]1); $bw.Write([uint16]32)
    $bw.Write([uint32]$p.bytes.Length); $bw.Write([uint32]$offset)
    $offset += $p.bytes.Length
}
foreach ($p in $pngs) { $bw.Write($p.bytes) }
$bw.Flush(); $bw.Dispose(); $fs.Dispose()
Get-ChildItem $outDir | Select-Object Name, Length | Format-Table -AutoSize