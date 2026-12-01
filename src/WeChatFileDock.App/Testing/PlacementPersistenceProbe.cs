using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI.Windowing;
using WeChatFileDock.App.Native;
using WeChatFileDock.App.Services;
using WeChatFileDock.App.Views;
using WeChatFileDock.Core;

namespace WeChatFileDock.App.Testing;

/// <summary>
/// Isolated programmatic regression. It controls only extra DockWindows created
/// by this process, while the real application window keeps its dispatcher alive.
/// No mouse interaction, material appearance or multi-monitor behavior is tested.
/// </summary>
internal static class PlacementPersistenceProbe
{
    private const uint WmClose = 0x0010;

    public static async Task RunAsync(AppServices services, DockWindow keeper)
    {
        var args = Environment.GetCommandLineArgs();
        int dataIndex = Array.IndexOf(args, "--data-dir");
        if (!args.Contains("--smoke-test") || !args.Contains("--placement-probe") || dataIndex < 0 || dataIndex + 1 >= args.Length)
            throw new InvalidOperationException("Placement probing requires --smoke-test --placement-probe --data-dir <new directory>.");
        var root = PathPolicy.Normalize(args[dataIndex + 1]);
        if (!root.Equals(SettingsStore.DataDirectory, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Placement probe data directory differs from the isolated profile.");
        PathPolicy.RejectLinks(root);
        // Program.ValidateArguments rejects an existing populated smoke profile
        // before SettingsStore or WinUI are initialized. Refuse probe reuse too.
        var owner = Guid.NewGuid().ToString("N");
        using (var marker = new FileStream(Path.Combine(root, ".placement-probe-owner"), FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var writer = new StreamWriter(marker)) writer.Write(owner);

        nint keeperHandle = OwnHandle(keeper);
        var direct = await RunCaseAsync(services, useSystemCloseMessage: false);
        if (!IsWindow(keeperHandle)) throw new IOException("The primary application window did not survive the direct-close case.");
        var systemMessage = await RunCaseAsync(services, useSystemCloseMessage: true);
        bool keeperAlive = IsWindow(keeperHandle);
        bool pathsDiffer = direct.ClosingCount == 0 && direct.ClosedCount == 1 &&
                           systemMessage.ClosingCount == 1 && systemMessage.ClosedCount == 0;
        // Event sequences are diagnostic: future SDK versions may converge them.
        // The permanent regression checks persistence and observable window state.
        bool passed = keeperAlive && direct.PersistedLatest && !direct.WindowAliveAfter &&
                      systemMessage.PersistedLatest && systemMessage.WindowAliveAfter &&
                      !systemMessage.VisibleAfter && systemMessage.CloseCancelled;
        var result = new
        {
            Probe = "Window placement persistence",
            Status = passed ? "PASS" : "FAIL",
            WinUiInitialized = true,
            PlacementProbeWindowsCreated = true,
            DefaultSmokeExecuted = false,
            Interactive = Environment.UserInteractive,
            ProcessId = Environment.ProcessId,
            SessionId = System.Diagnostics.Process.GetCurrentProcess().SessionId,
            Owner = owner,
            PrimaryWindowPreserved = keeperAlive,
            EventPathsDiffer = pathsDiffer,
            DirectClose = direct,
            SystemCloseMessage = systemMessage,
            ProgrammaticOwnWindowsOnly = true,
            MouseOrMultiMonitorTested = false,
            VisualOrCrossProcessDragTested = false
        };
        await File.WriteAllTextAsync(Path.Combine(root, "smoke-result.json"), JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
        if (!passed) throw new IOException("Placement persistence regression failed; inspect DirectClose/SystemCloseMessage and their P0/P1 snapshots in smoke-result.json.");
    }

    private static async Task<CaseResult> RunCaseAsync(AppServices services, bool useSystemCloseMessage)
    {
        var window = new DockWindow(services);
        nint handle = OwnHandle(window);
        int closingCount = 0, closedCount = 0;
        bool closeCancelled = false;
        var events = new List<string>();
        window.AppWindow.Closing += (_, args) =>
        {
            closingCount++;
            closeCancelled = args.Cancel;
            events.Add($"AppWindow.Closing(cancel={args.Cancel})");
        };
        window.Closed += (_, _) => { closedCount++; events.Add("Window.Closed"); };
        try
        {
            window.ShowDock();
            var area = DisplayArea.GetFromWindowId(window.AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
            WindowPlacementHelper.Restore(window, area.X + 32, area.Y + 32, 400, 500);
            var p0 = await CaptureStableAsync(window);
            window.HideDock(); // Establish a real production save before the change.
            var persistedP0 = ReadPersistedBounds();
            if (persistedP0 != p0) throw new IOException("The control HideDock operation did not persist P0.");

            window.ShowDock();
            WindowPlacementHelper.Restore(window, area.X + 104, area.Y + 104, 460, 560);
            var p1 = await CaptureStableAsync(window);
            if (p1 == p0) throw new IOException("Placement probe did not obtain distinct P0/P1 bounds; no regression conclusion can be drawn.");
            var beforeClose = ReadPersistedBounds();

            if (useSystemCloseMessage)
            {
                // This is a programmatic message to our own newly created window,
                // not desktop automation and not evidence of a physical click.
                OwnHandle(window);
                SendMessageW(handle, WmClose, 0, 0);
            }
            else
            {
                window.AllowClose = true;
                window.Close();
            }
            await Task.Delay(100);
            var persistedAfter = ReadPersistedBounds();
            bool alive = IsWindow(handle);
            bool visible = alive && window.AppWindow.IsVisible;
            return new(useSystemCloseMessage ? "SendMessage(WM_CLOSE)" : "Window.Close()", p0, p1,
                persistedP0, beforeClose, persistedAfter, persistedAfter == p1,
                closingCount, closedCount, closeCancelled, alive, visible, events.ToArray());
        }
        finally
        {
            // Do not hide or save before recording the result: that would conceal
            // a missing save in Window.Close(). Only then destroy this test window.
            if (IsWindow(handle)) { window.AllowClose = true; window.Close(); }
        }
    }

    private static async Task<WindowBounds> CaptureStableAsync(DockWindow window)
    {
        WindowBounds? previous = null;
        for (int attempt = 0; attempt < 20; attempt++)
        {
            await Task.Delay(50);
            var current = WindowPlacementHelper.Capture(window);
            if (current == previous) return current;
            previous = current;
        }
        throw new IOException("Placement probe window did not reach stable bounds.");
    }

    private static WindowBounds ReadPersistedBounds()
    {
        var settings = JsonSerializer.Deserialize<DockSettings>(File.ReadAllText(SettingsStore.SettingsPath))
            ?? throw new IOException("Placement probe settings are missing.");
        if (!settings.X.HasValue || !settings.Y.HasValue) throw new IOException("Placement probe settings lack a saved position.");
        return new(settings.X.Value, settings.Y.Value, settings.Width, settings.Height);
    }

    private static nint OwnHandle(DockWindow window)
    {
        nint handle = WinRT.Interop.WindowNative.GetWindowHandle(window);
        if (handle == 0 || !IsWindow(handle) || GetWindowThreadProcessId(handle, out uint processId) == 0 || processId != Environment.ProcessId)
            throw new IOException("Placement probe refuses to control a window outside its own process.");
        return handle;
    }

    private sealed record CaseResult(string Operation, WindowBounds P0, WindowBounds P1,
        WindowBounds PersistedP0, WindowBounds PersistedBeforeClose, WindowBounds PersistedAfterClose, bool PersistedLatest,
        int ClosingCount, int ClosedCount, bool CloseCancelled, bool WindowAliveAfter, bool VisibleAfter, string[] Events);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint handle);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint handle, out uint processId);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint SendMessageW(nint handle, uint message, nuint wParam, nint lParam);
}
