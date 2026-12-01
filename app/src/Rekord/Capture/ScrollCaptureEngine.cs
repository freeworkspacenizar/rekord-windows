using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Rekord.Native;
using Rekord.SystemServices;
using RekordCore;

namespace Rekord.Capture;

/// <summary>
/// Orchestrates manual live-stitch scrolling screenshot capture on Windows:
/// polls the selected region on a resilient background loop (~9 fps), feeds frames incrementally
/// into <see cref="ImageStitcher"/>, installs a safe low-level Esc cancel hook, surfaces errors instead
/// of swallowing them silently, and yields the stitched bitmap on Finish.
/// </summary>
public sealed class ScrollCaptureEngine : IDisposable
{
    private readonly object _lock = new();
    private ImageStitcher? _stitcher;
    private CancellationTokenSource? _cts;
    private Task? _pollTask;
    private DisplayMonitor? _monitor;
    private int _generation;

    private IntPtr _keyboardHook = IntPtr.Zero;
    private Win32Interop.LowLevelKeyboardProc? _keyboardProc;

    public event Action<int, int, bool>? ProgressUpdated;
    public event Action? CancelKeyPressed;
    public event Action<string>? CaptureFailed;

    public bool IsRunning
    {
        get { lock (_lock) return _cts is not null && !_cts.IsCancellationRequested; }
    }

    public void Start(DisplayMonitor monitor, RectD logicalLocalRect, bool includeCursor = false)
    {
        Cancel();

        var stitcher = new ImageStitcher();
        var cts = new CancellationTokenSource();
        int gen;

        lock (_lock)
        {
            _generation++;
            gen = _generation;
            _stitcher = stitcher;
            _cts = cts;
            _monitor = monitor;
        }

        // Best-effort global Esc hook; must NEVER throw or block polling start on PublishSingleFile builds
        TryInstallEscapeHook();

        // Capture initial frame immediately, then poll at ~9 fps (110 ms) for responsive smooth-scroll detection
        _pollTask = Task.Run(async () =>
        {
            var consecutiveErrors = 0;

            while (!cts.IsCancellationRequested)
            {
                try
                {
                    using var shot = ScreenshotCaptureEngine.CaptureRegion(monitor, logicalLocalRect, includeCursor);
                    consecutiveErrors = 0;

                    StitchAppendResult res;
                    lock (_lock)
                    {
                        if (_generation != gen || _stitcher is null || cts.IsCancellationRequested)
                            break;
                        res = _stitcher.AppendFrame(shot.Bitmap);
                    }

                    if (res.Accepted || res.LimitReached)
                    {
                        var h = res.TotalHeight;
                        var f = res.AcceptedFrames;
                        var lim = res.LimitReached;
                        Application.Current?.Dispatcher.BeginInvoke(() =>
                        {
                            lock (_lock)
                            {
                                if (_generation != gen) return;
                            }
                            ProgressUpdated?.Invoke(h, f, lim);
                        });
                    }

                    if (res.LimitReached)
                        break;
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    consecutiveErrors++;
                    if (consecutiveErrors >= 6)
                    {
                        var msg = ex.Message;
                        Application.Current?.Dispatcher.BeginInvoke(() =>
                        {
                            lock (_lock)
                            {
                                if (_generation != gen) return;
                            }
                            CaptureFailed?.Invoke($"Scrolling capture gagal menangkap layar: {msg}");
                        });
                        break;
                    }
                }

                try
                {
                    await Task.Delay(110, cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }, cts.Token);
    }

    public async Task<ScreenshotCaptureResult?> FinishAsync()
    {
        CancellationTokenSource? cts;
        Task? pollTask;
        ImageStitcher? stitcher;
        DisplayMonitor? monitor;

        lock (_lock)
        {
            _generation++;
            cts = _cts;
            pollTask = _pollTask;
            stitcher = _stitcher;
            monitor = _monitor;
            _cts = null;
            _pollTask = null;
            _stitcher = null;
        }

        RemoveEscapeHook();

        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }

        if (pollTask is not null)
        {
            try { await pollTask.ConfigureAwait(false); } catch { }
        }

        if (stitcher is null || monitor is null)
            return null;

        try
        {
            var stitched = await Task.Run(() => stitcher.BuildStitchedBitmap()).ConfigureAwait(false);
            if (stitched is null) return null;
            var scale = Math.Max(1.0, monitor.DpiScale);
            return new ScreenshotCaptureResult(
                stitched,
                new SizeD(stitched.Width / scale, stitched.Height / scale),
                scale,
                isWindowCapture: false
            );
        }
        finally
        {
            stitcher.Dispose();
        }
    }

    public void Cancel()
    {
        CancellationTokenSource? cts;
        ImageStitcher? stitcher;

        lock (_lock)
        {
            _generation++;
            cts = _cts;
            stitcher = _stitcher;
            _cts = null;
            _pollTask = null;
            _stitcher = null;
        }

        RemoveEscapeHook();

        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }

        stitcher?.Dispose();
    }

    private void TryInstallEscapeHook()
    {
        try
        {
            RemoveEscapeHook();
            _keyboardProc = KeyboardHookCallback;
            // GetModuleHandle(null) reliably returns the current executable HMODULE even under PublishSingleFile=true
            var hMod = Win32Interop.GetModuleHandle(null);
            _keyboardHook = Win32Interop.SetWindowsHookEx(Win32Interop.WH_KEYBOARD_LL, _keyboardProc, hMod, 0);
        }
        catch
        {
            _keyboardHook = IntPtr.Zero;
            _keyboardProc = null;
        }
    }

    private void RemoveEscapeHook()
    {
        if (_keyboardHook != IntPtr.Zero)
        {
            try { Win32Interop.UnhookWindowsHookEx(_keyboardHook); } catch { }
            _keyboardHook = IntPtr.Zero;
        }
        _keyboardProc = null;
    }

    private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && wParam.ToInt32() == Win32Interop.WM_KEYDOWN)
        {
            var info = Marshal.PtrToStructure<Win32Interop.KBDLLHOOKSTRUCT>(lParam);
            if (info.vkCode == Win32Interop.VK_ESCAPE)
            {
                Application.Current?.Dispatcher.BeginInvoke(() => CancelKeyPressed?.Invoke());
            }
        }
        return Win32Interop.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
    }

    public void Dispose() => Cancel();
}
