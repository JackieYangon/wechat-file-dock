using System.Diagnostics;
using WeChatFileDock.Core;

internal static class RootWatcherRebindRegression
{
    public static async Task RootRecreationUsesEvents()
    {
        await using var fixture=await OwnedFixture.Create();
        await fixture.Write("baseline.txt","baseline");
        await fixture.Engine.StartAsync();
        await fixture.Archived("baseline.txt","baseline");
        await fixture.Quiet();

        string old=Path.Combine(fixture.Parent,"Source-old");
        Directory.Move(fixture.Source,old);
        Directory.CreateDirectory(fixture.Source);
        var first=Stopwatch.StartNew();
        await fixture.Write("first.txt","first replacement root file");
        await fixture.Archived("first.txt","first replacement root file");
        long firstMilliseconds=first.ElapsedMilliseconds;
        await fixture.Quiet();
        int beforeSecond=fixture.Scans;
        var second=Stopwatch.StartNew();
        await fixture.Write("second.txt","second real-time root file");
        await fixture.Archived("second.txt","second real-time root file");
        long secondMilliseconds=second.ElapsedMilliseconds;
        Require(fixture.Scans==beforeSecond,"The second file needed another scan instead of the replacement child watcher.");
        await fixture.Quiet();

        fixture.Engine.Pause();
        int beforeOldEvent=fixture.Scans;
        var oldEvent=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using(var observer=new FileSystemWatcher(old) { NotifyFilter=NotifyFilters.FileName|NotifyFilters.LastWrite })
        {
            observer.Created+=(_,e)=> { if(e.Name=="phantom.txt") oldEvent.TrySetResult(true); };
            observer.Changed+=(_,e)=> { if(e.Name=="phantom.txt") oldEvent.TrySetResult(true); };
            observer.EnableRaisingEvents=true;
            await File.WriteAllTextAsync(Path.Combine(old,"phantom.txt"),"outside the selected replacement root");
            await oldEvent.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(500);
            Require(fixture.Engine.PendingCount==0 && fixture.Scans==beforeOldEvent,"An old-root callback entered the replacement root's queue or triggered a scan.");
        }

        // A real root event starts repair; hold its public scan progress callback
        // so disposal deterministically overlaps repair waiting/scan ownership.
        var repairing=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release=new ManualResetEventSlim(false);
        int held=0;
        EventHandler<ScanProgress> hold=(_,p)=>
        {
            if(p.IsScanning && Interlocked.CompareExchange(ref held,1,0)==0)
            {
                repairing.TrySetResult(true);
                if(!release.Wait(TimeSpan.FromSeconds(8))) throw new TimeoutException("Repair fixture was not released.");
            }
        };
        fixture.Engine.ScanProgressChanged+=hold;
        try
        {
            Directory.Move(fixture.Source,Path.Combine(fixture.Parent,"Source-again"));
            Directory.CreateDirectory(fixture.Source);
            await fixture.Write("after-close.txt","retained for restart");
            await repairing.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var stopped=fixture.Stop();
            release.Set();
            await stopped.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { release.Set(); fixture.Engine.ScanProgressChanged-=hold; }
        var remaining=await fixture.Store.LoadReviewSnapshotAsync(fixture.Sources);
        Require(remaining.Intents.Any(i=>i.Scope==ReviewScope.Source),"Stopping accepted root repair lost the source review intent.");
        Require(remaining.Intents.All(i=>!i.Path.EndsWith("phantom.txt",StringComparison.OrdinalIgnoreCase)),"An old-root callback created a phantom review intent.");
        Console.WriteLine($"ROOT REBIND: one-hour periodic interval; first={firstMilliseconds}ms; second={secondMilliseconds}ms; second needed no scan; old-root event ignored; repair shutdown completed.");
    }

    public static async Task ParentReplacementRefreshesOnActualScan()
    {
        await using var fixture=await OwnedFixture.Create();
        await fixture.Write("baseline.txt","baseline");
        await fixture.Engine.StartAsync();
        await fixture.Archived("baseline.txt","baseline");
        await fixture.Quiet();
        // Windows may deny renaming an ancestor while a descendant directory
        // handle is open. First make this source unavailable outside its parent;
        // the root event removes the child binding but keeps the parent sentinel.
        Directory.Move(fixture.Source,Path.Combine(fixture.Root,"DetachedSource"));
        await Wait(()=>Task.FromResult(fixture.Engine.SourceWarning.Length>0),"The missing source was not observed before parent replacement.");
        await fixture.Quiet();
        Directory.Move(fixture.Parent,Path.Combine(fixture.Root,"InputParent-old"));
        Directory.CreateDirectory(fixture.Source);
        await fixture.Write("manual-first.txt","found by explicit fallback scan");
        await fixture.Quiet();
        int beforeManual=fixture.Scans;
        await fixture.Engine.ScanAsync();
        Require(fixture.Scans==beforeManual+1,"The explicit fallback scan did not actually acquire its scan gate.");
        await fixture.Archived("manual-first.txt","found by explicit fallback scan");
        await fixture.Quiet();
        int beforeSecond=fixture.Scans;
        await fixture.Write("parent-second.txt","child is bound under the new parent");
        await fixture.Archived("parent-second.txt","child is bound under the new parent");
        Require(fixture.Scans==beforeSecond,"A second fallback scan masked a stale child watcher.");
        await fixture.Quiet();
        // The refreshed parent sentinel must also observe a subsequent root swap.
        Directory.Move(fixture.Source,Path.Combine(fixture.Parent,"Source-old"));
        Directory.CreateDirectory(fixture.Source);
        await fixture.Write("parent-sentinel.txt","parent sentinel was refreshed too");
        await fixture.Archived("parent-sentinel.txt","parent sentinel was refreshed too");
        Console.WriteLine("PARENT FALLBACK: exactly one explicit scan refreshed both levels; later child/root events worked with a one-hour periodic interval.");
    }

    public static async Task ProvisionalWatcherPreservesContentReview()
    {
        await using var fixture=await OwnedFixture.Create();
        FileSystemWatcher? current=null;
        fixture.Engine.BeforeChildWatcherPublication=(watcher,_,_)=>current=watcher;
        string path=await fixture.Write("report.txt","original-A");
        var timestamp=new DateTime(2025,1,2,3,4,5,DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(path,timestamp);
        await fixture.Engine.StartAsync();
        await fixture.Archived("report.txt","original-A");
        await fixture.Quiet();
        fixture.Engine.Pause();
        current!.EnableRaisingEvents=false; // Force repair of an actually disabled stream.
        var enabled=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var publish=new ManualResetEventSlim(false);
        fixture.Engine.BeforeChildWatcherPublication=(_,previous,_)=>
        {
            Require(previous is not null,"Expected a healthy old child watcher for the publication fixture.");
            previous!.EnableRaisingEvents=false;
            enabled.TrySetResult(true);
            if(!publish.Wait(TimeSpan.FromSeconds(8))) throw new TimeoutException("Provisional publication fixture was not released.");
        };
        var scan=Task.Run(()=>fixture.Engine.ScanAsync());
        try
        {
            await enabled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await File.WriteAllTextAsync(path,"changed--B");
            File.SetLastWriteTimeUtc(path,timestamp);
            Require(new FileInfo(path).Length==10 && File.GetLastWriteTimeUtc(path)==timestamp,"The content fixture did not preserve its metadata signature.");
            await Wait(()=>Task.FromResult(fixture.Engine.PendingCount>0),"The enabled provisional watcher discarded its pre-publication event.");
            Require(!scan.IsCompleted,"Publication unexpectedly completed before the pending-event assertion.");
        }
        finally
        {
            fixture.Engine.BeforeChildWatcherPublication=null;
            publish.Set();
            await scan.WaitAsync(TimeSpan.FromSeconds(5));
        }
        fixture.Engine.Resume();
        await fixture.Archived("report.txt","changed--B");
        var rows=(await fixture.Store.QueryAsync()).Where(r=>r.OriginalName=="report.txt").ToArray();
        var bytes=await Task.WhenAll(rows.Select(r=>File.ReadAllTextAsync(r.ArchivePath)));
        Require(bytes.Order().SequenceEqual(new[]{"original-A","changed--B"}.Order()),"Healthy watcher refresh lost or duplicated a same-signature version.");
        Console.WriteLine("PROVISIONAL EVENT: old stream deliberately disabled; real equal-size/time write became pending before publish and retained B. Old-root late callbacks are covered separately.");
    }

    public static async Task HealthyRetirementKeepsDispatchedEvents()
    {
        await using var fixture=await OwnedFixture.Create();
        FileSystemWatcher? current=null;
        fixture.Engine.BeforeChildWatcherPublication=(candidate,_,_)=>Volatile.Write(ref current,candidate);
        string path=await fixture.Write("report.txt","original-A");
        var timestamp=new DateTime(2025,1,2,3,4,5,DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(path,timestamp);
        await fixture.Engine.StartAsync();
        await fixture.Archived("report.txt","original-A");
        await fixture.Quiet();
        var old=Volatile.Read(ref current) ?? throw new Exception("No real child watcher was captured.");
        var delayed=new DelayedDispatch();
        old.SynchronizingObject=delayed;
        fixture.Engine.Pause();
        try
        {
            // All filesystem mutations finish before opening the replacement watcher.
            // Its stream cannot substitute for the old stream's already dispatched event.
            await File.WriteAllTextAsync(path,"changed--B");
            File.SetLastWriteTimeUtc(path,timestamp);
            await Wait(()=>Task.FromResult(delayed.Notifications>0),"The old real watcher did not queue a delayed file notification.");
            Require(new FileInfo(path).Length==10 && File.GetLastWriteTimeUtc(path)==timestamp,"The delayed event fixture changed metadata.");
            old.EnableRaisingEvents=false;
            await fixture.Engine.ScanAsync();
            Require(!ReferenceEquals(old,Volatile.Read(ref current)),"The healthy scan did not replace the old watcher.");
            delayed.Release();
            fixture.Engine.Resume();
            await fixture.Archived("report.txt","changed--B");
            await fixture.Quiet();
            Require(delayed.Faults.Count==0,"A delayed old callback threw during delivery.");
            var rows=(await fixture.Store.QueryAsync()).Where(r=>r.OriginalName=="report.txt").ToArray();
            var content=await Task.WhenAll(rows.Select(r=>File.ReadAllTextAsync(r.ArchivePath)));
            Require(content.Order().SequenceEqual(new[]{"original-A","changed--B"}.Order()),"Healthy retirement discarded or duplicated a delivered same-signature change.");
            Console.WriteLine($"LATE OLD EVENT: {delayed.Notifications} real notifications held before replacement; delivered after retirement; both A and B retained.");
        }
        finally { delayed.Release(); fixture.Engine.BeforeChildWatcherPublication=null; }
    }

    public static async Task HealthyParentRetirementKeepsRootEvents()
    {
        await using var fixture=await OwnedFixture.Create();
        FileSystemWatcher? parent=null;
        fixture.Engine.BeforeChildWatcherPublication=(_,_,candidate)=>Volatile.Write(ref parent,candidate);
        string path=await fixture.Write("report.txt","original-A");
        var timestamp=new DateTime(2025,1,2,3,4,5,DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(path,timestamp);
        await fixture.Engine.StartAsync();
        await fixture.Archived("report.txt","original-A");
        await fixture.Quiet();
        var old=Volatile.Read(ref parent) ?? throw new Exception("No real parent sentinel was captured.");
        var delayed=new DelayedDispatch("Source");
        old.SynchronizingObject=delayed;
        fixture.Engine.Pause();
        try
        {
            Directory.Move(fixture.Source,Path.Combine(fixture.Parent,"Source-old"));
            Directory.CreateDirectory(fixture.Source);
            await fixture.Write("report.txt","changed--B");
            File.SetLastWriteTimeUtc(path,timestamp);
            await Wait(()=>Task.FromResult(delayed.Notifications>=2),"The old parent did not queue the real rename/create root notifications.");
            Require(new FileInfo(path).Length==10 && File.GetLastWriteTimeUtc(path)==timestamp,"The replaced-root content did not preserve its metadata signature.");
            old.EnableRaisingEvents=false;
            await fixture.Engine.ScanAsync();
            Require(!ReferenceEquals(old,Volatile.Read(ref parent)),"The scan did not retire the old parent sentinel.");
            int beforeRelease=fixture.Scans;
            delayed.Release();
            fixture.Engine.Resume();
            await fixture.Archived("report.txt","changed--B");
            await fixture.Quiet();
            Require(fixture.Scans>beforeRelease && delayed.Faults.Count==0,"A delayed parent notification did not request a safe source review.");
            var rows=(await fixture.Store.QueryAsync()).Where(r=>r.OriginalName=="report.txt").ToArray();
            var content=await Task.WhenAll(rows.Select(r=>File.ReadAllTextAsync(r.ArchivePath)));
            Require(content.Order().SequenceEqual(new[]{"original-A","changed--B"}.Order()),"Healthy parent retirement discarded or duplicated replacement content.");
            Console.WriteLine($"LATE PARENT EVENT: {delayed.Notifications} real root notifications delivered after retirement; event-driven review retained A and B without a second manual scan.");
        }
        finally { delayed.Release(); fixture.Engine.BeforeChildWatcherPublication=null; }
    }

    public static async Task HealthyScanPreservesUndispatchedNativeEvents()
    {
        await using var fixture=await OwnedFixture.Create();
        FileSystemWatcher? current=null;
        fixture.Engine.BeforeChildWatcherPublication=(watcher,_,_)=>current=watcher;
        string path=await fixture.Write("report.txt","original-A");
        var timestamp=new DateTime(2025,1,2,3,4,5,DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(path,timestamp);
        await fixture.Engine.StartAsync();
        await fixture.Archived("report.txt","original-A");
        await fixture.Quiet();
        var old=current ?? throw new Exception("No real child watcher was captured.");
        await fixture.Engine.ScanAsync();
        Require(ReferenceEquals(old,current),"A healthy manual scan replaced the unchanged directory handle.");
        await fixture.Quiet();
        fixture.Engine.Pause();
        int delivered=0;
        old.Changed+=(_,e)=> { if(e.FullPath==path) Interlocked.Increment(ref delivered); };

        await Task.Factory.StartNew(()=>
        {
            ThreadPool.GetMinThreads(out int minWorkers,out int minIo);
            ThreadPool.GetMaxThreads(out int maxWorkers,out int maxIo);
            using var gate=new ManualResetEventSlim(false);
            using var held=new ManualResetEventSlim(false);
            const System.Reflection.BindingFlags flags=System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic;
            var scanGate=(SemaphoreSlim)typeof(ArchiveEngine).GetField("_scanGate",flags)!.GetValue(fixture.Engine)!;
            try
            {
                Require(ThreadPool.SetMinThreads(1,1) && ThreadPool.SetMaxThreads(1,1),"Could not control real native event dispatch.");
                ThreadPool.QueueUserWorkItem(_=> { held.Set(); gate.Wait(TimeSpan.FromSeconds(8)); });
                Require(held.Wait(TimeSpan.FromSeconds(5)),"The native dispatch fixture did not hold its worker.");
                File.WriteAllText(path,"changed--B"); File.SetLastWriteTimeUtc(path,timestamp);
                Require(Volatile.Read(ref delivered)==0,"Native event was dispatched before the controlled health check.");
                // The public scan runs this exact health step under this gate. Invoke
                // it synchronously while native callbacks are queued, so an unsafe
                // retirement cannot be masked by a callback winning the race.
                Require(scanGate.Wait(0),"A background scan overlapped the controlled health check.");
                try
                {
                    var check=(Task)typeof(ArchiveEngine).GetMethod("EnsureReadyWatchersAsync",flags)!.Invoke(fixture.Engine,new object[]{CancellationToken.None,true})!;
                    Require(check.IsCompleted,"The import-existing fixture's watcher health step unexpectedly awaited unrelated work.");
                    check.GetAwaiter().GetResult();
                }
                finally { scanGate.Release(); }
                Require(ReferenceEquals(old,current),"Healthy repair disposed a handle with native notifications awaiting dispatch.");
            }
            finally
            {
                gate.Set();
                ThreadPool.SetMaxThreads(maxWorkers,maxIo); ThreadPool.SetMinThreads(minWorkers,minIo);
            }
        },CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default);

        await Wait(()=>Task.FromResult(Volatile.Read(ref delivered)>0 && fixture.Engine.PendingCount>0),"The retained native stream did not deliver its queued real write.");
        fixture.Engine.Resume();
        await fixture.Archived("report.txt","changed--B");
        Console.WriteLine("NATIVE DISPATCH: healthy manual scan retained the exact handle; same-signature write queued before health check was delivered and B archived.");
    }

    private sealed class DelayedDispatch(string watchedName="report.txt") : System.ComponentModel.ISynchronizeInvoke
    {
        private readonly object _gate=new();
        private readonly Queue<(Delegate Method,object?[]? Args,TaskCompletionSource<object?> Completion)> _waiting=new();
        private bool _holding=true;
        private int _notifications;
        public int Notifications=>Volatile.Read(ref _notifications);
        public System.Collections.Concurrent.ConcurrentQueue<Exception> Faults { get; }=new();
        public bool InvokeRequired=>true;
        public IAsyncResult BeginInvoke(Delegate method,object?[]? args)
        {
            var completion=new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
            if(args is { Length: >1 } && args[1] is FileSystemEventArgs e &&
                (e.Name==watchedName || e is RenamedEventArgs renamed && renamed.OldName==watchedName))
                Interlocked.Increment(ref _notifications);
            lock(_gate)
            {
                if(_holding) { _waiting.Enqueue((method,args,completion)); return completion.Task; }
            }
            Complete(method,args,completion);
            return completion.Task;
        }
        public object? EndInvoke(IAsyncResult result)=>((Task<object?>)result).GetAwaiter().GetResult();
        public object? Invoke(Delegate method,object?[]? args)=>method.DynamicInvoke(args);
        public void Release()
        {
            (Delegate Method,object?[]? Args,TaskCompletionSource<object?> Completion)[] waiting;
            lock(_gate) { _holding=false; waiting=_waiting.ToArray(); _waiting.Clear(); }
            foreach(var item in waiting) Complete(item.Method,item.Args,item.Completion);
        }
        private void Complete(Delegate method,object?[]? args,TaskCompletionSource<object?> completion)
        {
            try { completion.TrySetResult(method.DynamicInvoke(args)); }
            catch(Exception ex) { Faults.Enqueue(ex); completion.TrySetException(ex); }
        }
    }

    private static async Task Wait(Func<Task<bool>> predicate,string message,int milliseconds=5000)
    {
        var timer=Stopwatch.StartNew();
        while(timer.ElapsedMilliseconds<milliseconds) { if(await predicate()) return; await Task.Delay(25); }
        throw new Exception(message);
    }
    private static void Require(bool condition,string message) { if(!condition) throw new Exception(message); }

    private sealed class OwnedFixture : IAsyncDisposable
    {
        private readonly string _base=Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        private readonly string _token=Guid.NewGuid().ToString("N");
        private Task? _stop;
        private int _scans;
        public int Scans=>Volatile.Read(ref _scans);
        public string Root { get; private set; }=null!;
        public string Parent=>Path.Combine(Root,"InputParent");
        public string Source=>Path.Combine(Parent,"Source");
        public string Archive=>Path.Combine(Root,"Archive");
        public ArchiveStore Store { get; private set; }=null!;
        public ArchiveEngine Engine { get; private set; }=null!;
        public IReadOnlyList<SourceFolder> Sources=>[new("fixture",Source,"owned root-rebinding fixture")];
        public static async Task<OwnedFixture> Create()
        {
            var fixture=new OwnedFixture();
            PathPolicy.RejectLinks(fixture._base);
            fixture.Root=Path.Combine(fixture._base,"wechat-file-dock-root-watch-"+Guid.NewGuid().ToString("N"));
            if(Directory.Exists(fixture.Root)) throw new IOException("Unexpected existing fixture.");
            Directory.CreateDirectory(fixture.Source);
            File.WriteAllText(Path.Combine(fixture.Root,".fixture-owner"),fixture._token);
            fixture.Store=new ArchiveStore(Path.Combine(fixture.Root,"index.sqlite"));
            await fixture.Store.InitializeAsync();
            fixture.Engine=new ArchiveEngine(fixture.Store,fixture.Archive,fixture.Sources,options:new ArchiveOptions
            { StabilityInterval=TimeSpan.FromMilliseconds(10),StableSamples=1,RetryCount=1,RescanInterval=TimeSpan.FromHours(1) });
            fixture.Engine.ScanProgressChanged+=(_,p)=> { if(p.IsScanning) Interlocked.Increment(ref fixture._scans); };
            return fixture;
        }
        public async Task<string> Write(string name,string text)
        { string path=Path.Combine(Source,name); await File.WriteAllTextAsync(path,text); return path; }
        public async Task Archived(string name,string text)
        {
            ArchiveRecord? found=null;
            await Wait(async()=>
            {
                foreach(var row in (await Store.QueryAsync()).Where(r=>r.OriginalName==name))
                    if(File.Exists(row.ArchivePath) && await File.ReadAllTextAsync(row.ArchivePath)==text) { found=row; return true; }
                return false;
            },"Expected real archived bytes were not retained: "+name);
            Require(found!.ContentHash==await ArchiveEngine.HashAsync(found.ArchivePath),"Archived bytes do not match the durable hash.");
        }
        public async Task Quiet()
        {
            int stable=-1; var quiet=Stopwatch.StartNew();
            await Wait(()=>
            {
                if(Engine.PendingCount!=0 || Engine.CurrentScanProgress.IsScanning || Scans!=stable)
                { stable=Scans; quiet.Restart(); return Task.FromResult(false); }
                return Task.FromResult(quiet.ElapsedMilliseconds>=500);
            },"Watcher fixture never reached observable scan/queue quiescence.");
        }
        public Task Stop()=>_stop??=Engine.DisposeAsync().AsTask();
        public async ValueTask DisposeAsync()
        {
            await Stop().WaitAsync(TimeSpan.FromSeconds(8));
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if(Path.GetDirectoryName(Path.GetFullPath(Root))!=_base ||
                !Path.GetFileName(Root).StartsWith("wechat-file-dock-root-watch-",StringComparison.Ordinal) ||
                File.ReadAllText(Path.Combine(Root,".fixture-owner"))!=_token) throw new InvalidOperationException("Unsafe fixture cleanup.");
            PathPolicy.RejectLinks(Root);
            Directory.Delete(Root,recursive:true);
        }
    }
}
