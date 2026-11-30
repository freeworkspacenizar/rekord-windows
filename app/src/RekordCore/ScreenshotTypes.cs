using System;

namespace RekordCore;

public enum CaptureMode
{
    Screenshot,
    Scroll,
    Record
}

public static class CaptureModeExtensions
{
    public static string GetDisplayLabel(this CaptureMode mode) => mode switch
    {
        CaptureMode.Screenshot => "Screenshot",
        CaptureMode.Scroll => "Scroll",
        CaptureMode.Record => "Rekam",
        _ => "Screenshot"
    };
}

public enum ScreenshotFormat
{
    Png,
    Jpg,
    WebP,
    Avif,
    Pdf
}

public static class ScreenshotFormatExtensions
{
    public static string GetDisplayLabel(this ScreenshotFormat format) => format switch
    {
        ScreenshotFormat.Png => "PNG",
        ScreenshotFormat.Jpg => "JPG",
        ScreenshotFormat.WebP => "WebP",
        ScreenshotFormat.Avif => "AVIF",
        ScreenshotFormat.Pdf => "PDF",
        _ => "PNG"
    };

    public static string GetFileExtension(this ScreenshotFormat format) => format switch
    {
        ScreenshotFormat.Png => "png",
        ScreenshotFormat.Jpg => "jpg",
        ScreenshotFormat.WebP => "webp",
        ScreenshotFormat.Avif => "avif",
        ScreenshotFormat.Pdf => "pdf",
        _ => "png"
    };

    public static bool SupportsQuality(this ScreenshotFormat format) =>
        format is ScreenshotFormat.Jpg or ScreenshotFormat.WebP or ScreenshotFormat.Avif;

    public static bool SupportsLosslessToggle(this ScreenshotFormat format) =>
        format == ScreenshotFormat.WebP;

    public static string GetBadgeText(this ScreenshotFormat format) => format switch
    {
        ScreenshotFormat.Png => "Lossless • Transparansi penuh",
        ScreenshotFormat.Jpg => "Ringan • Kompatibilitas universal",
        ScreenshotFormat.WebP => "Modern • Hemat 30–60% ukuran",
        ScreenshotFormat.Avif => "Next-gen • Kompresi paling kecil",
        ScreenshotFormat.Pdf => "Dokumen • Siap cetak & multi-halaman",
        _ => ""
    };
}

public enum PdfPageSize
{
    Auto,
    A4,
    Letter
}

public static class PdfPageSizeExtensions
{
    public static string GetDisplayLabel(this PdfPageSize pageSize) => pageSize switch
    {
        PdfPageSize.Auto => "Auto (Fit Gambar)",
        PdfPageSize.A4 => "A4 (Multi-Halaman)",
        PdfPageSize.Letter => "US Letter (Multi-Halaman)",
        _ => "Auto"
    };

    /// <summary>Returns page dimensions in PDF points (72 pt/inch), or null for Auto.</summary>
    public static (float WidthPt, float HeightPt)? GetPoints(this PdfPageSize pageSize) => pageSize switch
    {
        PdfPageSize.Auto => null,
        PdfPageSize.A4 => (595.28f, 841.89f),
        PdfPageSize.Letter => (612.0f, 792.0f),
        _ => null
    };
}

public sealed record ScreenshotExportOptions
{
    public const int MaxCustomWidth = 16384;
    public const int MinCustomWidth = 64;

    public ScreenshotFormat Format { get; init; } = ScreenshotFormat.Png;
    public int Quality { get; init; } = 85;
    public bool WebPLossless { get; init; }
    public ExportScaleMode ScaleMode { get; init; } = ExportScaleMode.Native2x;
    public int CustomWidth { get; init; } = 1920;
    public PdfPageSize PdfPageSize { get; init; } = PdfPageSize.Auto;

    public int ClampedQuality => Math.Clamp(Quality, 1, 100);
    public int ClampedCustomWidth => Math.Clamp(CustomWidth, MinCustomWidth, MaxCustomWidth);

    /// <summary>
    /// Computes the output pixel width for a source bitmap of <paramref name="sourcePixelWidth"/> captured at
    /// <paramref name="sourceScaleFactor"/> (DPI scale). Never returns &lt; 1 or &gt; <see cref="MaxCustomWidth"/>.
    /// </summary>
    public int ResolvedTargetWidth(int sourcePixelWidth, double sourceScaleFactor)
    {
        var safeSource = Math.Max(1, sourcePixelWidth);
        var safeScale = Math.Max(1.0, sourceScaleFactor);
        var logicalWidth = Math.Max(1, (int)Math.Round(safeSource / safeScale));

        var raw = ScaleMode switch
        {
            ExportScaleMode.Logical1x => Math.Min(logicalWidth, safeSource),
            ExportScaleMode.Native2x => safeSource,
            ExportScaleMode.Custom => ClampedCustomWidth,
            _ => safeSource
        };
        return Math.Clamp(raw, 1, MaxCustomWidth);
    }
}

public sealed record ScreenshotExportResult(
    string OutputPath,
    long FileSize,
    ScreenshotFormat Format,
    int PixelWidth,
    int PixelHeight,
    string? WarningMessage = null
);

public sealed class ScreenshotExportException : Exception
{
    public ScreenshotExportException(string message, Exception? inner = null)
        : base(message, inner)
    {
    }
}
