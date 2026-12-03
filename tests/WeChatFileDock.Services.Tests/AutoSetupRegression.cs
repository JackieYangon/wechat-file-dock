using System.Diagnostics;
using WeChatFileDock.App.Services;
using WeChatFileDock.Core;

namespace WeChatFileDock.Services.Tests;

internal static class AutoSetupRegression
{
    public static async Task AutomaticStartAsync(string root)
    {
        await using var services = new AppServices();
        await services.InitializeAsync();
        var sources = new[] { "file", "video", "attach" }.Select(name => Source(root, name)).ToArray();
        var paths = new List<string>();
        foreach (var source in sources)
        {
            var path = Path.Combine(source.Path, "2026-12", "nested", "sample.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, "Synthetic automatic setup sample: " + source.Id);
            paths.Add(path);
        }
        var hidden = Source(root, "unchecked") with { Enabled = false };
        Require(await services.TryAutoConfigureAsync(() => Task.FromResult<IReadOnlyList<SourceFolder>>([.. sources, hidden])),
            "Fresh source discovery did not automatically start archiving.");
        Require(services.Settings.SetupComplete && services.Engine?.IsRunning == true &&
            services.Settings.Sources.Count == 3 && SettingsStore.Load().Sources.Count == 3,
            "Automatic setup did not persist only the enabled discovered roots.");
        await WaitAsync(async () => (await services.Store.QueryAsync()).Count == 3, 25);
        foreach (var path in paths)
        {
            var row = (await services.Store.QueryAsync()).Single(record => record.SourcePath == path);
            Require(await ArchiveEngine.HashAsync(path) == await ArchiveEngine.HashAsync(row.ArchivePath),
                "Nested attachment copy differs from its source.");
        }
        var later = Path.Combine(sources[0].Path, "2027-01", "new-month.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(later)!);
        await File.WriteAllTextAsync(later, "New month folders are included without reconfiguration.");
        await WaitAsync(async () => (await services.Store.QueryAsync()).Any(record => record.SourcePath == later), 15);
        var bytes = await File.ReadAllBytesAsync(SettingsStore.SettingsPath);
        Require(!await services.TryAutoConfigureAsync(() => throw new Exception("Completed setup must not rediscover.")),
            "Completed configuration was replaced by automatic setup.");
        var unchanged = await File.ReadAllBytesAsync(SettingsStore.SettingsPath);
        Require(bytes.SequenceEqual(unchanged), "Repeated setup rewrote an existing configuration.");
        Console.WriteLine("AUTO_SETUP enabled=3 nestedCopies=3 newMonthEvent=True existingSettingsUntouched=True");
    }

    public static async Task FailureFallbackAsync(string root)
    {
        await using var services = new AppServices();
        await services.InitializeAsync();
        var original = services.Settings;
        Require(!await services.TryAutoConfigureAsync(() => Task.FromResult<IReadOnlyList<SourceFolder>>([])), "Empty discovery reported success.");
        Require(!await services.TryAutoConfigureAsync(() => throw new IOException("Owned discovery read failure")), "Discovery failure escaped its fallback.");
        Require(ReferenceEquals(original, services.Settings) && !services.Settings.SetupComplete && services.Engine is null &&
            !File.Exists(SettingsStore.SettingsPath), "Detection failure changed first-run settings or started a monitor.");

        var source = Source(root, "file");
        var blocker = Path.Combine(root, "archive-is-file");
        await File.WriteAllTextAsync(blocker, "Owned archive blocker.");
        original.ArchiveRoot = blocker;
        Require(!await services.TryAutoConfigureAsync(() => Task.FromResult<IReadOnlyList<SourceFolder>>([source])),
            "Archive startup failure was reported as automatic success.");
        Require(!services.Settings.SetupComplete && services.Engine is null && !File.Exists(SettingsStore.SettingsPath),
            "Failed automatic startup did not restore the fresh configuration.");

        original.ArchiveRoot = Path.Combine(root, "safe-archive");
        SettingsStore.Save(original);
        var bytes = await File.ReadAllBytesAsync(SettingsStore.SettingsPath);
        File.SetAttributes(SettingsStore.SettingsPath, File.GetAttributes(SettingsStore.SettingsPath) | FileAttributes.ReadOnly);
        try
        {
            Require(!await services.TryAutoConfigureAsync(() => Task.FromResult<IReadOnlyList<SourceFolder>>([source])),
                "A failed settings save was reported as automatic success.");
            var unchanged = await File.ReadAllBytesAsync(SettingsStore.SettingsPath);
            Require(services.Engine is null && !services.Settings.SetupComplete &&
                bytes.SequenceEqual(unchanged), "Read-only fallback changed original settings.");
        }
        finally { File.SetAttributes(SettingsStore.SettingsPath, File.GetAttributes(SettingsStore.SettingsPath) & ~FileAttributes.ReadOnly); }
        Require(await services.TryAutoConfigureAsync(() => Task.FromResult<IReadOnlyList<SourceFolder>>([source])),
            "Automatic setup could not retry after a recoverable failure.");
        Console.WriteLine("AUTO_FALLBACK empty=True discoveryFailure=True startupRollback=True readonlyPreserved=True retry=True");
    }

    public static async Task PreserveChoicesAsync(string root)
    {
        var chosen = Source(root, "chosen") with { Enabled = false };
        var settings = new DockSettings { Sources = [chosen], Transparency = 42, ImportExisting = false };
        SettingsStore.Save(settings);
        var bytes = await File.ReadAllBytesAsync(SettingsStore.SettingsPath);
        await using var services = new AppServices();
        await services.InitializeAsync();
        int calls = 0;
        Require(!await services.TryAutoConfigureAsync(() => { calls++; return Task.FromResult<IReadOnlyList<SourceFolder>>([Source(root, "other")]); }),
            "Incomplete manual choices were overwritten by automatic detection.");
        var unchanged = await File.ReadAllBytesAsync(SettingsStore.SettingsPath);
        Require(calls == 0 && services.Engine is null && !services.Settings.Sources.Single().Enabled &&
            bytes.SequenceEqual(unchanged), "Unchecked manual scope changed.");
        Console.WriteLine("AUTO_PRESERVE uncheckedSource=True existingBytes=True discoveryCalls=0");
    }

    public static async Task ManualSaveWinsAsync(string root)
    {
        await using var services = new AppServices();
        await services.InitializeAsync();
        var automatic = Source(root, "automatic");
        var manual = Source(root, "manual");
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<IReadOnlyList<SourceFolder>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var auto = services.TryAutoConfigureAsync(() => { entered.TrySetResult(true); return release.Task; });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var save = services.ApplyAsync(new DockSettings
        {
            SetupComplete = true, Sources = [manual], ArchiveRoot = Path.Combine(root, "manual-archive"), Transparency = 35
        });
        Require(!save.IsCompleted, "Manual save did not wait for the serialized discovery transaction.");
        release.SetResult([automatic]);
        Require(await auto.WaitAsync(TimeSpan.FromSeconds(10)), "Initial automatic transaction failed.");
        await save.WaitAsync(TimeSpan.FromSeconds(10));
        Require(services.Settings.Sources.Single().Path == manual.Path && SettingsStore.Load().Sources.Single().Path == manual.Path &&
            services.Settings.Transparency == 35 && services.Engine?.IsRunning == true, "Late automatic setup overwrote the user's manual save.");
        Console.WriteLine("AUTO_CONCURRENT finalManualSource=True manualAppearance=True");
    }

    private static SourceFolder Source(string root, string leaf)
    {
        var path = Path.Combine(root, "xwechat_files", "synthetic-account", "msg", leaf);
        Directory.CreateDirectory(path);
        return new(SourceIdentity.FromPath(path), path, "Synthetic discovery fixture", true);
    }
    private static async Task WaitAsync(Func<Task<bool>> condition, int seconds)
    {
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(seconds)) { if (await condition()) return; await Task.Delay(25); }
        throw new TimeoutException("Automatic setup fixture did not reach its required state.");
    }
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
