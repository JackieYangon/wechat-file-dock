using System.Runtime.InteropServices;
using WeChatFileDock.App.Native;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace WeChatFileDock.Native.Tests;

/// <summary>
/// A real hidden Win32 window exercises subclass lifetime and callback routing.
/// Session 0 has no Explorer: registration is explicitly NOT counted as a successful GUI test.
/// The tray and storage-item services are linked directly; the App build compiles WinUI-specific services.
/// </summary>
internal static class Program
{
    private static int _assertions;
    [STAThread]
    private static int Main()
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("UNSUPPORTED Native smoke tests require Windows (exit 2).");
            return 2;
        }
        nint window = 0;
        try
        {
            var shellAvailable = Native.GetShellWindow() != 0;
            Console.WriteLine($"Session={System.Diagnostics.Process.GetCurrentProcess().SessionId}; UserInteractive={Environment.UserInteractive}; ShellAvailable={shellAvailable}");
            window = Native.CreateWindowExW(0, "STATIC", "WeChat File Dock isolated native test", 0, 0, 0, 1, 1, 0, 0, 0, 0);
            Require(window != 0, "Native test window creation");
            var toggles = 0;
            var errors = new List<Exception>();
            var actions = new TrayActions(() => toggles++, () => { }, () => { }, () => { }, () => { }, () => { }, () => { });
            using (var tray = new TrayService(window, actions))
            {
                tray.Error += errors.Add;
                tray.SetPaused(true);
                Native.SendMessageW(window, 0x8000 + 93, 0, (nint)((1 << 16) | 0x400)); // NIN_SELECT.
                Native.SendMessageW(window, 0x8000 + 93, 0, (nint)((1 << 16) | 0x401)); // NIN_KEYSELECT.
                Require(toggles == 2, "Version-4 native click/keyboard callback routing");
                var leftMonitor = unchecked((nuint)((850u << 16) | (ushort)-1800));
                Require(tray.GetMenuAnchor(leftMonitor) == (-1800, 850), "Tray menu uses notification anchor on a monitor left of the primary display");
                var upperMonitor = unchecked((nuint)(((uint)(ushort)-500 << 16) | 120u));
                Require(tray.GetMenuAnchor(upperMonitor) == (120, -500), "Keyboard tray anchor preserves negative vertical coordinates");
                tray.SetPaused(false);

                if (shellAvailable)
                {
                    Require(tray.IsRegistered, "Shell accepted tray icon registration");
                    var id = new Native.IconId { Size = (uint)Marshal.SizeOf<Native.IconId>(), Window = window, Id = 1 };
                    Require(Native.Shell_NotifyIconGetRect(ref id, out _) == 0, "Shell can locate registered tray icon");
                    Console.WriteLine("NOTE Registration lookup is not a visual or user-click verification.");
                }
                else
                {
                    Require(!tray.IsRegistered, "No false registration success without Explorer");
                    Native.SendMessageW(window, Native.RegisterWindowMessageW("TaskbarCreated"), 0, 0);
                    Native.SendMessageW(window, 0x113, 0x574646, 0); // Retry timer, without touching another process.
                    Require(errors.Count == 0 && !tray.IsRegistered, "Shell-unavailable recovery retries remain nonfatal");
                    Console.WriteLine("SKIP Actual tray registration/presentation: no interactive Explorer in this session.");
                }

                tray.Dispose();
                tray.Dispose();
                Native.SendMessageW(window, 0x8000 + 93, 0, (nint)((1 << 16) | 0x400));
                Require(toggles == 2 && !tray.IsRegistered, "Idempotent disposal detaches native callback");
                Require(errors.Count == 0, "Native callbacks reported no managed errors");
                if (shellAvailable)
                {
                    var id = new Native.IconId { Size = (uint)Marshal.SizeOf<Native.IconId>(), Window = window, Id = 1 };
                    Require(Native.Shell_NotifyIconGetRect(ref id, out _) != 0, "Tray icon removed after disposal");
                }
            }
            TestStorageItemsAsync().GetAwaiter().GetResult();
            Console.WriteLine($"PASS {_assertions} assertions; Acrylic presentation and cross-process file drag remain manual checks.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("FAIL " + ex);
            return 1;
        }
        finally
        {
            if (window != 0) Native.DestroyWindow(window);
        }
    }

    private static async Task TestStorageItemsAsync()
    {
        // Only synthetic files are used. The package is inspected in-process: no clipboard write,
        // target app launch, drag simulation, or message send occurs in this test.
        var directory = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "wechat-file-dock-storage-test-" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(directory);
        var first = Path.Combine(directory, "项目计划 第一版.txt");
        var second = Path.Combine(directory, "会议记录 with spaces.txt");
        try
        {
            await File.WriteAllTextAsync(first, "Synthetic archive fixture one.");
            await File.WriteAllTextAsync(second, "Synthetic archive fixture two.");
            var package = new DataPackage();
            await FileInteractionService.PopulatePackageAsync(package, [first, second, first]);
            Require(package.RequestedOperation == DataPackageOperation.Copy, "File package requests Copy rather than Move");
            var view = package.GetView();
            Require(view.Contains(StandardDataFormats.StorageItems), "Native package exposes StorageItems format");
            var items = await view.GetStorageItemsAsync();
            Require(items.Count == 2 && items.All(item => item is StorageFile), "Duplicate paths deduplicate into two real StorageFile objects");
            var paths = items.Select(item => Path.GetFullPath(item.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Require(paths.SetEquals([first, second]), "Chinese filenames and spaces survive the native StorageItems roundtrip");
            Require(File.Exists(first) && File.Exists(second), "Preparing file transfer leaves both archive fixtures in place");
            GC.KeepAlive(package);
        }
        finally
        {
            // Delete only the two exact fixture names, then remove the now-empty directory.
            // No recursive cleanup can cross into unrelated temp data.
            File.Delete(first);
            File.Delete(second);
            Directory.Delete(directory);
        }
    }
    private static void Require(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException(name);
        _assertions++;
        Console.WriteLine("PASS " + name);
    }

    private static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        internal struct IconId { public uint Size; public nint Window; public uint Id; public Guid Guid; }
        [StructLayout(LayoutKind.Sequential)]
        internal struct Rectangle { public int Left, Top, Right, Bottom; }
        [DllImport("user32.dll")] internal static extern nint GetShellWindow();
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        internal static extern nint CreateWindowExW(uint extendedStyle, string windowClass, string title, uint style,
            int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        internal static extern nint SendMessageW(nint window, uint message, nuint wParam, nint lParam);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        internal static extern uint RegisterWindowMessageW(string name);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool DestroyWindow(nint window);
        [DllImport("shell32.dll")]
        internal static extern int Shell_NotifyIconGetRect(ref IconId identifier, out Rectangle rectangle);
    }
}




