using System;
using System.Collections.Generic;
using SkiaSharp;

namespace RekordCore;

public sealed class RenderedAnnotationOutput : IDisposable
{
    public SKBitmap Bitmap { get; }
    public SizeD LogicalSize { get; }
    public double ScaleFactor { get; }
    /// <summary>Normalized 0..1 rectangle where the cropped image sits inside the final canvas (1x1 when padding is Off).</summary>
    public RectD ImageFrameInCanvas { get; }

    public RenderedAnnotationOutput(SKBitmap bitmap, SizeD logicalSize, double scaleFactor, RectD imageFrameInCanvas)
    {
        Bitmap = bitmap;
        LogicalSize = logicalSize;
        ScaleFactor = scaleFactor;
        ImageFrameInCanvas = imageFrameInCanvas;
    }

    public void Dispose() => Bitmap.Dispose();
}

/// <summary>
/// Pure SkiaSharp renderer compositing non-destructive crop, Blur/Pixelate privacy regions,
/// vector annotations, and background padding with rounded corners and transparency-layer drop shadow.
/// </summary>
public static class AnnotationRenderer
{
    public static RenderedAnnotationOutput Render(
        SKBitmap source,
        AnnotationDocument document,
        double scaleFactor = 1.0,
        bool includeSelectionHighlight = false,
        Guid? selectedElementId = null)
    {
        var safeScale = Math.Max(1.0, scaleFactor);
        using var cropped = CropBitmap(source, document.CropRect);
        var imgW = cropped.Width;
        var imgH = cropped.Height;

        // 1. Render annotated image surface (privacy blur/pixelate + vector tools)
        var annotatedInfo = new SKImageInfo(imgW, imgH, SKColorType.Bgra8888, SKAlphaType.Premul, SKColorSpace.CreateSrgb());
        var annotated = new SKBitmap(annotatedInfo);
        using (var canvas = new SKCanvas(annotated))
        {
            canvas.Clear(SKColors.Transparent);
            canvas.DrawBitmap(cropped, 0, 0);

            // Privacy regions first so annotations drawn on top stay sharp
            foreach (var el in document.Elements)
            {
                if (el.Tool.IsPrivacyTool())
                    ApplyPrivacyRegion(canvas, annotated, el, safeScale);
            }

            // Vector annotations
            foreach (var el in document.Elements)
            {
                if (!el.Tool.IsPrivacyTool())
                    DrawVectorElement(canvas, el, imgW, imgH, safeScale);

                if (includeSelectionHighlight && selectedElementId.HasValue && el.Id == selectedElementId.Value)
                    DrawSelectionOutline(canvas, el, imgW, imgH, safeScale);
            }

            canvas.Flush();
        }

        // 2. If no background padding, return annotated bitmap directly
        var bg = document.Background;
        if (!bg.IsActive)
        {
            return new RenderedAnnotationOutput(
                annotated,
                new SizeD(imgW / safeScale, imgH / safeScale),
                safeScale,
                new RectD(0, 0, 1, 1)
            );
        }

        // 3. Composite background padding + rounded corners + drop shadow
        try
        {
            var padPx = (int)Math.Round((double)bg.Padding * safeScale);
            var outW = imgW + padPx * 2;
            var outH = imgH + padPx * 2;
            var outInfo = new SKImageInfo(outW, outH, SKColorType.Bgra8888, SKAlphaType.Premul, SKColorSpace.CreateSrgb());
            var composite = new SKBitmap(outInfo);

            using (var canvas = new SKCanvas(composite))
            {
                DrawBackgroundBackdrop(canvas, bg.Preset, outW, outH);

                var destRect = new SKRect(padPx, padPx, padPx + imgW, padPx + imgH);
                var radiusPx = (float)(Math.Clamp(bg.CornerRadius, 0, 64) * safeScale);

                // Render clipped rounded-corner image to an offscreen surface so transparency-layer shadow
                // preserves semi-transparent regions cleanly without filling an opaque box behind them.
                using var roundedSurface = new SKBitmap(annotatedInfo);
                using (var rc = new SKCanvas(roundedSurface))
                {
                    rc.Clear(SKColors.Transparent);
                    if (radiusPx > 0.5f)
                    {
                        using var clipPath = new SKPath();
                        clipPath.AddRoundRect(new SKRect(0, 0, imgW, imgH), radiusPx, radiusPx);
                        rc.ClipPath(clipPath, SKClipOperation.Intersect, antialias: true);
                    }
                    rc.DrawBitmap(annotated, 0, 0);
                    rc.Flush();
                }

                if (bg.ShadowEnabled)
                {
                    var shadowBlur = (float)(18.0 * safeScale);
                    var shadowDy = (float)(10.0 * safeScale);
                    using var shadowPaint = new SKPaint
                    {
                        IsAntialias = true,
                        ImageFilter = SKImageFilter.CreateDropShadow(
                            dx: 0,
                            dy: shadowDy,
                            sigmaX: shadowBlur,
                            sigmaY: shadowBlur,
                            color: new SKColor(0, 0, 0, 115)
                        )
                    };
                    canvas.DrawBitmap(roundedSurface, destRect.Left, destRect.Top, shadowPaint);
                }
                else
                {
                    canvas.DrawBitmap(roundedSurface, destRect.Left, destRect.Top);
                }

                // Subtle specular inner rim on rounded frame
                if (radiusPx > 0.5f && bg.Preset != BackgroundPreset.Transparent)
                {
                    using var rimPaint = new SKPaint
                    {
                        IsAntialias = true,
                        Style = SKPaintStyle.Stroke,
                        StrokeWidth = (float)Math.Max(1.0, safeScale),
                        Color = new SKColor(255, 255, 255, 38)
                    };
                    canvas.DrawRoundRect(destRect, radiusPx, radiusPx, rimPaint);
                }

                canvas.Flush();
            }

            var frameInCanvas = new RectD(
                (double)padPx / outW,
                (double)padPx / outH,
                (double)imgW / outW,
                (double)imgH / outH
            );

            return new RenderedAnnotationOutput(
                composite,
                new SizeD(outW / safeScale, outH / safeScale),
                safeScale,
                frameInCanvas
            );
        }
        finally
        {
            annotated.Dispose();
        }
    }

    private static SKBitmap CropBitmap(SKBitmap source, RectD? cropRect)
    {
        if (cropRect is null)
            return source.Copy();

        var r = cropRect.Value;
        var x = Math.Clamp((int)Math.Round(r.X * source.Width), 0, Math.Max(0, source.Width - 1));
        var y = Math.Clamp((int)Math.Round(r.Y * source.Height), 0, Math.Max(0, source.Height - 1));
        var w = Math.Clamp((int)Math.Round(r.Width * source.Width), 1, source.Width - x);
        var h = Math.Clamp((int)Math.Round(r.Height * source.Height), 1, source.Height - y);

        var info = new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul, SKColorSpace.CreateSrgb());
        var cropped = new SKBitmap(info);
        using var canvas = new SKCanvas(cropped);
        canvas.Clear(SKColors.Transparent);
        canvas.DrawBitmap(source, new SKRect(x, y, x + w, y + h), new SKRect(0, 0, w, h));
        canvas.Flush();
        return cropped;
    }

    private static void ApplyPrivacyRegion(SKCanvas canvas, SKBitmap currentBitmap, AnnotationElement el, double scale)
    {
        var r = el.NormalizedBoundingRect;
        var x = Math.Clamp((int)Math.Floor(r.MinX * currentBitmap.Width), 0, currentBitmap.Width - 1);
        var y = Math.Clamp((int)Math.Floor(r.MinY * currentBitmap.Height), 0, currentBitmap.Height - 1);
        var x2 = Math.Clamp((int)Math.Ceiling(r.MaxX * currentBitmap.Width), x + 1, currentBitmap.Width);
        var y2 = Math.Clamp((int)Math.Ceiling(r.MaxY * currentBitmap.Height), y + 1, currentBitmap.Height);
        var w = x2 - x;
        var h = y2 - y;
        if (w < 2 || h < 2) return;

        var dest = new SKRect(x, y, x2, y2);
        var patchInfo = new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul, SKColorSpace.CreateSrgb());
        using var patch = new SKBitmap(patchInfo);
        using (var pc = new SKCanvas(patch))
        {
            pc.Clear(SKColors.Transparent);
            pc.DrawBitmap(currentBitmap, dest, new SKRect(0, 0, w, h));
            pc.Flush();
        }

        if (el.Tool == AnnotationTool.Blur)
        {
            var sigma = (float)Math.Max(2.0, el.BlurIntensity * 0.6 * scale);
            using var blurred = new SKBitmap(patchInfo);
            using (var bc = new SKCanvas(blurred))
            {
                bc.Clear(SKColors.Transparent);
                using var blurPaint = new SKPaint
                {
                    ImageFilter = SKImageFilter.CreateBlur(sigma, sigma, SKShaderTileMode.Clamp)
                };
                bc.DrawBitmap(patch, 0, 0, blurPaint);
                bc.Flush();
            }

            // Use SKBlendMode.Src so semi-transparent UI regions are cleanly replaced without bleed
            using var copyPaint = new SKPaint { BlendMode = SKBlendMode.Src };
            canvas.DrawBitmap(blurred, dest.Left, dest.Top, copyPaint);
        }
        else if (el.Tool == AnnotationTool.Pixelate)
        {
            var block = Math.Max(4, (int)Math.Round(el.BlurIntensity * scale));
            var smallW = Math.Max(1, (int)Math.Ceiling((double)w / block));
            var smallH = Math.Max(1, (int)Math.Ceiling((double)h / block));

            var smallInfo = new SKImageInfo(smallW, smallH, SKColorType.Bgra8888, SKAlphaType.Premul, SKColorSpace.CreateSrgb());
            using var small = new SKBitmap(smallInfo);
            using (var sc = new SKCanvas(small))
            {
                sc.Clear(SKColors.Transparent);
                using var downPaint = new SKPaint { FilterQuality = SKFilterQuality.Medium };
                sc.DrawBitmap(patch, new SKRect(0, 0, w, h), new SKRect(0, 0, smallW, smallH), downPaint);
                sc.Flush();
            }

            using var upPaint = new SKPaint
            {
                FilterQuality = SKFilterQuality.None,
                IsAntialias = false,
                BlendMode = SKBlendMode.Src
            };
            canvas.DrawBitmap(small, new SKRect(0, 0, smallW, smallH), dest, upPaint);
        }
    }

    private static void DrawVectorElement(SKCanvas canvas, AnnotationElement el, int w, int h, double scale)
    {
        var color = ToSKColor(el.Color);
        var strokePx = (float)Math.Max(1.5, el.StrokeWidth * scale);

        switch (el.Tool)
        {
            case AnnotationTool.Rectangle:
            {
                var rect = ToPixelRect(el.NormalizedBoundingRect, w, h);
                using var paint = new SKPaint
                {
                    Color = color,
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = strokePx,
                    IsAntialias = true,
                    StrokeJoin = SKStrokeJoin.Round
                };
                var corner = (float)(3.0 * scale);
                canvas.DrawRoundRect(rect, corner, corner, paint);
                break;
            }
            case AnnotationTool.Ellipse:
            {
                var rect = ToPixelRect(el.NormalizedBoundingRect, w, h);
                using var paint = new SKPaint
                {
                    Color = color,
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = strokePx,
                    IsAntialias = true
                };
                canvas.DrawOval(rect, paint);
                break;
            }
            case AnnotationTool.Arrow:
            {
                var p1 = new SKPoint((float)(el.Start.X * w), (float)(el.Start.Y * h));
                var p2 = new SKPoint((float)(el.End.X * w), (float)(el.End.Y * h));
                DrawArrow(canvas, p1, p2, color, strokePx);
                break;
            }
            case AnnotationTool.Freehand:
            {
                DrawPathPoints(canvas, el.Points, w, h, color, strokePx, SKBlendMode.SrcOver);
                break;
            }
            case AnnotationTool.Highlighter:
            {
                var hiColor = new SKColor(el.Color.R, el.Color.G, el.Color.B, 115);
                var hiStroke = (float)Math.Max(10.0 * scale, el.StrokeWidth * 3.8 * scale);
                DrawPathPoints(canvas, el.Points, w, h, hiColor, hiStroke, SKBlendMode.Multiply);
                break;
            }
            case AnnotationTool.NumberedStep:
            {
                var cx = (float)(el.Start.X * w);
                var cy = (float)(el.Start.Y * h);
                var radius = (float)(14.5 * scale);

                using var shadowPaint = new SKPaint
                {
                    Color = new SKColor(0, 0, 0, 85),
                    IsAntialias = true,
                    MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, (float)(3.0 * scale))
                };
                canvas.DrawCircle(cx, cy + (float)(1.5 * scale), radius, shadowPaint);

                using var fillPaint = new SKPaint { Color = color, IsAntialias = true };
                canvas.DrawCircle(cx, cy, radius, fillPaint);

                using var ringPaint = new SKPaint
                {
                    Color = SKColors.White,
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = (float)(2.2 * scale),
                    IsAntialias = true
                };
                canvas.DrawCircle(cx, cy, radius, ringPaint);

                var isLightFill = (0.299 * el.Color.R + 0.587 * el.Color.G + 0.114 * el.Color.B) > 185;
                using var tf = SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Bold) ?? SKTypeface.Default;
                using var textPaint = new SKPaint
                {
                    Color = isLightFill ? new SKColor(20, 20, 24) : SKColors.White,
                    TextSize = (float)(14.0 * scale),
                    Typeface = tf,
                    IsAntialias = true,
                    TextAlign = SKTextAlign.Center
                };
                var label = el.StepNumber.ToString();
                var metrics = textPaint.FontMetrics;
                var baselineY = cy - (metrics.Ascent + metrics.Descent) / 2f;
                canvas.DrawText(label, cx, baselineY, textPaint);
                break;
            }
            case AnnotationTool.Text:
            {
                if (string.IsNullOrWhiteSpace(el.Text)) break;
                var tx = (float)(el.Start.X * w);
                var ty = (float)(el.Start.Y * h);
                var fontSizePx = (float)(Math.Max(10.0, el.FontSize) * scale);

                using var tf = SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Bold) ?? SKTypeface.Default;
                using var textPaint = new SKPaint
                {
                    Color = color,
                    TextSize = fontSizePx,
                    Typeface = tf,
                    IsAntialias = true
                };

                var lines = el.Text.Replace("\r\n", "\n").Split('\n');
                var lineHeight = fontSizePx * 1.28f;
                float maxW = 0;
                foreach (var line in lines)
                    maxW = Math.Max(maxW, textPaint.MeasureText(line));

                var padX = (float)(8.0 * scale);
                var padY = (float)(5.0 * scale);
                var boxRect = new SKRect(tx, ty, tx + maxW + padX * 2, ty + lines.Length * lineHeight + padY * 2);

                var luminance = 0.299 * el.Color.R + 0.587 * el.Color.G + 0.114 * el.Color.B;
                var pillBg = luminance > 165 ? new SKColor(16, 18, 24, 215) : new SKColor(255, 255, 255, 225);

                using var bgPaint = new SKPaint { Color = pillBg, IsAntialias = true };
                canvas.DrawRoundRect(boxRect, (float)(6.0 * scale), (float)(6.0 * scale), bgPaint);

                var metrics = textPaint.FontMetrics;
                for (var i = 0; i < lines.Length; i++)
                {
                    var baseline = ty + padY + i * lineHeight - metrics.Ascent;
                    canvas.DrawText(lines[i], tx + padX, baseline, textPaint);
                }
                break;
            }
        }
    }

    private static void DrawArrow(SKCanvas canvas, SKPoint p1, SKPoint p2, SKColor color, float strokePx)
    {
        var dx = p2.X - p1.X;
        var dy = p2.Y - p1.Y;
        var len = (float)double.Hypot(dx, dy);
        if (len < 2f) return;

        var headLen = Math.Min(len * 0.55f, Math.Max(12f, strokePx * 3.8f));
        var headWidth = headLen * 0.62f;
        var angle = (float)Math.Atan2(dy, dx);

        var shaftEnd = new SKPoint(
            p2.X - (float)Math.Cos(angle) * (headLen * 0.72f),
            p2.Y - (float)Math.Sin(angle) * (headLen * 0.72f)
        );

        using var linePaint = new SKPaint
        {
            Color = color,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = strokePx,
            StrokeCap = SKStrokeCap.Round,
            IsAntialias = true
        };
        canvas.DrawLine(p1, shaftEnd, linePaint);

        var leftWing = new SKPoint(
            p2.X - (float)Math.Cos(angle) * headLen + (float)Math.Sin(angle) * (headWidth / 2f),
            p2.Y - (float)Math.Sin(angle) * headLen - (float)Math.Cos(angle) * (headWidth / 2f)
        );
        var rightWing = new SKPoint(
            p2.X - (float)Math.Cos(angle) * headLen - (float)Math.Sin(angle) * (headWidth / 2f),
            p2.Y - (float)Math.Sin(angle) * headLen + (float)Math.Cos(angle) * (headWidth / 2f)
        );

        using var headPath = new SKPath();
        headPath.MoveTo(p2);
        headPath.LineTo(leftWing);
        headPath.LineTo(shaftEnd);
        headPath.LineTo(rightWing);
        headPath.Close();

        using var fillPaint = new SKPaint { Color = color, Style = SKPaintStyle.Fill, IsAntialias = true };
        canvas.DrawPath(headPath, fillPaint);
    }

    private static void DrawPathPoints(
        SKCanvas canvas,
        IReadOnlyList<PointD> points,
        int w,
        int h,
        SKColor color,
        float strokePx,
        SKBlendMode blendMode)
    {
        if (points.Count == 0) return;

        using var paint = new SKPaint
        {
            Color = color,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = strokePx,
            StrokeCap = SKStrokeCap.Round,
            StrokeJoin = SKStrokeJoin.Round,
            IsAntialias = true,
            BlendMode = blendMode
        };

        if (points.Count == 1)
        {
            using var dotPaint = new SKPaint { Color = color, Style = SKPaintStyle.Fill, IsAntialias = true, BlendMode = blendMode };
            canvas.DrawCircle((float)(points[0].X * w), (float)(points[0].Y * h), strokePx / 2f, dotPaint);
            return;
        }

        using var path = new SKPath();
        var p0 = new SKPoint((float)(points[0].X * w), (float)(points[0].Y * h));
        path.MoveTo(p0);
        for (var i = 1; i < points.Count; i++)
        {
            var prev = new SKPoint((float)(points[i - 1].X * w), (float)(points[i - 1].Y * h));
            var curr = new SKPoint((float)(points[i].X * w), (float)(points[i].Y * h));
            var mid = new SKPoint((prev.X + curr.X) / 2f, (prev.Y + curr.Y) / 2f);
            path.QuadTo(prev, mid);
        }
        var last = new SKPoint((float)(points[^1].X * w), (float)(points[^1].Y * h));
        path.LineTo(last);

        canvas.DrawPath(path, paint);
    }

    private static void DrawSelectionOutline(SKCanvas canvas, AnnotationElement el, int w, int h, double scale)
    {
        var r = ToPixelRect(el.NormalizedBoundingRect, w, h);
        var pad = (float)(6.0 * scale);
        var outline = new SKRect(r.Left - pad, r.Top - pad, r.Right + pad, r.Bottom + pad);

        using var paint = new SKPaint
        {
            Color = new SKColor(71, 161, 255, 230),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = (float)(1.5 * scale),
            IsAntialias = true,
            PathEffect = SKPathEffect.CreateDash(new[] { (float)(5.0 * scale), (float)(3.5 * scale) }, 0)
        };
        canvas.DrawRoundRect(outline, (float)(4.0 * scale), (float)(4.0 * scale), paint);
    }

    private static void DrawBackgroundBackdrop(SKCanvas canvas, BackgroundPreset preset, int w, int h)
    {
        if (preset == BackgroundPreset.Transparent)
        {
            canvas.Clear(SKColors.Transparent);
            return;
        }

        if (preset == BackgroundPreset.SolidWhite)
        {
            canvas.Clear(SKColors.White);
            return;
        }

        if (preset == BackgroundPreset.SolidDark)
        {
            canvas.Clear(new SKColor(18, 20, 26));
            return;
        }

        var colors = preset switch
        {
            BackgroundPreset.Sunset => new[] { new SKColor(255, 114, 98), new SKColor(245, 72, 138), new SKColor(138, 63, 252) },
            BackgroundPreset.Ocean => new[] { new SKColor(14, 165, 233), new SKColor(37, 99, 235), new SKColor(79, 70, 229) },
            BackgroundPreset.Aurora => new[] { new SKColor(16, 185, 129), new SKColor(6, 182, 212), new SKColor(59, 130, 246) },
            BackgroundPreset.Midnight => new[] { new SKColor(15, 23, 42), new SKColor(30, 41, 59), new SKColor(51, 65, 85) },
            BackgroundPreset.Slate => new[] { new SKColor(226, 232, 240), new SKColor(203, 213, 225) },
            BackgroundPreset.Graphite => new[] { new SKColor(39, 39, 42), new SKColor(24, 24, 27) },
            _ => new[] { new SKColor(30, 41, 59), new SKColor(15, 23, 42) }
        };

        using var shader = SKShader.CreateLinearGradient(
            new SKPoint(0, 0),
            new SKPoint(w, h),
            colors,
            null,
            SKShaderTileMode.Clamp
        );
        using var paint = new SKPaint { Shader = shader };
        canvas.DrawRect(0, 0, w, h, paint);
    }

    private static SKRect ToPixelRect(RectD norm, int w, int h) =>
        new((float)(norm.MinX * w), (float)(norm.MinY * h), (float)(norm.MaxX * w), (float)(norm.MaxY * h));

    private static SKColor ToSKColor(AnnotationColor c) => new(c.R, c.G, c.B, c.A);
}
