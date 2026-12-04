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
    public bool IsMigrating { get; private set; }
    public ArchiveMigrationProgress? MigrationProgress { get; private set; }
    public string ArchiveMigrationSummary { get; private set; } = "";
    private string _migrationWarning = "";
    private string _status = "选择来源目录，开始保留文件";
    public string Status
    {
        get
        {
            var status = _status;
            if (IsMigrating) return status;
            var engine = Engine;
            var warning = engine?.SourceWarning;
            if (!string.IsNullOrEmpty(warning) && !status.Contains(warning, StringComparison.Ordinal)) status += " · " + warning;
            if (engine?.IsPaused == true && !status.StartsWith("已暂停归档", StringComparison.Ordinal) && !status.Contains("归档保持暂停", StringComparison.Ordinal))
                status = "已暂停归档 · " + status;
            if (_migrationWarning.Length > 0 && !status.Contains(_migrationWarning, StringComparison.Ordinal)) status += " · " + _migrationWarning;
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
            var recovery = await Task.Run(() => new ArchiveMigrationService(Store).RecoverAsync(Settings.ArchiveRoot,
                Settings.Sources, persistArchiveRoot: PersistRecoveredArchiveRootAsync));
            _migrationWarning = CleanupWarning(recovery.CleanupPendingFiles);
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
        var migrationService = new ArchiveMigrationService(Store);
        var needsMigration = !SameDirectory(previousSettings.ArchiveRoot, settings.ArchiveRoot) ||
            await migrationService.NeedsMigrationAsync(settings.ArchiveRoot);
        ArchiveMigrationSummary = "";
        ArchiveMigrationTransaction? migration = null;
        bool migrationRolledBack = true;
        bool retainMigrationForRecovery = false;

        // A read-only file, full disk or failed atomic replacement must leave the
        // currently running monitor untouched. Only switch engines after this succeeds.
        // SettingsWindow has no geometry inputs. Its candidate may already be
        // stale after the lifecycle/source-resolution awaits; the live dock wins.
        CopyPlacement(previousSettings, settings);
        // Preflight the settings destination without publishing a new root before
        // a migration journal exists. A read-only file leaves the old engine intact.
        SettingsStore.Save(needsMigration ? previousSettings : settings);
        try
        {
            if (needsMigration)
            {
                IsMigrating = true;
                Status = "正在准备迁移已有归档，监控会暂时停止。";
                Changed?.Invoke(this, EventArgs.Empty);
            }
            if (previousEngine is not null) await DisposeEngineAsync(previousEngine);
            Engine = null;
            if (needsMigration)
            {
                var sources = previousSettings.Sources.Concat(settings.Sources)
                    .DistinctBy(source => PathPolicy.Normalize(source.Path), StringComparer.OrdinalIgnoreCase).ToArray();
                migration = await Task.Run(() => migrationService.PrepareAsync(previousSettings.ArchiveRoot,
                    settings.ArchiveRoot, sources, new MigrationProgressReporter(this)));
                CopyPlacement(previousSettings, settings);
                SettingsStore.Save(settings);
            }
            // A new worker must not add records while the migration can still be
            // rolled back. Core defers pending-file recovery until the decision.
            await RestartEngineAsync(settings, needsMigration || wasPaused);

            // Window placement can be saved while startup awaits a baseline scan.
            // Merge only its live geometry, then persist and publish without an
            // await in between. Other fields still come from the new configuration.
            CopyPlacement(previousSettings, settings);
            SettingsStore.Save(settings);
            Settings = settings;
            if (migration is not null)
            {
                // Publish before this await so independent placement saves write
                // the candidate root. A failed pre-commit operation still rolls back.
                var result = await Task.Run(() => migration.CommitAsync());
                _migrationWarning = CleanupWarning(result.CleanupPendingFiles);
                ArchiveMigrationSummary = $"已将 {result.MigratedFiles} 个已有归档统一到所选位置。" +
                    (result.MissingFiles > 0 ? $" {result.MissingFiles} 个副本原本已缺失，已保留记录。" : "") +
                    (_migrationWarning.Length > 0 ? " " + _migrationWarning : "");
                bool recovered = true;
                try { if (Engine is not null) await Engine.RecoverAsync(); }
                catch (Exception recoveryError)
                {
                    recovered = false;
                    Diagnostics.Write("Archive migration committed; pending files will recover on restart", recoveryError);
                    _migrationWarning = "待处理副本恢复尚未完成，已保持暂停；请重新打开程序完成恢复。";
                    ArchiveMigrationSummary += " " + _migrationWarning;
                }
                if (recovered && !wasPaused) Engine?.Resume();
                Status = ArchiveMigrationSummary + (Engine?.IsPaused == true ? " 归档保持暂停。" : " 已恢复后台归档。");
            }
        }
        catch (Exception applyError)
        {
            if (migration?.IsCommitted == true)
            {
                // Old copies may already have been cleaned. Never reverse a
                // durable commit because an observer or resume notification failed.
                Settings = settings;
                Diagnostics.Write("Archive migration committed; post-commit notification failed", applyError);
                throw new InvalidOperationException("归档已迁移到新位置，但恢复监控时遇到问题。请重新打开程序。", applyError);
            }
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
            if (ReferenceEquals(Settings, settings)) CopyPlacement(settings, previousSettings);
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
            catch (Exception restoreError)
            {
                rollbackErrors.Add(restoreError);
                if (needsMigration)
                {
                    migrationRolledBack = false;
                    retainMigrationForRecovery = true;
                }
            }
            // Persist the old root before clearing its recovery decision. If the
            // settings write fails, the journal must remain authoritative at restart.
            if (migrationRolledBack && migration is not null)
            {
                try { await Task.Run(() => migration.RollbackAsync()); }
                catch (Exception migrationError)
                {
                    migrationRolledBack = false;
                    retainMigrationForRecovery = true;
                    rollbackErrors.Add(migrationError);
                }
            }
            else if (migrationRolledBack && needsMigration)
            {
                // Prepare can fail before returning a transaction. Verify its
                // journal has recovered before an old engine may touch partials.
                try
                {
                    var expectedRoot = previousSettings.ArchiveRoot;
                    var recovery = await Task.Run(() => migrationService.RecoverAsync(expectedRoot, previousSettings.Sources,
                        persistArchiveRoot: PersistRecoveredArchiveRootAsync));
                    if (!SameDirectory(recovery.ArchiveRoot, expectedRoot))
                        throw new InvalidOperationException("归档迁移恢复位置与原配置不一致，请重新启动以完成恢复。");
                }
                catch (Exception migrationError) { migrationRolledBack = false; rollbackErrors.Add(migrationError); }
            }

            if (previousEngine is not null && migrationRolledBack)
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
        finally
        {
            IsMigrating = false;
            MigrationProgress = null;
            if (migration is not null && !retainMigrationForRecovery)
            {
                try { await migration.DisposeAsync(); }
                catch (Exception cleanupError) { Diagnostics.Write("Archive migration recovery remains pending", cleanupError); }
            }
        }
        SettingsChanged?.Invoke(this, EventArgs.Empty);
        if (needsMigration) Changed?.Invoke(this, EventArgs.Empty);
    }
    private static bool SameDirectory(string first, string second)
        => PathPolicy.Normalize(first).Equals(PathPolicy.Normalize(second), StringComparison.OrdinalIgnoreCase);
    private Task PersistRecoveredArchiveRootAsync(string archiveRoot)
    {
        if (SameDirectory(Settings.ArchiveRoot, archiveRoot)) return Task.CompletedTask;
        var previousRoot = Settings.ArchiveRoot;
        Settings.ArchiveRoot = archiveRoot;
        try { SettingsStore.Save(Settings); }
        catch { Settings.ArchiveRoot = previousRoot; throw; }
        return Task.CompletedTask;
    }
    private static string CleanupWarning(int count)
        => count > 0 ? $"{count} 个旧副本暂未清理，已保留并将在下次启动时重试。" : "";
    private sealed class MigrationProgressReporter(AppServices services) : IProgress<ArchiveMigrationProgress>
    {
        public void Report(ArchiveMigrationProgress progress) => services.ReportMigrationProgress(progress);
    }
    private void ReportMigrationProgress(ArchiveMigrationProgress progress)
    {
        if (!IsMigrating) return;
        MigrationProgress = progress;
        Status = progress.TotalFiles > 0
            ? $"正在迁移归档 · {progress.Stage} · {progress.CompletedFiles}/{progress.TotalFiles} 个文件"
            : "正在迁移归档 · " + progress.Stage;
        Changed?.Invoke(this, EventArgs.Empty);
    }
    private static (int? X, int? Y, int Width, int Height) PlacementOf(DockSettings settings)
        => (settings.X, settings.Y, settings.Width, settings.Height);
    private static void CopyPlacement(DockSettings source, DockSettings target)
        => (target.X, target.Y, target.Width, target.Height) = PlacementOf(source);
    private ArchiveEngine CreateEngine(DockSettings settings)
    {
        var engine = new ArchiveEngine(Store, settings.ArchiveRoot, settings.Sources.Where(s => s.Enabled).ToArray(), settings.Categories);
        engine.StatusChanged += (_, status) => { if (!ReferenceEquals(Engine, engine)) return; if (!IsMigrating) Status = status; Changed?.Invoke(this, EventArgs.Empty); };
        engine.ScanProgressChanged += (_, progress) => { if (ReferenceEquals(Engine, engine) && progress.IsScanning) { if (!IsMigrating) Status = $"扫描发现 {progress.Discovered} 个文件 · {engine.PendingCount} 个待处理"; Changed?.Invoke(this, EventArgs.Empty); } };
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
        if (Engine is null || _disposed || IsMigrating) return;
        if (Engine.IsPaused) Engine.Resume(); else Engine.Pause();
    }
    public async Task DeleteArchivesAsync(IEnumerable<long> recordIds)
    {
        var ids = recordIds.Distinct().ToArray();
        if (!await _lifecycle.WaitAsync(0))
            throw new InvalidOperationException("正在保存设置或迁移归档，请完成后再删除副本。");
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            foreach (var id in ids) await Store.DeleteAsync(id);
            Changed?.Invoke(this, EventArgs.Empty);
        }
        finally { _lifecycle.Release(); }
    }
    public async Task ReimportIgnoredAsync()
    {
        if (!await _lifecycle.WaitAsync(0))
            throw new InvalidOperationException("正在保存设置或迁移归档，请完成后再重新导入文件。");
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            await Store.ReimportIgnoredAsync();
            Changed?.Invoke(this, EventArgs.Empty);
        }
        finally { _lifecycle.Release(); }
    }
    public async Task ScanAsync(CancellationToken cancellationToken = default)
    {
        if (IsMigrating) { Changed?.Invoke(this, EventArgs.Empty); return; }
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
