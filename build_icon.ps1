Add-Type -AssemblyName System.Drawing

$inputPath = "MusicPlayer\icon_source.png"
$outputPath = "MusicPlayer\AppIcon.ico"
$cornerRadius = 32

if (-not (Test-Path $inputPath)) {
    Write-Host "ERROR: Source image not found at $inputPath"
    exit 1
}

Write-Host "Loading source image: $inputPath"
$srcImg = [System.Drawing.Image]::FromFile($inputPath)

$sizes = @(16, 32, 48, 64, 128, 256)

function New-RoundedBitmap {
    param([System.Drawing.Image]$Image, [int]$Size, [int]$Radius)

    $bmp = New-Object System.Drawing.Bitmap($Size, $Size)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.CompositingQuality = [System.Drawing.Drawing2D.CompositingQuality]::HighQuality

    $rect = New-Object System.Drawing.Rectangle(0, 0, $Size, $Size)
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $diameter = $Radius * 2

    $path.AddArc($rect.X, $rect.Y, $diameter, $diameter, 180, 90)
    $path.AddArc($rect.Right - $diameter, $rect.Y, $diameter, $diameter, 270, 90)
    $path.AddArc($rect.Right - $diameter, $rect.Bottom - $diameter, $diameter, $diameter, 0, 90)
    $path.AddArc($rect.X, $rect.Bottom - $diameter, $diameter, $diameter, 90, 90)
    $path.CloseFigure()

    $g.SetClip($path)
    $g.DrawImage($Image, 0, 0, $Size, $Size)

    $path.Dispose()
    $g.Dispose()

    return $bmp
}

$iconList = @()
foreach ($sz in $sizes) {
    Write-Host "  Processing size: ${sz}x${sz}"
    $scaledRadius = [int]($sz * $cornerRadius / 256)
    if ($scaledRadius -lt 1) { $scaledRadius = 1 }
    $rounded = New-RoundedBitmap -Image $srcImg -Size $sz -Radius $scaledRadius
    $iconList += $rounded
}
$srcImg.Dispose()

Write-Host "Saving multi-size ICO: $outputPath"

$iconFileStream = [System.IO.File]::Create($outputPath)
$writer = New-Object System.IO.BinaryWriter($iconFileStream)

$iconCount = $iconList.Count
$writer.Write([UInt16]0)
$writer.Write([UInt16]1)
$writer.Write([UInt16]$iconCount)

$imageOffset = 6 + (16 * $iconCount)
$entries = @()
$currentOffset = $imageOffset

for ($i = 0; $i -lt $iconCount; $i++) {
    $bmp = $iconList[$i]
    $sz = $sizes[$i]

    $pngStream = New-Object System.IO.MemoryStream
    $bmp.Save($pngStream, [System.Drawing.Imaging.ImageFormat]::Png)
    $pngBytes = $pngStream.ToArray()
    $pngStream.Dispose()

    $entrySize = $pngBytes.Length

    if ($sz -ge 256) {
        $writer.Write([Byte]0)
        $writer.Write([Byte]0)
    } else {
        $writer.Write([Byte]$sz)
        $writer.Write([Byte]$sz)
    }
    $writer.Write([Byte]0)
    $writer.Write([Byte]0)
    $writer.Write([UInt16]1)
    $writer.Write([UInt16]32)
    $writer.Write([UInt32]$entrySize)
    $writer.Write([UInt32]$currentOffset)

    $entries += ,$pngBytes
    $currentOffset += $entrySize
}

foreach ($entry in $entries) {
    $writer.Write($entry)
}

$writer.Close()
$iconFileStream.Close()

foreach ($bmp in $iconList) {
    $bmp.Dispose()
}

Write-Host "Done! ICO file created: $outputPath"
Write-Host "Sizes included: $($sizes -join ', ') px"
