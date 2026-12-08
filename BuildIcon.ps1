# Renders the app's SVG shapes with WPF and writes a multi-resolution Windows icon.
param(
    [string] $SvgPath = (Join-Path $PSScriptRoot 'SystemMonitor.svg'),
    [string] $IconPath = (Join-Path $PSScriptRoot 'SystemMonitor.ico')
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName WindowsBase, PresentationCore
[xml] $svg = Get-Content -LiteralPath $SvgPath -Raw
$root = $svg.DocumentElement
$view = $root.GetAttribute('viewBox').Split(' ', [StringSplitOptions]::RemoveEmptyEntries)
$width = [double] $view[2]
$height = [double] $view[3]
$gradients = @{}

function Get-Brush([string] $paint, [double] $opacity) {
    if (!$paint -or $paint -eq 'none') { return $null }
    if ($paint -match '^url\(#(.+)\)$') { return $gradients[$Matches[1]] }
    $brush = [Windows.Media.SolidColorBrush]::new([Windows.Media.ColorConverter]::ConvertFromString($paint))
    $brush.Opacity = $opacity
    return $brush
}

foreach ($gradient in $root.SelectNodes('*[local-name()="defs"]/*[local-name()="linearGradient"]')) {
    $brush = [Windows.Media.LinearGradientBrush]::new()
    $brush.StartPoint = [Windows.Point]::new([double] $gradient.GetAttribute('x1'), [double] $gradient.GetAttribute('y1'))
    $brush.EndPoint = [Windows.Point]::new([double] $gradient.GetAttribute('x2'), [double] $gradient.GetAttribute('y2'))
    foreach ($stop in $gradient.SelectNodes('*[local-name()="stop"]')) {
        $color = [Windows.Media.ColorConverter]::ConvertFromString($stop.GetAttribute('stop-color'))
        $brush.GradientStops.Add([Windows.Media.GradientStop]::new($color, [double] $stop.GetAttribute('offset')))
    }
    $gradients[$gradient.GetAttribute('id')] = $brush
}

$images = @()
foreach ($size in @(16, 20, 24, 32, 40, 48, 64, 96, 128, 256)) {
    $visual = [Windows.Media.DrawingVisual]::new()
    $draw = $visual.RenderOpen()
    $draw.PushTransform([Windows.Media.ScaleTransform]::new($size / $width, $size / $height))
    foreach ($shape in $root.ChildNodes) {
        if ($shape.LocalName -notin @('rect', 'path', 'circle')) { continue }
        $opacity = if ($shape.HasAttribute('opacity')) { [double] $shape.GetAttribute('opacity') } else { 1 }
        $fill = Get-Brush $shape.GetAttribute('fill') $opacity
        $stroke = Get-Brush $shape.GetAttribute('stroke') $opacity
        $pen = $null
        if ($stroke) {
            $pen = [Windows.Media.Pen]::new($stroke, [double] $shape.GetAttribute('stroke-width'))
            if ($shape.GetAttribute('stroke-linecap') -eq 'round') { $pen.StartLineCap = 'Round'; $pen.EndLineCap = 'Round' }
            if ($shape.GetAttribute('stroke-linejoin') -eq 'round') { $pen.LineJoin = 'Round' }
        }
        switch ($shape.LocalName) {
            'rect' {
                $rect = [Windows.Rect]::new([double] $shape.GetAttribute('x'), [double] $shape.GetAttribute('y'),
                    [double] $shape.GetAttribute('width'), [double] $shape.GetAttribute('height'))
                $radius = [double] $shape.GetAttribute('rx')
                $draw.DrawRoundedRectangle($fill, $pen, $rect, $radius, $radius)
            }
            'path' { $draw.DrawGeometry($fill, $pen, [Windows.Media.Geometry]::Parse($shape.GetAttribute('d'))) }
            'circle' {
                $point = [Windows.Point]::new([double] $shape.GetAttribute('cx'), [double] $shape.GetAttribute('cy'))
                $radius = [double] $shape.GetAttribute('r')
                $draw.DrawEllipse($fill, $pen, $point, $radius, $radius)
            }
        }
    }
    $draw.Pop()
    $draw.Close()
    $bitmap = [Windows.Media.Imaging.RenderTargetBitmap]::new($size, $size, 96, 96, [Windows.Media.PixelFormats]::Pbgra32)
    $bitmap.Render($visual)
    $encoder = [Windows.Media.Imaging.PngBitmapEncoder]::new()
    $encoder.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($bitmap))
    $stream = [IO.MemoryStream]::new()
    try {
        $encoder.Save($stream)
        $images += @{ Size = $size; Bytes = $stream.ToArray() }
    } finally { $stream.Dispose() }
}

$file = [IO.File]::Create($IconPath)
$writer = [IO.BinaryWriter]::new($file)
try {
    $writer.Write([uint16] 0)
    $writer.Write([uint16] 1)
    $writer.Write([uint16] $images.Count)
    $offset = 6 + 16 * $images.Count
    foreach ($image in $images) {
        $dimension = [byte] ($image.Size % 256)
        $writer.Write($dimension)
        $writer.Write($dimension)
        $writer.Write([uint16] 0)
        $writer.Write([uint16] 1)
        $writer.Write([uint16] 32)
        $writer.Write([uint32] $image.Bytes.Length)
        $writer.Write([uint32] $offset)
        $offset += $image.Bytes.Length
    }
    foreach ($image in $images) { $writer.Write([byte[]] $image.Bytes) }
} finally { $writer.Dispose() }
