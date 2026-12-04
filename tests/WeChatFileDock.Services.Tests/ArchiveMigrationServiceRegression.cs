using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using WeChatFileDock.App.Services;
using WeChatFileDock.Core;

namespace WeChatFileDock.Services.Tests;

internal static class ArchiveMigrationServiceRegression
{
    public static async Task MoveHistoryAndPausedReviewsAsync(string root)
    {
        var settings = CreateSettings(root);
        var store = await CreateStoreAsync();
        var current = await SeedArchivedAsync(store, settings.Sources[0], settings.ArchiveRoot, "current.txt");
        var history = await SeedArchivedAsync(store, settings.Sources[0], Path.Combine(root, "historical-archive"), "history.txt");
        SettingsStore.Save(settings);
        await using var services = new AppServices();
        await services.InitializeAsync();
        await AwaitStartupAsync(services.Engine!);
        services.TogglePause();
        var queued = Path.Combine(settings.Sources[0].Path, "queued-before-migration.txt");
        await File.WriteAllTextAsync(queued, "Synthetic file received before moving the archive.");
        await WaitAsync(() => Task.FromResult(services.Engine!.PendingCount > 0));
        var candidate = Copy(settings);
        candidate.ArchiveRoot = Path.Combine(root, "new-archive");
        int progressObserved = 0;
        Task? deleteDuringMigration = null, reimportDuringMigration = null;
        EventHandler placementDuringCopy = (_, _) =>
        {
            if (!services.IsMigrating || services.MigrationProgress?.Stage != "复制归档" ||
                Interlocked.CompareExchange(ref progressObserved, 1, 0) != 0) return;
            services.Settings.X = 203;
            services.Settings.Y = 117;
            SettingsStore.Save(services.Settings);
            deleteDuringMigration = services.DeleteArchivesAsync([current.Id]);
            reimportDuringMigration = services.ReimportIgnoredAsync();
        };
        services.Changed += placementDuringCopy;
        try { await services.ApplyAsync(candidate); }
        finally { services.Changed -= placementDuringCopy; }
        await RequireBusyRejectionAsync(deleteDuringMigration);
        await RequireBusyRejectionAsync(reimportDuringMigration);
        var rows = await services.Store.QueryAsync();
        Require(rows.Count == 2 && rows.Select(row => row.Id).Order().SequenceEqual(new[] { current.Id, history.Id }.Order()),
            "Moving historical archives changed indexed identities or processed a paused review.");
        Require(services.Engine?.IsRunning == true && services.Engine.IsPaused && !services.IsMigrating,
            "Archive migration changed the previous pause state or left the service busy.");
        Require(progressObserved == 1 && services.Settings.X == 203 && SettingsStore.Load().X == 203,
            "A window placement save during copying was lost.");
        await RequireCopiesAsync(rows, candidate.ArchiveRoot);
        Require(!File.Exists(current.ArchivePath) && !File.Exists(history.ArchivePath), "Successful migration retained unlocked old archive copies.");
        Require(File.Exists(current.SourcePath) && File.Exists(history.SourcePath), "Migration touched a synthetic source file.");
        var later = Path.Combine(settings.Sources[0].Path, "queued-after-migration.txt");
        await File.WriteAllTextAsync(later, "Synthetic file received after moving the paused archive.");
        await WaitAsync(() => Task.FromResult(services.Engine!.PendingCount >= 2));
        services.TogglePause();
        await WaitAsync(async () => (await services.Store.QueryAsync()).Count == 4, 25);
        await RequireCopiesAsync(await services.Store.QueryAsync(), candidate.ArchiveRoot);
        Require(SettingsStore.Load().ArchiveRoot == candidate.ArchiveRoot, "The archive location was not persisted.");
        Console.WriteLine("MIGRATION_HISTORY roots=2 oldCopiesRemoved=True sourceFilesPreserved=True pausedReviews=2 geometryPreserved=True concurrentMutationsRejected=True");
    }

    public static async Task ConsolidateExistingRootAsync(string root)
    {
        var settings = CreateSettings(root);
        var store = await CreateStoreAsync();
        var current = await SeedArchivedAsync(store, settings.Sources[0], settings.ArchiveRoot, "already-here.txt");
        var history = await SeedArchivedAsync(store, settings.Sources[0], Path.Combine(root, "older-archive"), "bring-history.txt");
        SettingsStore.Save(settings);
        await using var services = new AppServices();
        await services.InitializeAsync();
        await AwaitStartupAsync(services.Engine!);
        Require(File.Exists(history.ArchivePath), "Ordinary startup unexpectedly moved historical copies.");
        var candidate = Copy(settings);
        candidate.Transparency = 41;
        await services.ApplyAsync(candidate);
        var rows = await services.Store.QueryAsync();
        Require(rows.Count == 2 && File.Exists(current.ArchivePath) && !File.Exists(history.ArchivePath),
            "Saving the already-selected archive root did not consolidate old history.");
        await RequireCopiesAsync(rows, settings.ArchiveRoot);
        Require(services.Settings.Transparency == 41 && services.Engine?.IsPaused == false,
            "Historical consolidation discarded the setting or left normal archiving paused.");
        Console.WriteLine("MIGRATION_SAME_ROOT startupUnchanged=True saveConsolidated=True appearanceSaved=True");
    }

    public static async Task PendingRollbackAsync(string root)
    {
        var settings = CreateSettings(root);
        SettingsStore.Save(settings);
        await using var services = new AppServices();
        await services.InitializeAsync();
        await AwaitStartupAsync(services.Engine!);
        services.TogglePause();
        var pending = await SeedPendingAsync(services.Store, settings, "pending-before-move.txt");
        var originalBytes = await File.ReadAllBytesAsync(SettingsStore.SettingsPath);
        var predecessor = services.Engine;
        var candidate = Copy(settings);
        candidate.ArchiveRoot = Path.Combine(root, "rejected-archive");
        int injected = 0;
        EventHandler failAfterStartRecovery = (_, _) =>
        {
            if (services.Engine is null || ReferenceEquals(services.Engine, predecessor) ||
                !services.Engine.CurrentScanProgress.IsScanning || Interlocked.CompareExchange(ref injected, 1, 0) != 0) return;
            // Start has reached its baseline after the recovery step. While the
            // migration is reversible, Core must retain the original partial.
            Require(File.Exists(pending.TemporaryPath), "Starting the candidate deleted a partial needed by rollback.");
            throw new MigrationStartupFault();
        };
        services.Changed += failAfterStartRecovery;
        bool failed = false;
        try { await services.ApplyAsync(candidate); }
        catch (MigrationStartupFault) { failed = true; }
        finally { services.Changed -= failAfterStartRecovery; }
        Require(failed && injected == 1 && services.Engine?.IsRunning == true && services.Engine.IsPaused,
            "The migration startup fault did not restore a paused monitor.");
        var restoredBytes = await File.ReadAllBytesAsync(SettingsStore.SettingsPath);
        Require(originalBytes.SequenceEqual(restoredBytes) && services.Settings.ArchiveRoot == settings.ArchiveRoot,
            "Failed migration did not restore the exact configuration.");
        var row = (await services.Store.QueryAsync()).Single(record => record.Id == pending.Id);
        Require(row.Status == "Archived" && row.ArchivePath == pending.ArchivePath && File.Exists(row.ArchivePath),
            "Rollback could not recover the old pending copy after candidate startup.");
        Require(await ArchiveEngine.HashAsync(row.ArchivePath) == pending.Hash, "Pending rollback recovered different bytes.");
        Require(!Directory.EnumerateFiles(candidate.ArchiveRoot, "*", SearchOption.AllDirectories).Any(),
            "A rejected migration retained its newly created copies.");
        Console.WriteLine("MIGRATION_PENDING_ROLLBACK oldPartialProtected=True oldCopyRecovered=True settingsExact=True paused=True");
    }

    public static async Task StartupRecoveryAsync(string root)
    {
        var settings = CreateSettings(root);
        var store = await CreateStoreAsync();
        var original = await SeedArchivedAsync(store, settings.Sources[0], settings.ArchiveRoot, "restart-recovery.txt");
        SettingsStore.Save(settings);
        var candidate = Copy(settings);
        candidate.ArchiveRoot = Path.Combine(root, "interrupted-archive");
        var interrupted = await new ArchiveMigrationService(store).PrepareAsync(settings.ArchiveRoot, candidate.ArchiveRoot, settings.Sources);
        SettingsStore.Save(candidate);
        // This object owns no OS handles. Deliberately do not Dispose: a fresh
        // AppServices must recover the durable uncommitted journal after a crash.
        File.SetAttributes(SettingsStore.SettingsPath, File.GetAttributes(SettingsStore.SettingsPath) | FileAttributes.ReadOnly);
        try
        {
            await using var blockedRestart = new AppServices();
            bool failed = false;
            try { await blockedRestart.InitializeAsync(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { failed = true; }
            Require(failed && blockedRestart.Engine is null && SettingsStore.Load().ArchiveRoot == candidate.ArchiveRoot,
                "Startup proceeded before its recovered archive root could be durably saved.");
            await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = store.DatabasePath, Pooling = false }.ToString());
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT count(*) FROM archive_migration";
            Require((long)(await command.ExecuteScalarAsync())! == 1, "A failed root acknowledgment cleared the durable recovery decision.");
        }
        finally { File.SetAttributes(SettingsStore.SettingsPath, File.GetAttributes(SettingsStore.SettingsPath) & ~FileAttributes.ReadOnly); }
        await using var restarted = new AppServices();
        await restarted.InitializeAsync();
        await AwaitStartupAsync(restarted.Engine!);
        Require(restarted.Settings.ArchiveRoot == settings.ArchiveRoot && SettingsStore.Load().ArchiveRoot == settings.ArchiveRoot,
            "Startup started an engine with a candidate root before recovering the durable migration decision.");
        var row = (await restarted.Store.QueryAsync()).Single();
        Require(row.Id == original.Id && row.ArchivePath == original.ArchivePath && File.Exists(row.ArchivePath),
            "Startup did not restore the original index and copy from an interrupted migration.");
        Require(await ArchiveEngine.HashAsync(row.ArchivePath) == original.ContentHash, "Startup recovery changed archive bytes.");
        Require(!Directory.EnumerateFiles(candidate.ArchiveRoot, "*", SearchOption.AllDirectories).Any(),
            "Startup recovery left the uncommitted new copies behind.");
        GC.KeepAlive(interrupted);
        Console.WriteLine("MIGRATION_STARTUP uncommittedDecisionRecovered=True failedSettingsSaveRetainedJournal=True settingsRepaired=True oldCopyAvailable=True");
    }

    public static async Task CleanupRetryAsync(string root)
    {
        var settings = CreateSettings(root);
        var store = await CreateStoreAsync();
        var original = await SeedArchivedAsync(store, settings.Sources[0], settings.ArchiveRoot, "open-old-copy.txt");
        SettingsStore.Save(settings);
        var candidate = Copy(settings);
        candidate.ArchiveRoot = Path.Combine(root, "committed-archive");
        await using (var services = new AppServices())
        {
            await services.InitializeAsync();
            await AwaitStartupAsync(services.Engine!);
            using (var opened = new FileStream(original.ArchivePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                await services.ApplyAsync(candidate);
                Require(services.Settings.ArchiveRoot == candidate.ArchiveRoot && File.Exists(original.ArchivePath),
                    "An open old copy blocked committing the new location or was unexpectedly deleted.");
                await RequireCopiesAsync(await services.Store.QueryAsync(), candidate.ArchiveRoot);
                Require(services.ArchiveMigrationSummary.Contains("旧副本", StringComparison.Ordinal),
                    "Deferred old-copy cleanup was not visible to the user.");
            }
        }
        await using var restarted = new AppServices();
        await restarted.InitializeAsync();
        Require(!File.Exists(original.ArchivePath) && restarted.Settings.ArchiveRoot == candidate.ArchiveRoot,
            "Startup failed to retry committed cleanup after the file lock was released.");
        await RequireCopiesAsync(await restarted.Store.QueryAsync(), candidate.ArchiveRoot);
        Require(File.Exists(original.SourcePath), "Cleanup retried against a source file.");
        Console.WriteLine("MIGRATION_CLEANUP lockedOldCopyPreserved=True committedNewCopy=True restartRetriedCleanup=True");
    }

    private static DockSettings CreateSettings(string root)
    {
        var source = Path.Combine(root, "synthetic-source");
        var archive = Path.Combine(root, "original-archive");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(archive);
        return new DockSettings { SetupComplete = true, ArchiveRoot = archive, ImportExisting = false,
            Sources = [new SourceFolder("migration-fixture", source, "Synthetic archive migration fixture")],
            Categories = [FileCategory.Document] };
    }

    private static async Task<ArchiveStore> CreateStoreAsync()
    {
        var store = new ArchiveStore(Path.Combine(SettingsStore.DataDirectory, "index.sqlite"));
        await store.InitializeAsync();
        return store;
    }

    private static async Task<ArchiveRecord> SeedArchivedAsync(ArchiveStore store, SourceFolder source, string archiveRoot, string name)
    {
        Directory.CreateDirectory(archiveRoot);
        await store.RegisterArchiveRootAsync(archiveRoot);
        var path = Path.Combine(source.Path, name);
        await File.WriteAllTextAsync(path, "Synthetic migration bytes: " + name);
        await using var engine = new ArchiveEngine(store, archiveRoot, [source], options: new ArchiveOptions
        { StabilityInterval = TimeSpan.FromMilliseconds(5), StableSamples = 1, RetryCount = 1 });
        return await engine.ArchiveFileAsync(path, source.Id) ?? throw new InvalidOperationException("Could not seed an isolated archive copy.");
    }

    private static async Task<(long Id, string ArchivePath, string TemporaryPath, string Hash)> SeedPendingAsync(ArchiveStore store, DockSettings settings, string name)
    {
        var source = settings.Sources[0];
        var temporary = Path.Combine(settings.ArchiveRoot, ".wfd-" + Guid.NewGuid().ToString("N") + ".partial");
        var destination = Path.Combine(settings.ArchiveRoot, name);
        await File.WriteAllTextAsync(temporary, "Only surviving bytes of a synthetic interrupted copy.");
        var hash = await ArchiveEngine.HashAsync(temporary);
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = store.DatabasePath, Pooling = false }.ToString());
        await connection.OpenAsync();
        connection.CreateCollation("WFD_PATH", (left, right) => StringComparer.OrdinalIgnoreCase.Compare(left, right));
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO records(original_name,source_path,archive_path,source_id,category,extension,size,hash,
                discovered_ticks,archived_ticks,modified_ticks,status,note,temp_path)
            VALUES($name,$source,$archive,$id,0,'.txt',$size,$hash,$ticks,$ticks,$ticks,'Pending',NULL,$temporary);
            SELECT last_insert_rowid();
            """;
        foreach (var (key, value) in new (string, object)[] { ("$name", name), ("$source", Path.Combine(source.Path, name)),
            ("$archive", destination), ("$id", source.Id), ("$size", new FileInfo(temporary).Length), ("$hash", hash),
            ("$ticks", DateTimeOffset.UtcNow.UtcTicks), ("$temporary", temporary) }) command.Parameters.AddWithValue(key, value);
        var id = (long)(await command.ExecuteScalarAsync())!;
        return (id, destination, temporary, hash);
    }

    private static DockSettings Copy(DockSettings settings)
        => JsonSerializer.Deserialize<DockSettings>(JsonSerializer.Serialize(settings))!;

    private static async Task RequireCopiesAsync(IReadOnlyList<ArchiveRecord> records, string root)
    {
        foreach (var record in records)
            Require(record.Status == "Archived" && PathPolicy.IsWithin(record.ArchivePath, root) &&
                await ArchiveEngine.HashAsync(record.ArchivePath) == record.ContentHash, "A migrated archive is missing, outside the selected root or has different bytes.");
    }

    private static async Task RequireBusyRejectionAsync(Task? operation)
    {
        Require(operation is not null, "The migration progress checkpoint was not reached.");
        bool rejected = false;
        try { await operation!; }
        catch (InvalidOperationException) { rejected = true; }
        Require(rejected, "A user mutation was allowed while migration owned the archive snapshot.");
    }

    private static async Task AwaitStartupAsync(ArchiveEngine engine)
    {
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var scan = (Task?)typeof(ArchiveEngine).GetField("_initialScan", flags)!.GetValue(engine);
        if (scan is not null) await scan.WaitAsync(TimeSpan.FromSeconds(15));
    }

    private static async Task WaitAsync(Func<Task<bool>> predicate, int seconds = 10)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(seconds)) { if (await predicate()) return; await Task.Delay(25); }
        throw new TimeoutException("Archive migration fixture did not reach the required state.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
    private sealed class MigrationStartupFault : Exception { }
}
