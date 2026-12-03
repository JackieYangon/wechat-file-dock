using WeChatFileDock.Core;

namespace WeChatFileDock.App.Services;

public sealed class AppServices : IAsyncDisposable
{
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly List<ReviewHandoffState> _pendingReviewHandoffs = [];
    private readonly Dictionary<ArchiveEngine,List<ReviewHandoffState>> _acceptedReviewHandoffs = [];
    private bool _disposed;
    public DockSettings Settings { get; private set; } = SettingsStore.Load();
    public ArchiveStore Store { get; } = new(Path.Combine(SettingsStore.DataDirectory, "index.sqlite"));
    public ArchiveEngine? Engine { get; private set; }
    public bool IsInitialized { get; private set; }
    private string _status = "选择来源目录，开始保留文件";
    public string Status
    {
        get
        {
            var status = _status;
            var engine = Engine;
            var warning = engine?.SourceWarning;
            if (!string.IsNullOrEmpty(warning) && !status.Contains(warning, StringComparison.Ordinal)) status += " · " + warning;
            if (engine?.IsPaused == true && !status.StartsWith("已暂停归档", StringComparison.Ordinal) && !status.Contains("归档保持暂停", StringComparison.Ordinal))
                status = "已暂停归档 · " + status;
            return status;
        }
        private set => _status = value;
    }
    public event EventHandler? Changed;
    public event EventHandler? SettingsChanged;
    public async Task InitializeAsync()
    {
        await _lifecycle.WaitAsync();
        try
        {
            if (_disposed) return;
            await Store.InitializeAsync();
            var sources = await Store.ResolveSourcesAsync(Settings.Sources);
            var sourcesChanged = !Settings.Sources.SequenceEqual(sources);
            Settings.Sources = sources.ToList();
            IsInitialized = true;
            if (Settings.SetupComplete) await RestartEngineAsync(Settings);
            if (sourcesChanged) SettingsChanged?.Invoke(this, EventArgs.Empty);
        }
        finally { _lifecycle.Release(); }
    }
    public async Task ApplyAsync(DockSettings settings)
    {
        await _lifecycle.WaitAsync();
        try { await ApplyCoreAsync(settings); }
        finally { _lifecycle.Release(); }
    }
    public async Task<bool> TryAutoConfigureAsync(Func<Task<IReadOnlyList<SourceFolder>>>? discover = null)
    {
        await _lifecycle.WaitAsync();
        try
        {
            // Only a fresh configuration is eligible. Existing manual choices,
            // including deliberately unchecked sources, belong to the user.
            if (_disposed || !IsInitialized || Settings.SetupComplete || Settings.Sources.Count != 0) return false;
            var found = await (discover?.Invoke() ?? new DiscoveryService().DiscoverAsync());
            var sources = found.Where(source => source.Enabled).ToList();
            if (sources.Count == 0) return false;
            var current = Settings;
            var settings = new DockSettings
            {
                SetupComplete = true, Sources = sources, ArchiveRoot = current.ArchiveRoot,
                Categories = current.Categories.ToList(), ImportExisting = current.ImportExisting,
                Transparency = current.Transparency, AlwaysOnTop = current.AlwaysOnTop,
                ShowOnLaunch = current.ShowOnLaunch, RunAtLogin = current.RunAtLogin,
                X = current.X, Y = current.Y, Width = current.Width, Height = current.Height
            };
            // Reuse the settings transaction without re-entering the lifecycle
            // lock. A concurrent manual save will run after this transaction.
            await ApplyCoreAsync(settings);
            return Engine?.IsRunning == true;
        }
        catch (Exception error)
        {
            Diagnostics.Write("Automatic source configuration failed; manual setup remains available", error);
            return false;
        }
        finally { _lifecycle.Release(); }
    }
    private async Task ApplyCoreAsync(DockSettings settings)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var enabled = settings.Sources.Where(s => s.Enabled).ToList();
        if (enabled.Count == 0) throw new InvalidOperationException("请至少选择一个来源目录。");
        await using (var validation = new ArchiveEngine(Store, settings.ArchiveRoot, enabled, settings.Categories)) { }
        settings.Sources = (await Store.ResolveSourcesAsync(settings.Sources, Settings.Sources)).ToList();
        var previousSettings = Settings;
        var previousEngine = Engine;
        var previousStatus = _status;
        var wasRunning = previousEngine?.IsRunning == true;
        var wasPaused = previousEngine?.IsPaused == true;
        var placementAtSnapshot = PlacementOf(previousSettings);
        var snapshot = SettingsStore.CaptureSnapshot();

        // A read-only file, full disk or failed atomic replacement must leave the
        // currently running monitor untouched. Only switch engines after this succeeds.
        // SettingsWindow has no geometry inputs. Its candidate may already be
        // stale after the lifecycle/source-resolution awaits; the live dock wins.
        CopyPlacement(previousSettings, settings);
        SettingsStore.Save(settings);
        try
        {
            if (previousEngine is not null) await DisposeEngineAsync(previousEngine);
            Engine = null;
            await RestartEngineAsync(settings, wasPaused);

            // Window placement can be saved while startup awaits a baseline scan.
            // Merge only its live geometry, then persist and publish without an
            // await in between. Other fields still come from the new configuration.
            CopyPlacement(previousSettings, settings);
            SettingsStore.Save(settings);
            Settings = settings;
        }
        catch (Exception applyError)
        {
            var rollbackErrors = new List<Exception>();
            var failedEngine = Engine;
            Engine = null;
            // A predecessor whose Dispose failed is already stopped and its
            // failed snapshot was captured. Do not count that same task twice.
            if (failedEngine is not null && !ReferenceEquals(failedEngine, previousEngine))
            {
                try { await DisposeEngineAsync(failedEngine); }
                catch (Exception cleanupError) { rollbackErrors.Add(cleanupError); }
            }
            Settings = previousSettings;
            try
            {
                // A placement save made during the transaction is independent
                // of the failed configuration. Preserve it on the old settings.
                // With no geometry change, retain the original byte-for-byte (or
                // absent-file) rollback semantics instead of reserializing.
                if (PlacementOf(previousSettings) != placementAtSnapshot) SettingsStore.Save(previousSettings);
                else SettingsStore.RestoreSnapshot(snapshot);
            }
            catch (Exception restoreError) { rollbackErrors.Add(restoreError); }

            if (previousEngine is not null)
            {
                try
                {
                    if (wasRunning) await RestartEngineAsync(previousSettings, wasPaused);
                    else
                    {
                        // A cancelled first baseline was intentionally not monitoring.
                        Engine = CreateEngine(previousSettings);
                        var accepted = AcceptPendingReviews(Engine);
                        // This deliberately unstarted engine is now the carrier;
                        // Core saves its accepted snapshot even without Start.
                        ReleaseAcceptedReviews(accepted);
                        if (wasPaused) Engine.Pause();
                    }
                }
                catch (Exception restartError)
                {
                    rollbackErrors.Add(restartError);
                    var recoveryEngine = Engine;
                    Engine = null;
                    if (recoveryEngine is not null)
                    {
                        try { await DisposeEngineAsync(recoveryEngine); }
                        catch (Exception cleanupError) { rollbackErrors.Add(cleanupError); }
                    }
                }
            }
            Status = rollbackErrors.Count == 0
                ? wasRunning ? (wasPaused ? "新设置未能应用，原配置已恢复，归档保持暂停。" : "新设置未能应用，已恢复原配置并继续监控。") : previousStatus
                : "新设置未能应用，恢复原配置时也遇到问题，请查看诊断日志。";
            Diagnostics.Write("Applying settings failed; previous configuration recovery attempted", applyError);
            if (rollbackErrors.Count > 0)
            {
                var failure = new AggregateException("设置应用失败，原配置或监控未能完整恢复。请查看诊断日志。", new[] { applyError }.Concat(rollbackErrors));
                Diagnostics.Write("Settings rollback incomplete", failure);
                Changed?.Invoke(this, EventArgs.Empty);
                throw failure;
            }
            Changed?.Invoke(this, EventArgs.Empty);
            throw;
        }
        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }
    private static (int? X, int? Y, int Width, int Height) PlacementOf(DockSettings settings)
        => (settings.X, settings.Y, settings.Width, settings.Height);
    private static void CopyPlacement(DockSettings source, DockSettings target)
        => (target.X, target.Y, target.Width, target.Height) = PlacementOf(source);
    private ArchiveEngine CreateEngine(DockSettings settings)
    {
        var engine = new ArchiveEngine(Store, settings.ArchiveRoot, settings.Sources.Where(s => s.Enabled).ToArray(), settings.Categories);
        engine.StatusChanged += (_, status) => { if (!ReferenceEquals(Engine, engine)) return; Status = status; Changed?.Invoke(this, EventArgs.Empty); };
        engine.ScanProgressChanged += (_, progress) => { if (ReferenceEquals(Engine, engine) && progress.IsScanning) { Status = $"扫描发现 {progress.Discovered} 个文件 · {engine.PendingCount} 个待处理"; Changed?.Invoke(this, EventArgs.Empty); } };
        engine.Changed += (_, _) => { if (ReferenceEquals(Engine, engine)) Changed?.Invoke(this, EventArgs.Empty); };
        return engine;
    }
    private async Task RestartEngineAsync(DockSettings settings, bool paused = false)
    {
        var engine = CreateEngine(settings);
        Engine = engine;
        var accepted = AcceptPendingReviews(engine);
        if (paused) engine.Pause();
        await Task.Run(() => engine.StartAsync(settings.ImportExisting));
        // Acceptance alone is not a successful startup. Keep the service's
        // references until this await has returned, including partial failures.
        ReleaseAcceptedReviews(accepted);
        Changed?.Invoke(this, EventArgs.Empty);
    }
    private ReviewHandoffState[] AcceptPendingReviews(ArchiveEngine engine)
    {
        var accepted = _pendingReviewHandoffs.ToArray();
        foreach (var state in accepted)
        {
            engine.AcceptReviewHandoff(state);
            if (!_acceptedReviewHandoffs.TryGetValue(engine, out var owned))
                _acceptedReviewHandoffs.Add(engine, owned = []);
            owned.Add(state);
        }
        return accepted;
    }
    private void ReleaseAcceptedReviews(IEnumerable<ReviewHandoffState> accepted)
    {
        foreach (var state in accepted) _pendingReviewHandoffs.Remove(state);
    }
    private async Task DisposeEngineAsync(ArchiveEngine engine)
    {
        bool saved = false;
        try { await engine.DisposeAsync(); saved = true; }
        finally
        {
            var state = engine.UnpersistedReviewState;
            // Successful cleanup after a failed Start may have saved newer
            // requests too. Never let its old accepted token overwrite that
            // complete snapshot through a later service-only carrier.
            if ((saved || state is not null) && _acceptedReviewHandoffs.Remove(engine, out var accepted))
                ReleaseAcceptedReviews(accepted);
            if (state is not null && !_pendingReviewHandoffs.Contains(state)) _pendingReviewHandoffs.Add(state);
        }
    }
    public void TogglePause()
    {
        if (Engine is null || _disposed) return;
        if (Engine.IsPaused) Engine.Resume(); else Engine.Pause();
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
        try
        {
            if (_disposed) return;
            _disposed = true;
            if (Engine is not null) { await DisposeEngineAsync(Engine); Engine = null; }
            if (_pendingReviewHandoffs.Count > 0)
            {
                // Recovery startup may have failed before a replacement existed.
                // A stopped carrier performs the real save without starting work
                // or requiring the old/candidate source configuration to be valid.
                var carrier = new ArchiveEngine(Store, Path.GetDirectoryName(Store.DatabasePath)!, []);
                Engine = carrier;
                AcceptPendingReviews(carrier);
                await DisposeEngineAsync(carrier);
                Engine = null;
            }
        }
        finally { _lifecycle.Release(); }
    }
}
