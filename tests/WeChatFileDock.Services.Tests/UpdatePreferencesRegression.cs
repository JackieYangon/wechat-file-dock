using WeChatFileDock.App.Services;
using WeChatFileDock.Core;

namespace WeChatFileDock.Services.Tests;

internal static class UpdatePreferencesRegression
{
    public static async Task DefaultsAndPersistenceAsync(string root)
    {
        Require(Path.GetFullPath(SettingsStore.DataDirectory) == Path.GetFullPath(root), "An isolated settings directory is required.");
        var settings = new DockSettings
        {
            SetupComplete = true,
            ArchiveRoot = Path.Combine(root, "synthetic-archive"),
            Sources = [new SourceFolder("synthetic-account", Path.Combine(root, "synthetic-source"), "Update preference isolation fixture")],
            ImportExisting = false,
            Transparency = 37
        };
        SettingsStore.Save(settings);
        var originalSettings = await File.ReadAllBytesAsync(SettingsStore.SettingsPath);
        var path = Path.Combine(root, "updates.json");
        var store = new UpdatePreferencesStore();
        var preferences = store.Load();
        var now = new DateTimeOffset(2026, 12, 3, 8, 0, 0, TimeSpan.Zero);
        Require(preferences.AutomaticChecks && preferences.LastAttemptUtc is null && preferences.LastPromptedVersion is null &&
            preferences.ShouldCheck(now) && !File.Exists(path), "Missing update preferences did not keep upgrade defaults without writing a file.");

        preferences.AutomaticChecks = false;
        preferences.LastAttemptUtc = now;
        preferences.LastPromptedVersion = "0.2.0";
        store.Save(preferences);
        var loaded = new UpdatePreferencesStore().Load();
        Require(!loaded.AutomaticChecks && loaded.LastAttemptUtc == now && loaded.LastPromptedVersion == "0.2.0" &&
            !loaded.ShouldCheck(now.AddDays(2)), "Update switch, attempt time or prompted version did not survive a new store instance.");
        loaded.LastAttemptUtc = now.AddDays(3);
        Require(!loaded.ShouldCheck(now), "A future attempt date bypassed the disabled automatic-check preference.");
        loaded.AutomaticChecks = true;
        Require(loaded.ShouldCheck(now), "A future attempt date prevented checks after a clock correction.");
        loaded.LastAttemptUtc = now;
        Require(!loaded.ShouldCheck(now.AddHours(24).AddTicks(-1)) && loaded.ShouldCheck(now.AddHours(24)),
            "The daily check interval did not respect its 24-hour boundary.");
        store.Save(loaded);
        var restarted = new UpdatePreferencesStore().Load();
        Require(restarted.AutomaticChecks && !restarted.ShouldCheck(now.AddHours(1)) && restarted.ShouldCheck(now.AddDays(1)),
            "Re-enabled automatic checking lost its persisted throttle.");
        var unchangedSettings = await File.ReadAllBytesAsync(SettingsStore.SettingsPath);
        Require(originalSettings.SequenceEqual(unchangedSettings), "Update preferences rewrote archive settings.");
        Require(!Directory.GetFiles(root, "updates.json.tmp-*").Any(), "A successful save left a temporary file behind.");
        Console.WriteLine("UPDATE_PREFERENCES defaults=True persisted=True dailyThrottle=True clockCorrection=True archiveSettingsUntouched=True");
    }

    public static async Task CorruptRecoveryAsync(string root)
    {
        var path = Path.Combine(root, "nested", "updates.json");
        var store = new UpdatePreferencesStore(path);
        Require(store.Load().AutomaticChecks && !File.Exists(path), "An explicit new preference location did not use defaults.");
        foreach (var json in new[] { "{", "null", "{\"LastAttemptUtc\":\"invalid-date\"}" })
        {
            await File.WriteAllTextAsync(path, json);
            var original = await File.ReadAllBytesAsync(path);
            var directory = Path.GetDirectoryName(path)!;
            var before = Directory.GetFiles(directory, "updates.json.invalid-*").ToHashSet(StringComparer.OrdinalIgnoreCase);
            var recovered = store.Load();
            Require(recovered.AutomaticChecks && recovered.LastAttemptUtc is null && recovered.LastPromptedVersion is null,
                "Corrupt update preferences did not recover to defaults.");
            var backup = Directory.GetFiles(directory, "updates.json.invalid-*").Single(file => !before.Contains(file));
            var backupBytes = await File.ReadAllBytesAsync(backup);
            var unchanged = await File.ReadAllBytesAsync(path);
            Require(original.SequenceEqual(backupBytes) && original.SequenceEqual(unchanged),
                "Corrupt preference recovery failed to preserve the original bytes.");
        }
        store.Save(new UpdatePreferences { AutomaticChecks = false });
        Require(!new UpdatePreferencesStore(path).Load().AutomaticChecks, "Recovered preferences could not be saved normally.");
        Require(!File.Exists(Path.Combine(root, "updates.json")) && !File.Exists(SettingsStore.SettingsPath),
            "An explicit preference store touched default preference or archive settings files.");
        Console.WriteLine("UPDATE_RECOVERY backedUp=True originalPreserved=True retry=True explicitPathIsolated=True");
    }

    public static async Task LockedFilesAsync(string root)
    {
        var path = Path.Combine(root, "updates.json");
        var store = new UpdatePreferencesStore(path);
        store.Save(new UpdatePreferences { AutomaticChecks = false, LastPromptedVersion = "0.2.0" });
        var original = await File.ReadAllBytesAsync(path);
        using (var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var loadFailed = false;
            try { store.Load(); }
            catch (IOException) { loadFailed = true; }
            Require(loadFailed, "A temporary read lock was replaced with defaults.");
            var saveFailed = false;
            try { store.Save(new UpdatePreferences()); }
            catch (Exception exception) when (exception is UnauthorizedAccessException or IOException) { saveFailed = true; }
            Require(saveFailed, "Saving unexpectedly replaced locked preference bytes.");
        }
        var afterLock = await File.ReadAllBytesAsync(path);
        Require(original.SequenceEqual(afterLock) && !Directory.GetFiles(root, "updates.json.invalid-*").Any(),
            "A file lock changed preference bytes or was treated as corruption.");
        Require(!Directory.GetFiles(root, "updates.json.tmp-*").Any(), "A failed locked save left a temporary file behind.");

        File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.ReadOnly);
        try
        {
            var saveFailed = false;
            try { store.Save(new UpdatePreferences()); }
            catch (Exception exception) when (exception is UnauthorizedAccessException or IOException) { saveFailed = true; }
            Require(saveFailed, "Saving unexpectedly replaced read-only preference bytes.");
            var afterReadOnly = await File.ReadAllBytesAsync(path);
            Require(original.SequenceEqual(afterReadOnly) && !Directory.GetFiles(root, "updates.json.tmp-*").Any(),
                "A read-only save changed the original or left a temporary file.");
        }
        finally { File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly); }
        Require(!store.Load().AutomaticChecks, "Preferences were lost after a transient access error.");
        store.Save(new UpdatePreferences { AutomaticChecks = true });
        Require(store.Load().AutomaticChecks, "Saving did not recover after a temporary access error.");
        Console.WriteLine("UPDATE_LOCKED readFailurePropagated=True originalPreserved=True atomicSaveCleanup=True retry=True");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
