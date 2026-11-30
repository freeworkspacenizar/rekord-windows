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
/// Deep module performing live vertical scrolling screenshot stitching.
/// Materializes compact appended strips instead of retaining full frames, automatically detects
/// and deduplicates sticky headers/footers, supports fast scroll steps (up to ~70% viewport),
/// rejects static duplicates or upward scrolling, and enforces a safe 25,000 px cap.
/// </summary>
public sealed class ImageStitcher : IDisposable
{
    public const int MaxStitchedHeight = 25000;
    public const int MaxStitchedFrames = 120;

    private sealed class StripEntry : IDisposable
    {
        public SKBitmap Bitmap { get; }
        public StripEntry(SKBitmap bitmap) => Bitmap = bitmap;
        public void Dispose() => Bitmap.Dispose();
    }

    private readonly List<StripEntry> _strips = new();
    private SKBitmap? _lastFrame;
    private SKBitmap? _stickyFooterStrip;
    private int _frameWidth;
    private int _frameHeight;
    private int _stickyHeaderHeight;
    private int _stickyFooterHeight;
    private int _totalHeight;
    private int _acceptedFrames;

    public int TotalHeight => _totalHeight + (_stickyFooterStrip?.Height ?? 0);
    public int AcceptedFrames => _acceptedFrames;
    public bool LimitReached => TotalHeight >= MaxStitchedHeight || _acceptedFrames >= MaxStitchedFrames;

    public StitchAppendResult AppendFrame(SKBitmap frame)
    {
        if (frame is null || frame.Width <= 0 || frame.Height <= 0)
            return new StitchAppendResult(false, TotalHeight, _acceptedFrames, LimitReached, 0);

        if (LimitReached)
            return new StitchAppendResult(false, TotalHeight, _acceptedFrames, true, 0);

        // First frame initializes geometry
        if (_lastFrame is null)
        {
            _frameWidth = frame.Width;
            _frameHeight = frame.Height;
            _lastFrame = frame.Copy();
            _strips.Add(new StripEntry(frame.Copy()));
            _totalHeight = frame.Height;
            _acceptedFrames = 1;
            return new StitchAppendResult(true, TotalHeight, _acceptedFrames, LimitReached, 0);
        }

        // Ignore mismatched frame dimensions
        if (frame.Width != _frameWidth || frame.Height != _frameHeight)
            return new StitchAppendResult(false, TotalHeight, _acceptedFrames, LimitReached, 0);

        // Extract row luminance signatures for fast, robust vertical alignment & sticky detection
        var prevLuma = ComputeRowSignatures(_lastFrame);
        var currLuma = ComputeRowSignatures(frame);

        // 1. Check if frame is nearly identical (no scroll)
        if (ComputeMeanRowDiff(prevLuma, currLuma, 0, _frameHeight) < 2.0)
            return new StitchAppendResult(false, TotalHeight, _acceptedFrames, LimitReached, 0);

        // 2. Detect sticky header & sticky footer (unchanged top/bottom bands between frames)
        var detectedTop = DetectStickyHeader(prevLuma, currLuma, _frameHeight);
        var detectedBottom = DetectStickyFooter(prevLuma, currLuma, _frameHeight);

        // Lock sticky margins conservatively on the second frame (or refine upward if still pinned)
        if (_acceptedFrames == 1)
        {
            _stickyHeaderHeight = detectedTop;
            _stickyFooterHeight = detectedBottom;

            // If a sticky footer was detected, trim it off the bottom of the first strip and save it for finalization
            if (_stickyFooterHeight > 0 && _strips.Count == 1 && _strips[0].Bitmap.Height > _stickyFooterHeight + 20)
            {
                var first = _strips[0].Bitmap;
                var bodyH = first.Height - _stickyFooterHeight;
                _stickyFooterStrip = SliceRows(first, bodyH, _stickyFooterHeight);
                var trimmed = SliceRows(first, 0, bodyH);
                _strips[0].Dispose();
                _strips[0] = new StripEntry(trimmed);
                _totalHeight = bodyH;
            }
        }
        else
        {
            // Keep only the persistent intersection of sticky header/footer across frames
            _stickyHeaderHeight = Math.Min(_stickyHeaderHeight, detectedTop);
            _stickyFooterHeight = Math.Min(_stickyFooterHeight, detectedBottom);
            if (_stickyFooterHeight > 0)
            {
                _stickyFooterStrip?.Dispose();
                _stickyFooterStrip = SliceRows(frame, _frameHeight - _stickyFooterHeight, _stickyFooterHeight);
            }
        }

        var contentTop = _stickyHeaderHeight;
        var contentBottom = _frameHeight - _stickyFooterHeight;
        var contentHeight = contentBottom - contentTop;
        if (contentHeight < 40)
            return new StitchAppendResult(false, TotalHeight, _acceptedFrames, LimitReached, 0);

        // 3. Find downward scroll delta: content rows [contentTop + delta .. contentBottom] of prevFrame
        //    match content rows [contentTop .. contentBottom - delta] of currFrame.
        var bestDelta = FindDownwardScrollDelta(_lastFrame, frame, prevLuma, currLuma, contentTop, contentBottom);
        if (bestDelta <= 4)
            return new StitchAppendResult(false, TotalHeight, _acceptedFrames, LimitReached, 0);

        // Clamp appended strip to height cap
        var footerReserve = _stickyFooterStrip?.Height ?? 0;
        var remainingBudget = Math.Max(0, MaxStitchedHeight - _totalHeight - footerReserve);
        if (remainingBudget <= 0)
            return new StitchAppendResult(false, TotalHeight, _acceptedFrames, true, 0);

        var appendHeight = Math.Min(bestDelta, remainingBudget);
        var appendStartY = contentBottom - bestDelta;
        if (appendStartY < contentTop)
        {
            appendStartY = contentTop;
            appendHeight = Math.Min(contentHeight, remainingBudget);
        }

        var strip = SliceRows(frame, appendStartY, appendHeight);
        _strips.Add(new StripEntry(strip));
        _totalHeight += appendHeight;
        _acceptedFrames++;

        _lastFrame.Dispose();
        _lastFrame = frame.Copy();

        return new StitchAppendResult(true, TotalHeight, _acceptedFrames, LimitReached, bestDelta);
    }

    public SKBitmap? BuildStitchedBitmap()
    {
        if (_strips.Count == 0 || _frameWidth <= 0)
            return null;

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

        if (_stickyFooterStrip is not null && y < finalHeight)
        {
            var drawH = Math.Min(_stickyFooterStrip.Height, finalHeight - y);
            if (drawH > 0)
                canvas.DrawBitmap(_stickyFooterStrip, new SKRect(0, 0, _frameWidth, drawH), new SKRect(0, y, _frameWidth, y + drawH));
        }

        canvas.Flush();
        return output;
    }

    private static int FindDownwardScrollDelta(
        SKBitmap prev,
        SKBitmap curr,
        byte[][] prevRows,
        byte[][] currRows,
        int contentTop,
        int contentBottom)
    {
        var contentH = contentBottom - contentTop;
        var minDelta = Math.Max(6, contentH / 80);
        // Support fast scroll steps up to 78% of viewport height while maintaining >= 22% overlap
        var maxDelta = (int)(contentH * 0.78);
        var minOverlap = Math.Max(24, contentH - maxDelta);
        if (minDelta >= maxDelta) return 0;

        // Coarse pass (step 2) over row signatures for full overlap region
        var bestDelta = 0;
        var bestScore = double.MaxValue;
        var zeroShiftScore = EvaluateOverlapScore(prevRows, currRows, contentTop, contentBottom, 0);

        for (var delta = minDelta; delta <= maxDelta; delta += 2)
        {
            var overlap = contentH - delta;
            if (overlap < minOverlap) break;

            var score = EvaluateOverlapScore(prevRows, currRows, contentTop, contentBottom, delta);
            if (score < bestScore)
            {
                bestScore = score;
                bestDelta = delta;
            }
        }

        if (bestDelta == 0) return 0;

        // Fine pass (+/- 3 px) around bestDelta using full signature rows
        var refinedDelta = bestDelta;
        var refinedScore = bestScore;
        for (var d = Math.Max(minDelta, bestDelta - 3); d <= Math.Min(maxDelta, bestDelta + 3); d++)
        {
            var score = EvaluateOverlapScore(prevRows, currRows, contentTop, contentBottom, d);
            if (score < refinedScore)
            {
                refinedScore = score;
                refinedDelta = d;
            }
        }

        // Also check upward scroll: if upward scroll matches strictly better than downward, reject!
        var bestUpScore = double.MaxValue;
        for (var delta = minDelta; delta <= maxDelta; delta += 4)
        {
            var upScore = EvaluateUpwardOverlapScore(prevRows, currRows, contentTop, contentBottom, delta);
            if (upScore < bestUpScore)
                bestUpScore = upScore;
        }

        if (bestUpScore + 1.5 < refinedScore)
            return 0;

        // Require genuinely good visual match & strictly better than static (delta=0)
        if (refinedScore > 14.0 || refinedScore > zeroShiftScore * 0.78)
            return 0;

        // Final 2D pixel confirmation on sampled overlap strips to prevent false match on blank white pages
        if (!VerifyOverlapPixels(prev, curr, contentTop, contentBottom, refinedDelta))
            return 0;

        return refinedDelta;
    }

    private static double EvaluateOverlapScore(
        byte[][] prevRows,
        byte[][] currRows,
        int contentTop,
        int contentBottom,
        int delta)
    {
        var overlap = (contentBottom - contentTop) - delta;
        if (overlap <= 0) return double.MaxValue;

        var stride = Math.Max(1, overlap / 48);
        long sum = 0;
        long count = 0;
        var cols = prevRows[0].Length;

        for (var offset = 0; offset < overlap; offset += stride)
        {
            var pRow = prevRows[contentTop + delta + offset];
            var cRow = currRows[contentTop + offset];
            for (var c = 0; c < cols; c++)
            {
                sum += Math.Abs(pRow[c] - cRow[c]);
            }
            count += cols;
        }
        return count == 0 ? double.MaxValue : (double)sum / count;
    }

    private static double EvaluateUpwardOverlapScore(
        byte[][] prevRows,
        byte[][] currRows,
        int contentTop,
        int contentBottom,
        int delta)
    {
        var overlap = (contentBottom - contentTop) - delta;
        if (overlap <= 0) return double.MaxValue;

        var stride = Math.Max(1, overlap / 36);
        long sum = 0;
        long count = 0;
        var cols = prevRows[0].Length;

        for (var offset = 0; offset < overlap; offset += stride)
        {
            var pRow = prevRows[contentTop + offset];
            var cRow = currRows[contentTop + delta + offset];
            for (var c = 0; c < cols; c++)
            {
                sum += Math.Abs(pRow[c] - cRow[c]);
            }
            count += cols;
        }
        return count == 0 ? double.MaxValue : (double)sum / count;
    }

    private static bool VerifyOverlapPixels(
        SKBitmap prev,
        SKBitmap curr,
        int contentTop,
        int contentBottom,
        int delta)
    {
        var overlap = (contentBottom - contentTop) - delta;
        if (overlap < 12) return false;

        var rowStep = Math.Max(1, overlap / 18);
        var colStep = Math.Max(1, prev.Width / 48);
        long diffSum = 0;
        long samples = 0;

        for (var offset = 0; offset < overlap; offset += rowStep)
        {
            var py = contentTop + delta + offset;
            var cy = contentTop + offset;
            for (var x = 0; x < prev.Width; x += colStep)
            {
                var p = prev.GetPixel(x, py);
                var c = curr.GetPixel(x, cy);
                diffSum += Math.Abs(p.Red - c.Red) + Math.Abs(p.Green - c.Green) + Math.Abs(p.Blue - c.Blue);
                samples += 3;
            }
        }

        return samples > 0 && ((double)diffSum / samples) <= 15.0;
    }

    private static int DetectStickyHeader(byte[][] prevRows, byte[][] currRows, int height)
    {
        var maxHeader = Math.Min(height / 3, 260);
        var y = 0;
        while (y < maxHeader && RowDiff(prevRows[y], currRows[y]) < 2.2)
            y++;
        // Ignore tiny 1-3 px accidental borders; only count meaningful sticky header (>= 12 px)
        return y >= 12 ? y : 0;
    }

    private static int DetectStickyFooter(byte[][] prevRows, byte[][] currRows, int height)
    {
        var maxFooter = Math.Min(height / 3, 240);
        var count = 0;
        while (count < maxFooter)
        {
            var y = height - 1 - count;
            if (RowDiff(prevRows[y], currRows[y]) >= 2.2) break;
            count++;
        }
        return count >= 12 ? count : 0;
    }

    private static byte[][] ComputeRowSignatures(SKBitmap bitmap)
    {
        const int sampleCols = 64;
        var w = bitmap.Width;
        var h = bitmap.Height;
        var rows = new byte[h][];
        var cols = Math.Min(sampleCols, w);

        var pixels = bitmap.Pixels;
        for (var y = 0; y < h; y++)
        {
            var sig = new byte[cols];
            var rowOffset = y * w;
            for (var i = 0; i < cols; i++)
            {
                var x = (int)((long)i * (w - 1) / Math.Max(1, cols - 1));
                var c = pixels[rowOffset + x];
                sig[i] = (byte)((c.Red * 77 + c.Green * 150 + c.Blue * 29) >> 8);
            }
            rows[y] = sig;
        }
        return rows;
    }

    private static double RowDiff(byte[] a, byte[] b)
    {
        long sum = 0;
        for (var i = 0; i < a.Length; i++)
            sum += Math.Abs(a[i] - b[i]);
        return (double)sum / Math.Max(1, a.Length);
    }

    private static double ComputeMeanRowDiff(byte[][] a, byte[][] b, int startY, int endY)
    {
        var step = Math.Max(1, (endY - startY) / 40);
        double sum = 0;
        int count = 0;
        for (var y = startY; y < endY; y += step)
        {
            sum += RowDiff(a[y], b[y]);
            count++;
        }
        return count == 0 ? 0 : sum / count;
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
        _lastFrame?.Dispose();
        _lastFrame = null;
        _stickyFooterStrip?.Dispose();
        _stickyFooterStrip = null;
    }
}
