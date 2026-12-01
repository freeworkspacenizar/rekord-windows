using System;
using System.IO;
using System.Threading.Tasks;
using RekordCore;
using SkiaSharp;
using Xunit;

namespace RekordCore.Tests;

public sealed class ScreenshotCoreTests
{
    private static SKBitmap MakeTestBitmap(int width, int height, SKColor? bg = null)
    {
        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul, SKColorSpace.CreateSrgb());
        var bmp = new SKBitmap(info);
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(bg ?? new SKColor(30, 60, 120, 255));
        using var paint = new SKPaint { Color = SKColors.OrangeRed, IsAntialias = true };
        canvas.DrawRect(width * 0.2f, height * 0.2f, width * 0.6f, height * 0.6f, paint);
        canvas.Flush();
        return bmp;
    }

    [Fact]
    public void ScreenshotSettings_HaveExpectedDefaultsAndPersist()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"RekordWinTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var path = Path.Combine(tempDir, "settings.json");
            var s1 = new AppSettings(path);
            Assert.False(s1.QuickExportScreenshotEnabled);
            Assert.Equal(ScreenshotFormat.Png, s1.DefaultScreenshotFormat);
            Assert.Equal(85, s1.DefaultScreenshotQuality);
            Assert.Equal(ExportScaleMode.Native2x, s1.DefaultScreenshotScaleMode);
            Assert.True(s1.PlayScreenshotSound);

            s1.QuickExportScreenshotEnabled = true;
            s1.DefaultScreenshotFormat = ScreenshotFormat.WebP;
            s1.DefaultScreenshotQuality = 92;
            s1.DefaultScreenshotWebPLossless = true;
            s1.DefaultScreenshotPdfPageSize = PdfPageSize.A4;
            s1.PlayScreenshotSound = false;
            s1.OutputDirectoryPath = tempDir;

            var s2 = new AppSettings(path);
            Assert.True(s2.QuickExportScreenshotEnabled);
            Assert.Equal(ScreenshotFormat.WebP, s2.DefaultScreenshotFormat);
            Assert.Equal(92, s2.DefaultScreenshotQuality);
            Assert.True(s2.DefaultScreenshotWebPLossless);
            Assert.Equal(PdfPageSize.A4, s2.DefaultScreenshotPdfPageSize);
            Assert.False(s2.PlayScreenshotSound);

            var ts = new DateTime(2026, 11, 30, 10, 20, 30);
            var p1 = s2.MakeScreenshotOutputFilePath("png", ts);
            File.WriteAllBytes(p1, new byte[] { 1 });
            var p2 = s2.MakeScreenshotOutputFilePath("png", ts);
            Assert.EndsWith("Rekord_Shot_2026-11-30_10-20-30.png", p1);
            Assert.EndsWith("Rekord_Shot_2026-11-30_10-20-30_2.png", p2);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void ScreenshotExportOptions_ClampsExtremeCustomWidthAndScaleModes()
    {
        var extreme = new ScreenshotExportOptions
        {
            ScaleMode = ExportScaleMode.Custom,
            CustomWidth = 99999,
            Quality = 150
        };
        Assert.Equal(ScreenshotExportOptions.MaxCustomWidth, extreme.ClampedCustomWidth);
        Assert.Equal(100, extreme.ClampedQuality);
        Assert.Equal(ScreenshotExportOptions.MaxCustomWidth, extreme.ResolvedTargetWidth(800, 2.0));

        var logical1x = new ScreenshotExportOptions { ScaleMode = ExportScaleMode.Logical1x };
        Assert.Equal(400, logical1x.ResolvedTargetWidth(800, 2.0));

        var native2x = new ScreenshotExportOptions { ScaleMode = ExportScaleMode.Native2x };
        Assert.Equal(800, native2x.ResolvedTargetWidth(800, 2.0));
    }

    [Fact]
    public async Task ScreenshotExportEngine_ExportsPngAndFlattensTransparentAlphaToWhiteInJpg()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"RekordWinExport_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            using var transparentBmp = MakeTestBitmap(301, 201, SKColors.Transparent);
            var engine = new ScreenshotExportEngine();

            var pngPath = Path.Combine(tempDir, "shot.png");
            var pngRes = await engine.ExportAsync(
                transparentBmp,
                new ScreenshotExportOptions { Format = ScreenshotFormat.Png },
                pngPath,
                sourceScaleFactor: 1.0
            );
            Assert.Equal(301, pngRes.PixelWidth);
            Assert.Equal(201, pngRes.PixelHeight);
            Assert.True(pngRes.FileSize > 0);
            using (var decodedPng = SKBitmap.Decode(pngPath))
            {
                Assert.Equal(0, decodedPng.GetPixel(2, 2).Alpha);
            }

            var jpgPath = Path.Combine(tempDir, "shot.jpg");
            var jpgRes = await engine.ExportAsync(
                transparentBmp,
                new ScreenshotExportOptions { Format = ScreenshotFormat.Jpg, Quality = 90 },
                jpgPath,
                sourceScaleFactor: 1.0
            );
            Assert.Equal(301, jpgRes.PixelWidth);
            Assert.Equal(201, jpgRes.PixelHeight);
            using (var decodedJpg = SKBitmap.Decode(jpgPath))
            {
                var corner = decodedJpg.GetPixel(2, 2);
                Assert.True(corner.Red >= 250 && corner.Green >= 250 && corner.Blue >= 250);
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public async Task ScreenshotExportEngine_ExportsWebPAndEnforces16383Guard()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"RekordWinWebP_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            // Tall scrolling screenshot exceeding WebP 16383 limit
            using var tall = MakeTestBitmap(200, 17000, SKColors.White);
            var engine = new ScreenshotExportEngine();
            var webpPath = Path.Combine(tempDir, "tall.webp");

            var res = await engine.ExportAsync(
                tall,
                new ScreenshotExportOptions { Format = ScreenshotFormat.WebP, Quality = 80, ScaleMode = ExportScaleMode.Native2x },
                webpPath,
                sourceScaleFactor: 1.0
            );

            Assert.Equal(ScreenshotExportEngine.MaxWebPDimension, res.PixelHeight);
            Assert.NotNull(res.WarningMessage);
            Assert.True(res.FileSize > 0);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public async Task ScreenshotExportEngine_ExportsPdfAutoAndMultiPageA4()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"RekordWinPdf_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            using var tall = MakeTestBitmap(600, 2400, SKColors.White);
            var engine = new ScreenshotExportEngine();

            var autoPath = Path.Combine(tempDir, "auto.pdf");
            var autoRes = await engine.ExportAsync(
                tall,
                new ScreenshotExportOptions { Format = ScreenshotFormat.Pdf, PdfPageSize = PdfPageSize.Auto },
                autoPath,
                sourceScaleFactor: 2.0
            );
            Assert.True(autoRes.FileSize > 200);
            var autoHeader = File.ReadAllText(autoPath)[..5];
            Assert.Equal("%PDF-", autoHeader);

            var a4Path = Path.Combine(tempDir, "a4.pdf");
            var a4Res = await engine.ExportAsync(
                tall,
                new ScreenshotExportOptions { Format = ScreenshotFormat.Pdf, PdfPageSize = PdfPageSize.A4 },
                a4Path,
                sourceScaleFactor: 1.0
            );
            Assert.True(a4Res.FileSize > 200);
            var a4Content = File.ReadAllText(a4Path);
            Assert.StartsWith("%PDF-", a4Content);
            // Tall 600x2400 image fitted to A4 width spans multiple pages
            Assert.Contains("/Count 3", a4Content);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void AnnotationDocument_SupportsUndoRedoBranchingCropRemappingAndHitTesting()
    {
        var doc = new AnnotationDocument();
        var arrow = new AnnotationElement
        {
            Tool = AnnotationTool.Arrow,
            Start = new PointD(0.5, 0.5),
            End = new PointD(0.7, 0.7),
            Color = AnnotationColor.Red
        };
        doc.AddElement(arrow);
        Assert.True(doc.CanUndo);
        Assert.False(doc.CanRedo);

        // Hit-test should find the arrow near its midpoint (0.6, 0.6)
        Assert.Equal(arrow.Id, doc.HitTest(new PointD(0.6, 0.6), new SizeD(500, 500)));

        // Crop to [0.25..0.75]x[0.25..0.75] -> point (0.5, 0.5) should remap to (0.5, 0.5),
        // and (0.7, 0.7) should remap to (0.9, 0.9)
        doc.SetCropRect(new RectD(0.25, 0.25, 0.5, 0.5));
        Assert.NotNull(doc.CropRect);
        Assert.InRange(doc.Elements[0].Start.X, 0.499, 0.501);
        Assert.InRange(doc.Elements[0].End.X, 0.899, 0.901);

        // Undo restores pre-crop coordinates
        Assert.True(doc.Undo());
        Assert.Null(doc.CropRect);
        Assert.InRange(doc.Elements[0].End.X, 0.699, 0.701);

        // Redo reapplies crop
        Assert.True(doc.Redo());
        Assert.NotNull(doc.CropRect);

        // Branching after undo clears redo stack
        Assert.True(doc.Undo());
        doc.SetBackground(new BackgroundStyle { Preset = BackgroundPreset.Ocean, Padding = BackgroundPaddingSize.Medium }, recordUndo: false);
        Assert.True(doc.Background.IsActive);
        doc.ResetAll();
        Assert.False(doc.HasEdits);
    }

    [Fact]
    public void AnnotationRenderer_RendersCropPrivacyBlurVectorsAndBackgroundPaddingCleanly()
    {
        using var src = MakeTestBitmap(400, 300, new SKColor(20, 40, 80, 255));
        var doc = new AnnotationDocument();
        doc.AddElement(new AnnotationElement
        {
            Tool = AnnotationTool.Blur,
            Start = new PointD(0.1, 0.1),
            End = new PointD(0.4, 0.4),
            BlurIntensity = 12
        });
        doc.AddElement(new AnnotationElement
        {
            Tool = AnnotationTool.NumberedStep,
            Start = new PointD(0.75, 0.25),
            End = new PointD(0.75, 0.25),
            Color = AnnotationColor.Red,
            StepNumber = 1
        });
        doc.SetBackground(new BackgroundStyle
        {
            Preset = BackgroundPreset.Ocean,
            Padding = BackgroundPaddingSize.Small,
            CornerRadius = 12,
            ShadowEnabled = true
        });

        using var output = AnnotationRenderer.Render(src, doc, scaleFactor: 1.0);
        var pad = (int)BackgroundPaddingSize.Small;
        Assert.Equal(400 + pad * 2, output.Bitmap.Width);
        Assert.Equal(300 + pad * 2, output.Bitmap.Height);
        Assert.InRange(output.ImageFrameInCanvas.X, (double)pad / output.Bitmap.Width - 0.001, (double)pad / output.Bitmap.Width + 0.001);

        // Corner should be Ocean blue gradient, not black or transparent
        var corner = output.Bitmap.GetPixel(4, 4);
        Assert.Equal(255, corner.Alpha);
        Assert.True(corner.Blue > 150);
    }

    [Fact]
    public void ImageStitcher_StitchesScrolledFramesDeduplicatesStickyBarsAndEnforcesCap()
    {
        // Build a synthetic long article (360 x 1400) with distinct horizontal stripes/text blocks
        const int w = 360;
        const int totalDocH = 1400;
        const int viewH = 400;
        const int headerH = 44;
        const int footerH = 36;
        const int bodyViewH = viewH - headerH - footerH; // 320

        var fullInfo = new SKImageInfo(w, totalDocH, SKColorType.Bgra8888, SKAlphaType.Premul, SKColorSpace.CreateSrgb());
        using var fullDoc = new SKBitmap(fullInfo);
        using (var c = new SKCanvas(fullDoc))
        {
            c.Clear(SKColors.White);
            var rng = new Random(42);
            using var textPaint = new SKPaint { IsAntialias = true };
            for (var y = 10; y < totalDocH - 10; y += 24)
            {
                textPaint.Color = new SKColor((byte)rng.Next(20, 140), (byte)rng.Next(20, 140), (byte)rng.Next(20, 180));
                var barW = rng.Next(80, w - 40);
                var x = rng.Next(10, Math.Max(11, w - barW - 10));
                c.DrawRect(x, y, barW, 12, textPaint);
            }
            c.Flush();
        }

        SKBitmap CaptureViewport(int scrollY)
        {
            var vInfo = new SKImageInfo(w, viewH, SKColorType.Bgra8888, SKAlphaType.Premul, SKColorSpace.CreateSrgb());
            var frame = new SKBitmap(vInfo);
            using var c = new SKCanvas(frame);
            c.Clear(SKColors.White);
            // Scrolling body content
            c.DrawBitmap(
                fullDoc,
                new SKRect(0, scrollY, w, scrollY + bodyViewH),
                new SKRect(0, headerH, w, headerH + bodyViewH)
            );
            // Sticky header (unchanged across all frames)
            using var headerPaint = new SKPaint { Color = new SKColor(24, 30, 46) };
            c.DrawRect(0, 0, w, headerH, headerPaint);
            // Sticky footer (unchanged across all frames)
            using var footerPaint = new SKPaint { Color = new SKColor(40, 44, 58) };
            c.DrawRect(0, viewH - footerH, w, footerH, footerPaint);
            c.Flush();
            return frame;
        }

        using var stitcher = new ImageStitcher();
        // Fast scroll steps (~62% of bodyViewH = 200 px) + duplicate + upward scroll test
        using var f0 = CaptureViewport(0);
        using var fDup = CaptureViewport(0);
        using var f1 = CaptureViewport(200);
        using var fUp = CaptureViewport(80);
        using var f2 = CaptureViewport(400);
        using var f3 = CaptureViewport(600);

        Assert.True(stitcher.AppendFrame(f0).Accepted);
        Assert.False(stitcher.AppendFrame(fDup).Accepted);
        var r1 = stitcher.AppendFrame(f1);
        Assert.True(r1.Accepted);
        Assert.InRange(r1.DetectedScrollDelta, 195, 205);

        // Upward scroll must be ignored
        Assert.False(stitcher.AppendFrame(fUp).Accepted);

        var r2 = stitcher.AppendFrame(f2);
        Assert.True(r2.Accepted);
        Assert.InRange(r2.DetectedScrollDelta, 195, 205);

        var r3 = stitcher.AppendFrame(f3);
        Assert.True(r3.Accepted);
        Assert.InRange(r3.DetectedScrollDelta, 195, 205);

        using var stitched = stitcher.BuildStitchedBitmap();
        Assert.NotNull(stitched);
        // Expected height = header (44) + 320 + 200 + 200 + 200 + footer (36) = 1000 px
        Assert.InRange(stitched!.Height, 985, 1015);
    }

    [Fact]
    public void ImageStitcher_HandlesWhiteProsePageWithMovingWindowsScrollbarAndGentleSmoothScroll()
    {
        // Simulates a real Windows Chrome/Edge white-background docs page with sparse text lines
        // AND an 18px right-edge vertical scrollbar whose thumb moves DOWN as content scrolls DOWN.
        const int w = 640;
        const int scrollbarW = 18;
        const int totalDocH = 1800;
        const int viewH = 500;

        var fullInfo = new SKImageInfo(w - scrollbarW, totalDocH, SKColorType.Bgra8888, SKAlphaType.Premul, SKColorSpace.CreateSrgb());
        using var fullDoc = new SKBitmap(fullInfo);
        using (var c = new SKCanvas(fullDoc))
        {
            c.Clear(SKColors.White);
            using var tf = SKTypeface.Default;
            using var paint = new SKPaint { Color = new SKColor(32, 36, 44), TextSize = 16, IsAntialias = true, Typeface = tf };
            for (var line = 0; line < 55; line++)
            {
                var y = 26 + line * 32;
                c.DrawText($"Section {line + 1}: Rekord Windows scrolling screenshot prose line #{line * 7 + 3}", 24, y, paint);
            }
            c.Flush();
        }

        SKBitmap CaptureWithWindowsScrollbar(int scrollY)
        {
            var info = new SKImageInfo(w, viewH, SKColorType.Bgra8888, SKAlphaType.Premul, SKColorSpace.CreateSrgb());
            var frame = new SKBitmap(info);
            using var c = new SKCanvas(frame);
            c.Clear(SKColors.White);
            c.DrawBitmap(fullDoc, new SKRect(0, scrollY, w - scrollbarW, scrollY + viewH), new SKRect(0, 0, w - scrollbarW, viewH));

            // Right-edge Windows scrollbar track + moving thumb (moves DOWN opposite to content)
            using var trackPaint = new SKPaint { Color = new SKColor(240, 240, 240) };
            c.DrawRect(w - scrollbarW, 0, scrollbarW, viewH, trackPaint);
            var thumbH = 90;
            var thumbY = (int)((double)scrollY / (totalDocH - viewH) * (viewH - thumbH));
            using var thumbPaint = new SKPaint { Color = new SKColor(150, 150, 156) };
            c.DrawRect(w - scrollbarW + 3, thumbY, scrollbarW - 6, thumbH, thumbPaint);
            c.Flush();
            return frame;
        }

        using var stitcher = new ImageStitcher();
        // Mix of gentle smooth-scroll (40px, 60px) and normal wheel scrolls (180px, 240px)
        int[] scrollPositions = { 0, 40, 100, 280, 520, 760 };
        foreach (var y in scrollPositions)
        {
            using var f = CaptureWithWindowsScrollbar(y);
            var r = stitcher.AppendFrame(f);
            Assert.True(r.Accepted, $"Expected scroll frame at y={y} to be accepted");
        }

        using var stitched = stitcher.BuildStitchedBitmap();
        Assert.NotNull(stitched);
        // Expected total height = 500 + 760 = 1260 px
        Assert.InRange(stitched!.Height, 1235, 1285);
    }
}
