using System.Text.Json;
using Microsoft.Data.Sqlite;
using WeChatFileDock.App.Services;
using WeChatFileDock.Core;

namespace WeChatFileDock.Services.Tests;

internal static class SettingsGeometryRegression
{
    public static async Task RunAsync(string root, string token, string mode)
    {
        bool rollback = mode is "rollback" or "rollback-paused" or "rollback-unchanged";
        bool mutateGeometry = mode != "rollback-unchanged";
        bool paused = mode == "rollback-paused";
        if (mode is not ("success" or "rollback" or "rollback-paused" or "rollback-unchanged" or "early-await"))
            throw new ArgumentException("Unknown geometry transaction scenario.");
        root = Path.GetFullPath(root);
        PathPolicy.RejectLinks(root);
        if (Path.GetFullPath(SettingsStore.DataDirectory) != root ||
            File.ReadAllText(Path.Combine(root, ".services-test-fixture")) != token)
            throw new InvalidOperationException("Use the owned Services.Tests child profile.");

        await using var services = new AppServices();
        await services.InitializeAsync();
        SetGeometry(services.Settings, latest: false);
        SettingsStore.Save(services.Settings);
        var original = CreateSettings(root, "original");
        await services.ApplyAsync(original);
        if (mode == "early-await") { await EarlyAwaitAsync(services, root, original); return; }
        if (paused) services.TogglePause();
        var previousEngine = services.Engine;

        // With unchanged placement, rollback must preserve original bytes, including
        // valid formatting that differs from SettingsStore's normal serialization.
        if (!mutateGeometry)
            File.WriteAllText(SettingsStore.SettingsPath, " \n" + File.ReadAllText(SettingsStore.SettingsPath) + "\n");
        var snapshot = File.ReadAllBytes(SettingsStore.SettingsPath);
        var candidate = CreateSettings(root, "candidate");
        candidate.ImportExisting = false;
        int checkpoint = 0;
        EventHandler atStartup = (_, _) =>
        {
            if (ReferenceEquals(services.Engine, previousEngine) || services.Engine is null ||
                !services.Engine.CurrentScanProgress.IsScanning ||
                Interlocked.CompareExchange(ref checkpoint, 1, 0) != 0) return;

            // The first baseline progress event occurs after ApplyAsync's snapshot
            // and first file save, while it awaits startup, before final publication.
            var writtenCandidate = ReadSettings();
            if (!ReferenceEquals(services.Settings, original) || writtenCandidate.ArchiveRoot != candidate.ArchiveRoot)
                throw new InvalidOperationException("The expected post-save/pre-publication checkpoint was not reached.");
            if (mutateGeometry)
            {
                // The same in-memory + atomic-save operations performed by HideDock.
                // No timing delay, GUI, private reflection, or production hook is used.
                SetGeometry(services.Settings, latest: true);
                SettingsStore.Save(services.Settings);
                RequireGeometry(ReadSettings(), latest: true);
            }
            // Explicit subscriber fault exercises rollback; it is not a disk-full test.
            if (rollback) throw new StartupSubscriberFault();
        };
        services.Changed += atStartup;
        bool injectedFailureObserved = false;
        try { await services.ApplyAsync(candidate); }
        catch (StartupSubscriberFault) when (rollback) { injectedFailureObserved = true; }
        finally { services.Changed -= atStartup; }

        if (checkpoint != 1 || rollback != injectedFailureObserved)
            throw new Exception("The intended startup/interleaving outcome was not observed.");
        var persisted = ReadSettings();
        Console.WriteLine($"GEOMETRY {mode}: live=({services.Settings.X},{services.Settings.Y},{services.Settings.Width},{services.Settings.Height}); " +
                          $"disk=({persisted.X},{persisted.Y},{persisted.Width},{persisted.Height}); checkpoint={checkpoint}; injectedRollback={injectedFailureObserved}");
        RequireGeometry(services.Settings, latest: mutateGeometry);
        RequireGeometry(persisted, latest: mutateGeometry);
        var expectedConfiguration = rollback ? original : candidate;
        if (services.Settings.ArchiveRoot != expectedConfiguration.ArchiveRoot ||
            persisted.ArchiveRoot != expectedConfiguration.ArchiveRoot ||
            persisted.ImportExisting != expectedConfiguration.ImportExisting ||
            !persisted.Sources.SequenceEqual(expectedConfiguration.Sources))
            throw new Exception("Geometry handling changed the configuration commit/rollback outcome.");
        if (rollback && (!ReferenceEquals(services.Settings, original) || services.Engine?.IsRunning != true || services.Engine.IsPaused != paused))
            throw new Exception("Rollback did not preserve the original settings/monitor/pause state.");
        if (!mutateGeometry && !snapshot.SequenceEqual(File.ReadAllBytes(SettingsStore.SettingsPath)))
            throw new Exception("Unchanged geometry no longer preserves the exact rollback snapshot.");
    }

    private static async Task EarlyAwaitAsync(AppServices services, string root, DockSettings original)
    {
        // This candidate already contains P0, as SettingsWindow's snapshot would.
        var candidate = CreateSettings(root, "candidate");
        using var blocker = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(root, "index.sqlite"), Pooling = false, DefaultTimeout = 5
        }.ToString());
        blocker.Open();
        using var command = blocker.CreateCommand();
        command.CommandText = "BEGIN IMMEDIATE;";
        command.ExecuteNonQuery();
        Task apply;
        try
        {
            // Resolving this newly selected source must write its identity mapping,
            // so the existing public SQLite lock holds Apply before its first Save.
            // Sqlite may synchronously wait on locks inside an async call. Keep the
            // controller free to release its lock; this is not a UI-response test.
            apply = Task.Run(() => services.ApplyAsync(candidate));
            if (apply.IsCompleted || ReadSettings().ArchiveRoot != original.ArchiveRoot)
                throw new Exception("The early Apply await did not remain before the candidate file save.");
            SetGeometry(services.Settings, latest: true);
            SettingsStore.Save(services.Settings);
            RequireGeometry(ReadSettings(), latest: true);
        }
        finally { command.CommandText = "ROLLBACK;"; command.ExecuteNonQuery(); }
        await apply;
        var persisted = ReadSettings();
        Console.WriteLine($"GEOMETRY early-await: live=({services.Settings.X},{services.Settings.Y},{services.Settings.Width},{services.Settings.Height}); " +
                          $"disk=({persisted.X},{persisted.Y},{persisted.Width},{persisted.Height}); checkpoint=1; applyWasPendingUnderWriteLock=True");
        RequireGeometry(services.Settings, latest: true);
        RequireGeometry(persisted, latest: true);
        if (persisted.ArchiveRoot != candidate.ArchiveRoot || !persisted.Sources.SequenceEqual(candidate.Sources))
            throw new Exception("Early geometry preservation prevented the candidate settings from committing.");
    }

    private static DockSettings CreateSettings(string root, string name)
    {
        var source = Path.Combine(root, name + "-source");
        Directory.CreateDirectory(source);
        return new DockSettings
        {
            SetupComplete = true, ArchiveRoot = Path.Combine(root, name + "-archive"),
            Sources = [new SourceFolder(name, source, "Owned geometry transaction fixture")],
            X = 32, Y = 32, Width = 400, Height = 500
        };
    }

    private static DockSettings ReadSettings() => JsonSerializer.Deserialize<DockSettings>(File.ReadAllText(SettingsStore.SettingsPath))
        ?? throw new Exception("Missing settings in the owned fixture.");
    private static void SetGeometry(DockSettings settings, bool latest)
    {
        settings.X = latest ? 104 : 32; settings.Y = latest ? 104 : 32;
        settings.Width = latest ? 460 : 400; settings.Height = latest ? 560 : 500;
    }
    private static void RequireGeometry(DockSettings settings, bool latest)
    {
        if (settings.X != (latest ? 104 : 32) || settings.Y != (latest ? 104 : 32) ||
            settings.Width != (latest ? 460 : 400) || settings.Height != (latest ? 560 : 500))
            throw new Exception("Latest window placement was lost across the settings transaction.");
    }
    private sealed class StartupSubscriberFault : Exception { }
}
