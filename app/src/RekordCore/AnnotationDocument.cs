using System;
using System.Collections.Generic;
using System.Linq;

namespace RekordCore;

public enum AnnotationTool
{
    Select,
    Crop,
    Arrow,
    Rectangle,
    Ellipse,
    Freehand,
    Highlighter,
    Text,
    NumberedStep,
    Blur,
    Pixelate
}

public static class AnnotationToolExtensions
{
    public static string GetDisplayName(this AnnotationTool tool) => tool switch
    {
        AnnotationTool.Select => "Pilih",
        AnnotationTool.Crop => "Crop",
        AnnotationTool.Arrow => "Panah",
        AnnotationTool.Rectangle => "Kotak",
        AnnotationTool.Ellipse => "Elips",
        AnnotationTool.Freehand => "Pena",
        AnnotationTool.Highlighter => "Stabilo",
        AnnotationTool.Text => "Teks",
        AnnotationTool.NumberedStep => "Langkah",
        AnnotationTool.Blur => "Blur",
        AnnotationTool.Pixelate => "Pixelate",
        _ => tool.ToString()
    };

    public static bool IsDrawingTool(this AnnotationTool tool) =>
        tool is not (AnnotationTool.Select or AnnotationTool.Crop);

    public static bool IsPrivacyTool(this AnnotationTool tool) =>
        tool is AnnotationTool.Blur or AnnotationTool.Pixelate;
}

public readonly record struct AnnotationColor(byte R, byte G, byte B, byte A = 255)
{
    public static readonly AnnotationColor Red = new(239, 68, 68);
    public static readonly AnnotationColor Orange = new(249, 115, 22);
    public static readonly AnnotationColor Yellow = new(250, 204, 21);
    public static readonly AnnotationColor Green = new(34, 197, 94);
    public static readonly AnnotationColor Blue = new(59, 130, 246);
    public static readonly AnnotationColor Purple = new(168, 85, 247);
    public static readonly AnnotationColor White = new(255, 255, 255);
    public static readonly AnnotationColor Black = new(24, 24, 27);

    public static readonly AnnotationColor[] Palette =
    {
        Red, Orange, Yellow, Green, Blue, Purple, White, Black
    };
}

public readonly record struct PointD(double X, double Y);

public sealed record AnnotationElement
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public AnnotationTool Tool { get; init; }
    /// <summary>Normalized 0..1 coordinates relative to the cropped image.</summary>
    public PointD Start { get; init; }
    public PointD End { get; init; }
    public IReadOnlyList<PointD> Points { get; init; } = Array.Empty<PointD>();
    public AnnotationColor Color { get; init; } = AnnotationColor.Red;
    /// <summary>Stroke thickness in logical points (at 1x).</summary>
    public double StrokeWidth { get; init; } = 3.5;
    public double FontSize { get; init; } = 16.0;
    public string Text { get; init; } = string.Empty;
    public int StepNumber { get; init; } = 1;
    /// <summary>Blur radius or pixel block size in logical points.</summary>
    public double BlurIntensity { get; init; } = 14.0;

    public RectD NormalizedBoundingRect
    {
        get
        {
            if (Tool is AnnotationTool.Freehand or AnnotationTool.Highlighter && Points.Count > 0)
            {
                var minX = Points.Min(p => p.X);
                var minY = Points.Min(p => p.Y);
                var maxX = Points.Max(p => p.X);
                var maxY = Points.Max(p => p.Y);
                return new RectD(minX, minY, Math.Max(0.005, maxX - minX), Math.Max(0.005, maxY - minY));
            }
            var x1 = Math.Min(Start.X, End.X);
            var y1 = Math.Min(Start.Y, End.Y);
            var x2 = Math.Max(Start.X, End.X);
            var y2 = Math.Max(Start.Y, End.Y);
            return new RectD(x1, y1, Math.Max(0.005, x2 - x1), Math.Max(0.005, y2 - y1));
        }
    }
}

public enum BackgroundPreset
{
    None,
    Sunset,
    Ocean,
    Aurora,
    Midnight,
    Slate,
    Graphite,
    SolidWhite,
    SolidDark,
    Transparent
}

public static class BackgroundPresetExtensions
{
    public static string GetDisplayName(this BackgroundPreset preset) => preset switch
    {
        BackgroundPreset.None => "Tanpa Latar",
        BackgroundPreset.Sunset => "Sunset",
        BackgroundPreset.Ocean => "Ocean",
        BackgroundPreset.Aurora => "Aurora",
        BackgroundPreset.Midnight => "Midnight",
        BackgroundPreset.Slate => "Slate",
        BackgroundPreset.Graphite => "Graphite",
        BackgroundPreset.SolidWhite => "Putih",
        BackgroundPreset.SolidDark => "Gelap",
        BackgroundPreset.Transparent => "Transparan",
        _ => preset.ToString()
    };
}

public enum BackgroundPaddingSize
{
    Off = 0,
    Small = 32,
    Medium = 64,
    Large = 112
}

public static class BackgroundPaddingSizeExtensions
{
    public static string GetShortLabel(this BackgroundPaddingSize size) => size switch
    {
        BackgroundPaddingSize.Off => "Off",
        BackgroundPaddingSize.Small => "S",
        BackgroundPaddingSize.Medium => "M",
        BackgroundPaddingSize.Large => "L",
        _ => "Off"
    };
}

public sealed record BackgroundStyle
{
    public BackgroundPreset Preset { get; init; } = BackgroundPreset.None;
    public BackgroundPaddingSize Padding { get; init; } = BackgroundPaddingSize.Off;
    public double CornerRadius { get; init; } = 12.0;
    public bool ShadowEnabled { get; init; } = true;

    public bool IsActive => Padding != BackgroundPaddingSize.Off && Preset != BackgroundPreset.None;
}

/// <summary>
/// Non-destructive annotation document storing normalized 0..1 elements, crop rectangle,
/// background padding style, and branching Undo/Redo history (cap 50).
/// </summary>
public sealed class AnnotationDocument
{
    private const int MaxUndoSteps = 50;

    private sealed record Snapshot(
        IReadOnlyList<AnnotationElement> Elements,
        RectD? CropRect,
        BackgroundStyle Background
    );

    private readonly List<Snapshot> _undoStack = new();
    private readonly List<Snapshot> _redoStack = new();
    private readonly List<AnnotationElement> _elements = new();

    public IReadOnlyList<AnnotationElement> Elements => _elements;
    public RectD? CropRect { get; private set; }
    public BackgroundStyle Background { get; private set; } = new();

    public bool CanUndo => _undoStack.Count > 0;
    public bool CanRedo => _redoStack.Count > 0;
    public bool HasEdits => _elements.Count > 0 || CropRect is not null || Background.IsActive;

    public int NextStepNumber =>
        _elements.Where(e => e.Tool == AnnotationTool.NumberedStep)
                 .Select(e => e.StepNumber)
                 .DefaultIfEmpty(0)
                 .Max() + 1;

    public event Action? Changed;

    public void AddElement(AnnotationElement element)
    {
        PushUndo();
        _elements.Add(element);
        Changed?.Invoke();
    }

    public void UpdateElement(AnnotationElement updated, bool recordUndo = true)
    {
        var idx = _elements.FindIndex(e => e.Id == updated.Id);
        if (idx < 0) return;
        if (recordUndo) PushUndo();
        _elements[idx] = updated;
        Changed?.Invoke();
    }

    public void MoveElement(Guid id, double dx, double dy, bool recordUndo = false)
    {
        var idx = _elements.FindIndex(e => e.Id == id);
        if (idx < 0) return;
        if (recordUndo) PushUndo();

        var el = _elements[idx];
        var movedPoints = el.Points.Count > 0
            ? el.Points.Select(p => new PointD(p.X + dx, p.Y + dy)).ToArray()
            : el.Points;

        _elements[idx] = el with
        {
            Start = new PointD(el.Start.X + dx, el.Start.Y + dy),
            End = new PointD(el.End.X + dx, el.End.Y + dy),
            Points = movedPoints
        };
        Changed?.Invoke();
    }

    public void RecordSnapshotForDrag()
    {
        PushUndo();
    }

    public bool DeleteElement(Guid id)
    {
        var idx = _elements.FindIndex(e => e.Id == id);
        if (idx < 0) return false;
        PushUndo();
        _elements.RemoveAt(idx);
        Changed?.Invoke();
        return true;
    }

    /// <summary>
    /// Sets a normalized 0..1 crop rectangle relative to the ORIGINAL uncropped image,
    /// remapping existing annotations from the previous crop coordinate space so blur/arrows stay anchored.
    /// </summary>
    public void SetCropRect(RectD newCrop)
    {
        var clamped = ClampNormalizedCrop(newCrop);
        if (clamped.Width < 0.02 || clamped.Height < 0.02)
            return;

        PushUndo();
        var oldCrop = CropRect ?? new RectD(0, 0, 1, 1);
        RemapElements(oldCrop, clamped);
        CropRect = IsFullRect(clamped) ? null : clamped;
        Changed?.Invoke();
    }

    public void ResetCrop()
    {
        if (CropRect is null) return;
        PushUndo();
        var oldCrop = CropRect.Value;
        var full = new RectD(0, 0, 1, 1);
        RemapElements(oldCrop, full);
        CropRect = null;
        Changed?.Invoke();
    }

    public void SetBackground(BackgroundStyle style, bool recordUndo = true)
    {
        if (style == Background) return;
        if (recordUndo) PushUndo();
        Background = style;
        Changed?.Invoke();
    }

    public void ResetAll()
    {
        if (!HasEdits) return;
        PushUndo();
        _elements.Clear();
        CropRect = null;
        Background = new BackgroundStyle();
        Changed?.Invoke();
    }

    public bool Undo()
    {
        if (_undoStack.Count == 0) return false;
        _redoStack.Add(CaptureSnapshot());
        var snap = _undoStack[^1];
        _undoStack.RemoveAt(_undoStack.Count - 1);
        RestoreSnapshot(snap);
        Changed?.Invoke();
        return true;
    }

    public bool Redo()
    {
        if (_redoStack.Count == 0) return false;
        _undoStack.Add(CaptureSnapshot());
        var snap = _redoStack[^1];
        _redoStack.RemoveAt(_redoStack.Count - 1);
        RestoreSnapshot(snap);
        Changed?.Invoke();
        return true;
    }

    /// <summary>
    /// Hit-tests topmost annotation at a normalized point (0..1 relative to cropped image).
    /// </summary>
    public Guid? HitTest(PointD normalizedPoint, SizeD croppedImageLogicalSize)
    {
        var w = Math.Max(1.0, croppedImageLogicalSize.Width);
        var h = Math.Max(1.0, croppedImageLogicalSize.Height);
        var px = normalizedPoint.X * w;
        var py = normalizedPoint.Y * h;

        for (var i = _elements.Count - 1; i >= 0; i--)
        {
            var el = _elements[i];
            var tol = Math.Max(10.0, el.StrokeWidth * 1.8);

            switch (el.Tool)
            {
                case AnnotationTool.NumberedStep:
                {
                    var cx = el.Start.X * w;
                    var cy = el.Start.Y * h;
                    if (double.Hypot(px - cx, py - cy) <= 18.0)
                        return el.Id;
                    break;
                }
                case AnnotationTool.Text:
                {
                    var tx = el.Start.X * w;
                    var ty = el.Start.Y * h;
                    var estW = Math.Max(48.0, el.Text.Length * el.FontSize * 0.62 + 18.0);
                    var estH = el.FontSize * 1.65 + 10.0;
                    if (px >= tx - 8 && px <= tx + estW + 8 && py >= ty - 8 && py <= ty + estH + 8)
                        return el.Id;
                    break;
                }
                case AnnotationTool.Arrow:
                {
                    var d = DistancePointToSegment(
                        px, py,
                        el.Start.X * w, el.Start.Y * h,
                        el.End.X * w, el.End.Y * h
                    );
                    if (d <= tol)
                        return el.Id;
                    break;
                }
                case AnnotationTool.Freehand:
                case AnnotationTool.Highlighter:
                {
                    if (el.Points.Count == 1)
                    {
                        if (double.Hypot(px - el.Points[0].X * w, py - el.Points[0].Y * h) <= tol)
                            return el.Id;
                    }
                    for (var j = 1; j < el.Points.Count; j++)
                    {
                        var d = DistancePointToSegment(
                            px, py,
                            el.Points[j - 1].X * w, el.Points[j - 1].Y * h,
                            el.Points[j].X * w, el.Points[j].Y * h
                        );
                        if (d <= tol)
                            return el.Id;
                    }
                    break;
                }
                default:
                {
                    var r = el.NormalizedBoundingRect;
                    var rx1 = r.MinX * w - tol * 0.5;
                    var ry1 = r.MinY * h - tol * 0.5;
                    var rx2 = r.MaxX * w + tol * 0.5;
                    var ry2 = r.MaxY * h + tol * 0.5;
                    if (px >= rx1 && px <= rx2 && py >= ry1 && py <= ry2)
                        return el.Id;
                    break;
                }
            }
        }
        return null;
    }

    private void RemapElements(RectD fromCrop, RectD toCrop)
    {
        if (toCrop.Width <= 0.0001 || toCrop.Height <= 0.0001) return;

        PointD Remap(PointD p)
        {
            var origX = fromCrop.X + p.X * fromCrop.Width;
            var origY = fromCrop.Y + p.Y * fromCrop.Height;
            return new PointD(
                (origX - toCrop.X) / toCrop.Width,
                (origY - toCrop.Y) / toCrop.Height
            );
        }

        for (var i = 0; i < _elements.Count; i++)
        {
            var el = _elements[i];
            _elements[i] = el with
            {
                Start = Remap(el.Start),
                End = Remap(el.End),
                Points = el.Points.Count > 0 ? el.Points.Select(Remap).ToArray() : el.Points
            };
        }
    }

    private static RectD ClampNormalizedCrop(RectD r)
    {
        var x1 = Math.Clamp(Math.Min(r.MinX, r.MaxX), 0.0, 1.0);
        var y1 = Math.Clamp(Math.Min(r.MinY, r.MaxY), 0.0, 1.0);
        var x2 = Math.Clamp(Math.Max(r.MinX, r.MaxX), 0.0, 1.0);
        var y2 = Math.Clamp(Math.Max(r.MinY, r.MaxY), 0.0, 1.0);
        return new RectD(x1, y1, x2 - x1, y2 - y1);
    }

    private static bool IsFullRect(RectD r) =>
        r.X <= 0.001 && r.Y <= 0.001 && r.Width >= 0.998 && r.Height >= 0.998;

    private Snapshot CaptureSnapshot() => new(
        _elements.ToArray(),
        CropRect,
        Background
    );

    private void RestoreSnapshot(Snapshot snap)
    {
        _elements.Clear();
        _elements.AddRange(snap.Elements);
        CropRect = snap.CropRect;
        Background = snap.Background;
    }

    private void PushUndo()
    {
        _undoStack.Add(CaptureSnapshot());
        if (_undoStack.Count > MaxUndoSteps)
            _undoStack.RemoveAt(0);
        _redoStack.Clear();
    }

    private static double DistancePointToSegment(double px, double py, double x1, double y1, double x2, double y2)
    {
        var dx = x2 - x1;
        var dy = y2 - y1;
        var lenSq = dx * dx + dy * dy;
        if (lenSq < 1e-6) return double.Hypot(px - x1, py - y1);
        var t = Math.Clamp(((px - x1) * dx + (py - y1) * dy) / lenSq, 0.0, 1.0);
        return double.Hypot(px - (x1 + t * dx), py - (y1 + t * dy));
    }
}
