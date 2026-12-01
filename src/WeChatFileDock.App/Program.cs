using System.Runtime.CompilerServices;
using WeChatFileDock.App.Services;

namespace WeChatFileDock.App;
internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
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
            return StartUi();
        }
        catch (Exception ex) { Diagnostics.Write("Application bootstrap failed", ex); return 1; }
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int StartUi()
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Diagnostics.Write("ComWrappers initialized; entering Application.Start");
        Microsoft.UI.Xaml.Application.Start(initialization =>
        {
            Diagnostics.Write("WinUI dispatcher created");
            SynchronizationContext.SetSynchronizationContext(new Microsoft.UI.Dispatching.DispatcherQueueSynchronizationContext(Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread()));
            _ = new App();
            Diagnostics.Write("Application resources loaded");
        });
        return Environment.ExitCode;
    }
}