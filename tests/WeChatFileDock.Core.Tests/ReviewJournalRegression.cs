using System.Diagnostics;
using Microsoft.Data.Sqlite;
using WeChatFileDock.Core;

internal static class ReviewJournalRegression
{
    private static ArchiveOptions Options => new()
    {
        StabilityInterval = TimeSpan.FromMilliseconds(10), StableSamples = 1,
        RetryCount = 1, RescanInterval = TimeSpan.FromHours(1)
    };

    public static async Task PausedExitRetainsEvents()
    {
        foreach (var skipExisting in new[] { false, true })
        {
            await using var fixture = await Fixture.Create(Options);
            var path = await fixture.Write("report.txt", "original-A");
            await fixture.Write("untouched.txt", "unchanged sibling");
            var timestamp = File.GetLastWriteTimeUtc(path);
            await fixture.Engine.StartAsync(importExisting: !skipExisting);
            await WaitAsync(async () => (await fixture.Store.StatisticsAsync()).Count == (skipExisting ? 0 : 2) &&
                fixture.Engine.PendingCount == 0 && !fixture.Engine.CurrentScanProgress.IsScanning);
            fixture.Engine.Pause();
            await File.WriteAllTextAsync(path, "changed--B");
            File.SetLastWriteTimeUtc(path, timestamp);
            await WaitAsync(() => Task.FromResult(fixture.Engine.PendingCount > 0));
            Require(new FileInfo(path).Length == 10 && File.GetLastWriteTimeUtc(path) == timestamp, "The paused replacement did not preserve its metadata signature.");
            await fixture.StopEngine();

            fixture.NewEngine();
            await fixture.Engine.StartAsync(importExisting: !skipExisting);
            await WaitAsync(async () => (await fixture.Store.StatisticsAsync()).Count == (skipExisting ? 1 : 3) && fixture.Engine.PendingCount == 0,
                "Normal exit lost an observed, unprocessed same-signature change.");
            var rows = await fixture.Store.QueryAsync();
            var content = await Task.WhenAll(rows.Select(row => File.ReadAllTextAsync(row.ArchivePath)));
            Require(content.Contains("changed--B"), "The received replacement content was not retained after restart.");
            if (skipExisting) Require(rows.Count == 1 && rows[0].OriginalName == "report.txt", "Replay imported an untouched skipped sibling.");
        }
    }

    public static async Task ValidationAndPartialStartKeepJournal()
    {
        await using var fixture = await Fixture.Create(Options);
        var path = await fixture.Write("report.txt", "new content");
        var other = new SourceFolder("account", Path.Combine(fixture.Root, "temporarily-removed"), "Other root with the same ID");
        var sources = fixture.Sources.Concat([other]).ToArray();
        await SeedAsync(fixture.Store, sources,
            FileIntent(fixture.Sources[0], path), FileIntent(other, Path.Combine(other.Path, "other.txt")));
        await using (var validation = new ArchiveEngine(fixture.Store, fixture.Archive, fixture.Sources, options: Options)) { }
        await fixture.StopEngine();
        Require((await fixture.Store.LoadReviewSnapshotAsync(sources)).Intents.Count == 2, "A validation-only engine erased journal ownership it never loaded.");

        await using (var partial = new ArchiveEngine(fixture.Store, fixture.Archive, fixture.Sources, options: Options))
        {
            partial.ScanProgressChanged += (_, progress) => { if (progress.IsScanning) throw new InvalidOperationException("fixture abort after journal load"); };
            bool rejected = false;
            try { await partial.StartAsync(importExisting: false); }
            catch (InvalidOperationException ex) when (ex.Message == "fixture abort after journal load") { rejected = true; }
            Require(rejected && !partial.IsRunning, "The partial-start fixture did not fail after loading the journal.");
        }
        Require((await fixture.Store.LoadReviewSnapshotAsync(sources)).Intents.Count == 2, "A partial start or current-owner save cleared unconsumed/removed-source intent.");
    }

    public static async Task OldPendingPreservesNewReview()
    {
        await using var fixture = await Fixture.Create(Options);
        var source = await fixture.Write("report.txt", "changed--B");
        var temporary = Path.Combine(fixture.Archive, ".wfd-old-review.partial");
        var destination = Path.Combine(fixture.Archive, "old-report.txt");
        await File.WriteAllTextAsync(temporary, "original-A");
        var now = DateTimeOffset.UtcNow;
        var pending = new ArchiveRecord(0, "report.txt", source, destination, "account", FileCategory.Document,
            ".txt", 10, await ArchiveEngine.HashAsync(temporary), now, now, File.GetLastWriteTimeUtc(source), "Pending", null);
        await fixture.Store.PrepareAsync(pending, temporary);
        await SeedAsync(fixture.Store, fixture.Sources, FileIntent(fixture.Sources[0], source));
        fixture.Engine.Pause();
        await fixture.Engine.StartAsync();
        await WaitAsync(async () => (await fixture.Store.StatisticsAsync()).Count == 1 && fixture.Engine.PendingCount > 0 && !fixture.Engine.CurrentScanProgress.IsScanning);
        Require(await File.ReadAllTextAsync(destination) == "original-A", "The old staged copy did not recover.");
        Require((await fixture.Store.LoadReviewSnapshotAsync(fixture.Sources)).Intents.Count == 1, "Recovering the old Pending row consumed a newer source intent.");
        fixture.Engine.Resume();
        await WaitAsync(async () => (await fixture.Store.StatisticsAsync()).Count == 2 && fixture.Engine.PendingCount == 0);
        var bytes = await Task.WhenAll((await fixture.Store.QueryAsync()).Select(row => File.ReadAllTextAsync(row.ArchivePath)));
        Require(bytes.Contains("original-A") && bytes.Contains("changed--B"), "The older recovery masked the replacement content.");
        await fixture.StopEngine();
        Require((await fixture.Store.LoadReviewSnapshotAsync(fixture.Sources)).Intents.Count == 0, "A completed review was not removed by the normal-exit snapshot.");
    }

    public static async Task FailedReviewSurvivesOlderRecovery()
    {
        await using var fixture = await Fixture.Create(Options);
        var source = await fixture.Write("report.txt", "changed--B");
        var temporary = Path.Combine(fixture.Archive, ".wfd-earlier-version.partial");
        var destination = Path.Combine(fixture.Archive, "blocked-old-report.txt");
        await File.WriteAllTextAsync(temporary, "original-A");
        Directory.CreateDirectory(destination);
        var now = DateTimeOffset.UtcNow;
        await fixture.Store.PrepareAsync(new ArchiveRecord(0, "report.txt", source, destination, "account",
            FileCategory.Document, ".txt", 10, await ArchiveEngine.HashAsync(temporary),
            now, now, File.GetLastWriteTimeUtc(source), "Pending", null), temporary);
        await SeedAsync(fixture.Store, fixture.Sources, FileIntent(fixture.Sources[0], source));
        fixture.Engine.Pause();
        await fixture.Engine.StartAsync();
        await WaitAsync(() => Task.FromResult(fixture.Engine.PendingCount > 0 && !fixture.Engine.CurrentScanProgress.IsScanning));
        using (var locked = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            fixture.Engine.Resume();
            await WaitAsync(async () => (await fixture.Store.QueryAsync()).Count(row => row.Status == "Failed") == 2 && fixture.Engine.PendingCount == 0);
            await fixture.StopEngine();
        }
        Require((await fixture.Store.LoadReviewSnapshotAsync(fixture.Sources)).Intents.Count == 1,
            "A failed content attempt consumed the independent review before older Pending recovery could run.");
        Directory.Delete(destination);
        fixture.NewEngine();
        await fixture.Engine.StartAsync();
        await WaitAsync(async () => (await fixture.Store.StatisticsAsync()).Count == 2 && fixture.Engine.PendingCount == 0);
        var rows = await fixture.Store.QueryAsync();
        var bytes = await Task.WhenAll(rows.Select(row => File.ReadAllTextAsync(row.ArchivePath)));
        Require(rows.All(row => row.Status == "Archived") && bytes.Contains("original-A") && bytes.Contains("changed--B"),
            "Recovery of an older staged version discarded the failed newer source review.");
    }

    public static async Task MissingFileAndOfflineRoot()
    {
        await using (var fixture = await Fixture.Create(Options))
        {
            var missing = Path.Combine(fixture.Source, "gone.txt");
            await SeedAsync(fixture.Store, fixture.Sources, FileIntent(fixture.Sources[0], missing));
            await fixture.Engine.StartAsync();
            await WaitAsync(async () => (await fixture.Store.QueryAsync()).Any(row => row.SourcePath == missing && row.Status == "Failed") && !fixture.Engine.CurrentScanProgress.IsScanning);
            var failure = (await fixture.Store.QueryAsync()).Single();
            Require(failure.Note!.Contains("已不存在"), "Missing source replay did not explain that uncopied bytes cannot be recovered.");
            await fixture.StopEngine();
            Require((await fixture.Store.LoadReviewSnapshotAsync(fixture.Sources)).Intents.Count == 0, "A missing concrete file remained in the replay journal forever.");
        }
        await using (var fixture = await Fixture.Create(Options))
        {
            var path = await fixture.Write("returning.txt", "offline source returns");
            await SeedAsync(fixture.Store, fixture.Sources, FileIntent(fixture.Sources[0], path));
            var away = Path.Combine(fixture.Root, "source-offline");
            Directory.Move(fixture.Source, away);
            await fixture.Engine.StartAsync();
            await WaitAsync(() => Task.FromResult(!fixture.Engine.CurrentScanProgress.IsScanning && fixture.Engine.SourceWarning.Length > 0));
            Require((await fixture.Store.QueryAsync()).Count == 0, "An offline root created spurious missing-file failures.");
            await fixture.StopEngine();
            Require((await fixture.Store.LoadReviewSnapshotAsync(fixture.Sources)).Intents.Count == 1, "Normal exit discarded intent for an offline configured root.");
            Directory.Move(away, fixture.Source);
            fixture.NewEngine();
            await fixture.Engine.StartAsync();
            await WaitAsync(async () => (await fixture.Store.StatisticsAsync()).Count == 1 && fixture.Engine.PendingCount == 0);
            Require(await File.ReadAllTextAsync((await fixture.Store.QueryAsync()).Single().ArchivePath) == "offline source returns", "Returning root did not replay its saved content review.");
        }
    }

    public static async Task SourceScopeKeepsRootsAndBaselinesSeparate()
    {
        await using var fixture = await Fixture.Create(Options);
        var first = fixture.Sources[0];
        var second = new SourceFolder(first.Id, Path.Combine(fixture.Root, "second-source"), "Same ID, different root");
        Directory.CreateDirectory(second.Path);
        var sources = new[] { first, second };
        var a = await fixture.Write("report.txt", "original-A");
        var b = Path.Combine(second.Path, "report.txt");
        await File.WriteAllTextAsync(b, "original-B");
        var timestamp = new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(a, timestamp); File.SetLastWriteTimeUtc(b, timestamp);
        await using (var initial = new ArchiveEngine(fixture.Store, fixture.Archive, sources, options: Options))
        {
            await initial.ArchiveFileAsync(a, first.Id); await initial.ArchiveFileAsync(b, second.Id);
            await fixture.Write("skipped.txt", "first unchanged baseline");
            await File.WriteAllTextAsync(Path.Combine(second.Path, "skipped.txt"), "second unchanged baseline");
            await initial.StartAsync(importExisting: false);
            await WaitAsync(() => Task.FromResult(initial.PendingCount == 0 && !initial.CurrentScanProgress.IsScanning));
        }
        await File.WriteAllTextAsync(a, "changed--A"); File.SetLastWriteTimeUtc(a, timestamp);
        await File.WriteAllTextAsync(b, "changed--B"); File.SetLastWriteTimeUtc(b, timestamp);
        await SeedAsync(fixture.Store, sources, new ReviewIntent(Owner(second), ReviewScope.Source, "", ReviewFlags.Content));
        await using (var restarted = new ArchiveEngine(fixture.Store, fixture.Archive, sources, options: Options))
        {
            await restarted.StartAsync(importExisting: false);
            await WaitAsync(async () => (await fixture.Store.StatisticsAsync()).Count == 3 && restarted.PendingCount == 0 && !restarted.CurrentScanProgress.IsScanning);
            var rows = await fixture.Store.QueryAsync();
            var bytes = await Task.WhenAll(rows.Select(row => File.ReadAllTextAsync(row.ArchivePath)));
            Require(bytes.Contains("changed--B") && !bytes.Contains("changed--A"), "Source-wide force was consumed by a different root sharing the source ID.");
            Require(rows.All(row => row.OriginalName != "skipped.txt"), "Source-wide Content replay released an untouched Skipped baseline.");
        }
    }

    public static async Task ReplayUsesBackgroundBackpressure()
    {
        await using var fixture = await Fixture.Create(Options);
        var intents = new List<ReviewIntent>();
        for (int i = 0; i < 4100; i++)
        {
            var path = Path.Combine(fixture.Source, "pending-" + i.ToString("D4") + ".txt");
            using (File.Create(path)) { }
            intents.Add(FileIntent(fixture.Sources[0], path));
        }
        await SeedAsync(fixture.Store, fixture.Sources, intents.ToArray());
        fixture.Engine.Pause();
        await fixture.Engine.StartAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await WaitAsync(() => Task.FromResult(fixture.Engine.CurrentScanProgress.IsScanning && fixture.Engine.PendingCount >= 4097));
        fixture.Engine.CancelScan();
        await WaitAsync(() => Task.FromResult(!fixture.Engine.CurrentScanProgress.IsScanning));
        await fixture.StopEngine();
        var retained = await fixture.Store.LoadReviewSnapshotAsync(fixture.Sources);
        Require(retained.Intents.Count(intent => intent.Scope == ReviewScope.Path) == intents.Count &&
            retained.Intents.Where(intent => intent.Scope == ReviewScope.Path).All(intent => (intent.Flags & ReviewFlags.ChangedSinceBaseline) != 0),
            "Cancelling bounded background replay lost unsubmitted or paused review requests.");
        Require((await fixture.Store.StatisticsAsync()).Count == 0, "Paused replay unexpectedly archived content.");
    }

    public static async Task EngineSaveFailurePropagates()
    {
        await using var fixture = await Fixture.Create(Options);
        var oldPath = await fixture.Write("old-request.txt", "existing request");
        await SeedAsync(fixture.Store, fixture.Sources, FileIntent(fixture.Sources[0], oldPath));
        fixture.Engine.Pause();
        await fixture.Engine.StartAsync();
        await WaitAsync(() => Task.FromResult(fixture.Engine.PendingCount == 1 && !fixture.Engine.CurrentScanProgress.IsScanning));
        await fixture.Write("new-request.txt", "observed after loading the old snapshot");
        await WaitAsync(() => Task.FromResult(fixture.Engine.PendingCount == 2));
        using var connection = new SqliteConnection("Data Source=" + fixture.Db);
        await connection.OpenAsync();
        connection.CreateCollation("WFD_PATH", (left, right) => StringComparer.OrdinalIgnoreCase.Compare(left, right));
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TRIGGER reject_review_snapshot BEFORE INSERT ON review_intents BEGIN SELECT RAISE(ABORT,'fixture review write failure'); END;";
        await command.ExecuteNonQueryAsync();
        bool failed = false;
        try { await fixture.StopEngine(); }
        catch (SqliteException ex) when (ex.Message.Contains("fixture review write failure")) { failed = true; }
        finally
        {
            command.CommandText = "DROP TRIGGER reject_review_snapshot;";
            await command.ExecuteNonQueryAsync();
            // The failed engine has already released its resources. A fresh,
            // unstarted validation instance lets the fixture clean up safely.
            fixture.NewEngine();
        }
        Require(failed, "Engine disposal reported success after journal persistence failed.");
        var retained = await fixture.Store.LoadReviewSnapshotAsync(fixture.Sources);
        Require(retained.Intents.Count == 1 && retained.Intents[0].Path == oldPath,
            "A failed engine snapshot erased the old journal or claimed to persist new intent.");
    }

    private static ReviewOwner Owner(SourceFolder source) => new(source.Id, PathPolicy.Normalize(source.Path));
    private static ReviewIntent FileIntent(SourceFolder source, string path) => new(Owner(source), ReviewScope.Path,
        PathPolicy.Normalize(path), ReviewFlags.Content | ReviewFlags.ChangedSinceBaseline);
    private static async Task SeedAsync(ArchiveStore store, IReadOnlyList<SourceFolder> sources, params ReviewIntent[] intents)
    {
        var owned = await store.LoadReviewSnapshotAsync(sources);
        await store.ReplaceReviewSnapshotAsync(new ReviewSnapshot(owned.LoadedOwners, intents));
    }

    private static async Task WaitAsync(Func<Task<bool>> condition, string message = "The real-event journal fixture did not settle.", int seconds = 5)
    {
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(seconds)) { if (await condition()) return; await Task.Delay(25); }
        throw new Exception(message);
    }

    private static void Require(bool condition, string message) { if (!condition) throw new Exception(message); }
}
