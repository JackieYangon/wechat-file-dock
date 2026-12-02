using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using WeChatFileDock.App.Services;
using WeChatFileDock.Core;

namespace WeChatFileDock.Services.Tests;

internal static class ReviewHandoffRegression
{
    public static async Task SuccessfulRecoveryCleanupAsync(string root)
    {
        var source=Path.Combine(root,"cleanup-source"); Directory.CreateDirectory(source);
        var first=Path.Combine(source,"first.txt"); var later=Path.Combine(source,"later.txt");
        await File.WriteAllTextAsync(first,"original-B"); await File.WriteAllTextAsync(later,"original-D");
        await File.WriteAllTextAsync(Path.Combine(source,"untouched.txt"),"unchanged skipped sibling");
        var timestamp=File.GetLastWriteTimeUtc(first); File.SetLastWriteTimeUtc(later,timestamp);
        await using var services=new AppServices(); await services.InitializeAsync();
        await services.ApplyAsync(new DockSettings
        {
            SetupComplete=true,ImportExisting=false,ArchiveRoot=Path.Combine(root,"cleanup-archive"),
            Sources=[new SourceFolder("cleanup",source,"isolated successful cleanup fixture")],
            Categories=[FileCategory.Document],Transparency=55
        });
        await AwaitInitialScanAsync(services.Engine!);
        await WaitAsync(()=>Task.FromResult(!services.Engine!.CurrentScanProgress.IsScanning && services.Engine.PendingCount==0));
        services.TogglePause();
        await File.WriteAllTextAsync(first,"changed--B"); File.SetLastWriteTimeUtc(first,timestamp);
        await WaitAsync(()=>Task.FromResult(services.Engine!.PendingCount>0));
        var predecessor=services.Engine;
        using var connection=new SqliteConnection("Data Source="+services.Store.DatabasePath);
        await connection.OpenAsync();
        connection.CreateCollation("WFD_PATH",(left,right)=>StringComparer.OrdinalIgnoreCase.Compare(left,right));
        using(var trigger=connection.CreateCommand())
        {
            trigger.CommandText="CREATE TRIGGER reject_handoff_save BEFORE INSERT ON review_intents BEGIN SELECT RAISE(ABORT,'owned handoff insertion failure'); END;";
            await trigger.ExecuteNonQueryAsync();
        }
        bool injected=false;
        ArchiveEngine? hooked=null;
        services.Changed+=(_,_)=>
        {
            var recovery=services.Engine;
            if(recovery is null || ReferenceEquals(recovery,predecessor) || ReferenceEquals(recovery,hooked)) return;
            hooked=recovery;
            // The preserved Pause event exposes the replacement before Start.
            // Observe the exact final Start notification instead of racing the
            // mutable service status against concurrent background scan reports.
            recovery.StatusChanged+=(_,message)=>
            {
                if(injected || !message.StartsWith("正在监控；",StringComparison.Ordinal)) return;
                injected=true;
                using(var drop=connection.CreateCommand()) { drop.CommandText="DROP TRIGGER reject_handoff_save;"; drop.ExecuteNonQuery(); }
                File.WriteAllText(later,"changed--D"); File.SetLastWriteTimeUtc(later,timestamp);
                // The path was already queued by the initial scan. Observe the
                // private event map read-only to confirm this real new event.
                WaitForAcceptedEvent(recovery,later);
                throw new InvalidOperationException("owned recovery tail failure");
            };
        };
        Exception? rejected=null;
        try
        {
            var candidate=JsonSerializer.Deserialize<DockSettings>(JsonSerializer.Serialize(services.Settings))!;
            candidate.Transparency=42;
            try { await services.ApplyAsync(candidate); }
            catch(Exception error) when(ContainsFixtureFailure(error)) { rejected=error; }
        }
        finally
        {
            using var drop=connection.CreateCommand(); drop.CommandText="DROP TRIGGER IF EXISTS reject_handoff_save;";
            await drop.ExecuteNonQueryAsync();
        }
        Require(injected && rejected is AggregateException failures && failures.Flatten().InnerExceptions.Any(error=>error.Message=="owned recovery tail failure"),
            "The recovery Start did not fail after accepting the newer real file event.");
        Require(services.Engine is null && services.Settings.Transparency==55,"Failed recovery unexpectedly left an active engine or committed candidate settings.");
        Require(new FileInfo(later).Length==10 && File.GetLastWriteTimeUtc(later)==timestamp,"The newer skipped-file change did not keep its metadata signature.");
        var beforeExit=await JournalPaths();
        Require(beforeExit.Count==2 && beforeExit.Contains(first) && beforeExit.Contains(later),"Successful recovery cleanup did not save both received reviews.");
        await services.DisposeAsync();
        var afterExit=await JournalPaths();
        Require(afterExit.Count==2 && afterExit.Contains(first) && afterExit.Contains(later),
            "Final service disposal replayed an old accepted token over the newer successful cleanup snapshot.");
        Console.WriteLine("HANDOFF_CLEANUP journalBeforeExit=2 journalAfterExit=2");

        await using var restarted=new AppServices(); await restarted.InitializeAsync();
        await AwaitInitialScanAsync(restarted.Engine!);
        await WaitAsync(()=>Task.FromResult(!restarted.Engine!.CurrentScanProgress.IsScanning && restarted.Engine.PendingCount==0),20);
        var rows=await restarted.Store.QueryAsync();
        Require(rows.Count==2 && rows.All(row=>row.Status=="Archived") && rows.All(row=>row.OriginalName!="untouched.txt"),
            "Restart lost a received review or imported the unchanged skipped sibling.");
        foreach(var path in new[]{first,later})
            Require(rows.Single(row=>row.SourcePath==path).ContentHash==await ArchiveEngine.HashAsync(path),"Restart did not archive the correct same-signature replacement.");
        Console.WriteLine("HANDOFF_CLEANUP_RESTARTED archived=2 untouchedBaselineSkipped=True");

        async Task<List<string>> JournalPaths()
        {
            using var query=connection.CreateCommand(); query.CommandText="SELECT path FROM review_intents WHERE scope=1";
            using var reader=await query.ExecuteReaderAsync(); var result=new List<string>();
            while(await reader.ReadAsync()) result.Add(reader.GetString(0)); return result;
        }
    }

    private static async Task AwaitInitialScanAsync(ArchiveEngine engine)
    {
        // A scheduled scan can still have IsScanning=false and PendingCount=0.
        // Await the actual startup scan read-only before asserting idle/replay state.
        const System.Reflection.BindingFlags flags=System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic;
        var initial=(Task?)typeof(ArchiveEngine).GetField("_initialScan",flags)!.GetValue(engine);
        Require(initial is not null,"The started engine did not schedule its initial scan.");
        await initial!.WaitAsync(TimeSpan.FromSeconds(20));
    }

    private static void WaitForAcceptedEvent(ArchiveEngine engine,string path)
    {
        const System.Reflection.BindingFlags flags=System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic;
        var gate=typeof(ArchiveEngine).GetField("_queueLock",flags)!.GetValue(engine)!;
        var events=(System.Collections.IDictionary)typeof(ArchiveEngine).GetField("_unverifiedEvents",flags)!.GetValue(engine)!;
        var timer=Stopwatch.StartNew();
        while(timer.Elapsed<TimeSpan.FromSeconds(5))
        {
            lock(gate) if(events.Contains(path)) return;
            Thread.Sleep(10);
        }
        throw new TimeoutException("The recovery engine did not accept the real later-file change.");
    }

    public static async Task FailedPreviousSaveAsync(string root)
    {
        var source=Path.Combine(root,"handoff-source");
        Directory.CreateDirectory(source);
        var path=Path.Combine(source,"report.txt");
        await File.WriteAllTextAsync(path,"original-A");
        await File.WriteAllTextAsync(Path.Combine(source,"untouched.txt"),"untouched skipped sibling");
        var timestamp=File.GetLastWriteTimeUtc(path);
        await using var services=new AppServices();
        await services.InitializeAsync();
        await services.ApplyAsync(new DockSettings
        {
            SetupComplete=true,ImportExisting=false,ArchiveRoot=Path.Combine(root,"handoff-archive"),
            Sources=[new SourceFolder("handoff",source,"isolated journal handoff fixture")],
            Categories=[FileCategory.Document],Transparency=55
        });
        await AwaitInitialScanAsync(services.Engine!);
        await WaitAsync(()=>Task.FromResult(!services.Engine!.CurrentScanProgress.IsScanning && services.Engine.PendingCount==0));
        Require((await services.Store.QueryAsync()).Count==0,"The fixture did not establish its opt-out baseline.");
        services.TogglePause();
        await File.WriteAllTextAsync(path,"changed--B");
        File.SetLastWriteTimeUtc(path,timestamp);
        await WaitAsync(()=>Task.FromResult(services.Engine!.PendingCount>0));
        Require(new FileInfo(path).Length==10 && File.GetLastWriteTimeUtc(path)==timestamp,"Replacement changed its metadata signature.");
        var originalSettings=await File.ReadAllBytesAsync(SettingsStore.SettingsPath);
        var predecessor=services.Engine;

        using var connection=new SqliteConnection("Data Source="+services.Store.DatabasePath);
        await connection.OpenAsync();
        connection.CreateCollation("WFD_PATH",(left,right)=>StringComparer.OrdinalIgnoreCase.Compare(left,right));
        long priorRows=await JournalRows();
        using(var trigger=connection.CreateCommand())
        {
            trigger.CommandText="CREATE TRIGGER reject_handoff_save BEFORE INSERT ON review_intents BEGIN SELECT RAISE(ABORT,'owned handoff insertion failure'); END;";
            await trigger.ExecuteNonQueryAsync();
        }
        Exception? rejected=null;
        try
        {
            var candidate=JsonSerializer.Deserialize<DockSettings>(JsonSerializer.Serialize(services.Settings))!;
            candidate.Transparency=42;
            try { await services.ApplyAsync(candidate); }
            catch(Exception error) when(ContainsFixtureFailure(error)) { rejected=error; }
            Require(rejected is not null,"The real predecessor journal failure was not surfaced by ApplyAsync.");
            Require(await JournalRows()==priorRows,"Rejected replacement changed the previous journal rows.");
            Require(services.Engine?.IsRunning==true && services.Engine.IsPaused && !ReferenceEquals(predecessor,services.Engine),
                "Rollback did not restore a distinct paused monitor.");
            Require(CountFixtureFailures(rejected!)==1,
                "The same failed predecessor disposal was counted again as a rollback failure.");
            var restoredSettings=await File.ReadAllBytesAsync(SettingsStore.SettingsPath);
            Require(services.Settings.Transparency==55 && originalSettings.SequenceEqual(restoredSettings),
                "Journal failure committed candidate settings or changed the exact rollback bytes.");
            Console.WriteLine("HANDOFF_REJECTED error="+rejected!.GetType().Name+" oldJournalRows="+priorRows+" restoredPaused="+services.Engine!.IsPaused);
        }
        finally
        {
            using var drop=connection.CreateCommand(); drop.CommandText="DROP TRIGGER reject_handoff_save;";
            await drop.ExecuteNonQueryAsync();
        }

        services.TogglePause();
        await services.ScanAsync();
        await WaitAsync(()=>Task.FromResult(!services.Engine!.CurrentScanProgress.IsScanning && services.Engine.PendingCount==0),20);
        var rows=await services.Store.QueryAsync();
        Console.WriteLine("HANDOFF_RESUMED archived="+rows.Count+" pending="+services.Engine!.PendingCount+" names="+string.Join(",",rows.Select(row=>row.OriginalName)));
        Require(rows.Count==1 && rows[0].OriginalName=="report.txt" && rows[0].Status=="Archived" && await File.ReadAllTextAsync(rows[0].ArchivePath)=="changed--B",
            "Rollback discarded the received same-signature content review after predecessor journal persistence failed.");
        Require(await ArchiveEngine.HashAsync(path)==rows[0].ContentHash,"Handoff changed the received source content.");
        await services.DisposeAsync();

        await using var restarted=new AppServices();
        await restarted.InitializeAsync();
        await AwaitInitialScanAsync(restarted.Engine!);
        await WaitAsync(()=>Task.FromResult(!restarted.Engine!.CurrentScanProgress.IsScanning && restarted.Engine.PendingCount==0),20);
        var retained=await restarted.Store.QueryAsync();
        Require(retained.Count==1 && retained[0].ContentHash==rows[0].ContentHash,"Normal restart duplicated replay or lost the reviewed content.");
        Console.WriteLine("HANDOFF_RESTARTED archived=1 untouchedBaselineSkipped=True");

        async Task<long> JournalRows()
        {
            using var count=connection.CreateCommand(); count.CommandText="SELECT count(*) FROM review_intents";
            return (long)(await count.ExecuteScalarAsync())!;
        }
    }

    private static bool ContainsFixtureFailure(Exception error)=>CountFixtureFailures(error)>0;
    private static int CountFixtureFailures(Exception error)=>
        error is SqliteException sqlite && sqlite.Message.Contains("owned handoff insertion failure",StringComparison.Ordinal) ? 1 :
        error is AggregateException aggregate ? aggregate.InnerExceptions.Sum(CountFixtureFailures) :
        error.InnerException is not null ? CountFixtureFailures(error.InnerException) : 0;
    private static async Task WaitAsync(Func<Task<bool>> condition,int seconds=5)
    {
        var timer=Stopwatch.StartNew();
        while(timer.Elapsed<TimeSpan.FromSeconds(seconds)) { if(await condition()) return; await Task.Delay(25); }
        throw new TimeoutException("The isolated handoff fixture did not reach its real watcher state.");
    }
    private static void Require(bool condition,string message) { if(!condition) throw new InvalidOperationException(message); }
}
