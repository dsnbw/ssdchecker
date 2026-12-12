# Renders ssdcheck.ico (PNG frames 16-256 px) from vector artwork: SSD body + SMART pulse line.
# Usage: powershell -NoProfile -STA -File .\make-icon.ps1 [-Preview preview.png]
param([string]$Preview)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationCore, PresentationFramework, WindowsBase

function New-Art([int]$size) {
    $small = $size -le 24
    $pulse = if ($small) { 'M15,33 L24,33 L28,23 L34,43 L38,33 L49,33' } else { 'M15,33 L22,33 L26.5,23.5 L32,42.5 L36.5,28 L40,33 L49,33' }
    $stroke = if ($small) { 5 } else { 3.6 }
    $xaml = @"
<DrawingGroup xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
  <GeometryDrawing>
    <GeometryDrawing.Brush>
      <LinearGradientBrush StartPoint="0,0" EndPoint="1,1">
        <GradientStop Color="#2563EB" Offset="0"/>
        <GradientStop Color="#0D9488" Offset="1"/>
      </LinearGradientBrush>
    </GeometryDrawing.Brush>
    <GeometryDrawing.Geometry><RectangleGeometry Rect="2,2,60,60" RadiusX="14" RadiusY="14"/></GeometryDrawing.Geometry>
  </GeometryDrawing>
  <GeometryDrawing Brush="#33FFFFFF">
    <GeometryDrawing.Geometry><RectangleGeometry Rect="2,2,60,30" RadiusX="14" RadiusY="14"/></GeometryDrawing.Geometry>
  </GeometryDrawing>
  <GeometryDrawing Brush="#FFFFFF">
    <GeometryDrawing.Geometry><RectangleGeometry Rect="11,16,42,32" RadiusX="6" RadiusY="6"/></GeometryDrawing.Geometry>
  </GeometryDrawing>
  <GeometryDrawing Brush="#FFFFFF">
    <GeometryDrawing.Geometry><GeometryGroup>
      <RectangleGeometry Rect="17,11,5,6" RadiusX="1" RadiusY="1"/>
      <RectangleGeometry Rect="25,11,5,6" RadiusX="1" RadiusY="1"/>
      <RectangleGeometry Rect="33,11,5,6" RadiusX="1" RadiusY="1"/>
      <RectangleGeometry Rect="41,11,5,6" RadiusX="1" RadiusY="1"/>
    </GeometryGroup></GeometryDrawing.Geometry>
  </GeometryDrawing>
  <GeometryDrawing>
    <GeometryDrawing.Pen><Pen Brush="#1D4ED8" Thickness="$stroke" StartLineCap="Round" EndLineCap="Round" LineJoin="Round"/></GeometryDrawing.Pen>
    <GeometryDrawing.Geometry><PathGeometry Figures="$pulse"/></GeometryDrawing.Geometry>
  </GeometryDrawing>
</DrawingGroup>
"@
    $group = [Windows.Markup.XamlReader]::Parse($xaml)
    if ($small) { $group.Children.RemoveAt(3) }   # connector pins blur below 32 px
    $visual = New-Object Windows.Media.DrawingVisual
    $context = $visual.RenderOpen()
    $context.PushTransform((New-Object Windows.Media.ScaleTransform ($size / 64.0), ($size / 64.0)))
    $context.DrawDrawing($group)
    $context.Close()
    $bitmap = New-Object Windows.Media.Imaging.RenderTargetBitmap $size, $size, 96, 96, ([Windows.Media.PixelFormats]::Pbgra32)
    $bitmap.Render($visual)
    $encoder = New-Object Windows.Media.Imaging.PngBitmapEncoder
    $encoder.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($bitmap))
    $stream = New-Object IO.MemoryStream
    $encoder.Save($stream)
    return ,$stream.ToArray()
}

$sizes = 16, 20, 24, 32, 40, 48, 64, 96, 128, 256
$frames = foreach ($size in $sizes) { ,(New-Art $size) }
$out = New-Object IO.MemoryStream
$writer = New-Object IO.BinaryWriter $out
$writer.Write([uint16]0); $writer.Write([uint16]1); $writer.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $dim = if ($sizes[$i] -ge 256) { 0 } else { $sizes[$i] }
    $writer.Write([byte]$dim); $writer.Write([byte]$dim); $writer.Write([byte]0); $writer.Write([byte]0)
    $writer.Write([uint16]1); $writer.Write([uint16]32)
    $writer.Write([uint32]$frames[$i].Length); $writer.Write([uint32]$offset)
    $offset += $frames[$i].Length
}
foreach ($frame in $frames) { $writer.Write($frame) }
$writer.Flush()
[IO.File]::WriteAllBytes((Join-Path $PSScriptRoot 'ssdcheck.ico'), $out.ToArray())
if ($Preview) { [IO.File]::WriteAllBytes($Preview, $frames[$sizes.IndexOf(128)]) }
"ssdcheck.ico: $($sizes.Count) frames, $($out.Length) bytes"
