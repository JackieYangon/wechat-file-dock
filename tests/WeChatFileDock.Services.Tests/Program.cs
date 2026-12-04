using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using WeChatFileDock.App.Services;
using WeChatFileDock.Core;

namespace WeChatFileDock.Services.Tests;

internal static class Program
{
    private const string FixtureMarker = ".services-test-fixture";

    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        if (!OperatingSystem.IsWindows())
        {
            Console.WriteLine("SKIP Services tests require Windows file replacement/read-only semantics.");
            return 2;
        }

        // SettingsStore.DataDirectory is static. Each case starts a fresh process with an
        // explicit --data-dir before accessing any production settings or SQLite code.
        if (args.Length == 6 && args[0] == "--case" && args[2] == "--data-dir" && args[4] == "--fixture-token")
            return await RunChildAsync(args[1], args[3], args[5]);
        if (args.Length != 0) return 1;

        var temporaryRoot = Path.GetFullPath(Path.GetTempPath());
        var fixtureRoot = Path.GetFullPath(Path.Combine(temporaryRoot, "wechat-file-dock-services-tests-" + Guid.NewGuid().ToString("N")));
        var token = Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(fixtureRoot);
        try
        {
            foreach (var name in new[] { "readonly-save", "engine-start", "paused-rollback", "first-setup", "status-state",
                "invalid-settings", "locked-settings", "offline-settings", "missing-settings", "source-identity",
                "geometry-success", "geometry-rollback", "geometry-paused-rollback", "geometry-rollback-unchanged", "geometry-early-await", "paused-save", "journal-handoff", "journal-handoff-cleanup",
                "auto-setup", "auto-fallback", "auto-preserve", "auto-concurrent",
                "update-preferences", "update-preferences-corrupt", "update-preferences-locked",
                "migration-history", "migration-consolidate", "migration-rollback", "migration-startup", "migration-cleanup" })
            {
                var directory = Path.Combine(fixtureRoot, name);
                Directory.CreateDirectory(directory);
                await File.WriteAllTextAsync(Path.Combine(directory, FixtureMarker), token);
                var start = new ProcessStartInfo(Environment.ProcessPath!)
                {
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
                };
                if (Path.GetFileNameWithoutExtension(Environment.ProcessPath!).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                    start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
                foreach (var argument in new[] { "--case", name, "--data-dir", directory, "--fixture-token", token })
                    start.ArgumentList.Add(argument);
                using var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start isolated service test.");
                var output = child.StandardOutput.ReadToEndAsync();
                var error = child.StandardError.ReadToEndAsync();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                try { await child.WaitForExitAsync(timeout.Token); }
                catch (OperationCanceledException)
                {
                    child.Kill(entireProcessTree: true);
                    await child.WaitForExitAsync();
                    throw new TimeoutException("Isolated service test timed out: " + name);
                }
                Console.Write(await output);
                var errors = await error;
                if (!string.IsNullOrWhiteSpace(errors)) Console.Error.Write(errors);
                Require(child.ExitCode == 0, name + " child failed with exit " + child.ExitCode);
                Console.WriteLine("PASS " + name);
            }
            Console.WriteLine("PASS 30 isolated service scenarios; real settings files, SQLite and filesystem watchers.");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine("FAIL " + ex); return 1; }
        finally
        {
            // The parent owns this freshly-created directory. Validate its absolute path
            // before recursive removal; no configured source or user profile is cleaned.
            if (Path.GetDirectoryName(fixtureRoot) != Path.TrimEndingDirectorySeparator(temporaryRoot) ||
                !Path.GetFileName(fixtureRoot).StartsWith("wechat-file-dock-services-tests-", StringComparison.Ordinal))
                throw new InvalidOperationException("Refusing to clean an unexpected test directory.");
            Directory.Delete(fixtureRoot, recursive: true);
        }
    }

    private static async Task<int> RunChildAsync(string name, string directory, string token)
    {
        var root = Path.GetFullPath(directory);
        var marker = Path.Combine(root, FixtureMarker);
        if (!File.Exists(marker) || await File.ReadAllTextAsync(marker) != token)
            throw new InvalidOperationException("An owned isolated test directory is required.");
        Require(Path.GetFullPath(SettingsStore.DataDirectory) == root, "Production settings did not use the explicit test directory.");
        try
        {
            switch (name)
            {
                case "readonly-save": await ReadOnlySaveAsync(root); break;
                case "engine-start": await EngineStartupFailureAsync(root, paused: false); break;
                case "paused-rollback": await EngineStartupFailureAsync(root, paused: true); break;
                case "first-setup": await FirstSetupFailureAsync(root); break;
                case "status-state": await PersistentStatusAsync(root); break;
                case "invalid-settings": await InvalidSettingsAsync(root); break;
                case "locked-settings": await LockedSettingsAsync(root); break;
                case "offline-settings": await OfflineSettingsAsync(root); break;
                case "missing-settings": MissingSettings(); break;
                case "source-identity": await SourceIdentityReAddAsync(root); break;
                case "geometry-success": await SettingsGeometryRegression.RunAsync(root, token, "success"); break;
                case "geometry-rollback": await SettingsGeometryRegression.RunAsync(root, token, "rollback"); break;
                case "geometry-paused-rollback": await SettingsGeometryRegression.RunAsync(root, token, "rollback-paused"); break;
                case "geometry-rollback-unchanged": await SettingsGeometryRegression.RunAsync(root, token, "rollback-unchanged"); break;
                case "geometry-early-await": await SettingsGeometryRegression.RunAsync(root, token, "early-await"); break;
                case "paused-save": await PausedSettingsRegression.RunAsync(root); break;
                case "journal-handoff": await ReviewHandoffRegression.FailedPreviousSaveAsync(root); break;
                case "journal-handoff-cleanup": await ReviewHandoffRegression.SuccessfulRecoveryCleanupAsync(root); break;
                case "auto-setup": await AutoSetupRegression.AutomaticStartAsync(root); break;
                case "auto-fallback": await AutoSetupRegression.FailureFallbackAsync(root); break;
                case "auto-preserve": await AutoSetupRegression.PreserveChoicesAsync(root); break;
                case "auto-concurrent": await AutoSetupRegression.ManualSaveWinsAsync(root); break;
                case "update-preferences": await UpdatePreferencesRegression.DefaultsAndPersistenceAsync(root); break;
                case "update-preferences-corrupt": await UpdatePreferencesRegression.CorruptRecoveryAsync(root); break;
                case "update-preferences-locked": await UpdatePreferencesRegression.LockedFilesAsync(root); break;
                case "migration-history": await ArchiveMigrationServiceRegression.MoveHistoryAndPausedReviewsAsync(root); break;
                case "migration-consolidate": await ArchiveMigrationServiceRegression.ConsolidateExistingRootAsync(root); break;
                case "migration-rollback": await ArchiveMigrationServiceRegression.PendingRollbackAsync(root); break;
                case "migration-startup": await ArchiveMigrationServiceRegression.StartupRecoveryAsync(root); break;
                case "migration-cleanup": await ArchiveMigrationServiceRegression.CleanupRetryAsync(root); break;
                default: throw new ArgumentException("Unknown isolated test case.");
            }
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine("FAIL " + name + ": " + ex); return 1; }
        finally
        {
            // Only this process's synthetic settings file can have its attributes changed.
            if (File.Exists(SettingsStore.SettingsPath))
                File.SetAttributes(SettingsStore.SettingsPath, File.GetAttributes(SettingsStore.SettingsPath) & ~FileAttributes.ReadOnly);
        }
    }

    private static async Task SourceIdentityReAddAsync(string root)
    {
        var source = Path.Combine(root, "Candidates", "account-one", "FileStorage", "File");
        Directory.CreateDirectory(source);
        var legacyId = "account-one-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source.ToUpperInvariant())))[..8].ToLowerInvariant();
        var original = new DockSettings
        {
            SetupComplete = true, ImportExisting = true, ArchiveRoot = Path.Combine(root, "original-archive"),
            Sources = [new SourceFolder(legacyId, source, "Legacy automatic discovery fixture")]
        };
        var ignored = Path.Combine(source, "user-deleted.txt");
        var store = new ArchiveStore(Path.Combine(root, "index.sqlite"));
        await store.InitializeAsync();
        await using (var legacyEngine = new ArchiveEngine(store, original.ArchiveRoot, original.Sources,
            options: new ArchiveOptions { StabilityInterval = TimeSpan.FromMilliseconds(5), StableSamples = 1, RetryCount = 1 }))
        {
            legacyEngine.Pause();
            await legacyEngine.StartAsync();
            await File.WriteAllTextAsync(ignored, "This user-deleted source must stay ignored.");
            var record = await legacyEngine.ArchiveFileAsync(ignored, legacyId) ?? throw new InvalidOperationException("Legacy archive fixture failed.");
            await store.DeleteAsync(record.Id);
        }
        SettingsStore.Save(original);

        await using var services = new AppServices();
        await services.InitializeAsync();
        var activeEngine = services.Engine;
        var stableId = services.Settings.Sources.Single().Id;
        Require(stableId == legacyId, "Initialization discarded the existing source identity.");
        var manual = new DockSettings
        {
            SetupComplete = true, ImportExisting = true, ArchiveRoot = original.ArchiveRoot,
            Sources = [new SourceFolder(SourceIdentity.FromPath(source), source, "Manual re-add fixture")]
        };
        File.SetAttributes(SettingsStore.SettingsPath, File.GetAttributes(SettingsStore.SettingsPath) | FileAttributes.ReadOnly);
        try
        {
            await ExpectIoFailureAsync(() => services.ApplyAsync(manual));
            Require(ReferenceEquals(activeEngine, services.Engine) && services.Engine?.IsRunning == true,
                "Source identity resolution stopped the active engine when saving failed.");
            Require(await services.Engine!.ArchiveFileAsync(ignored, stableId) is null,
                "Resolving a failed settings change invalidated the running engine's ignore identity.");
            await AssertWatchingAsync(services, services.Settings, "after-identity-save-failure.txt");
        }
        finally
        {
            File.SetAttributes(SettingsStore.SettingsPath, File.GetAttributes(SettingsStore.SettingsPath) & ~FileAttributes.ReadOnly);
        }

        // Save another source so the original folder really disappears from settings,
        // then select that original path manually, with the old picker-style hash ID.
        await services.ApplyAsync(CreateSettings(root, "other"));
        manual.Sources = [new SourceFolder(SourceIdentity.FromPath(source), source + Path.DirectorySeparatorChar, "Manual re-add fixture")];
        await services.ApplyAsync(manual);
        Require(services.Settings.Sources.Single().Id == stableId && SettingsStore.Load().Sources.Single().Id == stableId,
            "Removing and re-adding the same folder changed the live or persisted identity.");
        Require(await services.Engine!.ArchiveFileAsync(ignored, stableId) is null,
            "Manual re-add resurrected a user-deleted file.");
        await AssertWatchingAsync(services, services.Settings, "after-manual-readd.txt");
        var stats = await services.Store.StatisticsAsync();
        Require(stats.Count == 2 && stats.IgnoredCount == 1,
            "Source re-add duplicated historical archives or lost the user's ignore marker.");
        Require((await services.Store.QueryAsync(new ArchiveQuery(Search: "user-deleted.txt"))).Count == 0,
            "The user-deleted file became visible again without explicit reimport.");
    }

    private static async Task ReadOnlySaveAsync(string root)
    {
        await using var services = new AppServices();
        await services.InitializeAsync();
        var original = CreateSettings(root, "original");
        await services.ApplyAsync(original);
        var originalEngine = services.Engine;
        var savedBytes = await File.ReadAllBytesAsync(SettingsStore.SettingsPath);
        var changes = 0;
        services.SettingsChanged += (_, _) => changes++;
        File.SetAttributes(SettingsStore.SettingsPath, File.GetAttributes(SettingsStore.SettingsPath) | FileAttributes.ReadOnly);
        try
        {
            await ExpectIoFailureAsync(() => services.ApplyAsync(CreateSettings(root, "rejected")));
            Require(ReferenceEquals(services.Engine, originalEngine) && originalEngine?.IsRunning == true,
                "Saving a read-only configuration stopped or replaced the original monitor.");
            Require(ReferenceEquals(services.Settings, original), "Failed saving published rejected settings in memory.");
            var afterFailure = await File.ReadAllBytesAsync(SettingsStore.SettingsPath);
            Require(savedBytes.SequenceEqual(afterFailure), "Read-only save changed persisted settings.");
            Require(changes == 0, "Failed saving announced a successful settings change.");
            Require(!Directory.EnumerateFiles(root, "settings.json.tmp-*").Any(), "Failed save left a temporary settings file.");
            await AssertWatchingAsync(services, original, "after-readonly-failure.txt");
        }
        finally
        {
            File.SetAttributes(SettingsStore.SettingsPath, File.GetAttributes(SettingsStore.SettingsPath) & ~FileAttributes.ReadOnly);
        }
    }

    private static async Task EngineStartupFailureAsync(string root, bool paused)
    {
        await using var services = new AppServices();
        await services.InitializeAsync();
        var original = CreateSettings(root, "original");
        await services.ApplyAsync(original);
        if (paused) services.TogglePause();
        var savedBytes = await File.ReadAllBytesAsync(SettingsStore.SettingsPath);
        var changes = 0;
        services.SettingsChanged += (_, _) => changes++;
        var candidate = CreateSettings(root, "candidate");
        candidate.ArchiveRoot = Path.Combine(root, "blocked-archive");
        await File.WriteAllTextAsync(candidate.ArchiveRoot, "This is a file, not a writable archive directory.");

        // Path validation accepts this ordinary file; the real engine's Directory.CreateDirectory
        // fails during startup. This is deterministic without ACL changes or mocked services.
        await ExpectIoFailureAsync(() => services.ApplyAsync(candidate));
        Require(ReferenceEquals(services.Settings, original), "Startup failure did not restore original in-memory settings.");
        var afterFailure = await File.ReadAllBytesAsync(SettingsStore.SettingsPath);
        Require(savedBytes.SequenceEqual(afterFailure), "Startup failure did not restore exact persisted settings.");
        Require(services.Engine?.IsRunning == true, "Original monitor was not restored after candidate startup failed.");
        Require(services.Engine!.IsPaused == paused, "Rollback changed the original pause state.");
        Require(changes == 0, "Failed startup announced a successful settings change.");
        Require(File.Exists(candidate.ArchiveRoot), "Rollback changed the file blocking the candidate archive.");
        if (paused) services.TogglePause();
        await AssertWatchingAsync(services, original, paused ? "after-paused-rollback.txt" : "after-startup-rollback.txt");
    }

    private static async Task FirstSetupFailureAsync(string root)
    {
        await using var services = new AppServices();
        await services.InitializeAsync();
        var original = services.Settings;
        Require(!original.SetupComplete && !File.Exists(SettingsStore.SettingsPath), "First-setup fixture was not fresh.");
        var changes = 0;
        services.SettingsChanged += (_, _) => changes++;
        var candidate = CreateSettings(root, "first");
        var validArchive = candidate.ArchiveRoot;
        candidate.ArchiveRoot = Path.Combine(root, "blocked-first-archive");
        await File.WriteAllTextAsync(candidate.ArchiveRoot, "Synthetic startup failure.");
        await ExpectIoFailureAsync(() => services.ApplyAsync(candidate));
        Require(ReferenceEquals(services.Settings, original) && !services.Settings.SetupComplete, "Failed first setup became completed in memory.");
        Require(!File.Exists(SettingsStore.SettingsPath), "Failed first setup left a committed settings file.");
        Require(services.Engine is null, "Failed first setup retained a failed engine.");
        Require(changes == 0, "Failed first setup announced success.");

        candidate.ArchiveRoot = validArchive;
        await services.ApplyAsync(candidate);
        Require(services.Settings.SetupComplete && SettingsStore.Load().SetupComplete && changes == 1,
            "A valid retry after first-setup failure did not commit normally.");
        await AssertWatchingAsync(services, candidate, "after-first-setup-retry.txt");
    }

    private static async Task PersistentStatusAsync(string root)
    {
        await using var services = new AppServices();
        await services.InitializeAsync();
        var settings = CreateSettings(root, "status");
        var offline = Path.Combine(root, "offline-source");
        settings.Sources.Add(new SourceFolder("offline", offline, "Isolated missing source"));
        var initialScanStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        services.Changed += (_, _) =>
        {
            if (services.Engine?.CurrentScanProgress.IsScanning == true) initialScanStarted.TrySetResult(true);
        };
        await services.ApplyAsync(settings);
        // Startup schedules the first scan. Observe its start before waiting for
        // completion; an idle snapshot may precede the queued scan entirely.
        await initialScanStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var wait = Stopwatch.StartNew();
        while (services.Engine!.CurrentScanProgress.IsScanning && wait.Elapsed < TimeSpan.FromSeconds(5)) await Task.Delay(10);
        Require(!services.Engine.CurrentScanProgress.IsScanning, "Initial status scan did not finish.");
        var events = new System.Collections.Concurrent.ConcurrentQueue<string>();
        services.Changed += (_, _) => events.Enqueue(services.Status);

        await services.ScanAsync();
        Require(events.Any(s => s.Contains("来源目录暂不可用")) && services.Status.Contains("1 个来源暂不可用") && services.Status.Contains("扫描部分完成"),
            "Scan completion hid an unavailable source.");
        Console.WriteLine("OFFLINE_FINAL " + services.Status);

        services.TogglePause(); events.Clear();
        await services.ScanAsync();
        Require(services.Engine.IsPaused && events.Count > 0 && events.All(s => s.Contains("已暂停归档")),
            "A scanning status event hid the current pause state.");
        Require(events.All(s => s.IndexOf("已暂停归档", StringComparison.Ordinal) == s.LastIndexOf("已暂停归档", StringComparison.Ordinal)),
            "Pause status was prefixed more than once.");
        Require(services.Status.Contains("1 个来源暂不可用"), "Paused scanning hid the unavailable source.");
        Console.WriteLine("PAUSED_FINAL " + services.Status);

        services.TogglePause();
        Require(!services.Engine.IsPaused && !services.Status.Contains("暂停") && services.Status.Contains("1 个来源暂不可用"),
            "Resuming retained a stale pause status or lost an unresolved source warning.");
        await AssertWatchingAsync(services, settings, "after-status-resume.txt");
        Require(services.Status.Contains("after-status-resume.txt") && services.Status.Contains("1 个来源暂不可用"),
            "A new archive event froze an old status or hid an unresolved source warning.");

        services.TogglePause(); Directory.CreateDirectory(offline);
        await services.ScanAsync();
        Require(services.Engine.SourceWarning.Length == 0 && !services.Status.Contains("不可用") && services.Status.Contains("已暂停归档"),
            "Healthy scanning did not clear stale source warnings while preserving pause state.");
        services.TogglePause();
        Require(!services.Status.Contains("暂停") && !services.Status.Contains("不可用") && services.Status.Contains("已恢复归档"),
            "Resuming a healthy source retained an old warning or pause message.");
        Console.WriteLine("RECOVERED_FINAL " + services.Status);
    }

    private static async Task InvalidSettingsAsync(string root)
    {
        var variants = new List<(string Name, string Json)> { ("malformed", "{"), ("null", "null") };
        foreach (var name in new[] { "invalid-category", "empty-categories", "empty-sources", "disabled-sources" })
        {
            var settings = CreateSettings(root, name);
            switch (name)
            {
                case "invalid-category": settings.Categories = [(FileCategory)999]; break;
                case "empty-categories": settings.Categories = []; break;
                case "empty-sources": settings.Sources = []; break;
                case "disabled-sources": settings.Sources = settings.Sources.Select(source => source with { Enabled = false }).ToList(); break;
            }
            variants.Add((name, System.Text.Json.JsonSerializer.Serialize(settings)));
        }
        foreach (var (name, json) in variants)
        {
            var original = System.Text.Encoding.UTF8.GetBytes(json);
            await File.WriteAllBytesAsync(SettingsStore.SettingsPath, original);
            var before = Directory.GetFiles(root, "settings.json.invalid-*").ToHashSet(StringComparer.OrdinalIgnoreCase);
            var recovered = SettingsStore.Load();
            Require(!recovered.SetupComplete && recovered.Sources.Count == 0 && recovered.Categories.Count > 0,
                name + " was accepted as a completed configuration.");
            var backup = Directory.GetFiles(root, "settings.json.invalid-*").Single(path => !before.Contains(path));
            var backupBytes = await File.ReadAllBytesAsync(backup);
            var sourceBytes = await File.ReadAllBytesAsync(SettingsStore.SettingsPath);
            Require(original.SequenceEqual(backupBytes), name + " backup changed the original bytes.");
            Require(original.SequenceEqual(sourceBytes), name + " recovery overwrote the source settings.");
        }
    }

    private static async Task LockedSettingsAsync(string root)
    {
        var settings = CreateSettings(root, "read-lock");
        SettingsStore.Save(settings);
        var original = await File.ReadAllBytesAsync(SettingsStore.SettingsPath);
        using (var locked = new FileStream(SettingsStore.SettingsPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var threw = false;
            try { SettingsStore.Load(); }
            catch (IOException) { threw = true; }
            Require(threw, "A temporarily unreadable profile returned defaults that could overwrite the valid configuration.");
        }
        var afterFailure = await File.ReadAllBytesAsync(SettingsStore.SettingsPath);
        Require(original.SequenceEqual(afterFailure), "Reading failure changed the original settings.");
        Require(!Directory.GetFiles(root, "settings.json.invalid-*").Any(), "A read lock was incorrectly treated as corrupt settings.");
        var loaded = SettingsStore.Load();
        Require(loaded.SetupComplete && loaded.ArchiveRoot == settings.ArchiveRoot, "Valid settings did not load after the lock was released.");
    }

    private static Task OfflineSettingsAsync(string root)
    {
        var settings = new DockSettings
        {
            SetupComplete = true, ArchiveRoot = Path.Combine(root, "offline-archive"),
            Sources = [new SourceFolder("offline", Path.Combine(root, "not-mounted-source"), "isolated unavailable source")],
            Categories = [FileCategory.Document, (FileCategory)999]
        };
        SettingsStore.Save(settings);
        Require(!Directory.Exists(settings.Sources[0].Path), "Offline fixture unexpectedly exists.");
        var loaded = SettingsStore.Load();
        Require(loaded.SetupComplete && loaded.Sources.Single().Enabled && loaded.Categories.SequenceEqual(new[] { FileCategory.Document }),
            "An unavailable but valid source, or one valid category among unknown values, was rejected.");
        File.WriteAllText(SettingsStore.SettingsPath, System.Text.Json.JsonSerializer.Serialize(settings), new System.Text.UTF8Encoding(true));
        Require(SettingsStore.Load().SetupComplete, "A valid UTF-8 BOM configuration was rejected.");
        Require(!Directory.GetFiles(root, "settings.json.invalid-*").Any(), "Offline settings were backed up as corrupt.");
        return Task.CompletedTask;
    }

    private static void MissingSettings()
    {
        Require(!File.Exists(SettingsStore.SettingsPath), "First-run fixture is not fresh.");
        var settings = SettingsStore.Load();
        Require(!settings.SetupComplete && settings.Sources.Count == 0 && settings.Categories.Count > 0, "First-run defaults changed.");
        Require(!File.Exists(SettingsStore.SettingsPath), "Loading first-run defaults unexpectedly persisted a configuration.");
    }

    private static DockSettings CreateSettings(string root, string name)
    {
        var source = Path.Combine(root, name + "-source");
        Directory.CreateDirectory(source);
        return new DockSettings
        {
            SetupComplete = true, ImportExisting = true,
            ArchiveRoot = Path.Combine(root, name + "-archive"),
            Sources = [new SourceFolder(name, source, "Isolated services test fixture")]
        };
    }

    private static async Task AssertWatchingAsync(AppServices services, DockSettings settings, string name)
    {
        var source = Path.Combine(settings.Sources[0].Path, name);
        var contents = "Synthetic watcher sentinel: " + name;
        await File.WriteAllTextAsync(source, contents);
        var timeout = Stopwatch.StartNew();
        while (timeout.Elapsed < TimeSpan.FromSeconds(20))
        {
            var rows = await services.Store.QueryAsync(new ArchiveQuery(Search: name));
            var archived = rows.SingleOrDefault(row => row.SourcePath == source && row.Status == "Archived");
            if (archived is not null)
            {
                Require(PathPolicy.IsWithin(archived.ArchivePath, settings.ArchiveRoot), "Restored monitor wrote to a rejected archive destination.");
                Require(await File.ReadAllTextAsync(archived.ArchivePath) == contents, "Restored monitor did not preserve file contents.");
                Require(File.Exists(source), "Monitoring removed the source fixture.");
                return;
            }
            await Task.Delay(100);
        }
        throw new TimeoutException("Real filesystem watcher did not archive the sentinel after rollback: " + name);
    }

    private static async Task ExpectIoFailureAsync(Func<Task> operation)
    {
        try { await operation(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
        throw new InvalidOperationException("The real filesystem failure was not propagated.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
