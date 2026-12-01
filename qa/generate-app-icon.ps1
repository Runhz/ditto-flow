param(
    [string]$OutputPath = (Join-Path $PSScriptRoot '..\Assets\DittoFlow.ico'),
    [string]$PreviewPath = (Join-Path $PSScriptRoot '..\design-qa\DittoFlow-icon-preview.png')
)

$ErrorActionPreference = 'Stop'
chcp 65001 > $null
[Console]::InputEncoding = [System.Text.UTF8Encoding]::new($false)
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$OutputEncoding = [System.Text.UTF8Encoding]::new($false)

try {
    Add-Type -AssemblyName System.Drawing.Common -ErrorAction Stop
} catch {
    Add-Type -AssemblyName System.Drawing -ErrorAction Stop
}

function New-RoundedRectanglePath {
    param(
        [System.Drawing.RectangleF]$Rectangle,
        [float]$Radius
    )

    $path = [System.Drawing.Drawing2D.GraphicsPath]::new()
    $r = [Math]::Min($Radius, [Math]::Min($Rectangle.Width, $Rectangle.Height) / 2.0)
    $diameter = $r * 2.0
    if ($diameter -le 0.01) {
        $path.AddRectangle($Rectangle)
        return $path
    }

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
        $isSmall = $Size -le 24

        # 1. Base canvas: matte warm obsidian squircle (#181614) with subtle warm rim (#38332E)
        if ($isSmall) {
            $outer = [System.Drawing.RectangleF]::new(6 * $scale, 6 * $scale, 244 * $scale, 244 * $scale)
            $outerRadius = 56 * $scale
        } else {
            $outer = [System.Drawing.RectangleF]::new(10 * $scale, 10 * $scale, 236 * $scale, 236 * $scale)
            $outerRadius = 60 * $scale
        }

        $outerPath = New-RoundedRectanglePath $outer $outerRadius
        try {
            $baseGrad = [System.Drawing.Drawing2D.LinearGradientBrush]::new(
                $outer,
                [System.Drawing.ColorTranslator]::FromHtml('#1B1916'),
                [System.Drawing.ColorTranslator]::FromHtml('#151311'),
                90.0)
            $baseGrad.WrapMode = [System.Drawing.Drawing2D.WrapMode]::TileFlipXY
            try { $graphics.FillPath($baseGrad, $outerPath) } finally { $baseGrad.Dispose() }

            $savedClip = $graphics.Clip
            $graphics.SetClip($outerPath)
            try {
                # Subtle architectural top warmth sheen (TileFlipXY avoids GDI+ wrap seam)
                $sheenRect = [System.Drawing.RectangleF]::new($outer.X, $outer.Y, $outer.Width, $outer.Height * 0.55)
                $sheen = [System.Drawing.Drawing2D.LinearGradientBrush]::new(
                    $sheenRect,
                    [System.Drawing.Color]::FromArgb(18, 250, 248, 242),
                    [System.Drawing.Color]::FromArgb(0, 250, 248, 242),
                    90.0)
                $sheen.WrapMode = [System.Drawing.Drawing2D.WrapMode]::TileFlipXY
                try { $graphics.FillPath($sheen, $outerPath) } finally { $sheen.Dispose() }

                # Subtle architectural warm highlight rim (#38332E)
                if ($Size -ge 24) {
                    $rimWidth = [Math]::Max(1.0, 2.4 * $scale)
                    $inset = $rimWidth * 0.5
                    $rimRect = [System.Drawing.RectangleF]::new(
                        $outer.X + $inset,
                        $outer.Y + $inset,
                        $outer.Width - ($inset * 2.0),
                        $outer.Height - ($inset * 2.0))
                    $rimPath = New-RoundedRectanglePath $rimRect ([Math]::Max(2.0, $outerRadius - $inset))
                    try {
                        $rimPen = [System.Drawing.Pen]::new([System.Drawing.ColorTranslator]::FromHtml('#38332E'), $rimWidth)
                        try { $graphics.DrawPath($rimPen, $rimPath) } finally { $rimPen.Dispose() }
                    }
                    finally {
                        $rimPath.Dispose()
                    }
                }
            }
            finally {
                $graphics.Clip = $savedClip
                $savedClip.Dispose()
            }
        }
        finally {
            $outerPath.Dispose()
        }

        # 2. Rear tilted/offset sculptural card in luminous Claude Terracotta gradient
        # Positioned so the top clip tab silhouettes cleanly against matte obsidian
        if ($isSmall) {
            $backCenterX = 152.0 * $scale
            $backCenterY = 132.0 * $scale
            $backW = 104.0 * $scale
            $backH = 134.0 * $scale
            $backAngle = 10.0
            $backColorTop = '#F2936D'
            $backColorBottom = '#D65F38'
        } else {
            $backCenterX = 151.0 * $scale
            $backCenterY = 134.0 * $scale
            $backW = 102.0 * $scale
            $backH = 134.0 * $scale
            $backAngle = 10.5
            $backColorTop = '#E88B68'
            $backColorBottom = '#D16947'
        }

        $backLocalRect = [System.Drawing.RectangleF]::new(-$backW / 2.0, -$backH / 2.0, $backW, $backH)
        $backPath = New-RoundedRectanglePath $backLocalRect (22 * $scale)
        try {
            $state = $graphics.Save()
            try {
                $graphics.TranslateTransform($backCenterX, $backCenterY)
                $graphics.RotateTransform($backAngle)
                $terracottaGrad = [System.Drawing.Drawing2D.LinearGradientBrush]::new(
                    $backLocalRect,
                    [System.Drawing.ColorTranslator]::FromHtml($backColorTop),
                    [System.Drawing.ColorTranslator]::FromHtml($backColorBottom),
                    48.0)
                $terracottaGrad.WrapMode = [System.Drawing.Drawing2D.WrapMode]::TileFlipXY
                try { $graphics.FillPath($terracottaGrad, $backPath) } finally { $terracottaGrad.Dispose() }
            }
            finally {
                $graphics.Restore($state)
            }
        }
        finally {
            $backPath.Dispose()
        }

        # 3. Front architectural card in crisp Warm Alabaster (#FAF8F2) with clean geometric top clip tab
        if ($isSmall) {
            $sheetRect = [System.Drawing.RectangleF]::new(44 * $scale, 66 * $scale, 122 * $scale, 146 * $scale)
            $sheetRadius = 22 * $scale
            $tabRect = [System.Drawing.RectangleF]::new(76 * $scale, 46 * $scale, 58 * $scale, 28 * $scale)
            $tabRadius = 11 * $scale
        } else {
            $sheetRect = [System.Drawing.RectangleF]::new(50 * $scale, 66 * $scale, 114 * $scale, 142 * $scale)
            $sheetRadius = 22 * $scale
            $tabRect = [System.Drawing.RectangleF]::new(80 * $scale, 47 * $scale, 54 * $scale, 27 * $scale)
            $tabRadius = 11 * $scale
        }

        # Crisp separation shadow behind front sheet so twin-sheet overlap stays razor-sharp
        if (-not $isSmall) {
            $shadowRect = [System.Drawing.RectangleF]::new(
                $sheetRect.X + (4.5 * $scale),
                $sheetRect.Y + (5.5 * $scale),
                $sheetRect.Width,
                $sheetRect.Height)
            $shadowPath = New-RoundedRectanglePath $shadowRect $sheetRadius
            try {
                $shadowBrush = [System.Drawing.SolidBrush]::new([System.Drawing.Color]::FromArgb(92, 18, 15, 12))
                try { $graphics.FillPath($shadowBrush, $shadowPath) } finally { $shadowBrush.Dispose() }
            }
            finally {
                $shadowPath.Dispose()
            }
        }

        $alabaster = [System.Drawing.ColorTranslator]::FromHtml('#FAF8F2')
        $sheetPath = New-RoundedRectanglePath $sheetRect $sheetRadius
        $tabPath = New-RoundedRectanglePath $tabRect $tabRadius
        try {
            $sheetBrush = [System.Drawing.SolidBrush]::new($alabaster)
            try {
                $graphics.FillPath($sheetBrush, $sheetPath)
                $graphics.FillPath($sheetBrush, $tabPath)
            }
            finally {
                $sheetBrush.Dispose()
            }
        }
        finally {
            $tabPath.Dispose()
            $sheetPath.Dispose()
        }

        # 4. Bold minimalist ink bars (#181614) + signature terracotta accent pill (#D97757)
        $inkColor = [System.Drawing.ColorTranslator]::FromHtml('#181614')
        if ($isSmall) {
            $barWidth = [Math]::Max(1.75, 21.0 * $scale)
            $inkPen = [System.Drawing.Pen]::new($inkColor, $barWidth)
            $inkPen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
            $inkPen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
            try {
                $graphics.DrawLine($inkPen, 68 * $scale, 114 * $scale, 142 * $scale, 114 * $scale)
                $graphics.DrawLine($inkPen, 68 * $scale, 158 * $scale, 118 * $scale, 158 * $scale)
            }
            finally {
                $inkPen.Dispose()
            }
        } else {
            $barWidth = [Math]::Max(1.8, 13.5 * $scale)
            $inkPen = [System.Drawing.Pen]::new($inkColor, $barWidth)
            $inkPen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
            $inkPen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
            try {
                $graphics.DrawLine($inkPen, 74 * $scale, 106 * $scale, 140 * $scale, 106 * $scale)
                $graphics.DrawLine($inkPen, 74 * $scale, 138 * $scale, 122 * $scale, 138 * $scale)
            }
            finally {
                $inkPen.Dispose()
            }

            $accentColor = [System.Drawing.ColorTranslator]::FromHtml('#D97757')
            $accentPen = [System.Drawing.Pen]::new($accentColor, $barWidth)
            $accentPen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
            $accentPen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
            try {
                $graphics.DrawLine($accentPen, 74 * $scale, 170 * $scale, 110 * $scale, 170 * $scale)
            }
            finally {
                $accentPen.Dispose()
            }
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
