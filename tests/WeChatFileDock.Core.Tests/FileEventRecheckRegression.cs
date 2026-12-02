using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using WeChatFileDock.Core;

internal static class FileEventRecheckRegression
{
    private static ArchiveOptions Options => new()
    {
        StabilityInterval = TimeSpan.FromMilliseconds(10), StableSamples = 1,
        RetryCount = 1, RescanInterval = TimeSpan.FromHours(1)
    };

    public static async Task SameSignatureEvents()
    {
        await using var fixture = await Fixture.Create(Options);
        var path = await fixture.Write("report.txt", "original-A");
        var timestamp = new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(path, timestamp);
        var observed = new ConcurrentQueue<string>();
        using var observer = Observe(fixture.Source, observed);
        await fixture.Engine.StartAsync();
        await WaitAsync(async () => (await fixture.Store.StatisticsAsync()).Count == 1 && fixture.Engine.PendingCount == 0);

        fixture.Engine.Pause();
        var replacement = await fixture.Write("replacement.tmp", "changed--B");
        File.SetLastWriteTimeUtc(replacement, timestamp);
        File.Move(replacement, path, overwrite: true);
        await WaitAsync(() => Task.FromResult(observed.Any(e => e == "Renamed:report.txt") && fixture.Engine.PendingCount > 0));
        Require(new FileInfo(path).Length == 10 && File.GetLastWriteTimeUtc(path) == timestamp, "Replacement did not preserve the original signature.");
        fixture.Engine.Resume();
        await WaitAsync(async () => (await fixture.Store.StatisticsAsync()).Count == 2 && fixture.Engine.PendingCount == 0, "A real replacement event with unchanged size/mtime lost its new content.");

        fixture.Engine.Pause();
        observed.Clear();
        await File.WriteAllTextAsync(path, "changed--C");
        File.SetLastWriteTimeUtc(path, timestamp);
        await WaitAsync(() => Task.FromResult(observed.Any(e => e == "Changed:report.txt") && fixture.Engine.PendingCount > 0));
        Require(new FileInfo(path).Length == 10 && File.GetLastWriteTimeUtc(path) == timestamp, "In-place edit did not restore the original signature.");
        fixture.Engine.Resume();
        await WaitAsync(async () => (await fixture.Store.StatisticsAsync()).Count == 3 && fixture.Engine.PendingCount == 0, "A real Changed event with unchanged size/mtime lost its new content.");
        var rows = await fixture.Store.QueryAsync();
        var contents = await Task.WhenAll(rows.Select(row => File.ReadAllTextAsync(row.ArchivePath)));
        Require(contents.Order().SequenceEqual(new[] { "original-A", "changed--B", "changed--C" }.Order()), "Event verification lost or duplicated a content version.");
    }

    public static async Task IgnoreRules()
    {
        await using (var fixture = await Fixture.Create(Options))
        {
            var path = await fixture.Write("ignored.txt", "original-A");
            var timestamp = File.GetLastWriteTimeUtc(path);
            await fixture.Engine.StartAsync();
            await WaitAsync(async () => (await fixture.Store.StatisticsAsync()).Count == 1 && fixture.Engine.PendingCount == 0);
            await fixture.Store.DeleteAsync((await fixture.Store.QueryAsync()).Single().Id);
            await EditWhilePausedAsync(fixture, path, "original-A", timestamp);
            fixture.Engine.Resume();
            await WaitAsync(() => Task.FromResult(fixture.Engine.PendingCount == 0));
            Require((await fixture.Store.QueryAsync()).Count == 0, "A duplicate content event revived an ignored version.");
            await EditWhilePausedAsync(fixture, path, "changed--B", timestamp);
            fixture.Engine.Resume();
            await WaitAsync(async () => (await fixture.Store.StatisticsAsync()).Count == 1 && fixture.Engine.PendingCount == 0);
            var row = (await fixture.Store.QueryAsync()).Single();
            Require(await File.ReadAllTextAsync(row.ArchivePath) == "changed--B" && (await fixture.Store.StatisticsAsync()).IgnoredCount == 1,
                "Ignoring an old content version also ignored its same-signature replacement.");
        }
        await using (var fixture = await Fixture.Create(Options))
        {
            var path = await fixture.Write("failed.txt", "original-A");
            var timestamp = File.GetLastWriteTimeUtc(path);
            var blocker = Path.Combine(fixture.Archive, "account", "Document");
            Directory.CreateDirectory(Path.GetDirectoryName(blocker)!);
            await File.WriteAllTextAsync(blocker, "blocks the archive directory");
            await fixture.Engine.ArchiveFileAsync(path, "account");
            var failed = (await fixture.Store.QueryAsync()).Single();
            Require(failed.ContentHash.Length == 0 && failed.ArchivePath.Length == 0, "Expected a path-wide failed-task ignore fixture.");
            await fixture.Store.DeleteAsync(failed.Id);
            File.Delete(blocker);
            await fixture.Engine.StartAsync();
            await WaitAsync(() => Task.FromResult(fixture.Engine.PendingCount == 0 && !fixture.Engine.CurrentScanProgress.IsScanning));
            await EditWhilePausedAsync(fixture, path, "changed--B", timestamp);
            fixture.Engine.Resume();
            await WaitAsync(() => Task.FromResult(fixture.Engine.PendingCount == 0));
            Require((await fixture.Store.QueryAsync()).Count == 0 && (await fixture.Store.StatisticsAsync()).IgnoredCount == 1,
                "A file event bypassed a path-wide ignore for a deleted failed task.");
            await fixture.Store.ReimportIgnoredAsync();
            await fixture.Engine.ScanAsync();
            await WaitAsync(async () => (await fixture.Store.StatisticsAsync()).Count == 1 && fixture.Engine.PendingCount == 0);
        }
    }

    public static async Task BaselineAndOrdinaryScan()
    {
        await using var fixture = await Fixture.Create(Options);
        var path = await fixture.Write("group/report.txt", "original-A");
        var timestamp = File.GetLastWriteTimeUtc(path);
        var events = new ConcurrentQueue<string>();
        using var observer = Observe(fixture.Source, events);
        await fixture.Engine.StartAsync(importExisting: false);
        await WaitAsync(() => Task.FromResult(fixture.Engine.PendingCount == 0 && !fixture.Engine.CurrentScanProgress.IsScanning));

        Directory.SetLastWriteTimeUtc(Path.GetDirectoryName(path)!, DateTime.UtcNow.AddSeconds(1));
        await WaitAsync(() => Task.FromResult(events.Any(e => e == "Changed:group")));
        await Task.Delay(100);
        await WaitAsync(() => Task.FromResult(fixture.Engine.PendingCount == 0));
        await fixture.Engine.ScanAsync();
        await WaitAsync(() => Task.FromResult(fixture.Engine.PendingCount == 0));
        Require((await fixture.Store.QueryAsync()).Count == 0, "Directory metadata events or ordinary scans imported a skipped baseline.");

        await EditWhilePausedAsync(fixture, path, "changed--B", timestamp);
        fixture.Engine.Resume();
        await WaitAsync(async () => (await fixture.Store.StatisticsAsync()).Count == 1 && fixture.Engine.PendingCount == 0);
        Require(await File.ReadAllTextAsync((await fixture.Store.QueryAsync()).Single().ArchivePath) == "changed--B",
            "An explicit post-baseline file change was treated as a permanent path ignore.");

        // Metadata-only rescans must not try to read an already archived source.
        using (var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await fixture.Engine.ScanAsync();
            await WaitAsync(() => Task.FromResult(fixture.Engine.PendingCount == 0));
            var rows = await fixture.Store.QueryAsync();
            Require(rows.Count == 1 && rows[0].Status == "Archived", "An ordinary scan re-read a stable exclusively locked source.");
        }

        var staging = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        using var archiveObserver = new FileSystemWatcher(fixture.Archive, ".wfd-*.partial") { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.FileName };
        archiveObserver.Created += (_, e) => staging.TryAdd(e.FullPath, 0);
        archiveObserver.EnableRaisingEvents = true;
        fixture.Engine.Pause();
        events.Clear();
        for (int i = 0; i < 40; i++) File.SetLastWriteTimeUtc(path, timestamp);
        await WaitAsync(() => Task.FromResult(events.Any(e => e.StartsWith("Changed:", StringComparison.Ordinal)) && fixture.Engine.PendingCount > 0));
        await Task.Delay(100);
        fixture.Engine.Resume();
        await WaitAsync(() => Task.FromResult(fixture.Engine.PendingCount == 0));
        await Task.Delay(100);
        Require(staging.Count is >= 1 and <= 2, "A duplicate event burst did not coalesce into a bounded content check.");
        Require((await fixture.Store.QueryAsync()).Count == 1, "Duplicate events published duplicate versions.");
    }

    public static async Task CancelledScanRetainsMergedEvent()
    {
        await using var fixture = await Fixture.Create(Options);
        var path = await fixture.Write("report.txt", "original-A");
        var timestamp = File.GetLastWriteTimeUtc(path);
        await fixture.Engine.StartAsync(importExisting: false);
        await WaitAsync(() => Task.FromResult(fixture.Engine.PendingCount == 0 && !fixture.Engine.CurrentScanProgress.IsScanning));
        Require((await fixture.Store.StatisticsAsync()).Count == 0, "The old file was not skipped for this baseline fixture.");
        fixture.Engine.Pause();
        // Empty directories fill the real bounded event queue without thousands
        // of SQLite writes or large files. One item is held by the paused worker.
        for (int i = 0; i < 4097; i++)
        {
            Directory.CreateDirectory(Path.Combine(fixture.Source, "arrival-" + i.ToString("D4")));
            if (i % 100 == 99) await WaitAsync(() => Task.FromResult(fixture.Engine.PendingCount >= i + 1));
        }
        await WaitAsync(() => Task.FromResult(fixture.Engine.PendingCount == 4097));
        var scan = fixture.Engine.ScanAsync();
        await WaitAsync(() => Task.FromResult(fixture.Engine.PendingCount == 4098 && fixture.Engine.CurrentScanProgress.IsScanning));
        var events = new ConcurrentQueue<string>();
        using var observer = Observe(fixture.Source, events);
        await File.WriteAllTextAsync(path, "changed--B");
        File.SetLastWriteTimeUtc(path, timestamp);
        await WaitAsync(() => Task.FromResult(events.Any(e => e == "Changed:report.txt")));
        await WaitAsync(() => Task.FromResult(HasReceivedReview(fixture.Engine,path)));
        fixture.Engine.CancelScan();
        await scan;
        Require(fixture.Engine.PendingCount == 4097, "Cancelled queue write did not release only its own pending entry.");
        Require(HasReceivedReview(fixture.Engine,path),"Cancelling the blocked queue write discarded the received content review.");
        fixture.Engine.Resume();
        await WaitAsync(() => Task.FromResult(fixture.Engine.PendingCount == 0), seconds: 20);
        // A healthy watcher remains alive across scans. A later notification from
        // the same real write may replay B before the explicit fallback scan.
        Require((await fixture.Store.StatisticsAsync()).Count <= 1, "Received event recovery duplicated the archived replacement.");
        await fixture.Engine.ScanAsync();
        await WaitAsync(async () => (await fixture.Store.StatisticsAsync()).Count == 1 && fixture.Engine.PendingCount == 0);
        var row = (await fixture.Store.QueryAsync()).Single();
        Require(await File.ReadAllTextAsync(row.ArchivePath) == "changed--B", "The forced rescan lost the specific post-baseline file change.");
    }

    private static bool HasReceivedReview(ArchiveEngine engine,string path)
    {
        const System.Reflection.BindingFlags flags=System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic;
        var gate=typeof(ArchiveEngine).GetField("_queueLock",flags)!.GetValue(engine)!;
        var events=(System.Collections.IDictionary)typeof(ArchiveEngine).GetField("_unverifiedEvents",flags)!.GetValue(engine)!;
        lock(gate) return events.Contains(path);
    }

    public static async Task FailedReviewSurvivesRestart()
    {
        foreach (var skipExisting in new[] { false, true })
        {
            await using var fixture = await Fixture.Create(Options);
            var path = await fixture.Write("report.txt", "original-A");
            var timestamp = File.GetLastWriteTimeUtc(path);
            await fixture.Engine.StartAsync(importExisting: !skipExisting);
            await WaitAsync(async () => (await fixture.Store.StatisticsAsync()).Count == (skipExisting ? 0 : 1) &&
                fixture.Engine.PendingCount == 0 && !fixture.Engine.CurrentScanProgress.IsScanning);
            await EditWhilePausedAsync(fixture, path, "changed--B", timestamp);
            using (var blocked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                fixture.Engine.Resume();
                await WaitAsync(async () => (await fixture.Store.QueryAsync()).Any(row => row.Status == "Failed") && fixture.Engine.PendingCount == 0);
                await fixture.StopEngine();
            }
            // No new write notification occurs after unlocking. A fresh engine has
            // only the persisted Failed row and its ordinary initial scan to recover.
            fixture.NewEngine();
            await fixture.Engine.StartAsync(importExisting: !skipExisting);
            await WaitAsync(async () => (await fixture.Store.StatisticsAsync()).Count == (skipExisting ? 1 : 2) && fixture.Engine.PendingCount == 0,
                "Restarted ordinary scanning forgot a failed same-signature content review.");
            var rows = await fixture.Store.QueryAsync();
            Require(rows.All(row => row.Status == "Archived"), "A completed content review retained a stale failure.");
            var bytes = await Task.WhenAll(rows.Select(row => File.ReadAllTextAsync(row.ArchivePath)));
            Require(bytes.Contains("changed--B"), "The persisted retry did not retain the replacement content.");
        }
    }

    private static async Task EditWhilePausedAsync(Fixture fixture, string path, string content, DateTime timestamp)
    {
        fixture.Engine.Pause();
        await File.WriteAllTextAsync(path, content);
        File.SetLastWriteTimeUtc(path, timestamp);
        await WaitAsync(() => Task.FromResult(fixture.Engine.PendingCount > 0));
    }

    private static FileSystemWatcher Observe(string source, ConcurrentQueue<string> observed)
    {
        var watcher = new FileSystemWatcher(source) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size };
        watcher.Changed += (_, e) => observed.Enqueue("Changed:" + e.Name);
        watcher.Renamed += (_, e) => observed.Enqueue("Renamed:" + e.Name);
        watcher.EnableRaisingEvents = true;
        return watcher;
    }

    private static async Task WaitAsync(Func<Task<bool>> condition, string message = "Required file event was not observed.", int seconds = 5)
    {
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(seconds)) { if (await condition()) return; await Task.Delay(25); }
        throw new Exception(message);
    }

    private static void Require(bool condition, string message) { if (!condition) throw new Exception(message); }
}
