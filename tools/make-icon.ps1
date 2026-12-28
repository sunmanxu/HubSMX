# 从 Assets\hubsmx.png 重新导出 HubSMX 项目使用的多尺寸 ICO 与 64px PNG。
# 母版来自 E:\Projects\smx-logos\HubSMX\01-flat-blue-fan\master.png。
param(
    [string]$Source = (Join-Path $PSScriptRoot '..\src\HubSMX\Assets\hubsmx.png')
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

$Source = (Resolve-Path -LiteralPath $Source).Path
$outDir = Split-Path -Parent $Source
$src = [System.Drawing.Bitmap]::FromFile($Source)

function Resize-Bitmap([System.Drawing.Image]$src, [int]$size) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)
    $g.DrawImage($src, 0, 0, $size, $size)
    $g.Dispose()
    return $bmp
}

# 64px 预览/附带资源
$b64 = Resize-Bitmap $src 64
$b64.Save((Join-Path $outDir 'hubsmx-64.png'), [System.Drawing.Imaging.ImageFormat]::Png)
$b64.Dispose()

# 多尺寸 ICO（16–256，小尺寸用 32bpp DIB，256 用 PNG）
$sizes = 16, 20, 24, 32, 40, 48, 64, 96, 128, 256
$blobs = @()
foreach ($size in $sizes) {
    $bmp = Resize-Bitmap $src $size
    if ($size -ge 256) {
        $ms = New-Object System.IO.MemoryStream
        $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        $blobs += , $ms.ToArray(); $ms.Dispose(); $bmp.Dispose(); continue
    }
    $rect = New-Object System.Drawing.Rectangle 0, 0, $size, $size
    $data = $bmp.LockBits($rect, [System.Drawing.Imaging.ImageLockMode]::ReadOnly, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $buf = New-Object byte[] ($data.Stride * $size)
    [System.Runtime.InteropServices.Marshal]::Copy($data.Scan0, $buf, 0, $buf.Length)
    $bmp.UnlockBits($data)

    $maskRow = [math]::Floor(($size + 31) / 32) * 4
    $ms = New-Object System.IO.MemoryStream
    $bw = New-Object System.IO.BinaryWriter $ms
    $bw.Write([int]40); $bw.Write([int]$size); $bw.Write([int]($size * 2))
    $bw.Write([uint16]1); $bw.Write([uint16]32)
    $bw.Write([int]0); $bw.Write([int]($size * $size * 4)); $bw.Write([int]0); $bw.Write([int]0); $bw.Write([int]0); $bw.Write([int]0)
    for ($y = $size - 1; $y -ge 0; $y--) { $bw.Write($buf, $y * $data.Stride, $size * 4) }
    for ($y = $size - 1; $y -ge 0; $y--) {
        for ($x = 0; $x -lt $maskRow; $x++) {
            $b = 0
            for ($bit = 0; $bit -lt 8; $bit++) {
                $px = $x * 8 + $bit
                if ($px -lt $size -and $buf[$y * $data.Stride + $px * 4 + 3] -eq 0) { $b = $b -bor (0x80 -shr $bit) }
            }
            $bw.Write([byte]$b)
        }
    }
    $bw.Flush(); $blobs += , $ms.ToArray(); $bw.Dispose(); $ms.Dispose(); $bmp.Dispose()
}
$src.Dispose()

$icoPath = Join-Path $outDir 'hubsmx.ico'
$fs = [System.IO.File]::Create($icoPath)
$bw = New-Object System.IO.BinaryWriter $fs
$bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]
    $bw.Write([byte]$(if ($s -ge 256) { 0 } else { $s }))
    $bw.Write([byte]$(if ($s -ge 256) { 0 } else { $s }))
    $bw.Write([byte]0); $bw.Write([byte]0)
    $bw.Write([uint16]1); $bw.Write([uint16]32)
    $bw.Write([int]$blobs[$i].Length); $bw.Write([int]$offset)
    $offset += $blobs[$i].Length
}
foreach ($b in $blobs) { $bw.Write($b) }
$bw.Flush(); $bw.Dispose(); $fs.Close()

Write-Output "OK  $icoPath"
Write-Output "OK  $(Join-Path $outDir 'hubsmx-64.png')"