using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Rekord.SystemServices;
using RekordCore;
using SkiaSharp;

namespace Rekord.UI;

/// <summary>
/// Interactive WPF canvas hosting the live SkiaSharp-rendered screenshot + non-destructive
/// 8-tool annotation interaction (Select/Move/Delete, Crop marquee, Arrow, Rect, Ellipse,
/// Freehand, Highlighter, NumberedStep, Text inline editor, Blur, Pixelate).
/// </summary>
public sealed class AnnotationCanvasControl : Grid
{
    private readonly SKBitmap _sourceBitmap;
    private readonly double _scaleFactor;
    private readonly AnnotationDocument _document;

    private readonly Image _imageView;
    private readonly Canvas _overlayCanvas;
    private readonly Border _inlineTextBoxContainer;
    private readonly TextBox _inlineTextBox;

    private RenderedAnnotationOutput? _currentRender;
    private Rect _displayedCanvasRect; // Rendered image rect in this control's DIP coordinates

    private bool _isDragging;
    private PointD _dragStartNorm;
    private PointD _dragCurrentNorm;
    private readonly List<PointD> _freehandPoints = new();
    private Guid? _draggingElementId;
    private PointD _lastMoveNorm;
    private PointD? _pendingTextNorm;

    public AnnotationTool ActiveTool { get; set; } = AnnotationTool.Arrow;
    public AnnotationColor ActiveColor { get; set; } = AnnotationColor.Red;
    public double ActiveStrokeWidth { get; set; } = 3.5;
    public double ActiveBlurIntensity { get; set; } = 14.0;
    public double ActiveFontSize { get; set; } = 18.0;

    public Guid? SelectedElementId { get; private set; }
    public RectD? PendingCropRect { get; private set; }

    public event Action? SelectionChanged;
    public event Action? RenderUpdated;
    public event Action<RectD?>? PendingCropChanged;

    public RenderedAnnotationOutput? CurrentRender => _currentRender;

    public AnnotationCanvasControl(SKBitmap sourceBitmap, double scaleFactor, AnnotationDocument document)
    {
        _sourceBitmap = sourceBitmap;
        _scaleFactor = Math.Max(1.0, scaleFactor);
        _document = document;

        Background = new SolidColorBrush(Color.FromRgb(17, 19, 24));
        ClipToBounds = true;
        Focusable = true;

        _imageView = new Image
        {
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            SnapsToDevicePixels = true
        };
        RenderOptions.SetBitmapScalingMode(_imageView, BitmapScalingMode.HighQuality);

        _overlayCanvas = new Canvas
        {
            Background = Brushes.Transparent,
            IsHitTestVisible = false
        };

        _inlineTextBox = new TextBox
        {
            MinWidth = 120,
            MaxWidth = 340,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
            CaretBrush = Brushes.White,
            Background = new SolidColorBrush(Color.FromArgb(235, 20, 22, 28)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(71, 161, 255)),
            BorderThickness = new Thickness(1.5),
            Padding = new Thickness(8, 5, 8, 5),
            AcceptsReturn = false
        };
        _inlineTextBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                CommitInlineText();
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                CancelInlineText();
            }
        };
        _inlineTextBox.LostKeyboardFocus += (_, _) => CommitInlineText();

        _inlineTextBoxContainer = new Border
        {
            Child = _inlineTextBox,
            CornerRadius = new CornerRadius(6),
            Visibility = Visibility.Collapsed,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top
        };

        Children.Add(_imageView);
        Children.Add(_overlayCanvas);
        Children.Add(_inlineTextBoxContainer);

        SizeChanged += (_, _) =>
        {
            RecomputeDisplayedRect();
            RedrawOverlay();
        };

        MouseLeftButtonDown += OnCanvasMouseDown;
        MouseMove += OnCanvasMouseMove;
        MouseLeftButtonUp += OnCanvasMouseUp;

        _document.Changed += OnDocumentChanged;
        RefreshRender();
    }

    public void DisposeResources()
    {
        _document.Changed -= OnDocumentChanged;
        _currentRender?.Dispose();
        _currentRender = null;
    }

    public void ClearSelection()
    {
        if (SelectedElementId is null) return;
        SelectedElementId = null;
        SelectionChanged?.Invoke();
        RefreshRender();
    }

    public void DeleteSelected()
    {
        if (!SelectedElementId.HasValue) return;
        var id = SelectedElementId.Value;
        SelectedElementId = null;
        _document.DeleteElement(id);
        SelectionChanged?.Invoke();
    }

    public void ApplyPendingCrop()
    {
        if (PendingCropRect is not RectD localCrop) return;
        // Convert crop relative to currently displayed cropped image back to original image space
        var baseCrop = _document.CropRect ?? new RectD(0, 0, 1, 1);
        var origCrop = new RectD(
            baseCrop.X + localCrop.X * baseCrop.Width,
            baseCrop.Y + localCrop.Y * baseCrop.Height,
            localCrop.Width * baseCrop.Width,
            localCrop.Height * baseCrop.Height
        );
        PendingCropRect = null;
        PendingCropChanged?.Invoke(null);
        _document.SetCropRect(origCrop);
    }

    public void CancelPendingCrop()
    {
        if (PendingCropRect is null) return;
        PendingCropRect = null;
        PendingCropChanged?.Invoke(null);
        RedrawOverlay();
    }

    public void RefreshRender()
    {
        var next = AnnotationRenderer.Render(
            _sourceBitmap,
            _document,
            _scaleFactor,
            includeSelectionHighlight: ActiveTool == AnnotationTool.Select,
            selectedElementId: SelectedElementId
        );
        var previous = _currentRender;
        _currentRender = next;
        _imageView.Source = ClipboardHelper.ToWpfBitmapSource(next.Bitmap);
        previous?.Dispose();

        RecomputeDisplayedRect();
        RedrawOverlay();
        RenderUpdated?.Invoke();
    }

    private void OnDocumentChanged()
    {
        if (SelectedElementId.HasValue && !_document.Elements.Any(e => e.Id == SelectedElementId.Value))
        {
            SelectedElementId = null;
            SelectionChanged?.Invoke();
        }
        RefreshRender();
    }

    private void RecomputeDisplayedRect()
    {
        if (_currentRender is null || ActualWidth <= 2 || ActualHeight <= 2)
        {
            _displayedCanvasRect = Rect.Empty;
            return;
        }

        const double margin = 16;
        var availW = Math.Max(1, ActualWidth - margin * 2);
        var availH = Math.Max(1, ActualHeight - margin * 2);
        var bmpW = (double)_currentRender.Bitmap.Width;
        var bmpH = (double)_currentRender.Bitmap.Height;

        var scale = Math.Min(availW / bmpW, availH / bmpH);
        var dispW = bmpW * scale;
        var dispH = bmpH * scale;
        var left = (ActualWidth - dispW) / 2.0;
        var top = (ActualHeight - dispH) / 2.0;

        _displayedCanvasRect = new Rect(left, top, dispW, dispH);
        _imageView.Margin = new Thickness(margin);
    }

    private Rect GetDisplayedImageInnerRect()
    {
        if (_currentRender is null || _displayedCanvasRect.IsEmpty)
            return Rect.Empty;

        var f = _currentRender.ImageFrameInCanvas;
        return new Rect(
            _displayedCanvasRect.Left + f.X * _displayedCanvasRect.Width,
            _displayedCanvasRect.Top + f.Y * _displayedCanvasRect.Height,
            f.Width * _displayedCanvasRect.Width,
            f.Height * _displayedCanvasRect.Height
        );
    }

    private bool TryPointToImageNormalized(Point pt, out PointD norm, bool clamp = true)
    {
        var inner = GetDisplayedImageInnerRect();
        if (inner.IsEmpty || inner.Width < 1 || inner.Height < 1)
        {
            norm = default;
            return false;
        }

        var nx = (pt.X - inner.Left) / inner.Width;
        var ny = (pt.Y - inner.Top) / inner.Height;
        if (clamp)
        {
            nx = Math.Clamp(nx, 0.0, 1.0);
            ny = Math.Clamp(ny, 0.0, 1.0);
        }
        norm = new PointD(nx, ny);
        return true;
    }

    private Point ImageNormalizedToCanvas(PointD norm)
    {
        var inner = GetDisplayedImageInnerRect();
        return new Point(inner.Left + norm.X * inner.Width, inner.Top + norm.Y * inner.Height);
    }

    private void OnCanvasMouseDown(object sender, MouseButtonEventArgs e)
    {
        Focus();
        if (_inlineTextBoxContainer.Visibility == Visibility.Visible)
            CommitInlineText();

        var pos = e.GetPosition(this);
        var inner = GetDisplayedImageInnerRect();
        if (inner.IsEmpty || !inner.Contains(pos))
            return;

        if (!TryPointToImageNormalized(pos, out var norm))
            return;

        if (ActiveTool == AnnotationTool.Select)
        {
            if (_currentRender is not null)
            {
                // Pass exact cropped image logical size (not padded canvas size) for accurate hit-testing
                var f = _currentRender.ImageFrameInCanvas;
                var croppedLogical = new SizeD(
                    _currentRender.LogicalSize.Width * f.Width,
                    _currentRender.LogicalSize.Height * f.Height
                );
                var hit = _document.HitTest(norm, croppedLogical);
                SelectedElementId = hit;
                SelectionChanged?.Invoke();
                RefreshRender();

                if (hit.HasValue)
                {
                    _draggingElementId = hit.Value;
                    _lastMoveNorm = norm;
                    _isDragging = true;
                    _document.RecordSnapshotForDrag();
                    CaptureMouse();
                }
            }
            return;
        }

        if (ActiveTool == AnnotationTool.NumberedStep)
        {
            _document.AddElement(new AnnotationElement
            {
                Tool = AnnotationTool.NumberedStep,
                Start = norm,
                End = norm,
                Color = ActiveColor,
                StepNumber = _document.NextStepNumber
            });
            return;
        }

        if (ActiveTool == AnnotationTool.Text)
        {
            BeginInlineText(pos, norm);
            return;
        }

        _isDragging = true;
        _dragStartNorm = norm;
        _dragCurrentNorm = norm;
        _freehandPoints.Clear();
        if (ActiveTool is AnnotationTool.Freehand or AnnotationTool.Highlighter)
            _freehandPoints.Add(norm);

        CaptureMouse();
        RedrawOverlay();
    }

    private void OnCanvasMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDragging) return;
        var pos = e.GetPosition(this);
        if (!TryPointToImageNormalized(pos, out var norm)) return;

        if (ActiveTool == AnnotationTool.Select && _draggingElementId.HasValue)
        {
            var dx = norm.X - _lastMoveNorm.X;
            var dy = norm.Y - _lastMoveNorm.Y;
            _lastMoveNorm = norm;
            _document.MoveElement(_draggingElementId.Value, dx, dy, recordUndo: false);
            return;
        }

        _dragCurrentNorm = norm;
        if (ActiveTool is AnnotationTool.Freehand or AnnotationTool.Highlighter)
        {
            if (_freehandPoints.Count == 0 ||
                double.Hypot(norm.X - _freehandPoints[^1].X, norm.Y - _freehandPoints[^1].Y) >= 0.003)
            {
                _freehandPoints.Add(norm);
            }
        }
        RedrawOverlay();
    }

    private void OnCanvasMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDragging) return;
        _isDragging = false;
        if (IsMouseCaptured) ReleaseMouseCapture();

        if (ActiveTool == AnnotationTool.Select)
        {
            _draggingElementId = null;
            return;
        }

        var dx = Math.Abs(_dragCurrentNorm.X - _dragStartNorm.X);
        var dy = Math.Abs(_dragCurrentNorm.Y - _dragStartNorm.Y);

        if (ActiveTool == AnnotationTool.Crop)
        {
            if (dx >= 0.025 && dy >= 0.025)
            {
                PendingCropRect = new RectD(
                    Math.Min(_dragStartNorm.X, _dragCurrentNorm.X),
                    Math.Min(_dragStartNorm.Y, _dragCurrentNorm.Y),
                    dx,
                    dy
                );
                PendingCropChanged?.Invoke(PendingCropRect);
            }
            RedrawOverlay();
            return;
        }

        if (ActiveTool is AnnotationTool.Freehand or AnnotationTool.Highlighter)
        {
            if (_freehandPoints.Count >= 2)
            {
                _document.AddElement(new AnnotationElement
                {
                    Tool = ActiveTool,
                    Start = _freehandPoints[0],
                    End = _freehandPoints[^1],
                    Points = _freehandPoints.ToArray(),
                    Color = ActiveColor,
                    StrokeWidth = ActiveStrokeWidth
                });
            }
            _freehandPoints.Clear();
            RedrawOverlay();
            return;
        }

        if (dx >= 0.006 || dy >= 0.006)
        {
            _document.AddElement(new AnnotationElement
            {
                Tool = ActiveTool,
                Start = _dragStartNorm,
                End = _dragCurrentNorm,
                Color = ActiveColor,
                StrokeWidth = ActiveStrokeWidth,
                BlurIntensity = ActiveBlurIntensity
            });
        }
        RedrawOverlay();
    }

    private void BeginInlineText(Point canvasPos, PointD normPos)
    {
        _pendingTextNorm = normPos;
        _inlineTextBox.Text = string.Empty;
        _inlineTextBoxContainer.Margin = new Thickness(
            Math.Clamp(canvasPos.X, 10, Math.Max(10, ActualWidth - 150)),
            Math.Clamp(canvasPos.Y, 10, Math.Max(10, ActualHeight - 48)),
            0,
            0
        );
        _inlineTextBoxContainer.Visibility = Visibility.Visible;
        _inlineTextBox.Focus();
    }

    private void CommitInlineText()
    {
        if (_inlineTextBoxContainer.Visibility != Visibility.Visible) return;
        var text = _inlineTextBox.Text.Trim();
        var pos = _pendingTextNorm;
        _inlineTextBoxContainer.Visibility = Visibility.Collapsed;
        _pendingTextNorm = null;

        if (!string.IsNullOrEmpty(text) && pos.HasValue)
        {
            _document.AddElement(new AnnotationElement
            {
                Tool = AnnotationTool.Text,
                Start = pos.Value,
                End = pos.Value,
                Color = ActiveColor,
                FontSize = ActiveFontSize,
                Text = text
            });
        }
    }

    private void CancelInlineText()
    {
        _inlineTextBoxContainer.Visibility = Visibility.Collapsed;
        _pendingTextNorm = null;
    }

    private void RedrawOverlay()
    {
        _overlayCanvas.Children.Clear();
        var inner = GetDisplayedImageInnerRect();
        if (inner.IsEmpty) return;

        // Draw pending crop marquee if active
        if (ActiveTool == AnnotationTool.Crop)
        {
            RectD? crop = _isDragging
                ? new RectD(
                    Math.Min(_dragStartNorm.X, _dragCurrentNorm.X),
                    Math.Min(_dragStartNorm.Y, _dragCurrentNorm.Y),
                    Math.Abs(_dragCurrentNorm.X - _dragStartNorm.X),
                    Math.Abs(_dragCurrentNorm.Y - _dragStartNorm.Y)
                )
                : PendingCropRect;

            if (crop is RectD c && c.Width > 0.005 && c.Height > 0.005)
            {
                var cr = new Rect(
                    inner.Left + c.X * inner.Width,
                    inner.Top + c.Y * inner.Height,
                    c.Width * inner.Width,
                    c.Height * inner.Height
                );

                // Dim outside crop region
                var dim = new GeometryGroup();
                dim.Children.Add(new RectangleGeometry(inner));
                dim.Children.Add(new RectangleGeometry(cr));
                dim.FillRule = FillRule.EvenOdd;
                _overlayCanvas.Children.Add(new Path
                {
                    Data = dim,
                    Fill = new SolidColorBrush(Color.FromArgb(145, 0, 0, 0))
                });

                var border = new Rectangle
                {
                    Width = cr.Width,
                    Height = cr.Height,
                    Stroke = new SolidColorBrush(Color.FromRgb(71, 161, 255)),
                    StrokeThickness = 2,
                    StrokeDashArray = new DoubleCollection { 5, 3 }
                };
                Canvas.SetLeft(border, cr.Left);
                Canvas.SetTop(border, cr.Top);
                _overlayCanvas.Children.Add(border);
            }
            return;
        }

        if (!_isDragging) return;

        var brush = new SolidColorBrush(Color.FromArgb(ActiveColor.A, ActiveColor.R, ActiveColor.G, ActiveColor.B));
        var p1 = ImageNormalizedToCanvas(_dragStartNorm);
        var p2 = ImageNormalizedToCanvas(_dragCurrentNorm);

        switch (ActiveTool)
        {
            case AnnotationTool.Arrow:
            {
                _overlayCanvas.Children.Add(new Line
                {
                    X1 = p1.X, Y1 = p1.Y, X2 = p2.X, Y2 = p2.Y,
                    Stroke = brush,
                    StrokeThickness = Math.Max(2, ActiveStrokeWidth),
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Triangle
                });
                break;
            }
            case AnnotationTool.Rectangle:
            case AnnotationTool.Blur:
            case AnnotationTool.Pixelate:
            {
                var r = new Rect(p1, p2);
                var rectShape = new Rectangle
                {
                    Width = r.Width,
                    Height = r.Height,
                    Stroke = ActiveTool.IsPrivacyTool()
                        ? new SolidColorBrush(Color.FromRgb(71, 161, 255))
                        : brush,
                    StrokeThickness = ActiveTool.IsPrivacyTool() ? 1.5 : Math.Max(2, ActiveStrokeWidth),
                    Fill = ActiveTool.IsPrivacyTool()
                        ? new SolidColorBrush(Color.FromArgb(45, 71, 161, 255))
                        : Brushes.Transparent
                };
                if (ActiveTool.IsPrivacyTool())
                    rectShape.StrokeDashArray = new DoubleCollection { 4, 3 };
                Canvas.SetLeft(rectShape, r.Left);
                Canvas.SetTop(rectShape, r.Top);
                _overlayCanvas.Children.Add(rectShape);
                break;
            }
            case AnnotationTool.Ellipse:
            {
                var r = new Rect(p1, p2);
                var ell = new Ellipse
                {
                    Width = r.Width,
                    Height = r.Height,
                    Stroke = brush,
                    StrokeThickness = Math.Max(2, ActiveStrokeWidth)
                };
                Canvas.SetLeft(ell, r.Left);
                Canvas.SetTop(ell, r.Top);
                _overlayCanvas.Children.Add(ell);
                break;
            }
            case AnnotationTool.Freehand:
            case AnnotationTool.Highlighter:
            {
                if (_freehandPoints.Count >= 2)
                {
                    var poly = new Polyline
                    {
                        Stroke = ActiveTool == AnnotationTool.Highlighter
                            ? new SolidColorBrush(Color.FromArgb(115, ActiveColor.R, ActiveColor.G, ActiveColor.B))
                            : brush,
                        StrokeThickness = ActiveTool == AnnotationTool.Highlighter
                            ? Math.Max(10, ActiveStrokeWidth * 3.5)
                            : Math.Max(2, ActiveStrokeWidth),
                        StrokeLineJoin = PenLineJoin.Round,
                        StrokeStartLineCap = PenLineCap.Round,
                        StrokeEndLineCap = PenLineCap.Round
                    };
                    foreach (var pt in _freehandPoints)
                        poly.Points.Add(ImageNormalizedToCanvas(pt));
                    _overlayCanvas.Children.Add(poly);
                }
                break;
            }
        }
    }
}
