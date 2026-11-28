# Copyright (C) 2026 Gordon
# SPDX-License-Identifier: MPL-2.0
# Generate transparent monochrome railcar icons for the notification area.
[CmdletBinding()]
param([string]$OutputDirectory)

$ErrorActionPreference = 'Stop'
if (-not $OutputDirectory) { $OutputDirectory = Join-Path $PSScriptRoot '..\Synctrain.App\Assets' }
$target = Get-Item -LiteralPath $OutputDirectory
if ($target -isnot [System.IO.DirectoryInfo]) { throw 'The output path must be a filesystem directory.' }
$OutputDirectory = $target.FullName

Add-Type -AssemblyName System.Drawing
$sizes = @(16, 20, 24, 28, 32, 36, 40, 48, 56, 64)

foreach ($name in @('Black', 'White')) {
    $color = [System.Drawing.Color]::FromName($name)
    $brush = [System.Drawing.SolidBrush]::new($color)
    $frames = [System.Collections.Generic.List[byte[]]]::new()
    try {
        foreach ($size in $sizes) {
            $frame = [System.Drawing.Bitmap]::new($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
            $graphics = [System.Drawing.Graphics]::FromImage($frame)
            $png = [System.IO.MemoryStream]::new()
            try {
                $graphics.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
                $graphics.ScaleTransform($size / 32.0, $size / 32.0)
                # The three slanted sushi pieces sit above the railcar's rim.
                for ($left = 6; $left -le 20; $left += 7) {
                    $piece = [System.Drawing.PointF[]]@(
                        [System.Drawing.PointF]::new($left, 12)
                        [System.Drawing.PointF]::new(($left + 2), 5)
                        [System.Drawing.PointF]::new(($left + 7), 7)
                        [System.Drawing.PointF]::new(($left + 6), 12)
                    )
                    $graphics.FillPolygon($brush, $piece)
                }
                $body = [System.Drawing.PointF[]]@(
                    [System.Drawing.PointF]::new(2, 14)
                    [System.Drawing.PointF]::new(30, 14)
                    [System.Drawing.PointF]::new(28, 23)
                    [System.Drawing.PointF]::new(4, 23)
                )
                $graphics.FillPolygon($brush, $body)
                $graphics.FillEllipse($brush, 6, 21, 7, 7)
                $graphics.FillEllipse($brush, 19, 21, 7, 7)
                $frame.Save($png, [System.Drawing.Imaging.ImageFormat]::Png)
                $frames.Add($png.ToArray())
            } finally {
                $png.Dispose()
                $graphics.Dispose()
                $frame.Dispose()
            }
        }

        $stream = [System.IO.File]::Create((Join-Path $OutputDirectory "Tray${name}.ico"))
        $writer = [System.IO.BinaryWriter]::new($stream)
        try {
            $writer.Write([uint16]0)
            $writer.Write([uint16]1)
            $writer.Write([uint16]$sizes.Count)
            $offset = 6 + 16 * $sizes.Count
            for ($index = 0; $index -lt $sizes.Count; $index++) {
                $writer.Write([byte]$sizes[$index])
                $writer.Write([byte]$sizes[$index])
                $writer.Write([uint16]0)
                $writer.Write([uint16]1)
                $writer.Write([uint16]32)
                $writer.Write([uint32]$frames[$index].Length)
                $writer.Write([uint32]$offset)
                $offset += $frames[$index].Length
            }
            foreach ($frame in $frames) { $writer.Write($frame) }
        } finally {
            $writer.Dispose()
        }
    } finally {
        $brush.Dispose()
    }
}
