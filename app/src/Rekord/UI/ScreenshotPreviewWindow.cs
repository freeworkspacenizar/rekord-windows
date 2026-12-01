using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using Rekord.App;
using Rekord.Capture;
using Rekord.SystemServices;
using RekordCore;

namespace Rekord.UI;

/// <summary>
/// Studio Preview & Export window for screenshots and scrolling captures:
/// Top 8-tool annotation toolbar + interactive canvas + right inspector for
/// Background Padding, 5-format export (PNG/JPG/WebP/AVIF/PDF), live size estimation,
/// instant Copy (with checkmark feedback), Save, and Save As.
/// </summary>
public sealed class ScreenshotPreviewWindow : Window
{
    private readonly AppCoordinator _coordinator;
    private readonly ScreenshotCaptureResult _capture;
    private readonly AnnotationDocument _document = new();
    private readonly AnnotationCanvasControl _canvas;

    private readonly Dictionary<AnnotationTool, Button> _toolButtons = new();
    private readonly Dictionary<AnnotationColor, Button> _swatchButtons = new();
    private readonly Dictionary<ScreenshotFormat, Button> _formatButtons = new();
    private readonly Dictionary<BackgroundPaddingSize, Button> _paddingButtons = new();
    private readonly Dictionary<BackgroundPreset, Button> _presetButtons = new();

    private readonly Button _undoBtn;
    private readonly Button _redoBtn;
    private readonly Button _resetBtn;
    private readonly Button _deleteSelBtn;
    private readonly Border _cropActionBar;

    private readonly TextBlock _dimensionsLabel;
    private readonly TextBlock _formatBadgeLabel;
    private readonly StackPanel _qualityPanel;
    private readonly Slider _qualitySlider;
    private readonly TextBlock _qualityValueLabel;
    private readonly CheckBox _webpLosslessCheck;
    private readonly StackPanel _pdfPagePanel;
    private readonly ComboBox _pdfPageCombo;
    private readonly ComboBox _scaleCombo;
    private readonly DockPanel _customWidthRow;
    private readonly TextBox _customWidthBox;
    private readonly Slider _cornerSlider;
    private readonly TextBlock _cornerValueLabel;
    private readonly CheckBox _shadowCheck;
    private readonly TextBlock _estimateLabel;
    private readonly Border _statusBanner;
    private readonly TextBlock _statusMessageLabel;
    private readonly Button _revealSavedBtn;
    private readonly Button _copyBtn;
    private readonly Button _saveBtn;
    private string? _lastSavedPath;

    private ScreenshotFormat _selectedFormat;
    private int _selectedQuality;
    private bool _webpLossless;
    private ExportScaleMode _selectedScaleMode;
    private int _customWidth;
    private PdfPageSize _pdfPageSize;
    private bool _isExporting;
    private CancellationTokenSource? _estimateCts;

    private static readonly Color AccentBlue = Color.FromRgb(71, 161, 255);
    private static readonly Color SurfaceCard = Color.FromRgb(26, 28, 35);
    private static readonly Color SurfaceRecessed = Color.FromRgb(18, 20, 26);

    public ScreenshotPreviewWindow(AppCoordinator coordinator, ScreenshotCaptureResult capture)
    {
        _coordinator = coordinator;
        _capture = capture;

        var s = coordinator.Settings;
        _selectedFormat = s.DefaultScreenshotFormat;
        _selectedQuality = s.DefaultScreenshotQuality;
        _webpLossless = s.DefaultScreenshotWebPLossless;
        _selectedScaleMode = s.DefaultScreenshotScaleMode;
        _customWidth = s.DefaultScreenshotCustomWidth;
        _pdfPageSize = s.DefaultScreenshotPdfPageSize;

        Title = "Rekord — Screenshot Studio";
        Width = 1080;
        Height = 720;
        MinWidth = 880;
        MinHeight = 580;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = new SolidColorBrush(Color.FromRgb(20, 22, 28));
        Foreground = Brushes.White;

        _canvas = new AnnotationCanvasControl(_capture.Bitmap, _capture.DpiScale, _document);

        var outerGrid = new Grid();
        outerGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Top Annotation Bar
        outerGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // Stage + Inspector

        // === 1. Top Annotation Toolbar ===
        var toolbar = new DockPanel
        {
            Background = new SolidColorBrush(Color.FromRgb(24, 26, 33)),
            Margin = new Thickness(0)
        };

        var rightHistory = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 6, 12, 6)
        };
        _deleteSelBtn = MakeToolChipContent(StudioUi.MakeIconLabel(StudioUi.Icons.Trash, "Hapus", Colors.White, 12.5), isActive: false);
        _deleteSelBtn.Visibility = Visibility.Collapsed;
        _deleteSelBtn.Click += (_, _) => _canvas.DeleteSelected();
        rightHistory.Children.Add(_deleteSelBtn);

        _undoBtn = MakeToolChipContent(StudioUi.MakeIconLabel(StudioUi.Icons.Undo, "Undo", Colors.White, 12.5), isActive: false);
        _undoBtn.ToolTip = "Undo (Ctrl+Z)";
        _undoBtn.Click += (_, _) => _document.Undo();
        rightHistory.Children.Add(_undoBtn);

        _redoBtn = MakeToolChipContent(StudioUi.MakeIconLabel(StudioUi.Icons.Redo, "Redo", Colors.White, 12.5), isActive: false);
        _redoBtn.ToolTip = "Redo (Ctrl+Y)";
        _redoBtn.Click += (_, _) => _document.Redo();
        rightHistory.Children.Add(_redoBtn);

        _resetBtn = MakeToolChip("Reset", isActive: false);
        _resetBtn.ToolTip = "Hapus semua anotasi & crop";
        _resetBtn.Click += (_, _) => _document.ResetAll();
        rightHistory.Children.Add(_resetBtn);

        DockPanel.SetDock(rightHistory, Dock.Right);
        toolbar.Children.Add(rightHistory);

        var toolsScroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        var toolsStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 6, 8, 6)
        };

        var toolSpecs = new (AnnotationTool Tool, string Label, string? IconPath)[]
        {
            (AnnotationTool.Select, "Pilih", StudioUi.Icons.Select),
            (AnnotationTool.Crop, "Crop", StudioUi.Icons.Crop),
            (AnnotationTool.Arrow, "Panah", StudioUi.Icons.Arrow),
            (AnnotationTool.Rectangle, "Kotak", StudioUi.Icons.Rect),
            (AnnotationTool.Ellipse, "Elips", StudioUi.Icons.Ellipse),
            (AnnotationTool.Freehand, "Pena", StudioUi.Icons.Pen),
            (AnnotationTool.Highlighter, "Stabilo", StudioUi.Icons.Highlighter),
            (AnnotationTool.Text, "T Teks", null),
            (AnnotationTool.NumberedStep, "① Step", null),
            (AnnotationTool.Blur, "Blur", StudioUi.Icons.Blur),
            (AnnotationTool.Pixelate, "Pixel", StudioUi.Icons.Pixel)
        };

        foreach (var (tool, label, iconPath) in toolSpecs)
        {
            var capturedTool = tool;
            var btn = iconPath is not null
                ? MakeToolChipContent(StudioUi.MakeIconLabel(iconPath, label, Colors.White, 12.5), isActive: tool == _canvas.ActiveTool)
                : MakeToolChip(label, isActive: tool == _canvas.ActiveTool);
            btn.Click += (_, _) => SelectTool(capturedTool);
            _toolButtons[tool] = btn;
            toolsStack.Children.Add(btn);
        }

        toolsStack.Children.Add(MakeVerticalRule());

        // Color swatches (circular dark-studio buttons without Aero hover glitch)
        foreach (var color in AnnotationColor.Palette)
        {
            var capturedColor = color;
            var sw = new Button
            {
                Width = 19,
                Height = 19,
                Margin = new Thickness(2.5, 0, 2.5, 0),
                Cursor = Cursors.Hand,
                Background = new SolidColorBrush(Color.FromRgb(color.R, color.G, color.B)),
                BorderBrush = color == _canvas.ActiveColor ? Brushes.White : new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)),
                BorderThickness = new Thickness(color == _canvas.ActiveColor ? 2 : 1),
                Style = StudioUi.CreateButtonStyle(cornerRadius: 9.5)
            };
            sw.Click += (_, _) => SelectColor(capturedColor);
            _swatchButtons[color] = sw;
            toolsStack.Children.Add(sw);
        }

        toolsScroll.Content = toolsStack;
        toolbar.Children.Add(toolsScroll);

        var topBarBorder = new Border
        {
            BorderBrush = new SolidColorBrush(Color.FromArgb(24, 255, 255, 255)),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = toolbar
        };
        Grid.SetRow(topBarBorder, 0);
        outerGrid.Children.Add(topBarBorder);

        // === 2. Main Split (Canvas Stage + Right Inspector) ===
        var bodyGrid = new Grid();
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(296) });
        Grid.SetRow(bodyGrid, 1);
        outerGrid.Children.Add(bodyGrid);

        // Left Stage
        var stageGrid = new Grid();
        stageGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        stageGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        Grid.SetRow(_canvas, 0);
        stageGrid.Children.Add(_canvas);

        // Floating Crop Apply/Cancel banner inside stage
        var cropApplyBtn = MakeAccentButton("✓ Terapkan Crop", AccentBlue);
        cropApplyBtn.Margin = new Thickness(0, 0, 6, 0);
        cropApplyBtn.Click += (_, _) => _canvas.ApplyPendingCrop();

        var cropCancelBtn = MakeSubtleButton("Batal");
        cropCancelBtn.Click += (_, _) => _canvas.CancelPendingCrop();

        var cropBarStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        cropBarStack.Children.Add(new TextBlock
        {
            Text = "Area crop dipilih:",
            FontSize = 11.5,
            Foreground = Brushes.White,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        });
        cropBarStack.Children.Add(cropApplyBtn);
        cropBarStack.Children.Add(cropCancelBtn);

        _cropActionBar = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(238, 22, 24, 30)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(90, 71, 161, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(10, 6, 10, 6),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 14),
            Visibility = Visibility.Collapsed,
            Child = cropBarStack
        };
        Grid.SetRow(_cropActionBar, 0);
        stageGrid.Children.Add(_cropActionBar);

        // Bottom info strip under canvas
        _dimensionsLabel = new TextBlock
        {
            FontSize = 11,
            Foreground = new SolidColorBrush(Color.FromArgb(170, 255, 255, 255)),
            VerticalAlignment = VerticalAlignment.Center
        };
        var strokeSlider = new Slider
        {
            Minimum = 1.5,
            Maximum = 12.0,
            Value = _canvas.ActiveStrokeWidth,
            Width = 90,
            VerticalAlignment = VerticalAlignment.Center
        };
        strokeSlider.ValueChanged += (_, e) =>
        {
            _canvas.ActiveStrokeWidth = e.NewValue;
            _canvas.ActiveBlurIntensity = Math.Clamp(e.NewValue * 3.2, 6, 36);
        };
        var strokeGroup = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        strokeGroup.Children.Add(new TextBlock
        {
            Text = "Ketebalan / Blur",
            FontSize = 11,
            Foreground = new SolidColorBrush(Color.FromArgb(160, 255, 255, 255)),
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center
        });
        strokeGroup.Children.Add(strokeSlider);

        var bottomStrip = new DockPanel { Margin = new Thickness(14, 7, 14, 7) };
        DockPanel.SetDock(strokeGroup, Dock.Right);
        bottomStrip.Children.Add(strokeGroup);
        bottomStrip.Children.Add(_dimensionsLabel);

        var bottomBar = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(22, 24, 30)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(20, 255, 255, 255)),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Child = bottomStrip
        };
        Grid.SetRow(bottomBar, 1);
        stageGrid.Children.Add(bottomBar);

        Grid.SetColumn(stageGrid, 0);
        bodyGrid.Children.Add(stageGrid);

        // === 3. Right Inspector Panel ===
        var inspectorDock = new DockPanel
        {
            Background = new SolidColorBrush(Color.FromRgb(24, 26, 33))
        };

        // Footer actions pinned to bottom
        var footerStack = new StackPanel { Margin = new Thickness(14, 10, 14, 14) };
        _estimateLabel = new TextBlock
        {
            Text = "Estimasi ukuran: menghitung…",
            FontSize = 11,
            Foreground = new SolidColorBrush(Color.FromArgb(170, 255, 255, 255)),
            Margin = new Thickness(0, 0, 0, 6)
        };
        footerStack.Children.Add(_estimateLabel);

        _statusMessageLabel = new TextBlock
        {
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(StudioUi.SuccessGreen)
        };
        _revealSavedBtn = MakeSubtleButton("Buka di Explorer");
        _revealSavedBtn.FontSize = 11;
        _revealSavedBtn.Padding = new Thickness(8, 4, 8, 4);
        _revealSavedBtn.Margin = new Thickness(0, 6, 0, 0);
        _revealSavedBtn.HorizontalAlignment = HorizontalAlignment.Left;
        _revealSavedBtn.Visibility = Visibility.Collapsed;
        _revealSavedBtn.Click += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(_lastSavedPath))
                AppCoordinator.RevealInExplorer(_lastSavedPath);
        };
        var statusInner = new StackPanel();
        statusInner.Children.Add(_statusMessageLabel);
        statusInner.Children.Add(_revealSavedBtn);
        _statusBanner = new Border
        {
            CornerRadius = new CornerRadius(7),
            Background = new SolidColorBrush(Color.FromArgb(20, 74, 222, 128)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(55, 74, 222, 128)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(9, 7, 9, 7),
            Margin = new Thickness(0, 0, 0, 8),
            Child = statusInner,
            Visibility = Visibility.Collapsed
        };
        footerStack.Children.Add(_statusBanner);

        var primaryBtnRow = new Grid();
        primaryBtnRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        primaryBtnRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        primaryBtnRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.25, GridUnitType.Star) });

        _copyBtn = MakeSubtleButtonContent(StudioUi.MakeIconLabel(StudioUi.Icons.Copy, "Copy", Colors.White, 13));
        _copyBtn.Padding = new Thickness(10, 9, 10, 9);
        _copyBtn.Click += async (_, _) => await CopyCurrentToClipboardAsync();
        Grid.SetColumn(_copyBtn, 0);

        _saveBtn = MakeAccentButtonContent(StudioUi.MakeIconLabel(StudioUi.Icons.Download, "Simpan", Colors.White, 13), AccentBlue);
        _saveBtn.Padding = new Thickness(10, 9, 10, 9);
        _saveBtn.Click += async (_, _) => await SaveCurrentAsync(promptSaveAs: false);
        Grid.SetColumn(_saveBtn, 2);

        primaryBtnRow.Children.Add(_copyBtn);
        primaryBtnRow.Children.Add(_saveBtn);
        footerStack.Children.Add(primaryBtnRow);

        var saveAsBtn = MakeSubtleButton("Simpan Sebagai (Save As)…");
        saveAsBtn.Margin = new Thickness(0, 7, 0, 0);
        saveAsBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        saveAsBtn.Click += async (_, _) => await SaveCurrentAsync(promptSaveAs: true);
        footerStack.Children.Add(saveAsBtn);

        var footerBorder = new Border
        {
            BorderBrush = new SolidColorBrush(Color.FromArgb(24, 255, 255, 255)),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Child = footerStack
        };
        DockPanel.SetDock(footerBorder, Dock.Bottom);
        inspectorDock.Children.Add(footerBorder);

        // Scrollable inspector controls
        var inspScroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var inspBody = new StackPanel { Margin = new Thickness(14) };

        // --- Section A: Export Format (5 formats) ---
        inspBody.Children.Add(MakeSectionHeader("FORMAT EKSPOR"));
        var fmtGrid = new UniformGrid { Columns = 5, Margin = new Thickness(0, 6, 0, 4) };
        foreach (var fmt in Enum.GetValues<ScreenshotFormat>())
        {
            var capturedFmt = fmt;
            var btn = MakeSegmentedButton(fmt.GetDisplayLabel(), isActive: fmt == _selectedFormat);
            btn.Margin = new Thickness(1.5, 0, 1.5, 0);
            btn.Click += (_, _) =>
            {
                _selectedFormat = capturedFmt;
                _coordinator.Settings.DefaultScreenshotFormat = capturedFmt;
                RefreshExportControls();
                ScheduleEstimate();
            };
            _formatButtons[fmt] = btn;
            fmtGrid.Children.Add(btn);
        }
        inspBody.Children.Add(fmtGrid);

        _formatBadgeLabel = new TextBlock
        {
            FontSize = 11,
            Foreground = new SolidColorBrush(Color.FromArgb(165, 255, 255, 255)),
            Margin = new Thickness(0, 2, 0, 10)
        };
        inspBody.Children.Add(_formatBadgeLabel);

        // Quality panel (JPG / WebP / AVIF)
        _qualityPanel = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        var qHeader = new DockPanel();
        _qualityValueLabel = new TextBlock
        {
            Text = $"{_selectedQuality}%",
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White
        };
        DockPanel.SetDock(_qualityValueLabel, Dock.Right);
        qHeader.Children.Add(_qualityValueLabel);
        qHeader.Children.Add(new TextBlock
        {
            Text = "Kualitas",
            FontSize = 11.5,
            Foreground = new SolidColorBrush(Color.FromArgb(200, 255, 255, 255))
        });
        _qualityPanel.Children.Add(qHeader);

        _qualitySlider = new Slider
        {
            Minimum = 10,
            Maximum = 100,
            Value = _selectedQuality,
            Margin = new Thickness(0, 4, 0, 4)
        };
        _qualitySlider.ValueChanged += (_, e) =>
        {
            _selectedQuality = (int)Math.Round(e.NewValue);
            _qualityValueLabel.Text = $"{_selectedQuality}%";
            _coordinator.Settings.DefaultScreenshotQuality = _selectedQuality;
            ScheduleEstimate();
        };
        _qualityPanel.Children.Add(_qualitySlider);

        _webpLosslessCheck = new CheckBox
        {
            Content = "WebP Lossless (tanpa kompresi lossy)",
            Foreground = Brushes.White,
            FontSize = 11.5,
            IsChecked = _webpLossless,
            Margin = new Thickness(0, 2, 0, 0)
        };
        _webpLosslessCheck.Click += (_, _) =>
        {
            _webpLossless = _webpLosslessCheck.IsChecked == true;
            _coordinator.Settings.DefaultScreenshotWebPLossless = _webpLossless;
            RefreshExportControls();
            ScheduleEstimate();
        };
        _qualityPanel.Children.Add(_webpLosslessCheck);
        inspBody.Children.Add(_qualityPanel);

        // PDF Page Size panel
        _pdfPagePanel = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        _pdfPagePanel.Children.Add(new TextBlock
        {
            Text = "Ukuran Halaman PDF",
            FontSize = 11.5,
            Foreground = new SolidColorBrush(Color.FromArgb(200, 255, 255, 255)),
            Margin = new Thickness(0, 0, 0, 4)
        });
        _pdfPageCombo = new ComboBox { FontSize = 11.5, Style = StudioUi.CreateDarkComboBoxStyle() };
        foreach (var ps in Enum.GetValues<PdfPageSize>())
            _pdfPageCombo.Items.Add(ps.GetDisplayLabel());
        _pdfPageCombo.SelectedIndex = Array.IndexOf(Enum.GetValues<PdfPageSize>(), _pdfPageSize);
        _pdfPageCombo.SelectionChanged += (_, _) =>
        {
            var vals = Enum.GetValues<PdfPageSize>();
            if (_pdfPageCombo.SelectedIndex >= 0 && _pdfPageCombo.SelectedIndex < vals.Length)
            {
                _pdfPageSize = vals[_pdfPageCombo.SelectedIndex];
                _coordinator.Settings.DefaultScreenshotPdfPageSize = _pdfPageSize;
                ScheduleEstimate();
            }
        };
        _pdfPagePanel.Children.Add(_pdfPageCombo);
        inspBody.Children.Add(_pdfPagePanel);

        // Scale Mode
        inspBody.Children.Add(new TextBlock
        {
            Text = "Skala Resolusi",
            FontSize = 11.5,
            Foreground = new SolidColorBrush(Color.FromArgb(200, 255, 255, 255)),
            Margin = new Thickness(0, 0, 0, 4)
        });
        var scaleModes = Enum.GetValues<ExportScaleMode>();
        _scaleCombo = new ComboBox { FontSize = 11.5, Margin = new Thickness(0, 0, 0, 8), Style = StudioUi.CreateDarkComboBoxStyle() };
        foreach (var m in scaleModes)
            _scaleCombo.Items.Add(m.GetDisplayLabel());
        _scaleCombo.SelectedIndex = Array.IndexOf(scaleModes, _selectedScaleMode);
        _scaleCombo.SelectionChanged += (_, _) =>
        {
            if (_scaleCombo.SelectedIndex >= 0 && _scaleCombo.SelectedIndex < scaleModes.Length)
            {
                _selectedScaleMode = scaleModes[_scaleCombo.SelectedIndex];
                _coordinator.Settings.DefaultScreenshotScaleMode = _selectedScaleMode;
                RefreshExportControls();
                ScheduleEstimate();
            }
        };
        inspBody.Children.Add(_scaleCombo);

        _customWidthRow = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        _customWidthBox = new TextBox
        {
            Text = _customWidth.ToString(),
            Width = 92,
            FontSize = 11.5,
            Background = new SolidColorBrush(SurfaceRecessed),
            Foreground = Brushes.White,
            CaretBrush = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromArgb(50, 255, 255, 255)),
            Padding = new Thickness(6, 3, 6, 3)
        };
        _customWidthBox.TextChanged += (_, _) =>
        {
            if (int.TryParse(_customWidthBox.Text, out var v) && v >= ScreenshotExportOptions.MinCustomWidth)
            {
                _customWidth = Math.Clamp(v, ScreenshotExportOptions.MinCustomWidth, ScreenshotExportOptions.MaxCustomWidth);
                _coordinator.Settings.DefaultScreenshotCustomWidth = _customWidth;
                ScheduleEstimate();
            }
        };
        DockPanel.SetDock(_customWidthBox, Dock.Right);
        _customWidthRow.Children.Add(_customWidthBox);
        _customWidthRow.Children.Add(new TextBlock
        {
            Text = "Lebar Custom (px)",
            FontSize = 11.5,
            Foreground = new SolidColorBrush(Color.FromArgb(190, 255, 255, 255)),
            VerticalAlignment = VerticalAlignment.Center
        });
        inspBody.Children.Add(_customWidthRow);

        inspBody.Children.Add(MakeHorizontalRule());

        // --- Section B: Background Padding & Frame ---
        inspBody.Children.Add(MakeSectionHeader("LATAR & BINGKAI"));

        var padGrid = new UniformGrid { Columns = 4, Margin = new Thickness(0, 6, 0, 8) };
        foreach (var padSize in Enum.GetValues<BackgroundPaddingSize>())
        {
            var capturedPad = padSize;
            var btn = MakeSegmentedButton(padSize.GetShortLabel(), isActive: _document.Background.Padding == padSize);
            btn.Margin = new Thickness(1.5, 0, 1.5, 0);
            btn.Click += (_, _) => ApplyPaddingSize(capturedPad);
            _paddingButtons[padSize] = btn;
            padGrid.Children.Add(btn);
        }
        inspBody.Children.Add(padGrid);

        var presetGrid = new UniformGrid { Columns = 5, Margin = new Thickness(0, 0, 0, 10) };
        foreach (var preset in Enum.GetValues<BackgroundPreset>())
        {
            var capturedPreset = preset;
            var btn = new Button
            {
                Height = 26,
                Margin = new Thickness(2),
                Cursor = Cursors.Hand,
                ToolTip = preset.GetDisplayName(),
                Background = MakePresetPreviewBrush(preset),
                BorderBrush = new SolidColorBrush(Color.FromArgb(70, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                Style = StudioUi.CreateButtonStyle(cornerRadius: 6)
            };
            btn.Click += (_, _) => ApplyBackgroundPreset(capturedPreset);
            _presetButtons[preset] = btn;
            presetGrid.Children.Add(btn);
        }
        inspBody.Children.Add(presetGrid);

        // Corner radius slider (single undo snapshot on drag start)
        var cornerHeader = new DockPanel();
        _cornerValueLabel = new TextBlock
        {
            Text = $"{(int)_document.Background.CornerRadius} px",
            FontSize = 11,
            Foreground = Brushes.White
        };
        DockPanel.SetDock(_cornerValueLabel, Dock.Right);
        cornerHeader.Children.Add(_cornerValueLabel);
        cornerHeader.Children.Add(new TextBlock
        {
            Text = "Radius Sudut",
            FontSize = 11.5,
            Foreground = new SolidColorBrush(Color.FromArgb(195, 255, 255, 255))
        });
        inspBody.Children.Add(cornerHeader);

        _cornerSlider = new Slider
        {
            Minimum = 0,
            Maximum = 36,
            Value = _document.Background.CornerRadius,
            Margin = new Thickness(0, 4, 0, 6)
        };
        _cornerSlider.PreviewMouseLeftButtonDown += (_, _) => _document.RecordSnapshotForDrag();
        _cornerSlider.ValueChanged += (_, e) =>
        {
            var val = Math.Round(e.NewValue);
            _cornerValueLabel.Text = $"{(int)val} px";
            _document.SetBackground(_document.Background with { CornerRadius = val }, recordUndo: false);
        };
        inspBody.Children.Add(_cornerSlider);

        _shadowCheck = new CheckBox
        {
            Content = "Bayangan (Drop Shadow)",
            Foreground = Brushes.White,
            FontSize = 11.5,
            IsChecked = _document.Background.ShadowEnabled
        };
        _shadowCheck.Click += (_, _) =>
        {
            _document.SetBackground(_document.Background with { ShadowEnabled = _shadowCheck.IsChecked == true });
        };
        inspBody.Children.Add(_shadowCheck);

        inspScroll.Content = inspBody;
        inspectorDock.Children.Add(inspScroll);

        var inspectorBorder = new Border
        {
            BorderBrush = new SolidColorBrush(Color.FromArgb(24, 255, 255, 255)),
            BorderThickness = new Thickness(1, 0, 0, 0),
            Child = inspectorDock
        };
        Grid.SetColumn(inspectorBorder, 1);
        bodyGrid.Children.Add(inspectorBorder);

        Content = outerGrid;

        // Wire document/canvas events
        _document.Changed += () =>
        {
            RefreshHistoryButtons();
            RefreshBackgroundControls();
            ScheduleEstimate();
        };
        _canvas.SelectionChanged += () =>
        {
            _deleteSelBtn.Visibility = _canvas.SelectedElementId.HasValue ? Visibility.Visible : Visibility.Collapsed;
        };
        _canvas.PendingCropChanged += crop =>
        {
            _cropActionBar.Visibility = crop.HasValue ? Visibility.Visible : Visibility.Collapsed;
        };
        _canvas.RenderUpdated += RefreshDimensionsLabel;

        // Keyboard shortcuts
        PreviewKeyDown += async (_, e) =>
        {
            if (Keyboard.FocusedElement is TextBox) return;

            var ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
            var shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;

            if (ctrl && e.Key == Key.Z)
            {
                e.Handled = true;
                if (shift) _document.Redo(); else _document.Undo();
            }
            else if (ctrl && e.Key == Key.Y)
            {
                e.Handled = true;
                _document.Redo();
            }
            else if (ctrl && e.Key == Key.C)
            {
                e.Handled = true;
                await CopyCurrentToClipboardAsync();
            }
            else if (ctrl && e.Key == Key.S)
            {
                e.Handled = true;
                await SaveCurrentAsync(promptSaveAs: shift);
            }
            else if (e.Key is Key.Delete or Key.Back && _canvas.SelectedElementId.HasValue)
            {
                e.Handled = true;
                _canvas.DeleteSelected();
            }
            else if (e.Key == Key.Escape)
            {
                if (_canvas.PendingCropRect.HasValue)
                {
                    e.Handled = true;
                    _canvas.CancelPendingCrop();
                }
            }
        };

        Closed += (_, _) =>
        {
            _estimateCts?.Cancel();
            _estimateCts?.Dispose();
            _canvas.DisposeResources();
            _capture.Dispose();
        };

        RefreshHistoryButtons();
        RefreshExportControls();
        RefreshBackgroundControls();
        RefreshDimensionsLabel();
        ScheduleEstimate();
    }

    private void SelectTool(AnnotationTool tool)
    {
        if (tool != AnnotationTool.Crop)
            _canvas.CancelPendingCrop();
        if (tool != AnnotationTool.Select)
            _canvas.ClearSelection();

        _canvas.ActiveTool = tool;
        foreach (var (t, btn) in _toolButtons)
            ApplyChipStyle(btn, t == tool);
        _canvas.RefreshRender();
    }

    private void SelectColor(AnnotationColor color)
    {
        _canvas.ActiveColor = color;
        foreach (var (c, btn) in _swatchButtons)
        {
            btn.BorderBrush = c == color ? Brushes.White : new SolidColorBrush(Color.FromArgb(90, 255, 255, 255));
            btn.BorderThickness = new Thickness(c == color ? 2 : 1);
        }
    }

    private void ApplyPaddingSize(BackgroundPaddingSize size)
    {
        var bg = _document.Background;
        var nextPreset = size == BackgroundPaddingSize.Off
            ? BackgroundPreset.None
            : (bg.Preset == BackgroundPreset.None ? BackgroundPreset.Ocean : bg.Preset);

        // Kelompok 1 fix: toggling Off -> S/M/L restores cornerRadius = 12 & shadow = true when previously 0
        var nextCorner = (bg.Padding == BackgroundPaddingSize.Off && size != BackgroundPaddingSize.Off && bg.CornerRadius <= 0)
            ? 12.0
            : bg.CornerRadius;
        var nextShadow = (bg.Padding == BackgroundPaddingSize.Off && size != BackgroundPaddingSize.Off && bg.CornerRadius <= 0)
            ? true
            : bg.ShadowEnabled;

        _document.SetBackground(bg with
        {
            Padding = size,
            Preset = nextPreset,
            CornerRadius = nextCorner,
            ShadowEnabled = nextShadow
        });
    }

    private void ApplyBackgroundPreset(BackgroundPreset preset)
    {
        var bg = _document.Background;
        var nextPadding = preset == BackgroundPreset.None
            ? BackgroundPaddingSize.Off
            : (bg.Padding == BackgroundPaddingSize.Off ? BackgroundPaddingSize.Medium : bg.Padding);
        _document.SetBackground(bg with { Preset = preset, Padding = nextPadding });
    }

    private ScreenshotExportOptions CurrentExportOptions() => new()
    {
        Format = _selectedFormat,
        Quality = _selectedQuality,
        WebPLossless = _webpLossless,
        ScaleMode = _selectedScaleMode,
        CustomWidth = _customWidth,
        PdfPageSize = _pdfPageSize
    };

    private void RefreshHistoryButtons()
    {
        _undoBtn.IsEnabled = _document.CanUndo;
        _undoBtn.Opacity = _document.CanUndo ? 1.0 : 0.45;
        _redoBtn.IsEnabled = _document.CanRedo;
        _redoBtn.Opacity = _document.CanRedo ? 1.0 : 0.45;
        _resetBtn.IsEnabled = _document.HasEdits;
        _resetBtn.Opacity = _document.HasEdits ? 1.0 : 0.45;
    }

    private void RefreshExportControls()
    {
        foreach (var (fmt, btn) in _formatButtons)
            ApplySegmentedStyle(btn, fmt == _selectedFormat);

        _formatBadgeLabel.Text = _selectedFormat.GetBadgeText();
        _qualityPanel.Visibility = _selectedFormat.SupportsQuality() ? Visibility.Visible : Visibility.Collapsed;
        _webpLosslessCheck.Visibility = _selectedFormat.SupportsLosslessToggle() ? Visibility.Visible : Visibility.Collapsed;
        _qualitySlider.IsEnabled = !(_selectedFormat == ScreenshotFormat.WebP && _webpLossless);
        _pdfPagePanel.Visibility = _selectedFormat == ScreenshotFormat.Pdf ? Visibility.Visible : Visibility.Collapsed;
        _customWidthRow.Visibility = _selectedScaleMode == ExportScaleMode.Custom ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshBackgroundControls()
    {
        var bg = _document.Background;
        foreach (var (pad, btn) in _paddingButtons)
            ApplySegmentedStyle(btn, bg.Padding == pad);
        foreach (var (preset, btn) in _presetButtons)
        {
            btn.BorderBrush = bg.Preset == preset
                ? new SolidColorBrush(AccentBlue)
                : new SolidColorBrush(Color.FromArgb(65, 255, 255, 255));
            btn.BorderThickness = new Thickness(bg.Preset == preset ? 2 : 1);
        }
        _cornerSlider.Value = bg.CornerRadius;
        _cornerValueLabel.Text = $"{(int)bg.CornerRadius} px";
        _shadowCheck.IsChecked = bg.ShadowEnabled;
    }

    private void RefreshDimensionsLabel()
    {
        if (_canvas.CurrentRender is not RenderedAnnotationOutput render) return;
        var editSuffix = _document.Elements.Count > 0 ? $" · {_document.Elements.Count} anotasi" : "";
        _dimensionsLabel.Text = $"{render.Bitmap.Width} × {render.Bitmap.Height} px · {_capture.DpiScale:0.##}x{editSuffix}";
    }

    private void ScheduleEstimate()
    {
        _estimateCts?.Cancel();
        _estimateCts?.Dispose();
        var cts = new CancellationTokenSource();
        _estimateCts = cts;

        var opts = CurrentExportOptions();
        var renderedCopy = _canvas.CurrentRender?.Bitmap.Copy();
        if (renderedCopy is null) return;

        _estimateLabel.Text = "Estimasi ukuran: menghitung…";

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(260, cts.Token).ConfigureAwait(false);
                var bytes = await _coordinator.ScreenshotExportEngine
                    .EstimateSizeAsync(renderedCopy, opts, _capture.DpiScale, cts.Token)
                    .ConfigureAwait(false);
                if (cts.IsCancellationRequested) return;

                _ = Dispatcher.BeginInvoke(() =>
                {
                    if (cts.IsCancellationRequested) return;
                    _estimateLabel.Text = bytes.HasValue
                        ? $"Estimasi ukuran: ~{AppCoordinator.FormatBytes(bytes.Value)} ({opts.Format.GetDisplayLabel()})"
                        : $"Format: {opts.Format.GetDisplayLabel()}";
                });
            }
            catch (OperationCanceledException) { }
            finally
            {
                renderedCopy.Dispose();
            }
        });
    }

    private async Task CopyCurrentToClipboardAsync()
    {
        if (_canvas.CurrentRender is not RenderedAnnotationOutput render) return;
        var ok = await ClipboardHelper.CopyScreenshotAsync(render.Bitmap);
        if (ok)
        {
            _copyBtn.Content = StudioUi.MakeIconLabel(StudioUi.Icons.Check, "Disalin", StudioUi.SuccessGreen, 13);
            _copyBtn.Foreground = new SolidColorBrush(StudioUi.SuccessGreen);
            await Task.Delay(1400);
            _copyBtn.Content = StudioUi.MakeIconLabel(StudioUi.Icons.Copy, "Copy", Colors.White, 13);
            _copyBtn.Foreground = Brushes.White;
        }
    }

    private async Task SaveCurrentAsync(bool promptSaveAs)
    {
        if (_isExporting || _canvas.CurrentRender is not RenderedAnnotationOutput render) return;

        var opts = CurrentExportOptions();
        var ext = opts.Format.GetFileExtension();
        string outputPath;

        if (promptSaveAs)
        {
            var dlg = new SaveFileDialog
            {
                Title = "Simpan Screenshot",
                InitialDirectory = _coordinator.Settings.OutputDirectoryPath,
                FileName = Path.GetFileName(_coordinator.Settings.MakeScreenshotOutputFilePath(ext)),
                Filter = $"{opts.Format.GetDisplayLabel()} (*.{ext})|*.{ext}|All Files (*.*)|*.*"
            };
            if (dlg.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dlg.FileName))
                return;
            outputPath = dlg.FileName;
        }
        else
        {
            outputPath = _coordinator.Settings.MakeScreenshotOutputFilePath(ext);
        }

        _isExporting = true;
        _saveBtn.IsEnabled = false;
        _saveBtn.Content = "Menyimpan…";
        _statusBanner.Visibility = Visibility.Collapsed;
        _revealSavedBtn.Visibility = Visibility.Collapsed;

        using var exportBmp = render.Bitmap.Copy();
        try
        {
            var result = await _coordinator.ScreenshotExportEngine.ExportAsync(
                exportBmp,
                opts,
                outputPath,
                _capture.DpiScale
            );

            await _coordinator.RecordScreenshotExportAsync(result, exportBmp);
            _lastSavedPath = result.OutputPath;

            var msg = $"Tersimpan: {Path.GetFileName(result.OutputPath)} ({AppCoordinator.FormatBytes(result.FileSize)})";
            if (!string.IsNullOrWhiteSpace(result.WarningMessage))
                msg += $"\n{result.WarningMessage}";

            _statusBanner.Background = new SolidColorBrush(Color.FromArgb(20, 74, 222, 128));
            _statusBanner.BorderBrush = new SolidColorBrush(Color.FromArgb(55, 74, 222, 128));
            _statusMessageLabel.Foreground = new SolidColorBrush(StudioUi.SuccessGreen);
            _statusMessageLabel.Text = msg;
            _revealSavedBtn.Visibility = Visibility.Visible;
            _statusBanner.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            _statusBanner.Background = new SolidColorBrush(Color.FromArgb(24, 245, 74, 69));
            _statusBanner.BorderBrush = new SolidColorBrush(Color.FromArgb(65, 245, 74, 69));
            _statusMessageLabel.Foreground = new SolidColorBrush(Color.FromRgb(255, 130, 125));
            _statusMessageLabel.Text = ex.Message;
            _revealSavedBtn.Visibility = Visibility.Collapsed;
            _statusBanner.Visibility = Visibility.Visible;
        }
        finally
        {
            _isExporting = false;
            _saveBtn.IsEnabled = true;
            _saveBtn.Content = StudioUi.MakeIconLabel(StudioUi.Icons.Download, "Simpan", Colors.White, 13);
        }
    }

    private static TextBlock MakeSectionHeader(string text) => new()
    {
        Text = text,
        FontSize = 10.5,
        FontWeight = FontWeights.SemiBold,
        Foreground = new SolidColorBrush(Color.FromArgb(145, 255, 255, 255))
    };

    private static Border MakeHorizontalRule() => new()
    {
        Height = 1,
        Background = new SolidColorBrush(Color.FromArgb(24, 255, 255, 255)),
        Margin = new Thickness(0, 10, 0, 12)
    };

    private static Border MakeVerticalRule() => new()
    {
        Width = 1,
        Height = 18,
        Background = new SolidColorBrush(Color.FromArgb(30, 255, 255, 255)),
        Margin = new Thickness(8, 0, 8, 0)
    };

    private static Button MakeToolChip(string text, bool isActive) =>
        MakeToolChipContent(text, isActive);

    private static Button MakeToolChipContent(object content, bool isActive)
    {
        var btn = new Button
        {
            Content = content,
            FontSize = 11.5,
            FontWeight = FontWeights.Medium,
            Padding = new Thickness(8, 5, 8, 5),
            Margin = new Thickness(2, 0, 2, 0),
            Cursor = Cursors.Hand,
            BorderThickness = new Thickness(1),
            Style = StudioUi.CreateButtonStyle(cornerRadius: 6)
        };
        ApplyChipStyle(btn, isActive);
        return btn;
    }

    private static void ApplyChipStyle(Button btn, bool isActive)
    {
        btn.Foreground = Brushes.White;
        btn.Background = new SolidColorBrush(isActive
            ? Color.FromArgb(65, 71, 161, 255)
            : Color.FromArgb(14, 255, 255, 255));
        btn.BorderBrush = new SolidColorBrush(isActive
            ? Color.FromArgb(170, 71, 161, 255)
            : Color.FromArgb(24, 255, 255, 255));
    }

    private static Button MakeSegmentedButton(string text, bool isActive)
    {
        var btn = new Button
        {
            Content = text,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Padding = new Thickness(4, 6, 4, 6),
            Cursor = Cursors.Hand,
            BorderThickness = new Thickness(1),
            Style = StudioUi.CreateButtonStyle(cornerRadius: 6)
        };
        ApplySegmentedStyle(btn, isActive);
        return btn;
    }

    private static void ApplySegmentedStyle(Button btn, bool isActive)
    {
        btn.Foreground = isActive ? Brushes.White : new SolidColorBrush(Color.FromArgb(190, 255, 255, 255));
        btn.Background = new SolidColorBrush(isActive
            ? Color.FromArgb(75, 71, 161, 255)
            : SurfaceRecessed);
        btn.BorderBrush = new SolidColorBrush(isActive
            ? Color.FromArgb(180, 71, 161, 255)
            : Color.FromArgb(24, 255, 255, 255));
    }

    private static Button MakeAccentButton(string text, Color color) =>
        MakeAccentButtonContent(text, color);

    private static Button MakeAccentButtonContent(object content, Color color) => new()
    {
        Content = content,
        Foreground = Brushes.White,
        Background = new SolidColorBrush(color),
        FontSize = 12,
        FontWeight = FontWeights.SemiBold,
        Padding = new Thickness(10, 7, 10, 7),
        BorderThickness = new Thickness(0),
        Cursor = Cursors.Hand,
        Style = StudioUi.CreateButtonStyle(cornerRadius: 7)
    };

    private static Button MakeSubtleButton(string text) =>
        MakeSubtleButtonContent(text);

    private static Button MakeSubtleButtonContent(object content) => new()
    {
        Content = content,
        Foreground = Brushes.White,
        Background = new SolidColorBrush(SurfaceCard),
        BorderBrush = new SolidColorBrush(Color.FromArgb(36, 255, 255, 255)),
        BorderThickness = new Thickness(1),
        FontSize = 12,
        FontWeight = FontWeights.Medium,
        Padding = new Thickness(10, 7, 10, 7),
        Cursor = Cursors.Hand,
        Style = StudioUi.CreateButtonStyle(cornerRadius: 7)
    };

    private static Brush MakePresetPreviewBrush(BackgroundPreset preset) => preset switch
    {
        BackgroundPreset.None => new SolidColorBrush(Color.FromRgb(30, 32, 38)),
        BackgroundPreset.Sunset => new LinearGradientBrush(Color.FromRgb(255, 114, 98), Color.FromRgb(138, 63, 252), 45),
        BackgroundPreset.Ocean => new LinearGradientBrush(Color.FromRgb(14, 165, 233), Color.FromRgb(79, 70, 229), 45),
        BackgroundPreset.Aurora => new LinearGradientBrush(Color.FromRgb(16, 185, 129), Color.FromRgb(59, 130, 246), 45),
        BackgroundPreset.Midnight => new LinearGradientBrush(Color.FromRgb(15, 23, 42), Color.FromRgb(51, 65, 85), 45),
        BackgroundPreset.Slate => new LinearGradientBrush(Color.FromRgb(226, 232, 240), Color.FromRgb(203, 213, 225), 45),
        BackgroundPreset.Graphite => new LinearGradientBrush(Color.FromRgb(52, 52, 58), Color.FromRgb(24, 24, 27), 45),
        BackgroundPreset.SolidWhite => Brushes.White,
        BackgroundPreset.SolidDark => new SolidColorBrush(Color.FromRgb(18, 20, 26)),
        BackgroundPreset.Transparent => new SolidColorBrush(Color.FromArgb(40, 255, 255, 255)),
        _ => Brushes.Gray
    };
}
