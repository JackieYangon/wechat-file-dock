using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using WeChatFileDock.App.Services;

namespace WeChatFileDock.App;
internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // The staged portable app also performs file replacement. This must run
        // before the desktop check, profile mutex, or any WinUI initialization.
        if (args.Contains("--apply-update")) return UpdateBootstrap.RunHelper(args);
        if (!ValidateArguments(args)) return 1;
        try
        {
            if (!UpdateBootstrap.WaitForInstallation(showDialog: !args.Contains("--smoke-test"))) return 1;
            Diagnostics.Write($"Process entered; interactive={Environment.UserInteractive}; session={System.Diagnostics.Process.GetCurrentProcess().SessionId}");
            if (!Environment.UserInteractive)
            {
                Diagnostics.Write("SKIP: WinUI requires an interactive Windows desktop. No GUI verification performed.");
                if (args.Contains("--smoke-test"))
                {
                    if (!args.Contains("--data-dir")) return 1;
                    Directory.CreateDirectory(SettingsStore.DataDirectory);
                    File.WriteAllText(Path.Combine(SettingsStore.DataDirectory, "smoke-result.json"), "{\"Status\":\"SKIP\",\"Reason\":\"No interactive Windows desktop\",\"GuiVerified\":false}");
                }
                return 2;
            }
            if (args.Contains("--smoke-test") && !args.Contains("--data-dir")) return 1;
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(SettingsStore.DataDirectory.ToUpperInvariant())))[..20];
            using var mutex = new Mutex(true, @"Local\WeChatFileDock-" + key, out var primary);
            try
            {
                using var activation = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\WeChatFileDock-Activate-" + key);
                Diagnostics.Write($"Instance gate; process={Environment.ProcessId}; owner={primary}; profile={key}");
                if (!primary)
                {
                    activation.Set();
                    Diagnostics.Write("Existing instance signaled; secondary process exits before WinUI initialization");
                    return 0;
                }
                return StartUi(activation);
            }
            finally { if (primary) mutex.ReleaseMutex(); }
        }
        catch (Exception ex) { StartupFailure.Report(ex, "Application bootstrap failed", showDialog: !args.Contains("--smoke-test")); return 1; }
    }
    private static bool ValidateArguments(string[] args)
    {
        try
        {
            var index = Array.IndexOf(args, "--data-dir");
            var smoke = args.Contains("--smoke-test");
            if (smoke && index < 0) return false;
            if (index < 0) return true;
            if (args.Count(a => a == "--data-dir") != 1 || index + 1 >= args.Length || args[index + 1].StartsWith("--") || string.IsNullOrWhiteSpace(args[index + 1])) return false;
            var directory = Path.GetFullPath(args[index + 1]);
            if (File.Exists(directory)) return false;
            // The smoke probe creates synthetic data and must never reuse a user's profile.
            if (smoke && Directory.Exists(directory) && Directory.EnumerateFileSystemEntries(directory).Any()) return false;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException) { return false; }
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int StartUi(EventWaitHandle activation)
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Diagnostics.Write("ComWrappers initialized; entering Application.Start");
        Microsoft.UI.Xaml.Application.Start(initialization =>
        {
            Diagnostics.Write("WinUI dispatcher created");
            SynchronizationContext.SetSynchronizationContext(new Microsoft.UI.Dispatching.DispatcherQueueSynchronizationContext(Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread()));
            _ = new App(activation);
            Diagnostics.Write("Application resources loaded");
        });
        Diagnostics.Write("WinUI application loop stopped");
        return Environment.ExitCode;
    }
}
