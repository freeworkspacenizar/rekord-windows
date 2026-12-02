using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using Rekord.Capture;
using Rekord.Overlay;
using Rekord.SystemServices;
using Rekord.UI;
using RekordCore;
using SkiaSharp;

namespace Rekord.App;

public enum AppSessionStateKind
{
    Idle,
    Selecting,
    Countdown,
    CapturingScreenshot,
    ScrollingCapture,
    Recording,
    Paused,
    Stopping,
    Previewing,
    QuickExporting
}

public sealed record LastExportInfo(
    string FilePath,
    long FileSize,
    string FormatLabel,
    DateTime Timestamp,
    BitmapSource? Thumbnail = null,
    bool IsScreenshot = false
);

/// <summary>
/// Central application coordinator managing the full Windows lifecycle:
/// System Tray / Dual Global Hotkeys (Ctrl+Shift+7 Screenshot, Ctrl+Shift+6 Record) ->
/// Unified 3-Mode Selection Overlay -> Instant Screenshot / Scrolling Capture / DXGI+GDI Recording ->
/// Studio Preview & Annotation Editor / Quick Export -> Bundled FFmpeg & SkiaSharp Export.
/// </summary>
public sealed class AppCoordinator : IDisposable
{
    public AppSettings Settings { get; } = new();
    public ExportEngine ExportEngine { get; } = new();
    public ScreenshotExportEngine ScreenshotExportEngine { get; }

    public AppSessionStateKind SessionState { get; private set; } = AppSessionStateKind.Idle;
    public CaptureMode ActiveSelectionMode { get; private set; } = CaptureMode.Record;
    public int CountdownRemaining { get; private set; }
    public double ElapsedSeconds { get; private set; }
    public int ScrollCapturedHeight { get; private set; }
    public int ScrollCapturedFrames { get; private set; }
    public bool ScrollLimitReached { get; private set; }
    public double QuickExportProgress { get; private set; }
    public LastExportInfo? LastExport { get; private set; }
    public string? LastError { get; private set; }

    public event Action? StateChanged;

    private readonly SelectionOverlayController _overlayController;
    private readonly CountdownHudWindow _countdownHud = new();
    private readonly ClickHighlightOverlayWindow _clickHighlightOverlay = new();
    private readonly ScreenCaptureEngine _captureEngine;
    private readonly ScrollCaptureEngine _scrollCaptureEngine = new();
    private TrayController? _trayController;
    private GlobalHotkeyManager? _hotkeyManager;
    private PreviewExportWindow? _previewWindow;
    private ScreenshotPreviewWindow? _screenshotPreviewWindow;
    private SettingsWindow? _settingsWindow;

    public AppCoordinator()
    {
        ScreenshotExportEngine = new ScreenshotExportEngine(ExportEngine);
        _overlayController = new SelectionOverlayController(Settings);
        _captureEngine = new ScreenCaptureEngine(ExportEngine);
        SetupCallbacks();
    }

    public void Start()
    {
        StartupManager.SetEnabled(Settings.StartWithWindows);
        Settings.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AppSettings.StartWithWindows))
                StartupManager.SetEnabled(Settings.StartWithWindows);
            NotifyStateChanged();
        };

        _trayController = new TrayController(this);
        _hotkeyManager = new GlobalHotkeyManager(HandleRecordHotkey, HandleScreenshotHotkey);
        var (recOk, shotOk) = _hotkeyManager.RegisterAll();
        if (!recOk || !shotOk)
        {
            if (!recOk && !shotOk)
                LastError = $"Global hotkey {GlobalHotkeyManager.RecordShortcutLabel} & {GlobalHotkeyManager.ScreenshotShortcutLabel} sedang digunakan aplikasi lain.";
            else if (!recOk)
                LastError = $"Global hotkey {GlobalHotkeyManager.RecordShortcutLabel} sedang digunakan aplikasi lain.";
            else
                LastError = $"Global hotkey {GlobalHotkeyManager.ScreenshotShortcutLabel} sedang digunakan aplikasi lain.";
            NotifyStateChanged();
        }
    }

    public void HandleRecordHotkey()
    {
        switch (SessionState)
        {
            case AppSessionStateKind.Idle:
            case AppSessionStateKind.Previewing:
                BeginSelection(CaptureMode.Record);
                break;
            case AppSessionStateKind.Selecting:
                if (ActiveSelectionMode != CaptureMode.Record)
                    _overlayController.SetCaptureMode(CaptureMode.Record);
                else
                    StartRecordingFromSelection();
                break;
            case AppSessionStateKind.Countdown:
                CancelSession();
                break;
            case AppSessionStateKind.Recording:
            case AppSessionStateKind.Paused:
                StopRecording();
                break;
            case AppSessionStateKind.ScrollingCapture:
                _ = FinishScrollCaptureAsync();
                break;
        }
    }

    public void HandleScreenshotHotkey()
    {
        switch (SessionState)
        {
            case AppSessionStateKind.Idle:
            case AppSessionStateKind.Previewing:
                BeginSelection(CaptureMode.Screenshot);
                break;
            case AppSessionStateKind.Selecting:
                if (ActiveSelectionMode == CaptureMode.Screenshot)
                    _ = CaptureScreenshotFromSelectionAsync();
                else if (ActiveSelectionMode == CaptureMode.Scroll)
                    StartScrollCaptureFromSelection();
                else
                    _overlayController.SetCaptureMode(CaptureMode.Screenshot);
                break;
            case AppSessionStateKind.ScrollingCapture:
                _ = FinishScrollCaptureAsync();
                break;
            case AppSessionStateKind.Countdown:
                CancelSession();
                break;
        }
    }

    public void BeginSelection(CaptureMode mode = CaptureMode.Record)
    {
        LastError = null;
        _trayController?.ClosePopup();

        if (!_overlayController.ShowForSelection(mode))
        {
            LastError = "Tidak ada layar aktif yang terdeteksi untuk menangkap layar.";
            SessionState = AppSessionStateKind.Idle;
            NotifyStateChanged();
            _trayController?.OpenPopup();
            return;
        }

        ActiveSelectionMode = mode;
        SessionState = AppSessionStateKind.Selecting;
        ElapsedSeconds = 0;
        ScrollCapturedHeight = 0;
        ScrollCapturedFrames = 0;
        ScrollLimitReached = false;
        NotifyStateChanged();
    }

    public async Task CaptureScreenshotFromSelectionAsync()
    {
        if (SessionState != AppSessionStateKind.Selecting) return;

        var monitor = _overlayController.TargetMonitor;
        if (monitor is null)
        {
            LastError = "Display target tidak ditemukan.";
            CancelSession();
            _trayController?.OpenPopup();
            return;
        }

        var rect = _overlayController.SelectionRect;
        var snappedHwnd = _overlayController.SnappedWindowHandle;
        var includeCursor = Settings.ShowCursor;

        LastError = null;
        _trayController?.ClosePopup();
        _overlayController.Close();

        SessionState = AppSessionStateKind.CapturingScreenshot;
        NotifyStateChanged();

        // Give DWM a brief frame to fully flush the closed selection overlay before capturing
        await Task.Delay(55);

        try
        {
            var capture = await Task.Run(() =>
                snappedHwnd.HasValue
                    ? ScreenshotCaptureEngine.CaptureWindowOrRegion(snappedHwnd.Value, monitor, rect, includeCursor)
                    : ScreenshotCaptureEngine.CaptureRegion(monitor, rect, includeCursor)
            );

            if (Settings.PlayScreenshotSound)
                ClipboardHelper.PlayShutterSound();

            if (Settings.QuickExportScreenshotEnabled)
            {
                await PerformQuickScreenshotExportAsync(capture);
            }
            else
            {
                SessionState = AppSessionStateKind.Previewing;
                NotifyStateChanged();
                ShowScreenshotPreviewWindow(capture);
            }
        }
        catch (Exception ex)
        {
            LastError = $"Gagal mengambil screenshot: {ex.Message}";
            SessionState = AppSessionStateKind.Idle;
            NotifyStateChanged();
            _trayController?.OpenPopup();
        }
    }

    public void StartScrollCaptureFromSelection()
    {
        if (SessionState != AppSessionStateKind.Selecting) return;

        var monitor = _overlayController.TargetMonitor;
        if (monitor is null)
        {
            LastError = "Display target tidak ditemukan untuk Scrolling Screenshot.";
            CancelSession();
            _trayController?.OpenPopup();
            return;
        }

        var rect = _overlayController.SelectionRect;
        var includeCursor = Settings.ShowCursor;

        LastError = null;
        _trayController?.ClosePopup();

        ScrollCapturedHeight = 0;
        ScrollCapturedFrames = 0;
        ScrollLimitReached = false;
        SessionState = AppSessionStateKind.ScrollingCapture;
        _overlayController.TransitionTo(OverlayMode.Scrolling);
        NotifyStateChanged();

        _ = BeginScrollPollingAfterFlushAsync(monitor, rect, includeCursor);
    }

    private async Task BeginScrollPollingAfterFlushAsync(DisplayMonitor monitor, RectD rect, bool includeCursor)
    {
        try
        {
            await Task.Delay(75);
            if (SessionState != AppSessionStateKind.ScrollingCapture) return;
            _scrollCaptureEngine.Start(monitor, rect, includeCursor);
        }
        catch (Exception ex)
        {
            LastError = $"Gagal memulai Scrolling Screenshot: {ex.Message}";
            CancelSession();
            _trayController?.OpenPopup();
        }
    }

    public async Task FinishScrollCaptureAsync()
    {
        if (SessionState != AppSessionStateKind.ScrollingCapture) return;

        SessionState = AppSessionStateKind.CapturingScreenshot;
        _overlayController.Close();
        NotifyStateChanged();

        try
        {
            var capture = await _scrollCaptureEngine.FinishAsync();
            if (capture is null)
            {
                LastError = "Tidak ada frame yang berhasil dijahit dari Scrolling Screenshot.";
                SessionState = AppSessionStateKind.Idle;
                NotifyStateChanged();
                _trayController?.OpenPopup();
                return;
            }

            if (Settings.PlayScreenshotSound)
                ClipboardHelper.PlayShutterSound();

            if (Settings.QuickExportScreenshotEnabled)
            {
                await PerformQuickScreenshotExportAsync(capture);
            }
            else
            {
                SessionState = AppSessionStateKind.Previewing;
                NotifyStateChanged();
                ShowScreenshotPreviewWindow(capture);
            }
        }
        catch (Exception ex)
        {
            LastError = $"Gagal menjahit Scrolling Screenshot: {ex.Message}";
            SessionState = AppSessionStateKind.Idle;
            NotifyStateChanged();
            _trayController?.OpenPopup();
        }
    }

    public void StartRecordingFromSelection()
    {
        if (SessionState != AppSessionStateKind.Selecting) return;
        LastError = null;
        _trayController?.ClosePopup();

        var countdownSec = Settings.CountdownSeconds;
        if (countdownSec > 0)
        {
            SessionState = AppSessionStateKind.Countdown;
            CountdownRemaining = countdownSec;
            _overlayController.TransitionTo(OverlayMode.Countdown);
            NotifyStateChanged();

            var dpiScale = _overlayController.TargetMonitor?.DpiScale ?? 1.0;
            _ = _countdownHud.RunAsync(countdownSec, _overlayController.SelectionGlobalPhysicalRect, dpiScale, LaunchActualCapture);
        }
        else
        {
            LaunchActualCapture();
        }
    }

    public void TogglePauseResume()
    {
        if (SessionState == AppSessionStateKind.Recording)
        {
            _captureEngine.Pause();
            SessionState = AppSessionStateKind.Paused;
            _overlayController.TransitionTo(OverlayMode.Paused);
            NotifyStateChanged();
        }
        else if (SessionState == AppSessionStateKind.Paused)
        {
            _captureEngine.Resume();
            SessionState = AppSessionStateKind.Recording;
            _overlayController.TransitionTo(OverlayMode.Recording);
            NotifyStateChanged();
        }
    }

    public void StopRecording()
    {
        if (SessionState is not (AppSessionStateKind.Recording or AppSessionStateKind.Paused))
            return;

        SessionState = AppSessionStateKind.Stopping;
        NotifyStateChanged();

        _trayController?.ClosePopup();
        _clickHighlightOverlay.Stop();
        _overlayController.Close();

        _ = FinishStopRecordingAsync();
    }

    private async Task FinishStopRecordingAsync()
    {
        try
        {
            var result = await _captureEngine.StopAsync();
            if (Settings.QuickExportEnabled)
            {
                await PerformQuickExportAsync(result);
            }
            else
            {
                SessionState = AppSessionStateKind.Previewing;
                NotifyStateChanged();
                ShowPreviewWindow(result);
            }
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            SessionState = AppSessionStateKind.Idle;
            NotifyStateChanged();
            _trayController?.OpenPopup();
        }
    }

    public void CancelSession()
    {
        _countdownHud.Cancel();
        _scrollCaptureEngine.Cancel();
        _captureEngine.Abort();
        _clickHighlightOverlay.Stop();
        _overlayController.Close();
        SessionState = AppSessionStateKind.Idle;
        ElapsedSeconds = 0;
        CountdownRemaining = 0;
        ScrollCapturedHeight = 0;
        ScrollCapturedFrames = 0;
        ScrollLimitReached = false;
        NotifyStateChanged();
    }

    public void OpenSettings()
    {
        _trayController?.ClosePopup();
        if (_settingsWindow is not null && _settingsWindow.IsLoaded)
        {
            _settingsWindow.Activate();
            return;
        }

        _settingsWindow = new SettingsWindow(Settings);
        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow.Show();
        _settingsWindow.Activate();
    }

    public void CopyMediaToClipboard(string filePath)
    {
        ClipboardHelper.CopyFileToClipboard(filePath);
    }

    public async Task CopyLastExportToClipboardAsync(LastExportInfo info)
    {
        if (info.IsScreenshot && File.Exists(info.FilePath))
        {
            var ext = Path.GetExtension(info.FilePath).ToLowerInvariant();
            if (ext is ".png" or ".jpg" or ".jpeg" or ".webp")
            {
                var decoded = await Task.Run(() => SKBitmap.Decode(info.FilePath)).ConfigureAwait(false);
                if (decoded is not null)
                {
                    try
                    {
                        await ClipboardHelper.CopyScreenshotAsync(decoded, info.FilePath).ConfigureAwait(false);
                        return;
                    }
                    finally
                    {
                        decoded.Dispose();
                    }
                }
            }
        }
        ClipboardHelper.CopyFileToClipboard(info.FilePath);
    }

    public async Task RecordScreenshotExportAsync(ScreenshotExportResult result, SKBitmap previewBitmap)
    {
        if (Settings.AutoCopyToClipboard)
        {
            if (result.Format == ScreenshotFormat.Pdf)
                ClipboardHelper.CopyFileToClipboard(result.OutputPath);
            else
                await ClipboardHelper.CopyScreenshotAsync(previewBitmap, result.OutputPath);
        }

        var thumb = CreateThumbnail(previewBitmap);
        LastExport = new LastExportInfo(
            FilePath: result.OutputPath,
            FileSize: result.FileSize,
            FormatLabel: result.Format.GetDisplayLabel(),
            Timestamp: DateTime.Now,
            Thumbnail: thumb,
            IsScreenshot: true
        );
        NotifyStateChanged();
    }

    public static void RevealInExplorer(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{filePath}\"") { UseShellExecute = true });
        }
        catch { }
    }

    public void Shutdown()
    {
        CancelSession();
        _previewWindow?.Close();
        _screenshotPreviewWindow?.Close();
        _settingsWindow?.Close();
        Dispose();
        Application.Current?.Shutdown();
    }

    private void SetupCallbacks()
    {
        _overlayController.StartRecordingRequested += StartRecordingFromSelection;
        _overlayController.CaptureScreenshotRequested += () => _ = CaptureScreenshotFromSelectionAsync();
        _overlayController.StartScrollRequested += StartScrollCaptureFromSelection;
        _overlayController.FinishScrollRequested += () => _ = FinishScrollCaptureAsync();
        _overlayController.CaptureModeChanged += mode =>
        {
            ActiveSelectionMode = mode;
            NotifyStateChanged();
        };
        _overlayController.StopRecordingRequested += StopRecording;
        _overlayController.TogglePauseRequested += TogglePauseResume;
        _overlayController.CancelRequested += CancelSession;
        _overlayController.PanDuringRecording += newRect => _captureEngine.UpdateRegion(newRect);

        _scrollCaptureEngine.ProgressUpdated += (height, frames, limitReached) =>
        {
            if (SessionState != AppSessionStateKind.ScrollingCapture) return;
            ScrollCapturedHeight = height;
            ScrollCapturedFrames = frames;
            ScrollLimitReached = limitReached;
            _overlayController.UpdateScrollProgress(height, frames, limitReached);
            NotifyStateChanged();
        };
        _scrollCaptureEngine.CancelKeyPressed += () =>
        {
            if (SessionState == AppSessionStateKind.ScrollingCapture)
                CancelSession();
        };
        _scrollCaptureEngine.CaptureFailed += msg =>
        {
            if (SessionState != AppSessionStateKind.ScrollingCapture) return;
            LastError = msg;
            CancelSession();
            _trayController?.OpenPopup();
        };

        _captureEngine.DurationUpdated += secs =>
        {
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                if (SessionState != AppSessionStateKind.Recording) return;
                ElapsedSeconds = secs;
                _overlayController.UpdateElapsed(secs);
                NotifyStateChanged();
            });
        };

        _captureEngine.StreamFailed += ex =>
        {
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                LastError = ex.Message;
                CancelSession();
                _trayController?.OpenPopup();
            });
        };
    }

    private async void LaunchActualCapture()
    {
        var monitor = _overlayController.TargetMonitor;
        if (monitor is null)
        {
            LastError = "Display target tidak ditemukan untuk perekaman.";
            CancelSession();
            _trayController?.OpenPopup();
            return;
        }

        var rect = _overlayController.SelectionRect;
        var showCursor = Settings.ShowCursor;

        if (Settings.HighlightClicks)
            _clickHighlightOverlay.Start(monitor);

        _overlayController.TransitionTo(OverlayMode.Recording);
        SessionState = AppSessionStateKind.Recording;
        ElapsedSeconds = 0;
        NotifyStateChanged();

        await Task.Delay(40);
        if (SessionState != AppSessionStateKind.Recording) return;

        try
        {
            await _captureEngine.StartAsync(
                monitor: monitor,
                logicalLocalRect: rect,
                captureFps: Math.Max(30, Settings.DefaultFps),
                showCursor: showCursor
            );
        }
        catch (Exception ex)
        {
            LastError = $"Gagal memulai perekaman: {ex.Message}";
            CancelSession();
            _trayController?.OpenPopup();
        }
    }

    private void ShowScreenshotPreviewWindow(ScreenshotCaptureResult capture)
    {
        if (_screenshotPreviewWindow is not null)
        {
            try { _screenshotPreviewWindow.Close(); } catch { }
        }

        var win = new ScreenshotPreviewWindow(this, capture);
        win.Closed += (_, _) =>
        {
            _screenshotPreviewWindow = null;
            if (SessionState == AppSessionStateKind.Previewing)
            {
                SessionState = AppSessionStateKind.Idle;
                NotifyStateChanged();
            }
        };

        _screenshotPreviewWindow = win;
        win.Show();
        win.Activate();
    }

    private async Task PerformQuickScreenshotExportAsync(ScreenshotCaptureResult capture)
    {
        try
        {
            SessionState = AppSessionStateKind.QuickExporting;
            QuickExportProgress = 0.25;
            NotifyStateChanged();

            var opts = new ScreenshotExportOptions
            {
                Format = Settings.DefaultScreenshotFormat,
                Quality = Settings.DefaultScreenshotQuality,
                WebPLossless = Settings.DefaultScreenshotWebPLossless,
                ScaleMode = Settings.DefaultScreenshotScaleMode,
                CustomWidth = Settings.DefaultScreenshotCustomWidth,
                PdfPageSize = Settings.DefaultScreenshotPdfPageSize
            };

            var outputPath = Settings.MakeScreenshotOutputFilePath(opts.Format.GetFileExtension());
            var result = await ScreenshotExportEngine.ExportAsync(
                capture.Bitmap,
                opts,
                outputPath,
                capture.DpiScale
            );

            await RecordScreenshotExportAsync(result, capture.Bitmap);

            var fileName = Path.GetFileName(result.OutputPath);
            var body = Settings.AutoCopyToClipboard
                ? $"{fileName} tersimpan & disalin ke clipboard."
                : $"{fileName} tersimpan ({result.PixelWidth}×{result.PixelHeight} px).";
            if (!string.IsNullOrWhiteSpace(result.WarningMessage))
                body += $" {result.WarningMessage}";

            _trayController?.ShowNotification(
                $"Rekord — {result.Format.GetDisplayLabel()} Siap ({FormatBytes(result.FileSize)})",
                body
            );

            SessionState = AppSessionStateKind.Idle;
            NotifyStateChanged();
        }
        catch (Exception ex)
        {
            LastError = $"Quick Export Screenshot gagal: {ex.Message}";
            SessionState = AppSessionStateKind.Idle;
            NotifyStateChanged();
            _trayController?.OpenPopup();
        }
        finally
        {
            capture.Dispose();
        }
    }

    private void ShowPreviewWindow(RecordingResult recording)
    {
        if (_previewWindow is not null)
        {
            try { _previewWindow.Close(); } catch { }
        }

        var win = new PreviewExportWindow(
            recording: recording,
            settings: Settings,
            exportEngine: ExportEngine,
            onExportCompleted: (path, size, format) => RecordExportSuccess(path, size, format),
            onCopyMedia: CopyMediaToClipboard
        );

        win.Closed += (_, _) =>
        {
            try
            {
                if (File.Exists(recording.VideoPath))
                    File.Delete(recording.VideoPath);
            }
            catch { }

            _previewWindow = null;
            if (SessionState == AppSessionStateKind.Previewing)
            {
                SessionState = AppSessionStateKind.Idle;
                NotifyStateChanged();
            }
        };

        _previewWindow = win;
        win.Show();
        win.Activate();
    }

    private async Task PerformQuickExportAsync(RecordingResult recording)
    {
        try
        {
            SessionState = AppSessionStateKind.QuickExporting;
            QuickExportProgress = 0.05;
            NotifyStateChanged();

            var format = Settings.DefaultFormat;
            var options = new ExportOptions
            {
                Format = format,
                Fps = Settings.DefaultFps,
                ScaleMode = Settings.DefaultScaleMode,
                CustomWidth = Settings.DefaultCustomWidth,
                LogicalWidth = (int)Math.Round(recording.LogicalSize.Width),
                NativePixelWidth = (int)Math.Round(recording.PixelSize.Width),
                Quality = Settings.DefaultQuality,
                LoopForever = Settings.DefaultLoopForever,
                TrimRange = null,
                TotalDuration = recording.Duration
            };

            var outputPath = Settings.MakeOutputFilePath(format.GetFileExtension());
            var exportedPath = await ExportEngine.ExportAnimationAsync(
                recording.VideoPath,
                outputPath,
                options,
                progress =>
                {
                    Application.Current?.Dispatcher.BeginInvoke(() =>
                    {
                        QuickExportProgress = progress;
                        NotifyStateChanged();
                    });
                }
            );

            var fileSize = File.Exists(exportedPath) ? new FileInfo(exportedPath).Length : 0L;
            if (Settings.AutoCopyToClipboard)
                CopyMediaToClipboard(exportedPath);

            RecordExportSuccess(exportedPath, fileSize, format);

            var fileName = Path.GetFileName(exportedPath);
            var folderName = Path.GetFileName(Path.GetDirectoryName(exportedPath) ?? "");
            var body = Settings.AutoCopyToClipboard
                ? $"{fileName} tersimpan & disalin ke clipboard."
                : $"{fileName} tersimpan di {folderName}.";
            _trayController?.ShowNotification(
                $"Rekord — {format.GetDisplayName()} Siap ({FormatBytes(fileSize)})",
                body
            );

            SessionState = AppSessionStateKind.Idle;
            NotifyStateChanged();
        }
        catch (Exception ex)
        {
            LastError = $"Quick Export gagal: {ex.Message}";
            SessionState = AppSessionStateKind.Idle;
            NotifyStateChanged();
            _trayController?.OpenPopup();
        }
        finally
        {
            try
            {
                if (File.Exists(recording.VideoPath))
                    File.Delete(recording.VideoPath);
            }
            catch { }
        }
    }

    private void RecordExportSuccess(string filePath, long fileSize, ExportFormat format)
    {
        LastExport = new LastExportInfo(
            FilePath: filePath,
            FileSize: fileSize,
            FormatLabel: format.GetDisplayName(),
            Timestamp: DateTime.Now,
            Thumbnail: null,
            IsScreenshot: false
        );
        NotifyStateChanged();
    }

    private static BitmapSource? CreateThumbnail(SKBitmap source)
    {
        try
        {
            const int maxSide = 96;
            var scale = Math.Min((double)maxSide / Math.Max(1, source.Width), (double)maxSide / Math.Max(1, source.Height));
            var tw = Math.Max(1, (int)Math.Round(source.Width * Math.Min(1.0, scale)));
            var th = Math.Max(1, (int)Math.Round(source.Height * Math.Min(1.0, scale)));
            using var resized = ScreenshotExportEngine.ResizeBitmap(source, tw, th);
            return ClipboardHelper.ToWpfBitmapSource(resized);
        }
        catch
        {
            return null;
        }
    }

    private void NotifyStateChanged()
    {
        _trayController?.SyncStatus();
        StateChanged?.Invoke();
    }

    public static string FormatBytes(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB" };
        double val = Math.Max(0, bytes);
        var idx = 0;
        while (val >= 1024 && idx < units.Length - 1)
        {
            val /= 1024.0;
            idx++;
        }
        return idx == 0 ? $"{val:F0} {units[idx]}" : $"{val:F1} {units[idx]}";
    }

    public void Dispose()
    {
        _hotkeyManager?.Dispose();
        _trayController?.Dispose();
        _clickHighlightOverlay.Dispose();
        _scrollCaptureEngine.Dispose();
        _captureEngine.Dispose();
    }
}
