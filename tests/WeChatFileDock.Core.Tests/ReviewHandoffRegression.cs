using System.Diagnostics;
using Microsoft.Data.Sqlite;
using WeChatFileDock.Core;

internal static class ReviewHandoffRegression
{
    private static ArchiveOptions Options => new()
    {
        StabilityInterval = TimeSpan.FromMilliseconds(10), StableSamples = 1,
        RetryCount = 1, RescanInterval = TimeSpan.FromHours(1)
    };

    public static async Task FailedSaveReplaysObservedChange()
    {
        await using var fixture = await Fixture.Create(Options);
        var path = await fixture.Write("report.txt", "original-A");
        await fixture.Write("untouched.txt", "unchanged skipped sibling");
        var token = await CapturePausedChangesAsync(fixture, fixture.Sources, [path]);
        Require((await fixture.Store.LoadReviewSnapshotAsync(fixture.Sources)).Intents.Count == 0,
            "The rejected save unexpectedly persisted the observed change.");

        await using var successor = new ArchiveEngine(fixture.Store, fixture.Archive, fixture.Sources, options: Options);
        successor.AcceptReviewHandoff(token);
        successor.AcceptReviewHandoff(token);
        successor.Pause();
        await successor.StartAsync(importExisting: false);
        Reject(() => successor.AcceptReviewHandoff(token), "A running engine accepted a late handoff.");
        // Normal scanning also queues the untouched sibling while paused; its
        // Skipped decision is made by the worker after Resume.
        await WaitAsync(() => Task.FromResult(successor.PendingCount > 0 && !successor.CurrentScanProgress.IsScanning));
        successor.Resume();
        await WaitAsync(async () => (await fixture.Store.StatisticsAsync()).Count == 1 && Idle(successor));
        var row = (await fixture.Store.QueryAsync()).Single();
        Require(row.SourcePath == path && await File.ReadAllTextAsync(row.ArchivePath) == "changed--B",
            "The successor lost the observed same-signature content or imported an untouched skipped sibling.");
        await successor.DisposeAsync();
        Require(successor.UnpersistedReviewState is null &&
            (await fixture.Store.LoadReviewSnapshotAsync(fixture.Sources)).Intents.Count == 0,
            "A successful save retained failure state or resurrected already consumed accepted requests.");

        await using var restarted = new ArchiveEngine(fixture.Store, fixture.Archive, fixture.Sources, options: Options);
        await restarted.StartAsync(importExisting: false);
        await restarted.ScanAsync();
        await WaitAsync(() => Task.FromResult(Idle(restarted)));
        Require((await fixture.Store.StatisticsAsync()).Count == 1, "Handoff replay duplicated the archived version after restart.");
    }

    public static async Task IdentityAndPreloadFailure()
    {
        await using var fixture = await Fixture.Create(Options);
        var path = await fixture.Write("report.txt", "original-A");
        var token = await CapturePausedChangesAsync(fixture, fixture.Sources, [path]);
        foreach (var otherStore in new[] { new ArchiveStore(fixture.Db), new ArchiveStore(Path.Combine(fixture.Root, "other.sqlite")) })
        {
            await using var wrong = new ArchiveEngine(otherStore, fixture.Archive, fixture.Sources, options: Options);
            Reject(() => wrong.AcceptReviewHandoff(token), "A different store/database instance accepted the failed journal token.");
            Require(wrong.UnpersistedReviewState is null, "Rejected handoff mutated recipient ownership.");
        }

        var blockedRoot = Path.Combine(fixture.Root, "archive-path-is-a-file");
        await using var partial = new ArchiveEngine(fixture.Store, blockedRoot, fixture.Sources, options: Options);
        partial.AcceptReviewHandoff(token);
        await File.WriteAllTextAsync(blockedRoot, "synthetic startup obstacle");
        bool failed = false;
        try { await partial.StartAsync(importExisting: false); }
        catch (IOException) { failed = true; }
        Require(failed && partial.UnpersistedReviewState is not null,
            "A pre-load startup failure lost accepted state or did not reach the intended failure.");
        Reject(() => partial.AcceptReviewHandoff(token), "A failed first Start attempt reopened handoff acceptance.");
        await partial.DisposeAsync();
        Require(partial.UnpersistedReviewState is null, "A successful pre-load carrier save did not clear its failure state.");
        Require((await fixture.Store.LoadReviewSnapshotAsync(fixture.Sources)).Intents.Any(intent => intent.Path == path),
            "Disposal before journal Load discarded accepted ownership.");
        Reject(() => partial.AcceptReviewHandoff(token), "A disposed engine accepted a handoff.");
    }

    public static async Task DormantOwnersSurviveRepeatedFailure()
    {
        await using var fixture = await Fixture.Create(Options);
        var a = await fixture.Write("report.txt", "original-A");
        var second = new SourceFolder(fixture.Sources[0].Id, Path.Combine(fixture.Root, "other-source"), "Same ID, dormant root");
        Directory.CreateDirectory(second.Path);
        var b = Path.Combine(second.Path, "report.txt");
        await File.WriteAllTextAsync(b, "original-A");
        var sources = fixture.Sources.Concat([second]).ToArray();
        var token = await CapturePausedChangesAsync(fixture, sources, [a, b]);

        var activeOnly = new ArchiveEngine(fixture.Store, fixture.Archive, fixture.Sources, options: Options);
        activeOnly.AcceptReviewHandoff(token);
        activeOnly.Pause();
        await activeOnly.StartAsync(importExisting: false);
        await WaitAsync(() => Task.FromResult(activeOnly.PendingCount == 1 && !activeOnly.CurrentScanProgress.IsScanning));
        activeOnly.Resume();
        await WaitAsync(async () => (await fixture.Store.StatisticsAsync()).Count == 1 && Idle(activeOnly));
        Require((await fixture.Store.QueryAsync()).Single().SourcePath == a,
            "The recipient processed an unselected owner instead of carrying it dormant.");
        var secondToken = await FailDisposeAsync(activeOnly, fixture);

        await using var partial = new ArchiveEngine(fixture.Store, fixture.Archive, fixture.Sources, options: Options);
        partial.AcceptReviewHandoff(secondToken);
        partial.ScanProgressChanged += (_, progress) =>
        {
            if (progress.IsScanning) throw new InvalidOperationException("fixture stop after complete journal load");
        };
        bool failed = false;
        try { await partial.StartAsync(importExisting: false); }
        catch (InvalidOperationException ex) when (ex.Message == "fixture stop after complete journal load") { failed = true; }
        Require(failed && partial.UnpersistedReviewState is not null, "Partial Start dropped the complete inherited failed state.");
        await partial.DisposeAsync();
        var retained = await fixture.Store.LoadReviewSnapshotAsync(sources);
        Require(partial.UnpersistedReviewState is null && retained.Intents.Count == 1 && retained.Intents[0].Path == b,
            "The repeated handoff lost a dormant root or resurrected a verified active request.");

        await using var reselected = new ArchiveEngine(fixture.Store, fixture.Archive, sources, options: Options);
        await reselected.StartAsync(importExisting: false);
        await WaitAsync(async () => (await fixture.Store.StatisticsAsync()).Count == 2 && Idle(reselected));
        var rows = await fixture.Store.QueryAsync();
        Require(rows.Any(row => row.SourcePath == b) &&
            (await Task.WhenAll(rows.Select(row => File.ReadAllTextAsync(row.ArchivePath)))).All(text => text == "changed--B"),
            "Reselecting the carried root did not recover its observed version.");
    }

    private static async Task<ReviewHandoffState> CapturePausedChangesAsync(Fixture fixture, IReadOnlyList<SourceFolder> sources, string[] paths)
    {
        var origin = new ArchiveEngine(fixture.Store, fixture.Archive, sources, options: Options);
        try
        {
            await origin.StartAsync(importExisting: false);
            await WaitAsync(() => Task.FromResult(Idle(origin)));
            origin.Pause();
            foreach (var path in paths)
            {
                var timestamp = File.GetLastWriteTimeUtc(path);
                await File.WriteAllTextAsync(path, "changed--B");
                File.SetLastWriteTimeUtc(path, timestamp);
                Require(new FileInfo(path).Length == 10 && File.GetLastWriteTimeUtc(path) == timestamp,
                    "The event fixture did not preserve the original metadata signature.");
            }
            await WaitAsync(() => Task.FromResult(origin.PendingCount == paths.Length));
            return await FailDisposeAsync(origin, fixture);
        }
        catch
        {
            try { await origin.DisposeAsync(); } catch { /* Preserve the original fixture failure. */ }
            throw;
        }
    }

    private static async Task<ReviewHandoffState> FailDisposeAsync(ArchiveEngine engine, Fixture fixture)
    {
        using var connection = new SqliteConnection("Data Source=" + fixture.Db);
        await connection.OpenAsync();
        connection.CreateCollation("WFD_PATH", (left, right) => StringComparer.OrdinalIgnoreCase.Compare(left, right));
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TRIGGER reject_handoff_snapshot BEFORE INSERT ON review_intents BEGIN SELECT RAISE(ABORT,'fixture handoff write failure'); END;";
        await command.ExecuteNonQueryAsync();
        bool failed = false;
        try { await engine.DisposeAsync(); }
        catch (SqliteException ex) when (ex.Message.Contains("fixture handoff write failure")) { failed = true; }
        finally
        {
            command.CommandText = "DROP TRIGGER reject_handoff_snapshot;";
            await command.ExecuteNonQueryAsync();
        }
        Require(failed, "The real journal transaction did not fail as requested.");
        return engine.UnpersistedReviewState ?? throw new Exception("A real journal-save failure exposed no handoff state.");
    }

    private static bool Idle(ArchiveEngine engine)
    {
        const System.Reflection.BindingFlags flags=System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic;
        var initial=(Task?)typeof(ArchiveEngine).GetField("_initialScan",flags)!.GetValue(engine);
        return initial?.IsCompleted==true && engine.PendingCount==0 && !engine.CurrentScanProgress.IsScanning;
    }
    private static void Reject(Action action, string message)
    {
        try { action(); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return; }
        throw new Exception(message);
    }
    private static async Task WaitAsync(Func<Task<bool>> condition)
    {
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(5)) { if (await condition()) return; await Task.Delay(25); }
        throw new Exception("The real-event handoff fixture did not settle.");
    }
    private static void Require(bool condition, string message) { if (!condition) throw new Exception(message); }
}
