[CmdletBinding()]
param(
    [string]$OutputDirectory = ''
)

$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $OutputDirectory = Join-Path (Split-Path -Parent $PSScriptRoot) 'src\ChargePilot.App\Assets'
}
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null

Add-Type -AssemblyName PresentationCore,PresentationFramework,WindowsBase

# Single canonical 24x24 vector geometry matching Assets\ChargePilot.svg and Themes\Icons.xaml.
# The inner bolt sits well inside the shield bounds (y = 6.4..17.6 vs shield y = 1.8..22.2)
# so it never clips or slices through the shield outline at any icon resolution.
$shieldPath = 'M12,1.8 L20.2,5.1 V11.3 C20.2,16.7 16.9,20.3 12,22.2 C7.1,20.3 3.8,16.7 3.8,11.3 V5.1 Z'
$innerRimPath = 'M12,2.55 L19.45,5.58 V11.3 C19.45,16.25 16.45,19.55 12,21.35 C7.55,19.55 4.55,16.25 4.55,11.3 V5.58 Z'
$boltPath = 'M13.05,6.4 L8.55,12.55 H11.75 L10.95,17.6 L15.45,11.45 H12.25 Z'

$shield = [System.Windows.Media.Geometry]::Parse($shieldPath)
$innerRim = [System.Windows.Media.Geometry]::Parse($innerRimPath)
$bolt = [System.Windows.Media.Geometry]::Parse($boltPath)
$shield.Freeze()
$innerRim.Freeze()
$bolt.Freeze()

$shieldGradient = [System.Windows.Media.LinearGradientBrush]::new(
    [System.Windows.Media.Color]::FromRgb(43, 131, 243),
    [System.Windows.Media.Color]::FromRgb(20, 88, 200),
    [System.Windows.Point]::new(0.5, 0.0),
    [System.Windows.Point]::new(0.5, 1.0))
$shieldGradient.Freeze()

$flatShieldBrush = [System.Windows.Media.SolidColorBrush]::new([System.Windows.Media.Color]::FromRgb(31, 114, 232))
$flatShieldBrush.Freeze()

$rimBrush = [System.Windows.Media.SolidColorBrush]::new([System.Windows.Media.Color]::FromArgb(115, 133, 188, 255))
$rimBrush.Freeze()
$rimPen = [System.Windows.Media.Pen]::new($rimBrush, 0.65)
$rimPen.Freeze()

$whiteBrush = [System.Windows.Media.Brushes]::White
$sizes = @(16, 20, 24, 32, 40, 48, 64, 128, 256)

function New-IconPngBytes {
    param([Parameter(Mandatory = $true)][int]$Size)

    $visual = [System.Windows.Media.DrawingVisual]::new()
    $drawing = $visual.RenderOpen()
    $scale = $Size / 24.0
    $drawing.PushTransform([System.Windows.Media.ScaleTransform]::new($scale, $scale))

    if ($Size -le 20) {
        $drawing.DrawGeometry($flatShieldBrush, $null, $shield)
    }
    else {
        $drawing.DrawGeometry($shieldGradient, $null, $shield)
        $drawing.DrawGeometry($null, $rimPen, $innerRim)
    }

    $drawing.DrawGeometry($whiteBrush, $null, $bolt)
    $drawing.Pop()
    $drawing.Close()

    $bitmap = [System.Windows.Media.Imaging.RenderTargetBitmap]::new(
        $Size,
        $Size,
        96,
        96,
        [System.Windows.Media.PixelFormats]::Pbgra32)
    $bitmap.Render($visual)
    $encoder = [System.Windows.Media.Imaging.PngBitmapEncoder]::new()
    $encoder.Frames.Add([System.Windows.Media.Imaging.BitmapFrame]::Create($bitmap))
    $stream = [IO.MemoryStream]::new()
    try {
        $encoder.Save($stream)
        return ,$stream.ToArray()
    }
    finally {
        $stream.Dispose()
    }
}

$frames = @{}
foreach ($size in $sizes) {
    $frames[$size] = New-IconPngBytes -Size $size
}

$png512 = New-IconPngBytes -Size 512
[IO.File]::WriteAllBytes((Join-Path $OutputDirectory 'ChargePilot-512.png'), $png512)

$icoPath = Join-Path $OutputDirectory 'ChargePilot.ico'
$stream = [IO.File]::Open($icoPath, [IO.FileMode]::Create, [IO.FileAccess]::Write, [IO.FileShare]::None)
try {
    $writer = [IO.BinaryWriter]::new($stream)
    $writer.Write([UInt16]0)
    $writer.Write([UInt16]1)
    $writer.Write([UInt16]$sizes.Count)
    $offset = 6 + (16 * $sizes.Count)
    foreach ($size in $sizes) {
        $bytes = $frames[$size]
        $dimension = if ($size -eq 256) { 0 } else { $size }
        $writer.Write([Byte]$dimension)
        $writer.Write([Byte]$dimension)
        $writer.Write([Byte]0)
        $writer.Write([Byte]0)
        $writer.Write([UInt16]1)
        $writer.Write([UInt16]32)
        $writer.Write([UInt32]$bytes.Length)
        $writer.Write([UInt32]$offset)
        $offset += $bytes.Length
    }
    foreach ($size in $sizes) {
        $writer.Write($frames[$size])
    }
    $writer.Flush()
    $writer.Dispose()
}
finally {
    $stream.Dispose()
}

Write-Host "Generated ChargePilot icon assets in $OutputDirectory"
Write-Host "ICO sizes: $($sizes -join ', ')"
