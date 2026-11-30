using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SkiaSharp;

namespace RekordCore;

/// <summary>
/// Deep module exporting still screenshots to 5 formats (PNG, JPG, WebP, AVIF, PDF)
/// with DPI-aware scaling, JPG alpha flattening, WebP 16,383 px guard, FFmpeg AVIF encoding,
/// and native multi-page SkiaSharp PDF slicing.
/// </summary>
public sealed class ScreenshotExportEngine
{
    public const int MaxWebPDimension = 16383;
    private readonly ExportEngine _ffmpegExportEngine;
    private string? _cachedAvifEncoder;

    public ScreenshotExportEngine(ExportEngine? ffmpegExportEngine = null)
    {
        _ffmpegExportEngine = ffmpegExportEngine ?? new ExportEngine();
    }

    public Task<ScreenshotExportResult> ExportAsync(
        SKBitmap source,
        ScreenshotExportOptions options,
        string outputPath,
        double sourceScaleFactor = 1.0,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() => ExportCore(source, options, outputPath, sourceScaleFactor, cancellationToken), cancellationToken);
    }

    public async Task<long?> EstimateSizeAsync(
        SKBitmap source,
        ScreenshotExportOptions options,
        double sourceScaleFactor = 1.0,
        CancellationToken cancellationToken = default)
    {
        var tempPath = Path.Combine(
            Path.GetTempPath(),
            $"Rekord_Est_{Guid.NewGuid():N}.{options.Format.GetFileExtension()}"
        );
        try
        {
            var result = await ExportAsync(source, options, tempPath, sourceScaleFactor, cancellationToken).ConfigureAwait(false);
            return result.FileSize;
        }
        catch
        {
            return null;
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
        }
    }

    private ScreenshotExportResult ExportCore(
        SKBitmap source,
        ScreenshotExportOptions options,
        string outputPath,
        double sourceScaleFactor,
        CancellationToken cancellationToken)
    {
        if (source is null || source.Width <= 0 || source.Height <= 0)
            throw new ScreenshotExportException("Gambar sumber kosong atau tidak valid.");

        cancellationToken.ThrowIfCancellationRequested();

        var dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        var safeScale = Math.Max(1.0, sourceScaleFactor);
        var targetWidth = options.ResolvedTargetWidth(source.Width, safeScale);
        var targetHeight = Math.Max(1, (int)Math.Round(source.Height * ((double)targetWidth / source.Width)));

        string? warning = null;
        if (options.Format == ScreenshotFormat.WebP && (targetWidth > MaxWebPDimension || targetHeight > MaxWebPDimension))
        {
            if (targetWidth >= targetHeight)
            {
                var scale = (double)MaxWebPDimension / targetWidth;
                targetWidth = MaxWebPDimension;
                targetHeight = Math.Max(1, (int)Math.Floor(targetHeight * scale));
            }
            else
            {
                var scale = (double)MaxWebPDimension / targetHeight;
                targetHeight = MaxWebPDimension;
                targetWidth = Math.Max(1, (int)Math.Floor(targetWidth * scale));
            }
            warning = $"Dimensi disesuaikan ke {targetWidth}×{targetHeight} px (batas maksimum WebP 16.383 px).";
        }

        SKBitmap working = source;
        var ownsWorking = false;
        if (targetWidth != source.Width || targetHeight != source.Height)
        {
            working = ResizeBitmap(source, targetWidth, targetHeight);
            ownsWorking = true;
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            switch (options.Format)
            {
                case ScreenshotFormat.Png:
                    EncodePng(working, outputPath);
                    break;
                case ScreenshotFormat.Jpg:
                    EncodeJpg(working, outputPath, options.ClampedQuality);
                    break;
                case ScreenshotFormat.WebP:
                    EncodeWebP(working, outputPath, options.ClampedQuality, options.WebPLossless, cancellationToken, ref warning);
                    break;
                case ScreenshotFormat.Avif:
                    EncodeAvif(working, outputPath, options.ClampedQuality, cancellationToken);
                    break;
                case ScreenshotFormat.Pdf:
                    EncodePdf(working, outputPath, options.PdfPageSize, safeScale);
                    break;
                default:
                    throw new ScreenshotExportException($"Format tidak didukung: {options.Format}");
            }

            var info = new FileInfo(outputPath);
            if (!info.Exists || info.Length == 0)
                throw new ScreenshotExportException("File hasil export kosong.");

            return new ScreenshotExportResult(
                OutputPath: outputPath,
                FileSize: info.Length,
                Format: options.Format,
                PixelWidth: working.Width,
                PixelHeight: working.Height,
                WarningMessage: warning
            );
        }
        finally
        {
            if (ownsWorking)
                working.Dispose();
        }
    }

    public static SKBitmap ResizeBitmap(SKBitmap source, int width, int height)
    {
        var w = Math.Max(1, width);
        var h = Math.Max(1, height);
        var info = new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul, SKColorSpace.CreateSrgb());
        var resized = new SKBitmap(info);
        using var canvas = new SKCanvas(resized);
        canvas.Clear(SKColors.Transparent);
        using var img = SKImage.FromBitmap(source);
        using var paint = new SKPaint { IsAntialias = true, FilterQuality = SKFilterQuality.High };
        canvas.DrawImage(img, new SKRect(0, 0, w, h), paint);
        canvas.Flush();
        return resized;
    }

    private static void EncodePng(SKBitmap bitmap, string outputPath)
    {
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100)
            ?? throw new ScreenshotExportException("Gagal mengodekan PNG.");
        using var fs = File.Create(outputPath);
        data.SaveTo(fs);
    }

    private static void EncodeJpg(SKBitmap bitmap, string outputPath, int quality)
    {
        // Flatten alpha onto crisp white background so transparent captures never turn black in JPG.
        var flatInfo = new SKImageInfo(bitmap.Width, bitmap.Height, SKColorType.Bgra8888, SKAlphaType.Opaque, SKColorSpace.CreateSrgb());
        using var flat = new SKBitmap(flatInfo);
        using (var canvas = new SKCanvas(flat))
        {
            canvas.Clear(SKColors.White);
            canvas.DrawBitmap(bitmap, 0, 0);
            canvas.Flush();
        }

        using var image = SKImage.FromBitmap(flat);
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, Math.Clamp(quality, 1, 100))
            ?? throw new ScreenshotExportException("Gagal mengodekan JPG.");
        using var fs = File.Create(outputPath);
        data.SaveTo(fs);
    }

    private void EncodeWebP(
        SKBitmap bitmap,
        string outputPath,
        int quality,
        bool lossless,
        CancellationToken cancellationToken,
        ref string? warning)
    {
        if (lossless)
        {
            if (TryEncodeViaFfmpegWebPLossless(bitmap, outputPath, cancellationToken))
                return;

            // Fallback to SkiaSharp q=100 WebP if ffmpeg is unavailable
            warning = string.IsNullOrEmpty(warning)
                ? "FFmpeg tidak ditemukan; WebP disimpan pada kualitas maksimum (q=100)."
                : warning;
        }

        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Webp, lossless ? 100 : Math.Clamp(quality, 1, 100))
            ?? throw new ScreenshotExportException("Gagal mengodekan WebP.");
        using var fs = File.Create(outputPath);
        data.SaveTo(fs);
    }

    private bool TryEncodeViaFfmpegWebPLossless(SKBitmap bitmap, string outputPath, CancellationToken cancellationToken)
    {
        string ffmpegPath;
        try
        {
            ffmpegPath = _ffmpegExportEngine.ResolveFfmpegPath();
        }
        catch
        {
            return false;
        }

        var tempPng = Path.Combine(Path.GetTempPath(), $"Rekord_WebP_{Guid.NewGuid():N}.png");
        try
        {
            EncodePng(bitmap, tempPng);
            var args = $"-y -hide_banner -loglevel error -i \"{tempPng}\" -c:v libwebp -lossless 1 -compression_level 4 -q:v 100 \"{outputPath}\"";
            var (code, _) = RunFfmpegSync(ffmpegPath, args, cancellationToken);
            return code == 0 && File.Exists(outputPath) && new FileInfo(outputPath).Length > 0;
        }
        finally
        {
            try { if (File.Exists(tempPng)) File.Delete(tempPng); } catch { }
        }
    }

    private void EncodeAvif(SKBitmap bitmap, string outputPath, int quality, CancellationToken cancellationToken)
    {
        string ffmpegPath;
        try
        {
            ffmpegPath = _ffmpegExportEngine.ResolveFfmpegPath();
        }
        catch (Exception ex)
        {
            throw new ScreenshotExportException("FFmpeg dibutuhkan untuk ekspor AVIF tetapi tidak ditemukan.", ex);
        }

        var encoder = DetectAvifEncoder(ffmpegPath);
        if (encoder is null)
            throw new ScreenshotExportException("FFmpeg yang terpasang tidak mendukung encoder AVIF (libaom-av1 / libsvtav1).");

        // Ensure even dimensions for yuv420p AVIF compatibility
        var targetW = bitmap.Width % 2 == 0 ? bitmap.Width : Math.Max(2, bitmap.Width - 1);
        var targetH = bitmap.Height % 2 == 0 ? bitmap.Height : Math.Max(2, bitmap.Height - 1);
        SKBitmap toEncode = bitmap;
        var ownsResized = false;
        if (targetW != bitmap.Width || targetH != bitmap.Height)
        {
            toEncode = ResizeBitmap(bitmap, targetW, targetH);
            ownsResized = true;
        }

        var tempPng = Path.Combine(Path.GetTempPath(), $"Rekord_Avif_{Guid.NewGuid():N}.png");
        try
        {
            EncodePng(toEncode, tempPng);

            // Map quality 1..100 -> CRF 62..4 (clamped safely away from 0 to avoid huge lossless bugs)
            var clampedQ = Math.Clamp(quality, 1, 99);
            var crf = (int)Math.Round(62.0 - (clampedQ / 99.0) * 58.0);
            crf = Math.Clamp(crf, 4, 62);

            string codecArgs = encoder switch
            {
                "libsvtav1" => $"-c:v libsvtav1 -crf {crf} -preset 8 -pix_fmt yuv420p -f avif",
                "libaom-av1" => $"-c:v libaom-av1 -still-picture 1 -crf {crf} -cpu-used 6 -pix_fmt yuv420p -f avif",
                "librav1e" => $"-c:v librav1e -qp {Math.Clamp(crf * 4, 20, 240)} -speed 8 -pix_fmt yuv420p -f avif",
                _ => $"-c:v {encoder} -crf {crf} -pix_fmt yuv420p -f avif"
            };

            var args = $"-y -hide_banner -loglevel error -i \"{tempPng}\" -frames:v 1 {codecArgs} \"{outputPath}\"";
            var (code, stderr) = RunFfmpegSync(ffmpegPath, args, cancellationToken);
            if (code != 0 || !File.Exists(outputPath) || new FileInfo(outputPath).Length == 0)
            {
                throw new ScreenshotExportException(
                    $"Gagal mengodekan AVIF ({encoder}): {(string.IsNullOrWhiteSpace(stderr) ? $"exit code {code}" : stderr.Trim())}"
                );
            }
        }
        finally
        {
            if (ownsResized) toEncode.Dispose();
            try { if (File.Exists(tempPng)) File.Delete(tempPng); } catch { }
        }
    }

    private string? DetectAvifEncoder(string ffmpegPath)
    {
        if (_cachedAvifEncoder is not null)
            return _cachedAvifEncoder;

        try
        {
            var (_, output) = RunFfmpegSync(ffmpegPath, "-hide_banner -encoders", CancellationToken.None, captureStdout: true);
            // Prefer libaom-av1 (native -still-picture 1 support) -> libsvtav1 -> librav1e
            if (output.Contains("libaom-av1", StringComparison.Ordinal))
                _cachedAvifEncoder = "libaom-av1";
            else if (output.Contains("libsvtav1", StringComparison.Ordinal))
                _cachedAvifEncoder = "libsvtav1";
            else if (output.Contains("librav1e", StringComparison.Ordinal))
                _cachedAvifEncoder = "librav1e";
        }
        catch
        {
            return null;
        }
        return _cachedAvifEncoder;
    }

    private static (int ExitCode, string Output) RunFfmpegSync(
        string ffmpegPath,
        string arguments,
        CancellationToken cancellationToken,
        bool captureStdout = false)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = captureStdout
        };

        using var proc = Process.Start(psi)
            ?? throw new ScreenshotExportException("Gagal menjalankan proses FFmpeg.");

        using var reg = cancellationToken.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        });

        var sb = new StringBuilder();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        var stdoutTask = captureStdout ? proc.StandardOutput.ReadToEndAsync() : Task.FromResult(string.Empty);

        proc.WaitForExit();
        sb.Append(stdoutTask.GetAwaiter().GetResult());
        sb.Append(stderrTask.GetAwaiter().GetResult());
        cancellationToken.ThrowIfCancellationRequested();
        return (proc.ExitCode, sb.ToString());
    }

    private static void EncodePdf(SKBitmap bitmap, string outputPath, PdfPageSize pageSize, double scaleFactor)
    {
        using var fs = File.Create(outputPath);
        using var doc = SKDocument.CreatePdf(fs, new SKDocumentPdfMetadata
        {
            Creator = "Rekord",
            Creation = DateTime.Now,
            RasterDpi = 144
        }) ?? throw new ScreenshotExportException("Gagal membuat dokumen PDF.");

        using var image = SKImage.FromBitmap(bitmap);
        using var paint = new SKPaint { IsAntialias = true, FilterQuality = SKFilterQuality.High };

        var fixedPage = pageSize.GetPoints();
        if (fixedPage is null)
        {
            // Auto: single page sized cleanly to logical points (72 pt/in at logical 1x)
            var pageW = Math.Max(72f, (float)(bitmap.Width / Math.Max(1.0, scaleFactor)));
            var pageH = Math.Max(72f, (float)(bitmap.Height / Math.Max(1.0, scaleFactor)));
            var canvas = doc.BeginPage(pageW, pageH);
            canvas.Clear(SKColors.White);
            canvas.DrawImage(image, new SKRect(0, 0, pageW, pageH), paint);
            doc.EndPage();
            doc.Close();
            return;
        }

        // Fixed A4 / Letter: 36 pt margins, fit width, slice vertically across pages for long screenshots
        const float margin = 36f;
        var (pw, ph) = fixedPage.Value;
        var contentW = pw - margin * 2f;
        var contentH = ph - margin * 2f;

        var scaleToFitWidth = contentW / bitmap.Width;
        var totalScaledHeight = bitmap.Height * scaleToFitWidth;

        if (totalScaledHeight <= contentH)
        {
            var canvas = doc.BeginPage(pw, ph);
            canvas.Clear(SKColors.White);
            var dest = new SKRect(margin, margin, margin + contentW, margin + totalScaledHeight);
            canvas.DrawImage(image, dest, paint);
            doc.EndPage();
        }
        else
        {
            var sliceSourceHeight = Math.Max(1f, contentH / scaleToFitWidth);
            var srcY = 0f;
            var pageGuard = 0;
            while (srcY < bitmap.Height - 0.5f && pageGuard < 200)
            {
                var remainingSrcH = Math.Min(sliceSourceHeight, bitmap.Height - srcY);
                var destH = remainingSrcH * scaleToFitWidth;

                var canvas = doc.BeginPage(pw, ph);
                canvas.Clear(SKColors.White);

                var srcRect = new SKRect(0, srcY, bitmap.Width, srcY + remainingSrcH);
                var destRect = new SKRect(margin, margin, margin + contentW, margin + destH);
                canvas.DrawImage(image, srcRect, destRect, paint);

                doc.EndPage();
                srcY += remainingSrcH;
                pageGuard++;
            }
        }

        doc.Close();
    }
}
