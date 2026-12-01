using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using Rekord.App;
using Rekord.Native;
using Rekord.SystemServices;
using RekordCore;
using CaptureMode = RekordCore.CaptureMode;
using DrawingColor = System.Drawing.Color;
using WinForms = System.Windows.Forms;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfColor = System.Windows.Media.Color;
using WpfImage = System.Windows.Controls.Image;

namespace Rekord.UI;

/// <summary>
/// Manages the Windows System Tray NotifyIcon, dynamically rendered state icon,
/// native balloon notifications, and the redesigned 3-tier studio quick-control popover window.
/// </summary>
public sealed class TrayController : IDisposable
{
    private readonly AppCoordinator _coordinator;
    private readonly WinForms.NotifyIcon _notifyIcon;
    private Icon? _currentIcon;
    private TrayPopupWindow? _popup;

    public TrayController(AppCoordinator coordinator)
    {
        _coordinator = coordinator;
        _notifyIcon = new WinForms.NotifyIcon
        {
            Visible = true,
            Text = $"Rekord ({GlobalHotkeyManager.ScreenshotShortcutLabel} • {GlobalHotkeyManager.RecordShortcutLabel})"
        };

        var contextMenu = new WinForms.ContextMenuStrip();
        contextMenu.Items.Add($"Screenshot ({GlobalHotkeyManager.ScreenshotShortcutLabel})", null, (_, _) => _coordinator.BeginSelection(CaptureMode.Screenshot));
        contextMenu.Items.Add("Scrolling Screenshot", null, (_, _) => _coordinator.BeginSelection(CaptureMode.Scroll));
        contextMenu.Items.Add($"Rekam Area ({GlobalHotkeyManager.RecordShortcutLabel})", null, (_, _) => _coordinator.BeginSelection(CaptureMode.Record));
        contextMenu.Items.Add(new WinForms.ToolStripSeparator());
        contextMenu.Items.Add("Settings…", null, (_, _) => _coordinator.OpenSettings());
        contextMenu.Items.Add(new WinForms.ToolStripSeparator());
        contextMenu.Items.Add("Quit", null, (_, _) => _coordinator.Shutdown());
        _notifyIcon.ContextMenuStrip = contextMenu;

        _notifyIcon.MouseUp += (_, e) =>
        {
            if (e.Button == WinForms.MouseButtons.Left)
                TogglePopup();
        };

        SyncStatus();
    }

    public void SyncStatus()
    {
        var (dotColor, tooltip) = _coordinator.SessionState switch
        {
            AppSessionStateKind.Recording => (
                DrawingColor.FromArgb(245, 74, 69),
                $"Rekord — Merekam {RecordingTimeline.FormatDuration(_coordinator.ElapsedSeconds)}"
            ),
            AppSessionStateKind.Paused => (
                DrawingColor.FromArgb(255, 165, 0),
                "Rekord — Dijeda"
            ),
            AppSessionStateKind.ScrollingCapture => (
                DrawingColor.FromArgb(71, 161, 255),
                $"Rekord — Scrolling {_coordinator.ScrollCapturedHeight} px"
            ),
            AppSessionStateKind.CapturingScreenshot => (
                DrawingColor.FromArgb(71, 161, 255),
                "Rekord — Memproses screenshot…"
            ),
            AppSessionStateKind.Countdown => (
                DrawingColor.FromArgb(255, 149, 0),
                $"Rekord — Countdown {_coordinator.CountdownRemaining}…"
            ),
            AppSessionStateKind.Stopping => (
                DrawingColor.FromArgb(255, 165, 0),
                "Rekord — Menyelesaikan rekaman…"
            ),
            AppSessionStateKind.QuickExporting => (
                DrawingColor.FromArgb(71, 161, 255),
                $"Rekord — Export {(int)(_coordinator.QuickExportProgress * 100)}%"
            ),
            _ => (
                DrawingColor.FromArgb(245, 74, 69),
                $"Rekord ({GlobalHotkeyManager.ScreenshotShortcutLabel} / {GlobalHotkeyManager.RecordShortcutLabel})"
            )
        };

        var isActive = _coordinator.SessionState is AppSessionStateKind.Recording or AppSessionStateKind.ScrollingCapture;
        var nextIcon = CreateTrayIcon(dotColor, isRecording: isActive);
        _notifyIcon.Icon = nextIcon;
        _currentIcon?.Dispose();
        _currentIcon = nextIcon;

        _notifyIcon.Text = tooltip.Length > 63 ? tooltip[..63] : tooltip;
        _popup?.RefreshUI();
    }

    public void ShowNotification(string title, string body)
    {
        try
        {
            _notifyIcon.ShowBalloonTip(3500, title, body, WinForms.ToolTipIcon.Info);
        }
        catch { }
    }

    public void OpenPopup()
    {
        if (_popup is not null && _popup.IsVisible)
        {
            _popup.RefreshUI();
            _popup.Activate();
            return;
        }

        _popup = new TrayPopupWindow(_coordinator);
        _popup.Closed += (_, _) => _popup = null;
        _popup.Loaded += (_, _) => PositionPopupNearTray(_popup);
        _popup.SizeChanged += (_, _) => PositionPopupNearTray(_popup);
        PositionPopupNearTray(_popup);
        _popup.Show();
        _popup.Activate();
    }

    public void ClosePopup()
    {
        if (_popup is not null)
        {
            try { _popup.Close(); } catch { }
            _popup = null;
        }
    }

    private void TogglePopup()
    {
        if (_popup is not null && _popup.IsVisible)
            ClosePopup();
        else
            OpenPopup();
    }

    private static void PositionPopupNearTray(Window popup)
    {
        var monitor = MonitorInfo.FindMonitorAtCursor();
        if (monitor is null)
        {
            popup.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            return;
        }

        var width = popup.ActualWidth > 10 ? popup.ActualWidth : 356.0;
        var height = popup.ActualHeight > 10 ? popup.ActualHeight : 380.0;
        var work = monitor.LogicalWorkArea;

        double targetX = work.MaxX - width - 10;
        if (Win32Interop.GetCursorPos(out var pt))
        {
            var cursorLogicalX = pt.X / Math.Max(1.0, monitor.DpiScale);
            targetX = Math.Clamp(cursorLogicalX - width / 2.0, work.MinX + 10, Math.Max(work.MinX + 10, work.MaxX - width - 10));
        }

        popup.Left = Math.Round(targetX);
        popup.Top = Math.Round(Math.Max(work.MinY + 10, work.MaxY - height - 8));
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    private static Icon CreateTrayIcon(DrawingColor centerColor, bool isRecording)
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(DrawingColor.Transparent);

        using (var bgBrush = new SolidBrush(DrawingColor.FromArgb(255, 28, 30, 38)))
        using (var path = CreateRoundedRect(2, 2, 28, 28, 7))
        {
            g.FillPath(bgBrush, path);
            using var rimPen = new System.Drawing.Pen(DrawingColor.FromArgb(80, 255, 255, 255), 1.2f);
            g.DrawPath(rimPen, path);
        }

        using (var bracketPen = new System.Drawing.Pen(DrawingColor.FromArgb(235, 255, 255, 255), 2.0f))
        {
            bracketPen.StartCap = LineCap.Round;
            bracketPen.EndCap = LineCap.Round;
            const int m = 7;
            const int arm = 5;
            g.DrawLines(bracketPen, new[] { new PointF(m, m + arm), new PointF(m, m), new PointF(m + arm, m) });
            g.DrawLines(bracketPen, new[] { new PointF(32 - m - arm, m), new PointF(32 - m, m), new PointF(32 - m, m + arm) });
            g.DrawLines(bracketPen, new[] { new PointF(m, 32 - m - arm), new PointF(m, 32 - m), new PointF(m + arm, 32 - m) });
            g.DrawLines(bracketPen, new[] { new PointF(32 - m - arm, 32 - m), new PointF(32 - m, 32 - m), new PointF(32 - m, 32 - m - arm) });
        }

        var r = isRecording ? 6.5f : 5.0f;
        using (var dotBrush = new SolidBrush(centerColor))
        {
            g.FillEllipse(dotBrush, 16 - r, 16 - r, r * 2, r * 2);
        }

        var hIcon = bmp.GetHicon();
        try
        {
            return (Icon)Icon.FromHandle(hIcon).Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    private static GraphicsPath CreateRoundedRect(float x, float y, float w, float h, float r)
    {
        var path = new GraphicsPath();
        var d = r * 2;
        path.AddArc(x, y, d, d, 180, 90);
        path.AddArc(x + w - d, y, d, d, 270, 90);
        path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
        path.AddArc(x, y + h - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public void Dispose()
    {
        ClosePopup();
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _currentIcon?.Dispose();
    }
}

/// <summary>
/// Redesigned 3-tier studio Tray Popover matching Rekord macOS Opsi 1 visual color hierarchy:
/// - Tier 1: Elevated subtle color-tinted Screenshot (Sky Blue) & Rekam (Crimson) tiles with 28x28 tinted icon badges
/// - Tier 2: Quiet neutral Scrolling Screenshot strip with soft sky-blue family cue
/// - Tier 3: Recessed Quick Preferences tray with flush-right sleek toggle switches
/// - Unified Last Export card with 38x38 thumbnail & green checkmark Copy feedback
/// </summary>
internal sealed class TrayPopupWindow : Window
{
    private static readonly WpfColor CaptureBlue = WpfColor.FromRgb(71, 161, 255);
    private static readonly WpfColor RekordCrimson = WpfColor.FromRgb(245, 74, 69);
    private static readonly WpfColor PopoverBg = WpfColor.FromRgb(24, 26, 32);
    private static readonly WpfColor RecessedBg = WpfColor.FromRgb(17, 19, 24);
    private static readonly WpfColor SurfaceCardBg = WpfColor.FromArgb(14, 255, 255, 255);

    private readonly AppCoordinator _coordinator;
    private readonly StackPanel _actionContainer = new();
    private readonly TextBlock _folderBtnLabel = new();

    private readonly PopoverSwitchRow _quickShotSwitch;
    private readonly PopoverSwitchRow _quickVideoSwitch;
    private readonly PopoverSwitchRow _autoCopySwitch;

    private readonly StackPanel _lastExportSection = new();
    private readonly Border _lastExportThumbHost;
    private readonly TextBlock _lastExportName = new();
    private readonly TextBlock _lastExportMeta = new();
    private readonly Button _copyLastBtn;

    private readonly Border _errorBanner;
    private readonly TextBlock _errorLabel;

    public TrayPopupWindow(AppCoordinator coordinator)
    {
        _coordinator = coordinator;

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = WpfBrushes.Transparent;
        ShowInTaskbar = false;
        Topmost = true;
        ResizeMode = ResizeMode.NoResize;
        Width = 356;
        SizeToContent = SizeToContent.Height;

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            Win32Interop.HideFromAltTab(hwnd, noActivate: false);
            Win32Interop.SetExcludeFromCapture(hwnd, true);
        };
        Deactivated += (_, _) =>
        {
            try { Close(); } catch { }
        };

        var root = new StackPanel { Margin = new Thickness(14) };

        // 1. Header — Rekord crimson mark + interactive Output Folder button
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };

        var folderBtn = MakeFolderHeaderButton();
        DockPanel.SetDock(folderBtn, Dock.Right);
        header.Children.Add(folderBtn);

        var brandStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var dotRing = new Grid { Width = 16, Height = 16, Margin = new Thickness(0, 0, 7, 0) };
        dotRing.Children.Add(new Ellipse
        {
            Width = 15,
            Height = 15,
            Stroke = new SolidColorBrush(WpfColor.FromArgb(90, RekordCrimson.R, RekordCrimson.G, RekordCrimson.B)),
            StrokeThickness = 2.5
        });
        dotRing.Children.Add(new Ellipse
        {
            Width = 9,
            Height = 9,
            Fill = new SolidColorBrush(RekordCrimson)
        });
        brandStack.Children.Add(dotRing);
        brandStack.Children.Add(new TextBlock
        {
            Text = "Rekord",
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = WpfBrushes.White,
            VerticalAlignment = VerticalAlignment.Center
        });
        header.Children.Add(brandStack);
        root.Children.Add(header);

        // 2. Primary + Secondary Capture Deck
        root.Children.Add(_actionContainer);

        // 3. Tier 3 — Recessed Quick Preferences Tray (flush-right aligned switches)
        var prefsStack = new StackPanel();

        _quickShotSwitch = new PopoverSwitchRow(
            title: "Quick Export Screenshot",
            badge: _coordinator.Settings.DefaultScreenshotFormat.GetDisplayLabel(),
            subtitle: "Langsung simpan tanpa Preview",
            initialValue: _coordinator.Settings.QuickExportScreenshotEnabled,
            onToggled: v => _coordinator.Settings.QuickExportScreenshotEnabled = v
        );
        prefsStack.Children.Add(_quickShotSwitch);
        prefsStack.Children.Add(MakeInnerRule());

        _quickVideoSwitch = new PopoverSwitchRow(
            title: "Quick Export Video",
            badge: _coordinator.Settings.DefaultFormat.GetDisplayName(),
            subtitle: "Langsung simpan begitu Stop",
            initialValue: _coordinator.Settings.QuickExportEnabled,
            onToggled: v => _coordinator.Settings.QuickExportEnabled = v
        );
        prefsStack.Children.Add(_quickVideoSwitch);
        prefsStack.Children.Add(MakeInnerRule());

        _autoCopySwitch = new PopoverSwitchRow(
            title: "Auto-Copy ke Clipboard",
            badge: null,
            subtitle: null,
            initialValue: _coordinator.Settings.AutoCopyToClipboard,
            onToggled: v => _coordinator.Settings.AutoCopyToClipboard = v
        );
        prefsStack.Children.Add(_autoCopySwitch);

        var prefsTray = new Border
        {
            CornerRadius = new CornerRadius(9),
            Background = new SolidColorBrush(RecessedBg),
            BorderBrush = new SolidColorBrush(WpfColor.FromArgb(18, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 12, 0, 0),
            Child = prefsStack
        };
        root.Children.Add(prefsTray);

        // 4. Unified Last Export Card
        _lastExportSection.Margin = new Thickness(0, 12, 0, 0);
        _lastExportSection.Children.Add(new TextBlock
        {
            Text = "Ekspor terakhir",
            FontSize = 11,
            FontWeight = FontWeights.Medium,
            Foreground = new SolidColorBrush(WpfColor.FromArgb(145, 255, 255, 255)),
            Margin = new Thickness(0, 0, 0, 6)
        });

        _lastExportThumbHost = new Border
        {
            Width = 38,
            Height = 38,
            CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(WpfColor.FromArgb(18, 255, 255, 255)),
            BorderBrush = new SolidColorBrush(WpfColor.FromArgb(24, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            Margin = new Thickness(0, 0, 10, 0)
        };

        _lastExportName.Foreground = WpfBrushes.White;
        _lastExportName.FontSize = 12;
        _lastExportName.FontWeight = FontWeights.Medium;
        _lastExportName.TextTrimming = TextTrimming.CharacterEllipsis;

        _lastExportMeta.Foreground = new SolidColorBrush(WpfColor.FromArgb(150, 255, 255, 255));
        _lastExportMeta.FontSize = 11;

        _copyLastBtn = MakeIconActionButton(StudioUi.Icons.Copy, "Salin ke Clipboard");
        _copyLastBtn.Margin = new Thickness(6, 0, 5, 0);
        _copyLastBtn.Click += async (_, _) =>
        {
            if (_coordinator.LastExport is LastExportInfo info)
            {
                await _coordinator.CopyLastExportToClipboardAsync(info);
                _copyLastBtn.Content = StudioUi.MakeVectorIcon(StudioUi.Icons.Check, StudioUi.SuccessGreen, 13);
                await Task.Delay(1400);
                _copyLastBtn.Content = StudioUi.MakeVectorIcon(StudioUi.Icons.Copy, Colors.White, 13);
            }
        };

        var revealBtn = MakeIconActionButton(StudioUi.Icons.Folder, "Tampilkan di File Explorer");
        revealBtn.Click += (_, _) =>
        {
            if (_coordinator.LastExport is LastExportInfo info)
                AppCoordinator.RevealInExplorer(info.FilePath);
        };

        var exportRow = new DockPanel();
        var iconBtns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        iconBtns.Children.Add(_copyLastBtn);
        iconBtns.Children.Add(revealBtn);
        DockPanel.SetDock(iconBtns, Dock.Right);
        exportRow.Children.Add(iconBtns);

        DockPanel.SetDock(_lastExportThumbHost, Dock.Left);
        exportRow.Children.Add(_lastExportThumbHost);

        var metaCol = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        metaCol.Children.Add(_lastExportName);
        metaCol.Children.Add(_lastExportMeta);
        exportRow.Children.Add(metaCol);

        var exportCard = new Border
        {
            CornerRadius = new CornerRadius(9),
            Background = new SolidColorBrush(SurfaceCardBg),
            BorderBrush = new SolidColorBrush(WpfColor.FromArgb(24, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(9),
            Child = exportRow
        };
        _lastExportSection.Children.Add(exportCard);
        _lastExportSection.Visibility = Visibility.Collapsed;
        root.Children.Add(_lastExportSection);

        // Error Banner
        _errorLabel = new TextBlock
        {
            Foreground = new SolidColorBrush(WpfColor.FromArgb(230, 255, 255, 255)),
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap
        };
        _errorBanner = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(WpfColor.FromArgb(28, RekordCrimson.R, RekordCrimson.G, RekordCrimson.B)),
            BorderBrush = new SolidColorBrush(WpfColor.FromArgb(65, RekordCrimson.R, RekordCrimson.G, RekordCrimson.B)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 10, 0, 0),
            Child = _errorLabel,
            Visibility = Visibility.Collapsed
        };
        root.Children.Add(_errorBanner);

        // 5. Quiet Footer Utility Bar
        root.Children.Add(new Border
        {
            Height = 1,
            Background = new SolidColorBrush(WpfColor.FromArgb(20, 255, 255, 255)),
            Margin = new Thickness(0, 12, 0, 8)
        });

        var footer = new DockPanel();
        var quitBtn = MakeFooterButton("Quit", muted: true);
        quitBtn.Click += (_, _) => _coordinator.Shutdown();
        DockPanel.SetDock(quitBtn, Dock.Right);
        footer.Children.Add(quitBtn);

        var settingsBtn = MakeFooterButton("Settings…", StudioUi.Icons.Gear, muted: false);
        settingsBtn.Click += (_, _) => _coordinator.OpenSettings();
        footer.Children.Add(settingsBtn);
        root.Children.Add(footer);

        Content = new Border
        {
            Margin = new Thickness(8),
            CornerRadius = new CornerRadius(12),
            Background = new SolidColorBrush(PopoverBg),
            BorderBrush = new SolidColorBrush(WpfColor.FromArgb(30, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            Effect = new DropShadowEffect { Color = Colors.Black, BlurRadius = 20, Opacity = 0.6, ShadowDepth = 4 },
            Child = root
        };

        RefreshUI();
    }

    public void RefreshUI()
    {
        var s = _coordinator.Settings;
        var folderName = System.IO.Path.GetFileName(s.OutputDirectoryPath.TrimEnd('\\', '/'));
        _folderBtnLabel.Text = string.IsNullOrWhiteSpace(folderName) ? "Rekord" : folderName;

        _quickShotSwitch.Update(s.QuickExportScreenshotEnabled, s.DefaultScreenshotFormat.GetDisplayLabel());
        _quickVideoSwitch.Update(s.QuickExportEnabled, s.DefaultFormat.GetDisplayName());
        _autoCopySwitch.Update(s.AutoCopyToClipboard, null);

        _actionContainer.Children.Clear();

        switch (_coordinator.SessionState)
        {
            case AppSessionStateKind.Idle:
            case AppSessionStateKind.Previewing:
            {
                // Tier 1: 2 equal-width color-coded tinted tiles
                var topRow = new Grid { Margin = new Thickness(0, 0, 0, 8) };
                topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
                topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var shotTile = MakeTier1Tile(
                    title: "Screenshot",
                    subtitle: $"{s.DefaultScreenshotFormat.GetDisplayLabel()} · {s.DefaultScreenshotScaleMode.GetShortLabel()}",
                    shortcut: "Ctrl+⇧+7",
                    iconPath: StudioUi.Icons.Camera,
                    iconFilled: false,
                    accent: CaptureBlue,
                    onClick: () => _coordinator.BeginSelection(CaptureMode.Screenshot)
                );
                Grid.SetColumn(shotTile, 0);

                var recTile = MakeTier1Tile(
                    title: "Rekam",
                    subtitle: $"{s.DefaultFormat.GetDisplayName()} · {s.DefaultFps} fps",
                    shortcut: "Ctrl+⇧+6",
                    iconPath: StudioUi.Icons.RecordDot,
                    iconFilled: true,
                    accent: RekordCrimson,
                    onClick: () => _coordinator.BeginSelection(CaptureMode.Record)
                );
                Grid.SetColumn(recTile, 2);

                topRow.Children.Add(shotTile);
                topRow.Children.Add(recTile);
                _actionContainer.Children.Add(topRow);

                // Tier 2: Quiet neutral Scrolling Screenshot strip with soft sky-blue family cue
                var scrollRow = MakeTier2WideRow(
                    title: "Scrolling Screenshot",
                    meta: "Manual live-stitch",
                    iconPath: StudioUi.Icons.Scroll,
                    accent: CaptureBlue,
                    onClick: () => _coordinator.BeginSelection(CaptureMode.Scroll)
                );
                _actionContainer.Children.Add(scrollRow);
                break;
            }
            case AppSessionStateKind.Selecting:
            {
                var mode = _coordinator.ActiveSelectionMode;
                var row = new Grid();
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var (ctaLabel, ctaIcon, ctaFilled, ctaColor) = mode switch
                {
                    CaptureMode.Screenshot => ("Ambil Screenshot", StudioUi.Icons.Camera, false, CaptureBlue),
                    CaptureMode.Scroll => ("Mulai Scroll", StudioUi.Icons.Scroll, false, CaptureBlue),
                    _ => ("Mulai Rekam", StudioUi.Icons.RecordDot, true, RekordCrimson)
                };
                var startBtn = MakeSolidButton(ctaLabel, ctaColor, ctaIcon, ctaFilled);
                startBtn.Click += (_, _) =>
                {
                    if (mode == CaptureMode.Screenshot)
                        _ = _coordinator.CaptureScreenshotFromSelectionAsync();
                    else if (mode == CaptureMode.Scroll)
                        _coordinator.StartScrollCaptureFromSelection();
                    else
                        _coordinator.StartRecordingFromSelection();
                };
                Grid.SetColumn(startBtn, 0);

                var cancelBtn = MakeNeutralButton("Batal");
                cancelBtn.Click += (_, _) => _coordinator.CancelSession();
                Grid.SetColumn(cancelBtn, 2);

                row.Children.Add(startBtn);
                row.Children.Add(cancelBtn);
                _actionContainer.Children.Add(row);
                break;
            }
            case AppSessionStateKind.Countdown:
            {
                var row = new DockPanel();
                var cancelBtn = MakeNeutralButton("Batal");
                cancelBtn.Click += (_, _) => _coordinator.CancelSession();
                DockPanel.SetDock(cancelBtn, Dock.Right);
                row.Children.Add(cancelBtn);
                row.Children.Add(new TextBlock
                {
                    Text = $"Memulai dalam {_coordinator.CountdownRemaining}…",
                    Foreground = WpfBrushes.White,
                    FontSize = 12.5,
                    VerticalAlignment = VerticalAlignment.Center
                });
                _actionContainer.Children.Add(WrapActiveCard(row));
                break;
            }
            case AppSessionStateKind.CapturingScreenshot:
            {
                _actionContainer.Children.Add(WrapActiveCard(new TextBlock
                {
                    Text = "Memproses screenshot…",
                    Foreground = WpfBrushes.White,
                    FontSize = 12.5
                }));
                break;
            }
            case AppSessionStateKind.ScrollingCapture:
            {
                var panel = new StackPanel();
                var top = new DockPanel { Margin = new Thickness(0, 0, 0, 7) };
                var meta = new TextBlock
                {
                    Text = $"{_coordinator.ScrollCapturedHeight:N0} px · {_coordinator.ScrollCapturedFrames}f",
                    Foreground = new SolidColorBrush(WpfColor.FromArgb(165, 255, 255, 255)),
                    FontSize = 11.5,
                    FontFamily = new System.Windows.Media.FontFamily("Consolas")
                };
                DockPanel.SetDock(meta, Dock.Right);
                top.Children.Add(meta);

                var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                left.Children.Add(new Ellipse
                {
                    Width = 8,
                    Height = 8,
                    Fill = new SolidColorBrush(_coordinator.ScrollLimitReached ? Colors.Orange : CaptureBlue),
                    Margin = new Thickness(0, 0, 6, 0)
                });
                left.Children.Add(new TextBlock
                {
                    Text = _coordinator.ScrollLimitReached ? "Batas 25.000 px tercapai" : "Scrolling Capture",
                    Foreground = WpfBrushes.White,
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold
                });
                top.Children.Add(left);
                panel.Children.Add(top);

                panel.Children.Add(new ProgressBar
                {
                    Minimum = 0,
                    Maximum = ImageStitcher.MaxStitchedHeight,
                    Value = Math.Min(ImageStitcher.MaxStitchedHeight, _coordinator.ScrollCapturedHeight),
                    Height = 5,
                    Margin = new Thickness(0, 0, 0, 8),
                    Foreground = new SolidColorBrush(_coordinator.ScrollLimitReached ? Colors.Orange : CaptureBlue)
                });

                var btns = new Grid();
                btns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                btns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
                btns.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var doneBtn = MakeSolidButton("✓ Selesai & Jahit", CaptureBlue);
                doneBtn.Click += (_, _) => _ = _coordinator.FinishScrollCaptureAsync();
                Grid.SetColumn(doneBtn, 0);

                var cancelBtn = MakeNeutralButton("Batal");
                cancelBtn.Click += (_, _) => _coordinator.CancelSession();
                Grid.SetColumn(cancelBtn, 2);

                btns.Children.Add(doneBtn);
                btns.Children.Add(cancelBtn);
                panel.Children.Add(btns);
                _actionContainer.Children.Add(WrapActiveCard(panel));
                break;
            }
            case AppSessionStateKind.Recording:
            case AppSessionStateKind.Paused:
            {
                var isPaused = _coordinator.SessionState == AppSessionStateKind.Paused;
                var panel = new StackPanel();
                var statusRow = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
                var timeTxt = new TextBlock
                {
                    Text = RecordingTimeline.FormatDuration(_coordinator.ElapsedSeconds, includeTenths: true),
                    FontFamily = new System.Windows.Media.FontFamily("Consolas"),
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = WpfBrushes.White
                };
                DockPanel.SetDock(timeTxt, Dock.Right);
                statusRow.Children.Add(timeTxt);

                var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                left.Children.Add(new Ellipse
                {
                    Width = 8,
                    Height = 8,
                    Fill = isPaused ? WpfBrushes.Orange : new SolidColorBrush(RekordCrimson),
                    Margin = new Thickness(0, 0, 6, 0)
                });
                left.Children.Add(new TextBlock
                {
                    Text = isPaused ? "Rekaman dijeda" : "Sedang merekam",
                    Foreground = WpfBrushes.White,
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold
                });
                statusRow.Children.Add(left);
                panel.Children.Add(statusRow);

                var btnRow = new Grid();
                btnRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                btnRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
                btnRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var pauseBtn = MakeNeutralButton(isPaused ? "▶ Resume" : "❚❚ Pause");
                pauseBtn.Click += (_, _) => _coordinator.TogglePauseResume();
                Grid.SetColumn(pauseBtn, 0);

                var stopBtn = MakeSolidButton("■ Stop", RekordCrimson);
                stopBtn.Click += (_, _) => _coordinator.StopRecording();
                Grid.SetColumn(stopBtn, 2);

                btnRow.Children.Add(pauseBtn);
                btnRow.Children.Add(stopBtn);
                panel.Children.Add(btnRow);
                _actionContainer.Children.Add(WrapActiveCard(panel));
                break;
            }
            case AppSessionStateKind.Stopping:
            {
                _actionContainer.Children.Add(WrapActiveCard(new TextBlock
                {
                    Text = "Menyelesaikan rekaman…",
                    Foreground = WpfBrushes.White,
                    FontSize = 12.5
                }));
                break;
            }
            case AppSessionStateKind.QuickExporting:
            {
                var pct = (int)(_coordinator.QuickExportProgress * 100);
                var panel = new StackPanel();
                panel.Children.Add(new TextBlock
                {
                    Text = $"Quick Export sedang memproses ({pct}%)…",
                    Foreground = WpfBrushes.White,
                    FontSize = 12,
                    Margin = new Thickness(0, 0, 0, 6)
                });
                panel.Children.Add(new ProgressBar
                {
                    Minimum = 0,
                    Maximum = 1,
                    Value = _coordinator.QuickExportProgress,
                    Height = 5,
                    Foreground = new SolidColorBrush(CaptureBlue)
                });
                _actionContainer.Children.Add(WrapActiveCard(panel));
                break;
            }
        }

        // Last Export Card
        if (_coordinator.LastExport is LastExportInfo info)
        {
            _lastExportSection.Visibility = Visibility.Visible;
            _lastExportName.Text = System.IO.Path.GetFileName(info.FilePath);
            _lastExportMeta.Text = $"{info.FormatLabel} · {AppCoordinator.FormatBytes(info.FileSize)}";
            if (info.Thumbnail is not null)
            {
                _lastExportThumbHost.Child = new WpfImage
                {
                    Source = info.Thumbnail,
                    Stretch = Stretch.UniformToFill
                };
            }
            else
            {
                _lastExportThumbHost.Child = StudioUi.MakeVectorIcon(
                    info.IsScreenshot ? StudioUi.Icons.Image : StudioUi.Icons.Film,
                    WpfColor.FromArgb(160, 255, 255, 255),
                    16
                );
            }
        }
        else
        {
            _lastExportSection.Visibility = Visibility.Collapsed;
        }

        // Error Banner
        if (!string.IsNullOrWhiteSpace(_coordinator.LastError))
        {
            _errorLabel.Text = _coordinator.LastError;
            _errorBanner.Visibility = Visibility.Visible;
        }
        else
        {
            _errorBanner.Visibility = Visibility.Collapsed;
        }
    }

    private Border MakeTier1Tile(string title, string subtitle, string shortcut, string iconPath, bool iconFilled, WpfColor accent, Action onClick)
    {
        var badgeBorder = new Border
        {
            Width = 28,
            Height = 28,
            CornerRadius = new CornerRadius(7.5),
            Background = new SolidColorBrush(WpfColor.FromArgb(44, accent.R, accent.G, accent.B)),
            BorderBrush = new SolidColorBrush(WpfColor.FromArgb(62, accent.R, accent.G, accent.B)),
            BorderThickness = new Thickness(1),
            Child = StudioUi.MakeVectorIcon(iconPath, accent, iconFilled ? 11.5 : 15, filled: iconFilled)
        };

        var shortcutPill = new Border
        {
            CornerRadius = new CornerRadius(4),
            Background = new SolidColorBrush(WpfColor.FromArgb(15, 255, 255, 255)),
            Padding = new Thickness(5, 2, 5, 2),
            VerticalAlignment = VerticalAlignment.Top,
            Child = new TextBlock
            {
                Text = shortcut,
                FontFamily = new System.Windows.Media.FontFamily("Consolas"),
                FontSize = 9.5,
                Foreground = new SolidColorBrush(WpfColor.FromArgb(155, 255, 255, 255))
            }
        };

        var topRow = new DockPanel { Margin = new Thickness(0, 0, 0, 11) };
        DockPanel.SetDock(shortcutPill, Dock.Right);
        topRow.Children.Add(shortcutPill);
        topRow.Children.Add(badgeBorder);

        var body = new StackPanel();
        body.Children.Add(topRow);
        body.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = WpfBrushes.White
        });
        body.Children.Add(new TextBlock
        {
            Text = subtitle,
            FontSize = 11,
            Foreground = new SolidColorBrush(WpfColor.FromArgb(150, 255, 255, 255)),
            Margin = new Thickness(0, 2, 0, 0)
        });

        System.Windows.Media.Brush MakeTileFill(bool hover) => new System.Windows.Media.LinearGradientBrush(
            WpfColor.FromArgb((byte)(hover ? 40 : 22), accent.R, accent.G, accent.B),
            WpfColor.FromArgb((byte)(hover ? 18 : 9), accent.R, accent.G, accent.B),
            45
        );

        var tile = new Border
        {
            CornerRadius = new CornerRadius(10),
            Background = MakeTileFill(false),
            BorderBrush = new SolidColorBrush(WpfColor.FromArgb(52, accent.R, accent.G, accent.B)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(11),
            Cursor = Cursors.Hand,
            Child = body
        };

        tile.MouseEnter += (_, _) =>
        {
            tile.Background = MakeTileFill(true);
            tile.BorderBrush = new SolidColorBrush(WpfColor.FromArgb(105, accent.R, accent.G, accent.B));
            badgeBorder.Background = new SolidColorBrush(WpfColor.FromArgb(66, accent.R, accent.G, accent.B));
        };
        tile.MouseLeave += (_, _) =>
        {
            tile.Background = MakeTileFill(false);
            tile.BorderBrush = new SolidColorBrush(WpfColor.FromArgb(52, accent.R, accent.G, accent.B));
            badgeBorder.Background = new SolidColorBrush(WpfColor.FromArgb(44, accent.R, accent.G, accent.B));
        };
        tile.MouseLeftButtonUp += (_, _) => onClick();
        return tile;
    }

    private Border MakeTier2WideRow(string title, string meta, string iconPath, WpfColor accent, Action onClick)
    {
        var iconHost = new ContentControl
        {
            Width = 20,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 7, 0),
            Content = StudioUi.MakeVectorIcon(iconPath, WpfColor.FromArgb(210, accent.R, accent.G, accent.B), 14)
        };

        var titleText = new TextBlock
        {
            Text = title,
            FontSize = 12.5,
            FontWeight = FontWeights.Medium,
            Foreground = new SolidColorBrush(WpfColor.FromArgb(228, 255, 255, 255)),
            VerticalAlignment = VerticalAlignment.Center
        };

        var chevron = new TextBlock
        {
            Text = "›",
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(WpfColor.FromArgb(115, 255, 255, 255)),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, -1, 0, 0)
        };

        var metaText = new TextBlock
        {
            Text = meta,
            FontSize = 11,
            Foreground = new SolidColorBrush(WpfColor.FromArgb(130, 255, 255, 255)),
            VerticalAlignment = VerticalAlignment.Center
        };

        var row = new DockPanel();
        var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        right.Children.Add(metaText);
        right.Children.Add(chevron);
        DockPanel.SetDock(right, Dock.Right);
        row.Children.Add(right);

        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(iconHost);
        left.Children.Add(titleText);
        row.Children.Add(left);

        var border = new Border
        {
            CornerRadius = new CornerRadius(9),
            Background = new SolidColorBrush(WpfColor.FromArgb(10, 255, 255, 255)),
            BorderBrush = new SolidColorBrush(WpfColor.FromArgb(20, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(11, 9, 11, 9),
            Cursor = Cursors.Hand,
            Child = row
        };

        border.MouseEnter += (_, _) =>
        {
            border.Background = new SolidColorBrush(WpfColor.FromArgb(20, 255, 255, 255));
            border.BorderBrush = new SolidColorBrush(WpfColor.FromArgb(62, accent.R, accent.G, accent.B));
            iconHost.Content = StudioUi.MakeVectorIcon(iconPath, accent, 14);
            titleText.Foreground = WpfBrushes.White;
            chevron.Foreground = new SolidColorBrush(accent);
        };
        border.MouseLeave += (_, _) =>
        {
            border.Background = new SolidColorBrush(WpfColor.FromArgb(10, 255, 255, 255));
            border.BorderBrush = new SolidColorBrush(WpfColor.FromArgb(20, 255, 255, 255));
            iconHost.Content = StudioUi.MakeVectorIcon(iconPath, WpfColor.FromArgb(210, accent.R, accent.G, accent.B), 14);
            titleText.Foreground = new SolidColorBrush(WpfColor.FromArgb(228, 255, 255, 255));
            chevron.Foreground = new SolidColorBrush(WpfColor.FromArgb(115, 255, 255, 255));
        };
        border.MouseLeftButtonUp += (_, _) => onClick();
        return border;
    }

    private Border MakeFolderHeaderButton()
    {
        var folderIconHost = new ContentControl
        {
            Margin = new Thickness(0, 0, 5, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Content = StudioUi.MakeVectorIcon(StudioUi.Icons.Folder, WpfColor.FromArgb(165, 255, 255, 255), 13)
        };
        var stack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(folderIconHost);
        _folderBtnLabel.FontSize = 12;
        _folderBtnLabel.FontWeight = FontWeights.Medium;
        _folderBtnLabel.Foreground = new SolidColorBrush(WpfColor.FromArgb(165, 255, 255, 255));
        _folderBtnLabel.VerticalAlignment = VerticalAlignment.Center;
        stack.Children.Add(_folderBtnLabel);

        var btn = new Border
        {
            CornerRadius = new CornerRadius(6),
            Background = WpfBrushes.Transparent,
            Padding = new Thickness(7, 3, 7, 3),
            Cursor = Cursors.Hand,
            ToolTip = "Buka folder output",
            Child = stack
        };
        btn.MouseEnter += (_, _) =>
        {
            btn.Background = new SolidColorBrush(WpfColor.FromArgb(22, 255, 255, 255));
            _folderBtnLabel.Foreground = WpfBrushes.White;
            folderIconHost.Content = StudioUi.MakeVectorIcon(StudioUi.Icons.Folder, Colors.White, 13);
        };
        btn.MouseLeave += (_, _) =>
        {
            btn.Background = WpfBrushes.Transparent;
            _folderBtnLabel.Foreground = new SolidColorBrush(WpfColor.FromArgb(165, 255, 255, 255));
            folderIconHost.Content = StudioUi.MakeVectorIcon(StudioUi.Icons.Folder, WpfColor.FromArgb(165, 255, 255, 255), 13);
        };
        btn.MouseLeftButtonUp += (_, _) =>
        {
            try
            {
                Directory.CreateDirectory(_coordinator.Settings.OutputDirectoryPath);
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_coordinator.Settings.OutputDirectoryPath}\"") { UseShellExecute = true });
            }
            catch { }
        };
        return btn;
    }

    private static Border WrapActiveCard(UIElement child) => new()
    {
        CornerRadius = new CornerRadius(9),
        Background = new SolidColorBrush(SurfaceCardBg),
        BorderBrush = new SolidColorBrush(WpfColor.FromArgb(24, 255, 255, 255)),
        BorderThickness = new Thickness(1),
        Padding = new Thickness(10),
        Child = child
    };

    private static Border MakeInnerRule() => new()
    {
        Height = 1,
        Background = new SolidColorBrush(WpfColor.FromArgb(16, 255, 255, 255)),
        Margin = new Thickness(12, 0, 0, 0)
    };

    private static Button MakeSolidButton(string text, WpfColor color, string? iconPath = null, bool iconFilled = false) => new()
    {
        Content = iconPath is null ? text : StudioUi.MakeIconLabel(iconPath, text, Colors.White, iconFilled ? 10.5 : 13, iconFilled),
        Foreground = WpfBrushes.White,
        Background = new SolidColorBrush(color),
        FontSize = 12,
        FontWeight = FontWeights.SemiBold,
        Padding = new Thickness(10, 7, 10, 7),
        BorderThickness = new Thickness(0),
        Cursor = Cursors.Hand,
        Style = StudioUi.CreateButtonStyle(cornerRadius: 7)
    };

    private static Button MakeNeutralButton(string text) => new()
    {
        Content = text,
        Foreground = WpfBrushes.White,
        Background = new SolidColorBrush(WpfColor.FromArgb(22, 255, 255, 255)),
        BorderBrush = new SolidColorBrush(WpfColor.FromArgb(26, 255, 255, 255)),
        BorderThickness = new Thickness(1),
        FontSize = 12,
        FontWeight = FontWeights.Medium,
        Padding = new Thickness(10, 7, 10, 7),
        Cursor = Cursors.Hand,
        Style = StudioUi.CreateButtonStyle(cornerRadius: 7)
    };

    private static Button MakeIconActionButton(string iconPath, string tooltip) => new()
    {
        Content = StudioUi.MakeVectorIcon(iconPath, Colors.White, 13),
        Width = 28,
        Height = 28,
        Foreground = WpfBrushes.White,
        Background = new SolidColorBrush(WpfColor.FromArgb(18, 255, 255, 255)),
        BorderBrush = new SolidColorBrush(WpfColor.FromArgb(24, 255, 255, 255)),
        BorderThickness = new Thickness(1),
        ToolTip = tooltip,
        Cursor = Cursors.Hand,
        Style = StudioUi.CreateButtonStyle(cornerRadius: 6)
    };

    private static Button MakeFooterButton(string text, string? iconPath = null, bool muted = false)
    {
        var fgColor = muted
            ? WpfColor.FromArgb(155, 255, 255, 255)
            : WpfColor.FromArgb(225, 255, 255, 255);
        var btn = new Button
        {
            Content = iconPath is null ? text : StudioUi.MakeIconLabel(iconPath, text, fgColor, 13),
            Foreground = new SolidColorBrush(fgColor),
            Background = WpfBrushes.Transparent,
            FontSize = 12,
            FontWeight = FontWeights.Medium,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(7, 4, 7, 4),
            Cursor = Cursors.Hand,
            Style = StudioUi.CreateButtonStyle(cornerRadius: 6)
        };
        return btn;
    }

    /// <summary>
    /// Flush-right aligned toggle switch row for the recessed Quick Preferences tray.
    /// </summary>
    private sealed class PopoverSwitchRow : Grid
    {
        private readonly Border _badgeBorder;
        private readonly TextBlock _badgeText;
        private readonly Border _track;
        private readonly Ellipse _thumb;
        private bool _isOn;

        public PopoverSwitchRow(string title, string? badge, string? subtitle, bool initialValue, Action<bool> onToggled)
        {
            _isOn = initialValue;
            Margin = new Thickness(12, subtitle is null ? 9 : 8, 12, subtitle is null ? 9 : 8);
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var titleRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            titleRow.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 12,
                FontWeight = FontWeights.Medium,
                Foreground = WpfBrushes.White
            });

            _badgeText = new TextBlock
            {
                Text = badge ?? string.Empty,
                FontSize = 9.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(WpfColor.FromArgb(165, 255, 255, 255))
            };
            _badgeBorder = new Border
            {
                CornerRadius = new CornerRadius(4),
                Background = new SolidColorBrush(WpfColor.FromArgb(20, 255, 255, 255)),
                Padding = new Thickness(5, 1, 5, 1),
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = string.IsNullOrEmpty(badge) ? Visibility.Collapsed : Visibility.Visible,
                Child = _badgeText
            };
            titleRow.Children.Add(_badgeBorder);
            left.Children.Add(titleRow);

            if (!string.IsNullOrEmpty(subtitle))
            {
                left.Children.Add(new TextBlock
                {
                    Text = subtitle,
                    FontSize = 11,
                    Foreground = new SolidColorBrush(WpfColor.FromArgb(145, 255, 255, 255)),
                    Margin = new Thickness(0, 2, 0, 0)
                });
            }

            SetColumn(left, 0);
            Children.Add(left);

            // Sleek macOS/Win11 pill switch
            _thumb = new Ellipse
            {
                Width = 14,
                Height = 14,
                Fill = WpfBrushes.White,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center
            };
            _track = new Border
            {
                Width = 34,
                Height = 18,
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(2),
                Cursor = Cursors.Hand,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(10, 0, 0, 0),
                Child = _thumb
            };
            _track.MouseLeftButtonUp += (_, _) =>
            {
                _isOn = !_isOn;
                ApplyVisual();
                onToggled(_isOn);
            };
            SetColumn(_track, 1);
            Children.Add(_track);

            ApplyVisual();
        }

        public void Update(bool isOn, string? badge)
        {
            _isOn = isOn;
            if (!string.IsNullOrEmpty(badge))
            {
                _badgeText.Text = badge;
                _badgeBorder.Visibility = Visibility.Visible;
            }
            ApplyVisual();
        }

        private void ApplyVisual()
        {
            _track.Background = new SolidColorBrush(_isOn
                ? WpfColor.FromRgb(40, 138, 255)
                : WpfColor.FromArgb(42, 255, 255, 255));
            _thumb.HorizontalAlignment = _isOn ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        }
    }
}
