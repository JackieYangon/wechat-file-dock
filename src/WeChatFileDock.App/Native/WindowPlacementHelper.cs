using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;

namespace WeChatFileDock.App.Native;

/// <summary>Position is stored in desktop pixels; size is stored in device-independent pixels.</summary>
public sealed record WindowBounds(int X, int Y, int WidthDip, int HeightDip);

public static class WindowPlacementHelper
{
    public static void Restore(Window window, int? x, int? y, int widthDip = 360, int heightDip = 480)
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        var appWindow = window.AppWindow;
        var monitor = x.HasValue && y.HasValue
            ? DisplayArea.GetFromPoint(new PointInt32(x.Value, y.Value), DisplayAreaFallback.Nearest)
            : DisplayArea.GetFromWindowId(appWindow.Id, DisplayAreaFallback.Primary);
        var area = monitor.WorkArea;
        // Move first so GetDpiForWindow reflects the restored monitor's current scaling.
        appWindow.Move(new PointInt32(Math.Clamp(x ?? area.X + area.Width - 420, area.X, area.X + area.Width - 80),
            Math.Clamp(y ?? area.Y + 72, area.Y, area.Y + area.Height - 80)));
        var scale = Math.Max(96u, GetDpiForWindow(hwnd)) / 96.0;
        var width = Math.Clamp((int)(Math.Clamp(widthDip, 320, 1600) * scale), 1, area.Width);
        var height = Math.Clamp((int)(Math.Clamp(heightDip, 360, 1600) * scale), 1, area.Height);
        var left = Math.Clamp(x ?? area.X + area.Width - width - 20, area.X, area.X + area.Width - width);
        var top = Math.Clamp(y ?? area.Y + 72, area.Y, area.Y + area.Height - height);
        appWindow.MoveAndResize(new RectInt32(left, top, width, height));
    }

    public static WindowBounds Capture(Window window)
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        var scale = Math.Max(96u, GetDpiForWindow(hwnd)) / 96.0;
        var position = window.AppWindow.Position;
        var size = window.AppWindow.Size;
        return new WindowBounds(position.X, position.Y, (int)Math.Round(size.Width / scale), (int)Math.Round(size.Height / scale));
    }

    public static void SetAlwaysOnTop(Window window, bool value)
    {
        if (window.AppWindow.Presenter is OverlappedPresenter presenter) presenter.IsAlwaysOnTop = value;
    }

    /// <summary>Keep a live or hidden dock reachable after DPI/display topology changes.</summary>
    public static IDisposable WatchDisplayChanges(Window window) => new DisplayChangeSubscription(window);

    public static void ConstrainToVisibleWorkArea(Window window)
    {
        var app = window.AppWindow;
        if (app.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized }) return;
        var area = DisplayArea.GetFromWindowId(app.Id, DisplayAreaFallback.Nearest).WorkArea;
        var oldSize = app.Size;
        var oldPosition = app.Position;
        var width = Math.Min(oldSize.Width, area.Width);
        var height = Math.Min(oldSize.Height, area.Height);
        var x = Math.Clamp(oldPosition.X, area.X, area.X + area.Width - width);
        var y = Math.Clamp(oldPosition.Y, area.Y, area.Y + area.Height - height);
        if (x != oldPosition.X || y != oldPosition.Y || width != oldSize.Width || height != oldSize.Height)
            app.MoveAndResize(new RectInt32(x, y, width, height));
    }

    private sealed class DisplayChangeSubscription : IDisposable
    {
        private readonly Window _window;
        private readonly nint _hwnd;
        private readonly SubclassProc _callback;
        private bool _disposed;
        private const nuint Id = 0x574645;

        public DisplayChangeSubscription(Window window)
        {
            _window = window;
            _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
            _callback = HandleMessage;
            if (!SetWindowSubclass(_hwnd, _callback, Id, 0))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        }

        private nint HandleMessage(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data)
        {
            if (message == 0x82) Dispose(); // WM_NCDESTROY
            var result = DefSubclassProc(hwnd, message, wParam, lParam);
            if (message is 0x7e or 0x2e0 && !_disposed) // WM_DISPLAYCHANGE / WM_DPICHANGED
                _window.DispatcherQueue.TryEnqueue(() =>
                {
                    if (!_disposed) ConstrainToVisibleWorkArea(_window);
                });
            return result;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            RemoveWindowSubclass(_hwnd, _callback, Id);
            GC.KeepAlive(_callback);
        }

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate nint SubclassProc(nint hwnd, uint msg, nuint wParam, nint lParam, nuint id, nuint data);
        [DllImport("comctl32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowSubclass(nint hwnd, SubclassProc callback, nuint id, nuint data);
        [DllImport("comctl32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool RemoveWindowSubclass(nint hwnd, SubclassProc callback, nuint id);
        [DllImport("comctl32.dll")] private static extern nint DefSubclassProc(nint hwnd, uint msg, nuint wParam, nint lParam);
    }
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
}

