using System.Runtime.InteropServices;
using System.Windows.Interop;
using Poe2MultiPricer.Core.Models;

namespace Poe2MultiPricer.App.Native;

/// <summary>
/// Registers global hotkeys using the documented Windows RegisterHotKey API.
/// Does NOT use low-level keyboard hooks or record keystrokes.
/// Uses MOD_NOREPEAT so holding a key does not trigger repeated scans.
/// </summary>
public sealed class HotkeyManager : IDisposable
{
    private const int WM_HOTKEY = 0x0312;
    private const uint MOD_NOREPEAT = 0x4000;

    public const int ScanHotkeyId = 9001;
    public const int DismissHotkeyId = 9002;

    private HwndSource? _source;
    private IntPtr _hwnd;
    private readonly HashSet<int> _registeredIds = new();

    public event EventHandler? ScanHotkeyPressed;
    public event EventHandler? DismissHotkeyPressed;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    public void Attach(IntPtr hwnd)
    {
        if (_hwnd == hwnd && _source is not null) return;
        Detach();
        _hwnd = hwnd;
        _source = HwndSource.FromHwnd(hwnd);
        _source?.AddHook(WndProc);
    }

    public (bool Success, string? ErrorMessage) Register(int id, HotkeyConfig config)
    {
        if (_hwnd == IntPtr.Zero)
            return (false, "Window handle is not initialized yet.");

        if (_registeredIds.Contains(id))
        {
            UnregisterHotKey(_hwnd, id);
            _registeredIds.Remove(id);
        }

        var mods = config.Modifiers | MOD_NOREPEAT;
        if (!RegisterHotKey(_hwnd, id, mods, config.VirtualKey))
        {
            var err = Marshal.GetLastWin32Error();
            var reason = err == 1409
                ? $"Hotkey '{config.DisplayText}' is already registered by another application."
                : $"Failed to register hotkey '{config.DisplayText}' (Win32 error {err}).";
            return (false, reason);
        }

        _registeredIds.Add(id);
        return (true, null);
    }

    public void UnregisterAll()
    {
        if (_hwnd == IntPtr.Zero) return;
        foreach (var id in _registeredIds.ToList())
        {
            UnregisterHotKey(_hwnd, id);
        }
        _registeredIds.Clear();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY)
        {
            var id = wParam.ToInt32();
            if (id == ScanHotkeyId)
            {
                ScanHotkeyPressed?.Invoke(this, EventArgs.Empty);
                handled = true;
            }
            else if (id == DismissHotkeyId)
            {
                DismissHotkeyPressed?.Invoke(this, EventArgs.Empty);
                handled = true;
            }
        }
        return IntPtr.Zero;
    }

    private void Detach()
    {
        UnregisterAll();
        if (_source is not null)
        {
            _source.RemoveHook(WndProc);
            _source = null;
        }
        _hwnd = IntPtr.Zero;
    }

    public void Dispose()
    {
        Detach();
    }
}
