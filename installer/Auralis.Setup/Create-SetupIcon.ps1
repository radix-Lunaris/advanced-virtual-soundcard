# Reproducible vector mark: three physical fader tracks, matching the console.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationCore, WindowsBase
$visual = New-Object Windows.Media.DrawingVisual
$drawing = $visual.RenderOpen()
function Brush([string]$Color) { return [Windows.Media.BrushConverter]::new().ConvertFromString($Color) }
$drawing.DrawRoundedRectangle((Brush '#111318'), $null, [Windows.Rect]::new(0,0,256,256), 46,46)
$track = [Windows.Media.Pen]::new((Brush '#596371'), 5)
foreach ($x in @(65,128,191)) { $drawing.DrawLine($track,[Windows.Point]::new($x,48),[Windows.Point]::new($x,208)) }
$drawing.DrawRoundedRectangle((Brush '#56D5BD'),$null,[Windows.Rect]::new(43,82,44,27),4,4)
$drawing.DrawRoundedRectangle((Brush '#56D5BD'),$null,[Windows.Rect]::new(106,135,44,27),4,4)
$drawing.DrawRoundedRectangle((Brush '#DDB16A'),$null,[Windows.Rect]::new(169,61,44,27),4,4)
$drawing.Close()
$bitmap = [Windows.Media.Imaging.RenderTargetBitmap]::new(256,256,96,96,[Windows.Media.PixelFormats]::Pbgra32)
$bitmap.Render($visual)
$encoder = [Windows.Media.Imaging.PngBitmapEncoder]::new()
$encoder.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($bitmap))
$memory = [IO.MemoryStream]::new()
$encoder.Save($memory)
$png = $memory.ToArray()
$file = [IO.File]::Create((Join-Path $PSScriptRoot 'Setup.ico'))
$writer = [IO.BinaryWriter]::new($file)
try {
    $writer.Write([UInt16]0); $writer.Write([UInt16]1); $writer.Write([UInt16]1)
    $writer.Write([byte]0); $writer.Write([byte]0); $writer.Write([byte]0); $writer.Write([byte]0)
    $writer.Write([UInt16]1); $writer.Write([UInt16]32); $writer.Write([UInt32]$png.Length); $writer.Write([UInt32]22)
    $writer.Write($png)
} finally { $writer.Dispose(); $file.Dispose(); $memory.Dispose() }
