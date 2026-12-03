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
    private readonly EventWaitHandle _activation;
    private RegisteredWaitHandle? _activationWait;
    private bool _exiting;
    public App(EventWaitHandle activation)
    {
        _activation = activation;
        InitializeComponent();
        UnhandledException += (_, e) => StartupFailure.Report(e.Exception, "Unhandled UI error", showDialog: !Environment.GetCommandLineArgs().Contains("--smoke-test"));
    }
    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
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
            if (await _services.TryAutoConfigureAsync())
                _dock.Library.ShowMessage($"已自动连接 {_services.Settings.Sources.Count} 个微信附件目录，包含下级日期目录；正在后台归档。");
            if (!_services.Settings.SetupComplete) ShowSettings();
            Diagnostics.Write("Application started");
            _ = UpdateBootstrap.CleanupCompletedAsync(Environment.GetCommandLineArgs());
            StartUpdateChecks();
        }
        catch (Exception ex)
        {
            var smokeTest = Environment.GetCommandLineArgs().Contains("--smoke-test");
            StartupFailure.Report(ex, "Startup failed", showDialog: !smokeTest && _dock is null);
            if (smokeTest)
            {
                try
                {
                    Directory.CreateDirectory(SettingsStore.DataDirectory);
                    File.WriteAllText(Path.Combine(SettingsStore.DataDirectory, "smoke-error.txt"), StartupFailure.FormatException(ex));
                }
                catch (Exception logError) { Diagnostics.Write("Could not write smoke-test error file", logError); }
            }
            if (smokeTest || _dock is null) { await ExitAfterStartupFailureAsync(); return; }
            try
            {
                _dock.ShowDock();
                _dock.Library.ShowMessage("启动归档失败。已存文件不会被删除，请检查设置或诊断日志。");
                if (_services is not null) ShowSettings();
            }
            catch (Exception recoveryError)
            {
                StartupFailure.Report(recoveryError, "Startup recovery failed");
                await ExitAfterStartupFailureAsync();
            }
        }
    }
    private async Task ExitAfterStartupFailureAsync()
    {
        Environment.ExitCode = 1;
        try { await ExitAsync(); }
        catch (Exception ex) { StartupFailure.Report(ex, "Startup cleanup failed", showDialog: false); Exit(); }
    }
    private async Task SmokeTestAsync()
    {
        if (!Environment.GetCommandLineArgs().Contains("--data-dir")) throw new InvalidOperationException("Smoke testing requires an explicit isolated --data-dir.");
        if (Environment.GetCommandLineArgs().Contains("--shutdown-failure-probe"))
        {
            await Testing.ShutdownPersistenceProbe.ArmAsync(_services!);
            await ExitAsync();
            return;
        }
        if (Environment.GetCommandLineArgs().Contains("--placement-probe"))
        {
            await Testing.PlacementPersistenceProbe.RunAsync(_services!, _dock!);
            await ExitAsync();
            return;
        }
        ShowManager(); ShowSettings();
        var source = Path.Combine(SettingsStore.DataDirectory, "SmokeSource");
        Directory.CreateDirectory(source);
        var sourceFile = Path.Combine(source, "中文 smoke 文件.txt");
        await File.WriteAllTextAsync(sourceFile, "WeChat File Dock isolated startup test");
        var settings = new DockSettings
        {
            ArchiveRoot = Path.Combine(SettingsStore.DataDirectory, "SmokeArchive"),
            Sources = [new WeChatFileDock.Core.SourceFolder("smoke", source, "Isolated self-test")],
            SetupComplete = true
        };
        await _services!.ApplyAsync(settings);
        await _services.Engine!.ArchiveFileAsync(sourceFile, "smoke");
        var records = await _services.Store.QueryAsync();
        var item = records.Single(r => r.Status == "Archived");
        File.Delete(sourceFile);
        if (!File.Exists(item.ArchivePath)) throw new IOException("Archive did not survive source deletion.");
        var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
        await FileInteractionService.PopulatePackageAsync(package, [item.ArchivePath]);
        var items = await package.GetView().GetStorageItemsAsync();
        if (items.Count != 1 || items[0].Path != item.ArchivePath || package.RequestedOperation != Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy) throw new IOException("Native file package verification failed.");
        // Simulate selection arriving while a database query is in flight. This model
        // has no timer, so the check is independent of the visible list's refresh cadence.
        var refreshProbe = new ViewModels.LibraryViewModel(_services);
        var replaceChecks = 0;
        await refreshProbe.RefreshAsync(() => ++replaceChecks == 1);
        if (replaceChecks < 2 || refreshProbe.Files.Count != 0) throw new IOException("Refresh replaced rows after selection was protected.");
        await refreshProbe.RefreshAsync();
        if (refreshProbe.Files.Count != 1 || refreshProbe.Files[0].StorageFile?.Path != item.ArchivePath)
            throw new IOException("Library did not load the archived file handle.");
        for (var attempt = 0; attempt < 40 && _dock!.Library.ViewModel!.Files.Count == 0; attempt++)
        {
            await _dock.Library.RefreshAsync();
            await Task.Delay(50);
        }
        if (_dock!.Library.ViewModel!.Files.All(row => row.Id != item.Id)) throw new IOException("The window's library did not load the archived row.");

        _manager!.Close();
        _dock.HideDock();
        if (_dock.IsVisible || !_services.Engine!.IsRunning) throw new IOException("Hiding the dock stopped the archive service or left the window visible.");
        var backgroundFile = Path.Combine(source, "隐藏窗口 后的新文件.txt");
        await File.WriteAllTextAsync(backgroundFile, "Created while the dock is hidden and the manager is closed.");
        WeChatFileDock.Core.ArchiveRecord? backgroundRecord = null;
        var watcherDeadline = DateTimeOffset.UtcNow.AddSeconds(15);
        while (DateTimeOffset.UtcNow < watcherDeadline)
        {
            backgroundRecord = (await _services.Store.QueryAsync()).FirstOrDefault(row => row.SourcePath == backgroundFile && row.Status == "Archived");
            if (backgroundRecord is not null) break;
            await Task.Delay(100);
        }
        if (backgroundRecord is null || !File.Exists(backgroundRecord.ArchivePath)) throw new IOException("The hidden dock did not archive a newly created file through its watcher.");
        if (_dock.IsVisible) throw new IOException("Receiving a file unexpectedly reopened the hidden dock.");
        _dock.ShowDock();
        if (_dock.AppWindow.Presenter is not Microsoft.UI.Windowing.OverlappedPresenter presenter) throw new IOException("Unexpected window presenter.");
        presenter.Minimize();
        await Task.Delay(100);
        _dock.ShowDock();
        await Task.Delay(100);
        if (presenter.State == Microsoft.UI.Windowing.OverlappedPresenterState.Minimized) throw new IOException("Showing the dock did not restore its minimized window.");

        _dock.HideDock();
        var duplicateStart = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
        duplicateStart.ArgumentList.Add("--data-dir");
        // A trailing separator still names the same profile and must not bypass the mutex.
        duplicateStart.ArgumentList.Add(Path.TrimEndingDirectorySeparator(SettingsStore.DataDirectory) + Path.DirectorySeparatorChar);
        using (var duplicate = System.Diagnostics.Process.Start(duplicateStart) ?? throw new IOException("Could not start duplicate-instance probe."))
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
        {
            try { await duplicate.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException) { if (!duplicate.HasExited) duplicate.Kill(); await duplicate.WaitForExitAsync(); throw new IOException("Duplicate instance did not exit."); }
            if (duplicate.ExitCode != 0) throw new IOException("Duplicate-instance activation failed.");
        }
        for (var attempt = 0; attempt < 40 && !_dock.IsVisible; attempt++) await Task.Delay(50);
        if (!_dock.IsVisible) throw new IOException("Duplicate launch did not activate the original dock.");

        var appDirectory = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        var modules = process.Modules.Cast<System.Diagnostics.ProcessModule>().ToArray();
        foreach (var name in new[] { "coreclr.dll", "Microsoft.UI.Xaml.dll", "e_sqlite3.dll" })
        {
            var module = modules.FirstOrDefault(candidate => string.Equals(candidate.ModuleName, name, StringComparison.OrdinalIgnoreCase));
            if (module is null || !Path.GetFullPath(module.FileName).StartsWith(appDirectory, StringComparison.OrdinalIgnoreCase))
                throw new IOException($"The runtime module {name} was not loaded from this application directory.");
        }
        string sqliteVersion, sqliteSourceId;
        using (var nativeProbe = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:"))
        {
            nativeProbe.Open();
            using var command = nativeProbe.CreateCommand();
            command.CommandText = "SELECT sqlite_version(), sqlite_source_id()";
            using var reader = command.ExecuteReader();
            if (!reader.Read()) throw new IOException("Could not identify the packaged SQLite runtime.");
            sqliteVersion = reader.GetString(0); sqliteSourceId = reader.GetString(1);
        }
        if (sqliteVersion != "3.54.1") throw new IOException($"Unexpected packaged SQLite runtime: {sqliteVersion}.");
        var discovered = await new WeChatFileDock.Core.DiscoveryService().DiscoverAsync();
        var result = new { WinUiInitialized = true, ViewsCreated = true, ArchiveSurvivesSourceDeletion = true, StorageItemsRoundTrip = true,
            LibraryRowsLoaded = true, RefreshGuardVerified = true, HiddenWindowMonitoring = true, MinimizedWindowRestored = true,
            DuplicateInstanceActivated = true, LocalRuntimeModulesVerified = true, SQLiteVersion = sqliteVersion, SQLiteSourceId = sqliteSourceId, DiscoveredCandidateCount = discovered.Count,
            TrayRegistered = _tray!.IsRegistered, Interactive = Environment.UserInteractive, VisualOrCrossProcessDragTested = false };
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
        _updateLifetime.Cancel(); _updateTimer?.Stop();
        bool saved = false;
        try { if (_services is not null) await _services.DisposeAsync(); saved = true; }
        catch (Exception ex)
        {
            Environment.ExitCode = 1;
            var smokeTest = Environment.GetCommandLineArgs().Contains("--smoke-test");
            StartupFailure.Report(ex, "Shutdown failed", showDialog: !smokeTest,
                operationMessage: "退出时未能完整保存待处理任务。下次启动可能无法恢复部分尚未归档的变更。");
            if (smokeTest)
            {
                // A result produced before shutdown must not conceal a failed save.
                try { File.WriteAllText(Path.Combine(SettingsStore.DataDirectory, "shutdown-error.txt"), StartupFailure.FormatException(ex)); }
                catch (Exception logError) { Diagnostics.Write("Could not write shutdown error file", logError); }
            }
        }
        _activationWait?.Unregister(null); _tray?.Dispose();
        _settingsWindow?.Close(); _manager?.Close();
        if (_dock is not null) { _dock.AllowClose = true; _dock.Close(); }
        if (saved && _afterSafeShutdown is not null)
        {
            try { _afterSafeShutdown(); }
            catch (Exception ex) { Environment.ExitCode = 1; StartupFailure.Report(ex, "Update shutdown handshake failed", operationMessage: "更新已取消，原程序文件保持不变。请重新打开后重试。"); }
        }
        Exit();
    }
}
