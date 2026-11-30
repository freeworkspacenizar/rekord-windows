using System;
using System.Windows.Interop;
using Rekord.Native;

namespace Rekord.SystemServices;

/// <summary>
/// Registers dual system-wide Windows hotkeys (Ctrl+Shift+6 for Record, Ctrl+Shift+7 for Screenshot)
/// via Win32 RegisterHotKey on a dedicated message-only HWND without requiring admin privileges.
/// </summary>
public sealed class GlobalHotkeyManager : IDisposable
{
    public const string RecordShortcutLabel = "Ctrl+Shift+6";
    public const string ScreenshotShortcutLabel = "Ctrl+Shift+7";
    public const string ShortcutDisplayLabel = RecordShortcutLabel;

    private const int HotkeyIdRecord = 0x524B;     // 'RK'
    private const int HotkeyIdScreenshot = 0x5253; // 'RS'

    private readonly Action _onRecordTrigger;
    private readonly Action _onScreenshotTrigger;
    private HwndSource? _hwndSource;
    private bool _recordRegistered;
    private bool _screenshotRegistered;

    public GlobalHotkeyManager(Action onRecordTrigger, Action? onScreenshotTrigger = null)
    {
        _onRecordTrigger = onRecordTrigger;
        _onScreenshotTrigger = onScreenshotTrigger ?? onRecordTrigger;
    }

    public (bool RecordOk, bool ScreenshotOk) RegisterAll()
    {
        Unregister();

        var parameters = new HwndSourceParameters("RekordHotkeyMessageWindow")
        {
            Width = 0,
            Height = 0,
            PositionX = 0,
            PositionY = 0,
            WindowStyle = 0
        };

        _hwndSource = new HwndSource(parameters);
        _hwndSource.AddHook(WndProc);

        const uint mods = Win32Interop.MOD_CONTROL | Win32Interop.MOD_SHIFT | Win32Interop.MOD_NOREPEAT;
        _recordRegistered = Win32Interop.RegisterHotKey(_hwndSource.Handle, HotkeyIdRecord, mods, Win32Interop.VK_6);
        _screenshotRegistered = Win32Interop.RegisterHotKey(_hwndSource.Handle, HotkeyIdScreenshot, mods, Win32Interop.VK_7);
        return (_recordRegistered, _screenshotRegistered);
    }

    public bool Register() => RegisterAll().RecordOk;

    public void Unregister()
    {
        if (_hwndSource is not null)
        {
            if (_recordRegistered)
            {
                Win32Interop.UnregisterHotKey(_hwndSource.Handle, HotkeyIdRecord);
                _recordRegistered = false;
            }
            if (_screenshotRegistered)
            {
                Win32Interop.UnregisterHotKey(_hwndSource.Handle, HotkeyIdScreenshot);
                _screenshotRegistered = false;
            }
            _hwndSource.RemoveHook(WndProc);
            _hwndSource.Dispose();
            _hwndSource = null;
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Win32Interop.WM_HOTKEY)
        {
            var id = wParam.ToInt32();
            if (id == HotkeyIdRecord)
            {
                handled = true;
                _onRecordTrigger();
            }
            else if (id == HotkeyIdScreenshot)
            {
                handled = true;
                _onScreenshotTrigger();
            }
        }
        return IntPtr.Zero;
    }

    public void Dispose() => Unregister();
}
