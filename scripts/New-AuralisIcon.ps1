[CmdletBinding()]
param([string]$OutputDirectory = (Join-Path $PSScriptRoot '../assets/branding'))

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
[IO.Directory]::CreateDirectory($OutputDirectory) | Out-Null

function New-RoundedRectanglePath([single]$X, [single]$Y, [single]$Width, [single]$Height, [single]$Radius) {
    $shape = [Drawing.Drawing2D.GraphicsPath]::new()
    $diameter = 2 * $Radius
    $shape.AddArc($X, $Y, $diameter, $diameter, 180, 90)
    $shape.AddArc($X + $Width - $diameter, $Y, $diameter, $diameter, 270, 90)
    $shape.AddArc($X + $Width - $diameter, $Y + $Height - $diameter, $diameter, $diameter, 0, 90)
    $shape.AddArc($X, $Y + $Height - $diameter, $diameter, $diameter, 90, 90)
    $shape.CloseFigure()
    return ,$shape
}

function Fill-RoundedRectangle($Graphics, $Brush, [single]$X, [single]$Y, [single]$Width, [single]$Height, [single]$Radius) {
    $shape = New-RoundedRectanglePath $X $Y $Width $Height $Radius
    try { $Graphics.FillPath($Brush, $shape) } finally { $shape.Dispose() }
}

function New-IconBitmap([int]$Size) {
    # The shapes exactly mirror auralis-mark.svg. Supersampling is rendering the
    # original vector design, rather than modifying a generated bitmap.
    $renderSize = [Math]::Max(1024, $Size * 4)
    $canvas = [Drawing.Bitmap]::new($renderSize, $renderSize, [Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $graphics = [Drawing.Graphics]::FromImage($canvas)
    $graphite = [Drawing.SolidBrush]::new([Drawing.ColorTranslator]::FromHtml('#171f24'))
    $teal = [Drawing.SolidBrush]::new([Drawing.ColorTranslator]::FromHtml('#56d5bd'))
    $handle = [Drawing.SolidBrush]::new([Drawing.ColorTranslator]::FromHtml('#c4fff3'))
    $outline = [Drawing.Pen]::new([Drawing.ColorTranslator]::FromHtml('#354b4d'), 1)
    try {
        $graphics.Clear([Drawing.Color]::Transparent)
        $graphics.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::AntiAlias
        $graphics.PixelOffsetMode = [Drawing.Drawing2D.PixelOffsetMode]::HighQuality
        $graphics.ScaleTransform($renderSize / 64.0, $renderSize / 64.0)
        Fill-RoundedRectangle $graphics $graphite 2 2 60 60 14
        $tile = New-RoundedRectanglePath 2 2 60 60 14
        try { $graphics.DrawPath($outline, $tile) } finally { $tile.Dispose() }
        Fill-RoundedRectangle $graphics $teal 15 22 6 28 3
        Fill-RoundedRectangle $graphics $teal 29 13 6 37 3
        Fill-RoundedRectangle $graphics $teal 43 18 6 32 3
        Fill-RoundedRectangle $graphics $graphite 10 28 16 10 4
        Fill-RoundedRectangle $graphics $graphite 24 20 16 10 4
        Fill-RoundedRectangle $graphics $graphite 38 35 16 10 4
        Fill-RoundedRectangle $graphics $handle 11 30 14 6 3
        Fill-RoundedRectangle $graphics $handle 25 22 14 6 3
        Fill-RoundedRectangle $graphics $handle 39 37 14 6 3
        $bitmap = [Drawing.Bitmap]::new($Size, $Size, [Drawing.Imaging.PixelFormat]::Format32bppArgb)
        $resampler = [Drawing.Graphics]::FromImage($bitmap)
        try {
            $resampler.CompositingMode = [Drawing.Drawing2D.CompositingMode]::SourceCopy
            $resampler.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
            $resampler.PixelOffsetMode = [Drawing.Drawing2D.PixelOffsetMode]::HighQuality
            $resampler.DrawImage($canvas, 0, 0, $Size, $Size)
        } finally { $resampler.Dispose() }
        return ,$bitmap
    } finally {
        $graphics.Dispose(); $canvas.Dispose()
        $graphite.Dispose(); $teal.Dispose(); $handle.Dispose(); $outline.Dispose()
    }
}

$sizes = @(16, 20, 24, 32, 40, 48, 64, 128, 256)
$frames = @()
foreach ($size in $sizes) {
    $bitmap = New-IconBitmap $size
    $stream = [IO.MemoryStream]::new()
    try {
        $bitmap.Save($stream, [Drawing.Imaging.ImageFormat]::Png)
        $bytes = $stream.ToArray()
        [IO.File]::WriteAllBytes((Join-Path $OutputDirectory "auralis-$size.png"), $bytes)
        $frames += [pscustomobject]@{ Size = $size; Bytes = $bytes }
    } finally { $bitmap.Dispose(); $stream.Dispose() }
}
$source = New-IconBitmap 1024
try { $source.Save((Join-Path $OutputDirectory 'auralis-icon-source.png'), [Drawing.Imaging.ImageFormat]::Png) } finally { $source.Dispose() }

# ICO embeds a PNG frame per size; Windows Vista and newer decode these natively.
$icoPath = Join-Path $OutputDirectory 'auralis.ico'
$icoStream = [IO.File]::Create($icoPath)
$writer = [IO.BinaryWriter]::new($icoStream)
try {
    $writer.Write([uint16]0); $writer.Write([uint16]1); $writer.Write([uint16]$frames.Count)
    $offset = 6 + 16 * $frames.Count
    foreach ($frame in $frames) {
        $side = if ($frame.Size -eq 256) { 0 } else { $frame.Size }
        $writer.Write([byte]$side); $writer.Write([byte]$side)
        $writer.Write([byte]0); $writer.Write([byte]0)
        $writer.Write([uint16]1); $writer.Write([uint16]32)
        $writer.Write([uint32]$frame.Bytes.Length); $writer.Write([uint32]$offset)
        $offset += $frame.Bytes.Length
    }
    foreach ($frame in $frames) { $writer.Write([byte[]]$frame.Bytes) }
} finally { $writer.Dispose(); $icoStream.Dispose() }

# Preview the true small frames against both common taskbar backgrounds.
$preview = [Drawing.Bitmap]::new(720, 236, [Drawing.Imaging.PixelFormat]::Format32bppArgb)
$previewGraphics = [Drawing.Graphics]::FromImage($preview)
$darkBrush = [Drawing.SolidBrush]::new([Drawing.ColorTranslator]::FromHtml('#101418'))
$lightBrush = [Drawing.SolidBrush]::new([Drawing.ColorTranslator]::FromHtml('#edf0f2'))
$font = [Drawing.Font]::new('Segoe UI', 10)
try {
    $previewGraphics.FillRectangle($darkBrush, 0, 0, 720, 118)
    $previewGraphics.FillRectangle($lightBrush, 0, 118, 720, 118)
    $previewSizes = @(16, 20, 24, 32, 40, 48, 64)
    for ($index = 0; $index -lt $previewSizes.Count; $index++) {
        $size = $previewSizes[$index]; $bitmap = New-IconBitmap $size
        try {
            foreach ($row in @(0, 1)) {
                $x = $index * 100 + 50 - $size / 2; $y = $row * 118 + 12 + (64 - $size) / 2
                $previewGraphics.DrawImageUnscaled($bitmap, [int]$x, [int]$y)
                $textBrush = if ($row -eq 0) { $lightBrush } else { $darkBrush }
                $previewGraphics.DrawString("${size}px", $font, $textBrush, [single]($index * 100 + 34), [single]($row * 118 + 85))
            }
        } finally { $bitmap.Dispose() }
    }
    $preview.Save((Join-Path $OutputDirectory 'auralis-icon-preview.png'), [Drawing.Imaging.ImageFormat]::Png)
} finally { $previewGraphics.Dispose(); $preview.Dispose(); $darkBrush.Dispose(); $lightBrush.Dispose(); $font.Dispose() }

[pscustomobject]@{ Icon = $icoPath; Frames = $sizes; Source = (Join-Path $OutputDirectory 'auralis-icon-source.png') } | ConvertTo-Json
