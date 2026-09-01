param(
    [string]$OutputPath = (Join-Path $PSScriptRoot '..\Assets\DittoFlow.ico'),
    [string]$PreviewPath = (Join-Path $PSScriptRoot '..\design-qa\DittoFlow-icon-preview.png')
)

$ErrorActionPreference = 'Stop'
chcp 65001 > $null
[Console]::InputEncoding = [System.Text.UTF8Encoding]::new($false)
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$OutputEncoding = [System.Text.UTF8Encoding]::new($false)

Add-Type -AssemblyName System.Drawing.Common

function New-RoundedRectanglePath {
    param(
        [System.Drawing.RectangleF]$Rectangle,
        [float]$Radius
    )

    $path = [System.Drawing.Drawing2D.GraphicsPath]::new()
    $diameter = $Radius * 2
    $arc = [System.Drawing.RectangleF]::new($Rectangle.X, $Rectangle.Y, $diameter, $diameter)
    $path.AddArc($arc, 180, 90)
    $arc.X = $Rectangle.Right - $diameter
    $path.AddArc($arc, 270, 90)
    $arc.Y = $Rectangle.Bottom - $diameter
    $path.AddArc($arc, 0, 90)
    $arc.X = $Rectangle.X
    $path.AddArc($arc, 90, 90)
    $path.CloseFigure()
    return $path
}

function New-DittoFlowBitmap {
    param([int]$Size)

    $bitmap = [System.Drawing.Bitmap]::new($Size, $Size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $bitmap.SetResolution(96, 96)
    $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
    try {
        $graphics.Clear([System.Drawing.Color]::Transparent)
        $graphics.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
        $graphics.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
        $graphics.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic

        $scale = $Size / 256.0
        $outer = [System.Drawing.RectangleF]::new(10 * $scale, 10 * $scale, 236 * $scale, 236 * $scale)
        $outerPath = New-RoundedRectanglePath $outer (58 * $scale)
        try {
            $gradient = [System.Drawing.Drawing2D.LinearGradientBrush]::new(
                $outer,
                [System.Drawing.ColorTranslator]::FromHtml('#00A6FF'),
                [System.Drawing.ColorTranslator]::FromHtml('#6D4CFF'),
                52.0)
            try { $graphics.FillPath($gradient, $outerPath) } finally { $gradient.Dispose() }

            $highlight = [System.Drawing.Drawing2D.LinearGradientBrush]::new(
                [System.Drawing.RectangleF]::new(18 * $scale, 18 * $scale, 220 * $scale, 110 * $scale),
                [System.Drawing.Color]::FromArgb(120, 255, 255, 255),
                [System.Drawing.Color]::FromArgb(0, 255, 255, 255),
                90.0)
            try { $graphics.FillPath($highlight, $outerPath) } finally { $highlight.Dispose() }

            if ($Size -ge 32) {
                $rimPen = [System.Drawing.Pen]::new([System.Drawing.Color]::FromArgb(105, 255, 255, 255), [Math]::Max(1.0, 2.0 * $scale))
                try { $graphics.DrawPath($rimPen, $outerPath) } finally { $rimPen.Dispose() }
            }
        }
        finally {
            $outerPath.Dispose()
        }

        $backRect = [System.Drawing.RectangleF]::new(86 * $scale, 48 * $scale, 112 * $scale, 150 * $scale)
        $backPath = New-RoundedRectanglePath $backRect (25 * $scale)
        try {
            $backBrush = [System.Drawing.SolidBrush]::new([System.Drawing.Color]::FromArgb(88, 255, 255, 255))
            try { $graphics.FillPath($backBrush, $backPath) } finally { $backBrush.Dispose() }
        }
        finally {
            $backPath.Dispose()
        }

        $sheetRect = [System.Drawing.RectangleF]::new(57 * $scale, 64 * $scale, 128 * $scale, 150 * $scale)
        $sheetPath = New-RoundedRectanglePath $sheetRect (27 * $scale)
        try {
            $sheetBrush = [System.Drawing.SolidBrush]::new([System.Drawing.Color]::FromArgb(246, 255, 255, 255))
            try { $graphics.FillPath($sheetBrush, $sheetPath) } finally { $sheetBrush.Dispose() }
        }
        finally {
            $sheetPath.Dispose()
        }

        $tabRect = [System.Drawing.RectangleF]::new(91 * $scale, 47 * $scale, 62 * $scale, 36 * $scale)
        $tabPath = New-RoundedRectanglePath $tabRect (18 * $scale)
        try {
            $tabBrush = [System.Drawing.SolidBrush]::new([System.Drawing.Color]::White)
            try { $graphics.FillPath($tabBrush, $tabPath) } finally { $tabBrush.Dispose() }
        }
        finally {
            $tabPath.Dispose()
        }

        $lineColor = [System.Drawing.Color]::FromArgb(205, 66, 104, 244)
        $lineWidth = [Math]::Max(1.2, 12 * $scale)
        $linePen = [System.Drawing.Pen]::new($lineColor, $lineWidth)
        $linePen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
        $linePen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
        try {
            $graphics.DrawLine($linePen, 84 * $scale, 112 * $scale, 158 * $scale, 112 * $scale)
            $graphics.DrawLine($linePen, 84 * $scale, 145 * $scale, 143 * $scale, 145 * $scale)
            $graphics.DrawLine($linePen, 84 * $scale, 178 * $scale, 128 * $scale, 178 * $scale)
        }
        finally {
            $linePen.Dispose()
        }
    }
    finally {
        $graphics.Dispose()
    }

    return $bitmap
}

$resolvedOutput = [System.IO.Path]::GetFullPath($OutputPath)
$outputDirectory = [System.IO.Path]::GetDirectoryName($resolvedOutput)
[System.IO.Directory]::CreateDirectory($outputDirectory) | Out-Null

$sizes = @(16, 20, 24, 32, 40, 48, 64, 128, 256)
$frames = foreach ($size in $sizes) {
    $bitmap = New-DittoFlowBitmap $size
    try {
        $stream = [System.IO.MemoryStream]::new()
        try {
            $bitmap.Save($stream, [System.Drawing.Imaging.ImageFormat]::Png)
            [pscustomobject]@{ Size = $size; Bytes = $stream.ToArray() }
        }
        finally {
            $stream.Dispose()
        }
    }
    finally {
        $bitmap.Dispose()
    }
}

$iconStream = [System.IO.MemoryStream]::new()
$writer = [System.IO.BinaryWriter]::new($iconStream)
try {
    $writer.Write([uint16]0)
    $writer.Write([uint16]1)
    $writer.Write([uint16]$frames.Count)
    $offset = 6 + (16 * $frames.Count)
    foreach ($frame in $frames) {
        $dimension = if ($frame.Size -eq 256) { [byte]0 } else { [byte]$frame.Size }
        $writer.Write($dimension)
        $writer.Write($dimension)
        $writer.Write([byte]0)
        $writer.Write([byte]0)
        $writer.Write([uint16]1)
        $writer.Write([uint16]32)
        $writer.Write([uint32]$frame.Bytes.Length)
        $writer.Write([uint32]$offset)
        $offset += $frame.Bytes.Length
    }
    foreach ($frame in $frames) {
        $writer.Write($frame.Bytes)
    }
    $writer.Flush()
    [System.IO.File]::WriteAllBytes($resolvedOutput, $iconStream.ToArray())
}
finally {
    $writer.Dispose()
    $iconStream.Dispose()
}

$resolvedPreview = [System.IO.Path]::GetFullPath($PreviewPath)
[System.IO.Directory]::CreateDirectory([System.IO.Path]::GetDirectoryName($resolvedPreview)) | Out-Null
$preview = New-DittoFlowBitmap 512
try { $preview.Save($resolvedPreview, [System.Drawing.Imaging.ImageFormat]::Png) } finally { $preview.Dispose() }

[pscustomobject]@{
    Icon = $resolvedOutput
    Preview = $resolvedPreview
    Sizes = $sizes -join ', '
}
