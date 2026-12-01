using System;
using System.Collections.Generic;
using SkiaSharp;

namespace RekordCore;

public readonly record struct StitchAppendResult(
    bool Accepted,
    int TotalHeight,
    int AcceptedFrames,
    bool LimitReached,
    int DetectedScrollDelta
);

/// <summary>
/// Deep module performing live vertical scrolling screenshot stitching (feature-parity with Rekord macOS).
/// Uses full-overlap validated grayscale template matching with automatic right-edge Windows scrollbar exclusion,
/// outlier-tolerant sticky header/footer deduplication, compact materialized strips (never retaining full frames),
/// ClearType/smooth-scroll tolerance, upward-scroll rejection, and a safe 25,000 px height cap.
/// </summary>
public sealed class ImageStitcher : IDisposable
{
    public const int MaxStitchedHeight = 25000;
    public const int MaxStitchedFrames = 160;

    private readonly struct GrayFingerprint
    {
        public int Width { get; }
        public int Height { get; }
        public int VStep { get; }
        /// <summary>Excludes rightmost columns so Windows vertical scrollbars (~18-24px) never corrupt matching.</summary>
        public int ActiveColumns { get; }
        public byte[] Pixels { get; }

        public GrayFingerprint(int width, int height, int vStep, int activeColumns, byte[] pixels)
        {
            Width = width;
            Height = height;
            VStep = vStep;
            ActiveColumns = activeColumns;
            Pixels = pixels;
        }
    }

    private sealed class StripEntry : IDisposable
    {
        public SKBitmap Bitmap { get; }
        public StripEntry(SKBitmap bitmap) => Bitmap = bitmap;
        public void Dispose() => Bitmap.Dispose();
    }

    private readonly List<StripEntry> _strips = new();
    private GrayFingerprint? _prevFingerprint;
    private SKBitmap? _lastFooterStrip;

    private int _frameWidth;
    private int _frameHeight;
    private bool _hasStartedScrolling;
    private int _lockedScrollBottomPx;
    private int _accumulatedBodyHeight;
    private int _acceptedFrames;
    private bool _isLimitReached;

    public int TotalHeight
    {
        get
        {
            var footerH = _hasStartedScrolling ? (_lastFooterStrip?.Height ?? 0) : 0;
            return Math.Min(MaxStitchedHeight, _accumulatedBodyHeight + footerH);
        }
    }

    public int AcceptedFrames => _acceptedFrames;
    public bool LimitReached => _isLimitReached || TotalHeight >= MaxStitchedHeight || _acceptedFrames >= MaxStitchedFrames;

    public StitchAppendResult AppendFrame(SKBitmap frame)
    {
        if (frame is null || frame.Width <= 0 || frame.Height <= 0)
            return new StitchAppendResult(false, TotalHeight, _acceptedFrames, LimitReached, 0);

        if (LimitReached)
            return new StitchAppendResult(false, TotalHeight, _acceptedFrames, true, 0);

        var currFP = MakeFingerprint(frame);

        // First frame initializes dimensions and materialized base strip
        if (_acceptedFrames == 0)
        {
            _frameWidth = frame.Width;
            _frameHeight = frame.Height;
            _prevFingerprint = currFP;
            var initialCap = Math.Min(frame.Height, MaxStitchedHeight);
            var baseStrip = SliceRows(frame, 0, initialCap);
            _strips.Add(new StripEntry(baseStrip));
            _accumulatedBodyHeight = baseStrip.Height;
            _lastFooterStrip = null;
            _acceptedFrames = 1;
            if (_accumulatedBodyHeight >= MaxStitchedHeight)
                _isLimitReached = true;
            return new StitchAppendResult(true, TotalHeight, _acceptedFrames, _isLimitReached, 0);
        }

        // Reject mismatched dimensions
        if (frame.Width != _frameWidth || frame.Height != _frameHeight || _prevFingerprint is not GrayFingerprint prevFP ||
            prevFP.Width != currFP.Width || prevFP.Height != currFP.Height)
        {
            return new StitchAppendResult(false, TotalHeight, _acceptedFrames, LimitReached, 0);
        }

        // 1. Skip unchanged frames quickly via middle-band MAD (gentle threshold 0.65 catches white prose + smooth scroll)
        var midStart = currFP.Height * 25 / 100;
        var midEnd = currFP.Height * 80 / 100;
        var zeroMidMAD = BandMAD(prevFP, currFP, midStart, midStart, Math.Max(1, midEnd - midStart));
        if (zeroMidMAD < 0.65)
            return new StitchAppendResult(false, TotalHeight, _acceptedFrames, LimitReached, 0);

        // 2. Detect static sticky header & sticky footer rows (excluding right scrollbar, tolerating cursor outliers)
        var maxStickyTop = currFP.Height * 35 / 100;
        var maxStickyBottom = currFP.Height * 25 / 100;
        var stickyTop = 0;
        while (stickyTop < maxStickyTop && IsStaticRow(prevFP, currFP, stickyTop))
            stickyTop++;

        var stickyBottom = 0;
        while (stickyBottom < maxStickyBottom)
        {
            var r = currFP.Height - 1 - stickyBottom;
            if (IsStaticRow(prevFP, currFP, r))
                stickyBottom++;
            else
                break;
        }

        var scrollTop = stickyTop;
        var scrollBottom = currFP.Height - stickyBottom;
        var scrollH = scrollBottom - scrollTop;
        if (scrollH < 32)
            return new StitchAppendResult(false, TotalHeight, _acceptedFrames, LimitReached, 0);

        // 3. High-range downward template matching (supports both smooth 4px scrolls and fast ~80% viewport jumps)
        var minShift = Math.Max(2, 4 / Math.Max(1, currFP.VStep));
        var templateH = Math.Min(64, Math.Max(18, scrollH / 6));

        // Anchor template near bottom of scrolling region for maximum shift range; fall back upward if bottom is blank
        var primaryStart = Math.Max(scrollTop + 4, scrollBottom - templateH - 2);
        var fallbackStart = scrollTop + Math.Max(4, (scrollH - templateH) * 58 / 100);
        var fallbackTopStart = scrollTop + Math.Max(4, (scrollH - templateH) * 35 / 100);

        int templateStart;
        if (BandMAD(prevFP, currFP, primaryStart, primaryStart, templateH) >= 1.2)
            templateStart = primaryStart;
        else if (BandMAD(prevFP, currFP, fallbackStart, fallbackStart, templateH) >= 1.2)
            templateStart = fallbackStart;
        else if (BandMAD(prevFP, currFP, fallbackTopStart, fallbackTopStart, templateH) >= 1.2)
            templateStart = fallbackTopStart;
        else
            return new StitchAppendResult(false, TotalHeight, _acceptedFrames, LimitReached, 0);

        var maxDownShift = Math.Min(templateStart - scrollTop, scrollH - 16);
        if (maxDownShift < minShift)
            return new StitchAppendResult(false, TotalHeight, _acceptedFrames, LimitReached, 0);

        // Collect downward candidates via template strip, then score top 5 over FULL overlap viewport
        var candidates = new List<(int Dy, double Mad)>();
        for (var dy = minShift; dy <= maxDownShift; dy++)
        {
            var mad = BandMAD(prevFP, currFP, templateStart, templateStart - dy, templateH);
            if (mad < 16.0)
                candidates.Add((dy, mad));
        }

        if (candidates.Count == 0)
            return new StitchAppendResult(false, TotalHeight, _acceptedFrames, LimitReached, 0);

        candidates.Sort((a, b) => a.Mad.CompareTo(b.Mad));

        var bestDownDy = 0;
        var bestFullDownMAD = double.MaxValue;
        var topCount = Math.Min(5, candidates.Count);
        for (var i = 0; i < topCount; i++)
        {
            var cand = candidates[i];
            var overlapH = scrollH - cand.Dy;
            if (overlapH < 16) continue;

            var fullMAD = BandMAD(prevFP, currFP, scrollTop + cand.Dy, scrollTop, overlapH);
            if (fullMAD < bestFullDownMAD)
            {
                bestFullDownMAD = fullMAD;
                bestDownDy = cand.Dy;
            }
        }

        var zeroFullMAD = BandMAD(prevFP, currFP, scrollTop, scrollTop, scrollH);

        // Symmetrically verify best upward shift over full overlap so upward scrolling is cleanly ignored
        var upTemplateStart = scrollTop + Math.Max(4, (scrollH - templateH) * 18 / 100);
        var maxUpShift = Math.Min(scrollBottom - (upTemplateStart + templateH), scrollH - 16);
        var bestFullUpMAD = double.MaxValue;
        if (maxUpShift >= minShift)
        {
            var upBestDy = 0;
            var upBestTplMAD = double.MaxValue;
            for (var dy = minShift; dy <= maxUpShift; dy++)
            {
                var mad = BandMAD(prevFP, currFP, upTemplateStart, upTemplateStart + dy, templateH);
                if (mad < upBestTplMAD)
                {
                    upBestTplMAD = mad;
                    upBestDy = dy;
                }
            }
            if (upBestDy >= minShift && upBestTplMAD < 16.0)
            {
                var upOverlapH = scrollH - upBestDy;
                if (upOverlapH >= 16)
                    bestFullUpMAD = BandMAD(prevFP, currFP, scrollTop, scrollTop + upBestDy, upOverlapH);
            }
        }

        // Accept downward shift only when confident, clearly better than zero-shift, and not beaten by upward shift
        if (bestDownDy < minShift || bestFullDownMAD >= 11.5 || bestFullDownMAD >= zeroFullMAD * 0.78)
            return new StitchAppendResult(false, TotalHeight, _acceptedFrames, LimitReached, 0);

        if (bestFullUpMAD + 0.5 < bestFullDownMAD)
            return new StitchAppendResult(false, TotalHeight, _acceptedFrames, LimitReached, 0);

        if (bestFullDownMAD > 1.8 && bestFullUpMAD <= bestFullDownMAD * 1.15)
            return new StitchAppendResult(false, TotalHeight, _acceptedFrames, LimitReached, 0);

        var dyPx = bestDownDy * currFP.VStep;
        var detectedBottomPx = stickyBottom == 0
            ? _frameHeight
            : Math.Min(_frameHeight, scrollBottom * currFP.VStep);

        var effectiveBottom = _hasStartedScrolling ? _lockedScrollBottomPx : Math.Max(32, detectedBottomPx);
        var footerH = Math.Max(0, _frameHeight - effectiveBottom);
        var maxBodyHeight = Math.Max(1, MaxStitchedHeight - footerH);

        var tentativeBodyHeight = _hasStartedScrolling
            ? _accumulatedBodyHeight
            : Math.Min(_accumulatedBodyHeight, effectiveBottom);
        var remainingBody = maxBodyHeight - tentativeBodyHeight;
        if (remainingBody <= 0)
        {
            _isLimitReached = true;
            return new StitchAppendResult(false, TotalHeight, _acceptedFrames, true, 0);
        }

        var clampedDy = Math.Min(dyPx, effectiveBottom);
        var stripH = Math.Min(clampedDy, remainingBody);
        if (stripH <= 0)
        {
            _isLimitReached = true;
            return new StitchAppendResult(false, TotalHeight, _acceptedFrames, true, 0);
        }

        var cropOriginY = Math.Max(0, effectiveBottom - clampedDy);
        var newStrip = SliceRows(frame, cropOriginY, stripH);

        // Trim sticky footer from first strip cleanly only once downward scrolling begins
        if (!_hasStartedScrolling)
        {
            _lockedScrollBottomPx = effectiveBottom;
            if (footerH > 0 && _strips.Count == 1 && _strips[0].Bitmap.Height > effectiveBottom)
            {
                var trimmedFirst = SliceRows(_strips[0].Bitmap, 0, effectiveBottom);
                _strips[0].Dispose();
                _strips[0] = new StripEntry(trimmedFirst);
                _accumulatedBodyHeight = trimmedFirst.Height;
            }
            _hasStartedScrolling = true;
        }

        _strips.Add(new StripEntry(newStrip));
        _accumulatedBodyHeight += newStrip.Height;

        _lastFooterStrip?.Dispose();
        _lastFooterStrip = footerH > 0 ? SliceRows(frame, effectiveBottom, footerH) : null;

        _prevFingerprint = currFP;
        _acceptedFrames++;

        if (_accumulatedBodyHeight >= maxBodyHeight || _acceptedFrames >= MaxStitchedFrames)
            _isLimitReached = true;

        return new StitchAppendResult(true, TotalHeight, _acceptedFrames, _isLimitReached, dyPx);
    }

    public SKBitmap? BuildStitchedBitmap()
    {
        if (_strips.Count == 0 || _frameWidth <= 0)
            return null;

        if (!_hasStartedScrolling || _strips.Count == 1)
            return _strips[0].Bitmap.Copy();

        var finalHeight = Math.Min(MaxStitchedHeight, TotalHeight);
        if (finalHeight <= 0)
            return null;

        var info = new SKImageInfo(_frameWidth, finalHeight, SKColorType.Bgra8888, SKAlphaType.Premul, SKColorSpace.CreateSrgb());
        var output = new SKBitmap(info);
        using var canvas = new SKCanvas(output);
        canvas.Clear(SKColors.White);

        var y = 0;
        foreach (var strip in _strips)
        {
            var drawH = Math.Min(strip.Bitmap.Height, finalHeight - y);
            if (drawH <= 0) break;
            canvas.DrawBitmap(strip.Bitmap, new SKRect(0, 0, _frameWidth, drawH), new SKRect(0, y, _frameWidth, y + drawH));
            y += drawH;
        }

        if (_lastFooterStrip is not null && y < finalHeight)
        {
            var drawH = Math.Min(_lastFooterStrip.Height, finalHeight - y);
            if (drawH > 0)
                canvas.DrawBitmap(_lastFooterStrip, new SKRect(0, 0, _frameWidth, drawH), new SKRect(0, y, _frameWidth, y + drawH));
        }

        canvas.Flush();
        return output;
    }

    private static GrayFingerprint MakeFingerprint(SKBitmap bitmap)
    {
        // Keep exact 1px vertical resolution up to 1400px (covers 1080p/1440p windows without quantization jitter)
        var vStep = bitmap.Height > 1400 ? 2 : 1;
        var fpW = Math.Min(128, Math.Max(16, bitmap.Width));
        var fpH = Math.Max(16, bitmap.Height / vStep);

        // Exclude rightmost ~8% of columns (at least 4 cols when fpW >= 48) so Windows vertical scrollbars
        // never corrupt static-row detection or overlap template matching.
        var scrollbarTrim = fpW >= 48 ? Math.Max(4, fpW * 8 / 100) : 0;
        var activeCols = Math.Max(12, fpW - scrollbarTrim);

        // Downsample directly to compact BGRA surface using Skia box/bilinear filtering (fast & ClearType-smooth)
        var smallInfo = new SKImageInfo(fpW, fpH, SKColorType.Bgra8888, SKAlphaType.Opaque, SKColorSpace.CreateSrgb());
        using var small = new SKBitmap(smallInfo);
        using (var canvas = new SKCanvas(small))
        {
            canvas.Clear(SKColors.White);
            using var paint = new SKPaint { FilterQuality = SKFilterQuality.Low };
            canvas.DrawBitmap(bitmap, new SKRect(0, 0, bitmap.Width, bitmap.Height), new SKRect(0, 0, fpW, fpH), paint);
            canvas.Flush();
        }

        var gray = new byte[fpW * fpH];
        var srcBytes = small.Bytes;
        for (var i = 0; i < gray.Length; i++)
        {
            var o = i * 4;
            // BGRA8888: [0]=B, [1]=G, [2]=R
            gray[i] = (byte)((srcBytes[o + 2] * 77 + srcBytes[o + 1] * 150 + srcBytes[o] * 29) >> 8);
        }

        return new GrayFingerprint(fpW, fpH, vStep, activeCols, gray);
    }

    /// <summary>
    /// Tolerates up to 8% outlier columns (e.g., mouse cursor hovering over a sticky navbar/footer)
    /// while requiring >= 92% of active columns to remain virtually unchanged.
    /// </summary>
    private static bool IsStaticRow(GrayFingerprint a, GrayFingerprint b, int row)
    {
        var cols = a.ActiveColumns;
        var off = row * a.Width;
        var changedCount = 0;
        var maxOutliers = Math.Max(1, cols * 8 / 100);
        for (var x = 0; x < cols; x++)
        {
            if (Math.Abs(a.Pixels[off + x] - b.Pixels[off + x]) > 4)
            {
                changedCount++;
                if (changedCount > maxOutliers)
                    return false;
            }
        }
        return true;
    }

    private static double BandMAD(GrayFingerprint a, GrayFingerprint b, int rowStartA, int rowStartB, int rowCount)
    {
        var w = a.Width;
        var cols = a.ActiveColumns;
        var rStep = rowCount > 60 ? 2 : 1;
        long sum = 0;
        long samples = 0;

        for (var r = 0; r < rowCount; r += rStep)
        {
            var offA = (rowStartA + r) * w;
            var offB = (rowStartB + r) * w;
            for (var x = 0; x < cols; x += 2)
            {
                sum += Math.Abs(a.Pixels[offA + x] - b.Pixels[offB + x]);
                samples++;
            }
        }

        return samples == 0 ? 255.0 : (double)sum / samples;
    }

    private static SKBitmap SliceRows(SKBitmap source, int startY, int height)
    {
        var safeY = Math.Clamp(startY, 0, Math.Max(0, source.Height - 1));
        var safeH = Math.Clamp(height, 1, source.Height - safeY);
        var info = new SKImageInfo(source.Width, safeH, SKColorType.Bgra8888, SKAlphaType.Premul, SKColorSpace.CreateSrgb());
        var slice = new SKBitmap(info);
        using var canvas = new SKCanvas(slice);
        canvas.Clear(SKColors.Transparent);
        canvas.DrawBitmap(source, new SKRect(0, safeY, source.Width, safeY + safeH), new SKRect(0, 0, source.Width, safeH));
        canvas.Flush();
        return slice;
    }

    public void Dispose()
    {
        foreach (var s in _strips) s.Dispose();
        _strips.Clear();
        _prevFingerprint = null;
        _lastFooterStrip?.Dispose();
        _lastFooterStrip = null;
    }
}
