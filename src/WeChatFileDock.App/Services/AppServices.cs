using WeChatFileDock.Core;

namespace WeChatFileDock.App.Services;

public sealed class AppServices : IAsyncDisposable
{
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private bool _disposed;
    public DockSettings Settings { get; private set; } = SettingsStore.Load();
    public ArchiveStore Store { get; } = new(Path.Combine(SettingsStore.DataDirectory, "index.sqlite"));
    public ArchiveEngine? Engine { get; private set; }
    public bool IsInitialized { get; private set; }
    public string Status { get; private set; } = "选择来源目录，开始保留文件";
    public event EventHandler? Changed;
    public event EventHandler? SettingsChanged;
    public async Task InitializeAsync()
    {
        await _lifecycle.WaitAsync();
        try
        {
            if (_disposed) return;
            await Store.InitializeAsync();
            IsInitialized = true;
            if (Settings.SetupComplete) await RestartEngineAsync();
        }
        finally { _lifecycle.Release(); }
    }
    public async Task ApplyAsync(DockSettings settings)
    {
        await _lifecycle.WaitAsync();
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var enabled = settings.Sources.Where(s => s.Enabled).ToList();
            if (enabled.Count == 0) throw new InvalidOperationException("请至少选择一个来源目录。");
            await using (var validation = new ArchiveEngine(Store, settings.ArchiveRoot, enabled, settings.Categories)) { }
            if (Engine is not null) { await Engine.DisposeAsync(); Engine = null; }
            Settings = settings;
            SettingsStore.Save(Settings);
            await RestartEngineAsync();
            SettingsChanged?.Invoke(this, EventArgs.Empty);
        }
        finally { _lifecycle.Release(); }
    }
    private async Task RestartEngineAsync()
    {
        Engine = new ArchiveEngine(Store, Settings.ArchiveRoot, Settings.Sources.Where(s => s.Enabled).ToArray(), Settings.Categories);
        Engine.StatusChanged += (_, status) => { Status = status; Changed?.Invoke(this, EventArgs.Empty); };
        Engine.ScanProgressChanged += (_, progress) => { if (progress.IsScanning) { Status = $"扫描发现 {progress.Discovered} 个文件 · {Engine?.PendingCount ?? 0} 个待处理"; Changed?.Invoke(this, EventArgs.Empty); } };
        Engine.Changed += (_, _) => Changed?.Invoke(this, EventArgs.Empty);
        await Task.Run(() => Engine.StartAsync(Settings.ImportExisting));
        Changed?.Invoke(this, EventArgs.Empty);
    }
    public void TogglePause()
    {
        if (Engine is null || _disposed) return;
        if (Engine.IsPaused) Engine.Resume(); else Engine.Pause();
        Status = Engine.IsPaused ? "已暂停归档 · 已存文件仍可使用" : "正在监控来源目录";
        Changed?.Invoke(this, EventArgs.Empty);
    }
    public async Task ScanAsync(CancellationToken cancellationToken = default)
    {
        if (Engine is null || !Engine.IsRunning) { Status = "请先在设置中选择来源目录并开始归档"; Changed?.Invoke(this, EventArgs.Empty); return; }
        await Engine.ScanAsync(cancellationToken);
    }
    public async ValueTask DisposeAsync()
    {
        // Cancellation is immediate even when an initial baseline holds the lifecycle lock.
        Engine?.CancelScan();
        await _lifecycle.WaitAsync();
        try { if (_disposed) return; _disposed = true; if (Engine is not null) await Engine.DisposeAsync(); Engine = null; }
        finally { _lifecycle.Release(); }
    }
}
