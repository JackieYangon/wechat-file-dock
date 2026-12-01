using System.ComponentModel;
using System.Runtime.InteropServices;

namespace WeChatFileDock.App.Native;

public sealed record TrayActions(Action ToggleDock, Action Manage, Action OpenArchive,
    Action TogglePause, Action Rescan, Action Settings, Action Exit);

/// <summary>Owns the tray icon and subclass callback for a persistent, hideable UI-thread window.</summary>
public sealed class TrayService : IDisposable
{
    private const uint CallbackMessage = 0x8000 + 93;
    private const nuint SubclassId = 0x574644;
    private const nuint RetryTimerId = 0x574646;
    private readonly nint _hwnd;
    private readonly TrayActions _actions;
    private readonly SubclassProc _callback;
    private readonly uint _taskbarCreated;
    private readonly nint _icon;
    private NotifyIconData _data;
    private bool _paused;
    private bool _disposed;
    public event Action<Exception>? Error;
    public bool IsRegistered { get; private set; }

    public TrayService(nint hwnd, TrayActions actions)
    {
        _hwnd = hwnd;
        _actions = actions;
        _callback = WindowProcedure;
        _taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
        _icon = CreateDockIcon();
        _data = new NotifyIconData
        {
            Size = (uint)Marshal.SizeOf<NotifyIconData>(), Window = hwnd, Id = 1,
            Flags = 1 | 2 | 4 | 0x80, Callback = CallbackMessage, Icon = _icon,
            Tip = "微信文件坞 · 收到的文件，留在手边。", Info = "", InfoTitle = ""
        };
        if (!SetWindowSubclass(hwnd, _callback, SubclassId, 0))
        {
            DestroyIcon(_icon);
            throw new Win32Exception(Marshal.GetLastWin32Error(), "无法建立托盘消息回调。");
        }
        // Explorer can be restarting at launch. Keep the callback alive and retry without
        // stopping the archive service or leaking the HICON/subclass.
        if (!AddIcon()) SetTimer(_hwnd, RetryTimerId, 5000, 0);
    }

    private bool AddIcon()
    {
        IsRegistered = Shell_NotifyIconW(0, ref _data);
        if (!IsRegistered) return false;
        _data.Version = 4;
        Shell_NotifyIconW(4, ref _data);
        KillTimer(_hwnd, RetryTimerId);
        return true;
    }

    public void SetPaused(bool value)
    {
        _paused = value;
        if (_disposed) return;
        _data.Tip = value ? "微信文件坞 · 已暂停归档" : "微信文件坞 · 正在监控文件";
        Shell_NotifyIconW(1, ref _data);
    }

    private nint WindowProcedure(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data)
    {
        try
        {
            if (message == _taskbarCreated && !_disposed)
            {
                if (!AddIcon()) SetTimer(_hwnd, RetryTimerId, 5000, 0);
            }
            else if (message == 0x113 && wParam == RetryTimerId && !_disposed)
            {
                AddIcon();
                return 0;
            }
            else if (message == CallbackMessage && !_disposed)
            {
                var notification = (uint)((long)lParam & 0xffff);
                if (notification is 0x400 or 0x401) _actions.ToggleDock(); // NIN_SELECT / NIN_KEYSELECT (version 4).
                else if (notification == 0x7b) ShowMenu(wParam); // WM_CONTEXTMENU.
                return 0;
            }
            else if (message == 0x82) Dispose(); // WM_NCDESTROY.
        }
        catch (Exception ex)
        {
            // Never allow managed exceptions to escape a native window callback.
            try { Error?.Invoke(ex); } catch { }
        }
        return DefSubclassProc(hwnd, message, wParam, lParam);
    }

    internal (int X, int Y) GetMenuAnchor(nuint packedPosition)
    {
        // Version-4 notifications carry the icon/click anchor, including keyboard
        // activation. Signed words also preserve coordinates on secondary monitors.
        // https://learn.microsoft.com/windows/win32/api/shellapi/ns-shellapi-notifyicondataw
        var x = unchecked((short)(packedPosition & 0xffff));
        var y = unchecked((short)((packedPosition >> 16) & 0xffff));
        if (x != -1 || y != -1) return (x, y);
        var identifier = new NotifyIconIdentifier { Size = (uint)Marshal.SizeOf<NotifyIconIdentifier>(), Window = _hwnd, Id = _data.Id };
        if (Shell_NotifyIconGetRect(ref identifier, out var bounds) == 0) return (bounds.Left, bounds.Bottom);
        GetCursorPos(out var cursor);
        return (cursor.X, cursor.Y);
    }

    private void ShowMenu(nuint packedPosition)
    {
        var menu = CreatePopupMenu();
        if (menu == 0) return;
        try
        {
            AppendMenuW(menu, 0, 1, "显示 / 隐藏悬浮窗");
            AppendMenuW(menu, 0, 2, "文件管理");
            AppendMenuW(menu, 0, 3, "打开归档目录");
            AppendMenuW(menu, 0x800, 0, null);
            AppendMenuW(menu, 0, 4, _paused ? "恢复归档" : "暂停归档");
            AppendMenuW(menu, 0, 5, "重新扫描");
            AppendMenuW(menu, 0, 6, "设置");
            AppendMenuW(menu, 0x800, 0, null);
            AppendMenuW(menu, 0, 7, "退出微信文件坞");
            var point = GetMenuAnchor(packedPosition);
            SetForegroundWindow(_hwnd);
            var selected = TrackPopupMenuEx(menu, 0x102, point.X, point.Y, _hwnd, 0);
            PostMessageW(_hwnd, 0, 0, 0);
            Action? action = selected switch
            {
                1 => _actions.ToggleDock, 2 => _actions.Manage, 3 => _actions.OpenArchive,
                4 => _actions.TogglePause, 5 => _actions.Rescan, 6 => _actions.Settings,
                7 => _actions.Exit, _ => null
            };
            action?.Invoke();
            if (!_disposed) Shell_NotifyIconW(3, ref _data);
        }
        finally { DestroyMenu(menu); }
    }

    private static nint CreateDockIcon()
    {
        // Original monochrome 32px file-and-dock glyph: transparent exterior, outlined white paper.
        var andMask = Enumerable.Repeat((byte)255, 128).ToArray();
        var xorMask = new byte[128];
        for (var y = 0; y < 32; y++)
        for (var x = 0; x < 32; x++)
        {
            var paper = x >= 8 && x <= 23 && y >= 4 && y <= 23;
            var dock = x >= 3 && x <= 28 && y >= 20 && y <= 28;
            if (!paper && !dock) continue;
            var white = paper && x >= 10 && x <= 21 && y >= 6 && y <= 21;
            white |= dock && x >= 5 && x <= 26 && y >= 22 && y <= 26;
            // Small neutral horizontal page lines.
            if (y is 11 or 15 && x >= 13 && x <= 19) white = false;
            var index = y * 4 + x / 8;
            var bit = (byte)(0x80 >> (x % 8));
            andMask[index] &= (byte)~bit;
            if (white) xorMask[index] |= bit;
        }
        var icon = CreateIcon(0, 32, 32, 1, 1, andMask, xorMask);
        if (icon == 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "无法创建托盘图标。");
        return icon;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        KillTimer(_hwnd, RetryTimerId);
        Shell_NotifyIconW(2, ref _data);
        IsRegistered = false;
        RemoveWindowSubclass(_hwnd, _callback, SubclassId);
        DestroyIcon(_icon);
        GC.KeepAlive(_callback);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint Size;
        public nint Window;
        public uint Id, Flags, Callback;
        public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle;
        public uint InfoFlags;
        public Guid Guid;
        public nint BalloonIcon;
    }
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct Rectangle { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct NotifyIconIdentifier { public uint Size; public nint Window; public uint Id; public Guid Guid; }
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint SubclassProc(nint hwnd, uint msg, nuint wParam, nint lParam, nuint subclassId, nuint data);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(uint message, ref NotifyIconData data);
    [DllImport("shell32.dll")] private static extern int Shell_NotifyIconGetRect(ref NotifyIconIdentifier identifier, out Rectangle rectangle);
    [DllImport("comctl32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(nint hwnd, SubclassProc callback, nuint id, nuint data);
    [DllImport("comctl32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(nint hwnd, SubclassProc callback, nuint id);
    [DllImport("comctl32.dll")] private static extern nint DefSubclassProc(nint hwnd, uint msg, nuint wParam, nint lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessageW(string message);
    [DllImport("user32.dll")] private static extern nuint SetTimer(nint hwnd, nuint id, uint milliseconds, nint callback);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool KillTimer(nint hwnd, nuint id);
    [DllImport("user32.dll")] private static extern nint CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenuW(nint menu, uint flags, nuint id, string? text);
    [DllImport("user32.dll")] private static extern uint TrackPopupMenuEx(nint menu, uint flags, int x, int y, nint hwnd, nint parameters);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DestroyMenu(nint menu);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool PostMessageW(nint hwnd, uint msg, nuint wParam, nint lParam);
    [DllImport("user32.dll", SetLastError = true)] private static extern nint CreateIcon(nint instance, int width, int height, byte planes, byte bitsPixel, byte[] andBits, byte[] xorBits);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DestroyIcon(nint icon);
}

