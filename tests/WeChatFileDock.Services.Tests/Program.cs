using System.Diagnostics;
using System.Reflection;
using WeChatFileDock.App.Services;
using WeChatFileDock.Core;

namespace WeChatFileDock.Services.Tests;

internal static class Program
{
    private const string FixtureMarker = ".services-test-fixture";

    private static async Task<int> Main(string[] args)
    {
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
            foreach (var name in new[] { "readonly-save", "engine-start", "paused-rollback", "first-setup", "status-state" })
            {
                var directory = Path.Combine(fixtureRoot, name);
                Directory.CreateDirectory(directory);
                await File.WriteAllTextAsync(Path.Combine(directory, FixtureMarker), token);
                var start = new ProcessStartInfo(Environment.ProcessPath!)
                {
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true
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
            Console.WriteLine("PASS 5 isolated service scenarios; real settings files, SQLite and filesystem watchers.");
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
        await services.ApplyAsync(settings);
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
