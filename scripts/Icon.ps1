# Render a multi-resolution Windows application icon from the same five-bar waveform.
param([string]$Output = (Join-Path $PSScriptRoot '..\Assets\AppIcon.ico'))
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
[IO.Directory]::CreateDirectory((Split-Path $Output)) | Out-Null
$sizes = @(16, 24, 32, 48, 64, 128, 256)
$images = [Collections.Generic.List[byte[]]]::new()
foreach ($size in $sizes) {
    $bitmap = [Drawing.Bitmap]::new($size,$size)
    $graphics = [Drawing.Graphics]::FromImage($bitmap)
    $graphics.SmoothingMode = 'AntiAlias'
    $graphics.ScaleTransform($size/64, $size/64)
    $shape = [Drawing.Drawing2D.GraphicsPath]::new()
    $shape.AddArc(1,1,30,30,180,90)
    $shape.AddArc(33,1,30,30,270,90)
    $shape.AddArc(33,33,30,30,0,90)
    $shape.AddArc(1,33,30,30,90,90)
    $shape.CloseFigure()
    $gradient = [Drawing.Drawing2D.LinearGradientBrush]::new([Drawing.Point]::new(6,2),[Drawing.Point]::new(55,64),
        [Drawing.Color]::FromArgb(36,166,210), [Drawing.Color]::FromArgb(57,55,184))
    $graphics.FillPath($gradient,$shape)
    $pen = [Drawing.Pen]::new([Drawing.Color]::White,5)
    $pen.StartCap = 'Round'
    $pen.EndCap = 'Round'
    $x = 14
    foreach ($height in @(5,14,8,18,6)) {
        $graphics.DrawLine($pen,$x,(32-$height),$x,(32+$height))
        $x += 9
    }
    $stream = [IO.MemoryStream]::new()
    $bitmap.Save($stream,[Drawing.Imaging.ImageFormat]::Png)
    $images.Add($stream.ToArray())
    foreach ($d in @($stream,$pen,$gradient,$shape,$graphics,$bitmap)) { $d.Dispose() }
}
$writer = [IO.BinaryWriter]::new([IO.File]::Create($Output))
try {
    $writer.Write([uint16]0)
    $writer.Write([uint16]1)
    $writer.Write([uint16]$sizes.Count)
    $offset = 6 + 16 * $sizes.Count
    for ($i=0; $i -lt $sizes.Count; $i++) {
        $writer.Write([byte]($sizes[$i] % 256))
        $writer.Write([byte]($sizes[$i] % 256))
        $writer.Write([uint16]0)
        $writer.Write([uint16]1)
        $writer.Write([uint16]32)
        $writer.Write([int]$images[$i].Length)
        $writer.Write([int]$offset)
        $offset += $images[$i].Length
    }
    foreach ($image in $images) { $writer.Write([byte[]]$image) }
} finally { $writer.Dispose() }
