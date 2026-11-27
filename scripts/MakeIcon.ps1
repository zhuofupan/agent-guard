$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$sizes = @(16, 24, 32, 48, 64, 128, 256)
$frames = foreach ($size in $sizes) {
    $image = [Drawing.Bitmap]::new($size, $size)
    $graphics = [Drawing.Graphics]::FromImage($image)
    $graphics.SmoothingMode = 'AntiAlias'
    $graphics.ScaleTransform($size / 64, $size / 64)
    $tile = [Drawing.Drawing2D.GraphicsPath]::new()
    $tile.AddArc(2, 2, 28, 28, 180, 90)
    $tile.AddArc(34, 2, 28, 28, 270, 90)
    $tile.AddArc(34, 34, 28, 28, 0, 90)
    $tile.AddArc(2, 34, 28, 28, 90, 90)
    $tile.CloseFigure()
    $gradient = [Drawing.Drawing2D.LinearGradientBrush]::new([Drawing.Rectangle]::new(2,2,60,60),[Drawing.Color]::FromArgb(44,162,224),[Drawing.Color]::FromArgb(38,79,171),45)
    $graphics.FillPath($gradient, $tile)
    $glass = [Drawing.Drawing2D.GraphicsPath]::new()
    $glass.AddLine(15, 15, 49, 15)
    $glass.AddLine(49, 15, 44, 46)
    $glass.AddBezier(44, 46, 43.5, 49, 42, 50, 39, 50)
    $glass.AddLine(39, 50, 25, 50)
    $glass.AddBezier(25, 50, 22, 50, 20.5, 49, 20, 46)
    $glass.CloseFigure()
    $water = [Drawing.Drawing2D.GraphicsPath]::new()
    $water.AddBezier(17, 30, 28, 22, 35, 37, 47, 29)
    $water.AddLine(47, 29, 43, 50)
    $water.AddLine(43, 50, 21, 50)
    $water.CloseFigure()
    $aqua = [Drawing.SolidBrush]::new([Drawing.Color]::FromArgb(123, 244, 231))
    $white = [Drawing.Pen]::new([Drawing.Color]::White, 4.5)
    $white.LineJoin = 'Round'
    $graphics.FillPath($aqua, $water)
    $graphics.DrawPath($white, $glass)
    if ($size -ge 32) { $graphics.FillEllipse([Drawing.Brushes]::White, 35, 36, 4, 4) }
    $stream = [IO.MemoryStream]::new()
    $image.Save($stream, [Drawing.Imaging.ImageFormat]::Png)
    if ($size -eq 256) { $image.Save((Join-Path $PSScriptRoot 'icon-preview.png'), [Drawing.Imaging.ImageFormat]::Png) }
    if ($size -eq 16) { $image.Save((Join-Path $PSScriptRoot 'icon-tray-preview.png'), [Drawing.Imaging.ImageFormat]::Png) }
    ,$stream.ToArray()
    $stream.Dispose(); $graphics.Dispose(); $image.Dispose(); $gradient.Dispose(); $tile.Dispose(); $glass.Dispose(); $water.Dispose(); $aqua.Dispose(); $white.Dispose()
}
$file = [IO.BinaryWriter]::new([IO.File]::Create((Join-Path $PSScriptRoot 'AgentGuard.ico')))
$file.Write([uint16]0); $file.Write([uint16]1); $file.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($index = 0; $index -lt $sizes.Count; $index++) {
    $side = [byte]($sizes[$index] % 256)
    $file.Write($side); $file.Write($side); $file.Write([uint16]0)
    $file.Write([uint16]1); $file.Write([uint16]32)
    $file.Write([uint32]$frames[$index].Length); $file.Write([uint32]$offset)
    $offset += $frames[$index].Length
}
foreach ($frame in $frames) { $file.Write([byte[]]$frame) }
$file.Dispose()
