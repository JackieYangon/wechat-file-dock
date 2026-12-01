using System.Security.Cryptography;
using System.Text;
using Microsoft.UI.Xaml;
using WeChatFileDock.App.Native;
using WeChatFileDock.App.Services;
using WeChatFileDock.App.Views;

namespace WeChatFileDock.App;

public partial class App : Application
{
    private AppServices? _services;
    private DockWindow? _dock;
    private ManagerWindow? _manager;
    private SettingsWindow? _settingsWindow;
    private TrayService? _tray;
    private Mutex? _instanceMutex;
    private EventWaitHandle? _activation;
    private RegisteredWaitHandle? _activationWait;
    private bool _exiting;
    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) => { Diagnostics.Write("Unhandled UI error", e.Exception); };
    }
    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(SettingsStore.DataDirectory.ToUpperInvariant())))[..20];
        _instanceMutex = new Mutex(true, @"Local\WeChatFileDock-" + key, out var first);
        _activation = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\WeChatFileDock-Activate-" + key);
        if (!first) { _activation.Set(); _activation.Dispose(); _instanceMutex.Dispose(); Exit(); return; }
        try
        {
            _services = new AppServices();
            _dock = new DockWindow(_services);
            _activationWait = ThreadPool.RegisterWaitForSingleObject(_activation, (_, _) => _dock.DispatcherQueue.TryEnqueue(() => _dock.ShowDock()), null, Timeout.Infinite, false);
            _tray = new TrayService(WinRT.Interop.WindowNative.GetWindowHandle(_dock), new TrayActions(ToggleDock, ShowManager, OpenArchive, TogglePause, () => _ = RescanAsync(), ShowSettings, () => _ = ExitAsync()));
            _tray.Error += ex => Diagnostics.Write("Tray action failed", ex);
            _services.SettingsChanged += (_, _) => _dock.DispatcherQueue.TryEnqueue(() => { _dock.ApplyAppearance(); _dock.Library.ReloadSources(); _manager?.Library.ReloadSources(); });
            _services.Changed += (_, _) => _dock.DispatcherQueue.TryEnqueue(() => _tray.SetPaused(_services.Engine?.IsPaused == true));
            if (!_services.Settings.SetupComplete || (_services.Settings.ShowOnLaunch && !Environment.GetCommandLineArgs().Contains("--background"))) _dock.ShowDock();
            await _services.InitializeAsync();
            if (Environment.GetCommandLineArgs().Contains("--smoke-test")) { await SmokeTestAsync(); return; }
            if (!_services.Settings.SetupComplete) ShowSettings();
            Diagnostics.Write("Application started");
        }
        catch (Exception ex)
        {
            Diagnostics.Write("Startup failed", ex);
            if (Environment.GetCommandLineArgs().Contains("--smoke-test")) { File.WriteAllText(Path.Combine(SettingsStore.DataDirectory, "smoke-error.txt"), ex.ToString()); Environment.ExitCode = 1; await ExitAsync(); return; }
            if (_dock is null) { Environment.ExitCode = 1; await ExitAsync(); return; }
            _dock.ShowDock();
            _dock?.Library.ShowMessage("启动归档失败。已存文件不会被删除，请检查设置或诊断日志。");
            if (_services is not null) ShowSettings();
        }
    }
    private async Task SmokeTestAsync()
    {
        if (!Environment.GetCommandLineArgs().Contains("--data-dir")) throw new InvalidOperationException("Smoke testing requires an explicit isolated --data-dir.");
        ShowManager(); ShowSettings();
        var source = Path.Combine(SettingsStore.DataDirectory, "SmokeSource");
        Directory.CreateDirectory(source);
        var sourceFile = Path.Combine(source, "中文 smoke 文件.txt");
        await File.WriteAllTextAsync(sourceFile, "WeChat File Dock isolated startup test");
        var settings = _services!.Settings;
        settings.ArchiveRoot = Path.Combine(SettingsStore.DataDirectory, "SmokeArchive");
        settings.Sources = [new WeChatFileDock.Core.SourceFolder("smoke", source, "Isolated self-test")];
        settings.SetupComplete = true;
        await _services.ApplyAsync(settings);
        await _services.Engine!.ArchiveFileAsync(sourceFile, "smoke");
        var records = await _services.Store.QueryAsync();
        var item = records.Single(r => r.Status == "Archived");
        File.Delete(sourceFile);
        if (!File.Exists(item.ArchivePath)) throw new IOException("Archive did not survive source deletion.");
        var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
        await FileInteractionService.PopulatePackageAsync(package, [item.ArchivePath]);
        var items = await package.GetView().GetStorageItemsAsync();
        if (items.Count != 1 || items[0].Path != item.ArchivePath || package.RequestedOperation != Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy) throw new IOException("Native file package verification failed.");
        var result = new { WinUiInitialized = true, ViewsCreated = true, ArchiveSurvivesSourceDeletion = true, StorageItemsRoundTrip = true, TrayRegistered = _tray!.IsRegistered, Interactive = Environment.UserInteractive, VisualOrCrossProcessDragTested = false };
        await File.WriteAllTextAsync(Path.Combine(SettingsStore.DataDirectory, "smoke-result.json"), System.Text.Json.JsonSerializer.Serialize(result, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        await ExitAsync();
    }
    public void ToggleDock() { if (_dock?.IsVisible == true) _dock.HideDock(); else _dock?.ShowDock(); }
    public void ShowManager()
    {
        if (_services is null) return;
        if (_manager is null) { _manager = new ManagerWindow(_services); _manager.Closed += (_, _) => _manager = null; }
        _manager.Activate();
    }
    public void ShowSettings()
    {
        if (_services is null) return;
        if (_settingsWindow is null) { _settingsWindow = new SettingsWindow(_services); _settingsWindow.Closed += (_, _) => _settingsWindow = null; }
        _settingsWindow.Activate();
    }
    public void PreviewTransparency(double value) => _dock?.PreviewTransparency(value);
    public void RestoreAppearance() => _dock?.ApplyAppearance();
    private void OpenArchive()
    {
        if (_services is null) return;
        try { Directory.CreateDirectory(_services.Settings.ArchiveRoot); System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_services.Settings.ArchiveRoot) { UseShellExecute = true }); }
        catch (Exception ex) { Diagnostics.Write("Open archive directory failed", ex); _dock?.Library.ShowMessage("无法打开归档目录，请检查设置。"); }
    }
    private void TogglePause() { _services?.TogglePause(); _tray?.SetPaused(_services?.Engine?.IsPaused == true); }
    private async Task RescanAsync() { try { if (_services is not null) await _services.ScanAsync(); } catch (Exception ex) { Diagnostics.Write("Scan failed", ex); } }
    private async Task ExitAsync()
    {
        if (_exiting || _dock?.Library.IsDragging == true || _manager?.Library.IsDragging == true) return;
        _exiting = true;
        try { if (_services is not null) await _services.DisposeAsync(); }
        catch (Exception ex) { Diagnostics.Write("Shutdown failed", ex); }
        _activationWait?.Unregister(null); _activation?.Dispose(); _tray?.Dispose();
        _settingsWindow?.Close(); _manager?.Close();
        if (_dock is not null) { _dock.AllowClose = true; _dock.Close(); }
        _instanceMutex?.ReleaseMutex(); _instanceMutex?.Dispose();
        Exit();
    }
}