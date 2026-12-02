using System.Security.Cryptography;
using System.Threading.Channels;
namespace WeChatFileDock.Core;

public sealed class ArchiveEngine : IAsyncDisposable
{
    private readonly ArchiveStore _store;
    private readonly string _root;
    private readonly IReadOnlyList<SourceFolder> _sources;
    private readonly HashSet<FileCategory> _categories;
    private readonly ArchiveOptions _options;
    private readonly RollingLog _log;
    private readonly Channel<(string Path, string SourceId)> _queue = Channel.CreateBounded<(string,string)>(new BoundedChannelOptions(4096) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    [Flags] private enum ContentReview { None=0, Content=1, ChangedSinceBaseline=2 }
    private enum ReviewOutcome { Covered, ContentVerified, RetryPending }
    private sealed class PendingWork
    {
        public long EventVersion;
        public ContentReview Review;
        public bool ScanAgain;
    }
    private readonly Dictionary<string,PendingWork> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string,(ContentReview Review,long Version)> _unverifiedEvents = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<ReviewOwner,long> _forcedRescans = new(ReviewOwner.Comparer);
    private IReadOnlyList<ReviewOwner>? _loadedReviewOwners;
    private ReviewSnapshot? _shutdownReviewSnapshot;
    private ReviewSnapshot? _acceptedReviewSnapshot, _dormantReviewSnapshot;
    private ReviewHandoffState? _unpersistedReviewState;
    private bool _reviewAcceptanceClosed;
    private bool _acceptEvents=true;
    private long _eventVersion;
    private readonly object _queueLock = new();
    private readonly SemaphoreSlim _copyGate = new(1,1);
    private readonly SemaphoreSlim _scanGate = new(1,1);
    private readonly CancellationTokenSource _stop = new();
    private sealed class WatcherLease(FileSystemWatcher watcher,string sourceRoot,long rootGeneration,DirectoryIdentity? identity)
    {
        public FileSystemWatcher Watcher { get; }=watcher;
        public string SourceRoot { get; }=sourceRoot;
        public long RootGeneration { get; }=rootGeneration;
        public DirectoryIdentity? Identity { get; }=identity;
        public volatile bool Active=true;
    }
    private readonly Dictionary<string,WatcherLease> _watchers=new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string,WatcherLease> _parentWatchers=new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string,long> _rootWatchGenerations=new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _pendingRootRefreshes=new(StringComparer.OrdinalIgnoreCase);
    private Task? _rootRefreshTask;
    private bool _watchersReady;
    // Instance-only internal synchronization point for a real-event publication
    // regression. Production leaves it null; it never runs under _queueLock.
    internal Action<FileSystemWatcher,FileSystemWatcher?,FileSystemWatcher?>? BeforeChildWatcherPublication { get; set; }
    private Task? _worker, _periodic, _initialScan;
    private readonly object _scanStateLock = new();
    private CancellationTokenSource? _activeScan;
    private ScanProgress _currentProgress = new(0,null,false);
    private string _sourceWarning = "";
    public ScanProgress CurrentScanProgress => Volatile.Read(ref _currentProgress);
    public string SourceWarning => Volatile.Read(ref _sourceWarning);
    public bool IsRunning => _started && !_stop.IsCancellationRequested;
    private volatile bool _paused;
    private bool _started;
    private bool _importExisting = true;
    public bool IsPaused => _paused;
    public int PendingCount { get { lock(_queueLock) return _pending.Count; } }
    public event EventHandler<string>? StatusChanged;
    public event EventHandler? Changed;
    public event EventHandler<ScanProgress>? ScanProgressChanged;
    public ArchiveEngine(ArchiveStore store, string archiveRoot, IReadOnlyList<SourceFolder> sources,
        IEnumerable<FileCategory>? categories = null, ArchiveOptions? options = null)
    {
        _store=store; _root=PathPolicy.Normalize(archiveRoot); _sources=sources.Where(s=>s.Enabled).Select(s=>s with { Path=PathPolicy.Normalize(s.Path) }).ToArray();
        _categories=(categories ?? Enum.GetValues<FileCategory>()).ToHashSet(); _options=options ?? new();
        _log=new RollingLog(Path.Combine(Path.GetDirectoryName(store.DatabasePath)!,"Logs"));
        PathPolicy.Validate(_root,_sources);
    }
    /// <summary>
    /// State retained after a failed journal save, including inherited failed state.
    /// Capture after failed disposal; it is not a snapshot of current running work.
    /// </summary>
    public ReviewHandoffState? UnpersistedReviewState { get { lock(_queueLock) return _unpersistedReviewState; } }
    public void AcceptReviewHandoff(ReviewHandoffState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        lock(_queueLock)
        {
            if(_reviewAcceptanceClosed) throw new InvalidOperationException("Review handoff must be accepted before the first Start or Dispose.");
            var accepted=ReviewHandoffState.Combine(_acceptedReviewSnapshot,state.CopyFor(_store));
            _acceptedReviewSnapshot=accepted;
            _unpersistedReviewState=new ReviewHandoffState(_store,accepted);
        }
    }
    public async Task StartAsync(bool importExisting = true)
    {
        lock(_queueLock) _reviewAcceptanceClosed=true;
        if(_started) return;
        _importExisting=importExisting;
        await _store.InitializeAsync();
        Directory.CreateDirectory(_root); PathPolicy.Validate(_root,_sources);
        await _store.RegisterArchiveRootAsync(_root);
        foreach(var priorRoot in await _store.ArchiveRootsAsync()) PathPolicy.Validate(priorRoot,_sources);
        var reviews=await _store.LoadReviewSnapshotAsync(_sources);
        lock(_queueLock)
        {
            var activeOwners=reviews.LoadedOwners.ToHashSet(ReviewOwner.Comparer);
            var acceptedActive=_acceptedReviewSnapshot is null ? null : new ReviewSnapshot(
                _acceptedReviewSnapshot.LoadedOwners.Where(activeOwners.Contains).ToArray(),
                _acceptedReviewSnapshot.Intents.Where(intent=>activeOwners.Contains(intent.Owner)).ToArray());
            var merged=ReviewHandoffState.Combine(reviews,acceptedActive);
            var dormant=_acceptedReviewSnapshot is null ? null : new ReviewSnapshot(
                _acceptedReviewSnapshot.LoadedOwners.Where(owner=>!activeOwners.Contains(owner)).ToArray(),
                _acceptedReviewSnapshot.Intents.Where(intent=>!activeOwners.Contains(intent.Owner)).ToArray());
            foreach(var intent in merged.Intents)
                if(intent.Scope==ReviewScope.Source) _forcedRescans[intent.Owner]=++_eventVersion;
                else RememberReview(intent.Path,(ContentReview)intent.Flags);
            // Complete load owns only enabled roots; carried unselected roots stay dormant.
            _dormantReviewSnapshot=dormant;
            _loadedReviewOwners=reviews.LoadedOwners;
        }
        await RecoverAsync(_stop.Token);
        // Baseline before watchers, then a full scan catches files arriving during watcher setup.
        if(!importExisting)
        {
            await _scanGate.WaitAsync(_stop.Token);
            using var baseline=CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            lock(_scanStateLock) _activeScan=baseline;
            int count=0;
            try
            {
                ReportProgress(new(0,null,true)); Report("正在记录已有文件；这些文件不会自动导入…");
                await Task.Run(async () =>
                {
                    foreach(var source in _sources)
                    {
                        await EnsureBaselineAsync(source, () => {
                            if(++count % 100 == 0) { ReportProgress(new(count,null,true)); Report($"正在记录已有文件：{count} 个…"); }
                        },baseline.Token);
                    }
                },baseline.Token);
            }
            catch(OperationCanceledException) when(!_stop.IsCancellationRequested)
            {
                Report("已有文件基线已取消，尚未开始监控；请重新开始归档以完成范围确认。"); return;
            }
            finally
            {
                lock(_scanStateLock) if(ReferenceEquals(_activeScan,baseline)) _activeScan=null;
                ReportProgress(new(count,null,false));
                _scanGate.Release();
            }
        }
        await _scanGate.WaitAsync(_stop.Token);
        try
        {
            await EnsureReadyWatchersAsync(_stop.Token,refresh:true);
            lock(_queueLock)
            {
                if(!_acceptEvents) throw new OperationCanceledException("Engine stopped during watcher startup.");
                _started=true; _watchersReady=true;
                _worker=Task.Run(WorkerAsync);
                _initialScan=Task.Run(()=>ScanCoreAsync(_stop.Token,waitForGate:true));
                _periodic=Task.Run(PeriodicAsync);
                StartRootRefreshLocked();
            }
        }
        finally { _scanGate.Release(); }
        Report(_sources.Count==0 ? "尚未选择来源目录；已归档文件仍可浏览。" : "正在监控；文件写入稳定后自动归档。");
    }
    public void Pause() { _paused=true; Report("已暂停归档；已有文件仍可使用。正在提交的副本会安全完成。"); }
    public void Resume() { _paused=false; Report("已恢复归档。"); }
    private void Report(string message) => StatusChanged?.Invoke(this,message);
    private void ReportProgress(ScanProgress progress) { Volatile.Write(ref _currentProgress,progress); ScanProgressChanged?.Invoke(this,progress); }
    public void CancelScan() { lock(_scanStateLock) _activeScan?.Cancel(); }
    private void UpdateSourceWarning(int unavailable,int accessFailures,int baselinePending,bool completeScan)
    {
        var problems=new List<string>();
        if(unavailable>0) problems.Add($"{unavailable} 个来源暂不可用");
        if(accessFailures>0) problems.Add($"{accessFailures} 处路径访问失败，请检查权限或日志");
        if(baselinePending>0) problems.Add($"{baselinePending} 个来源尚未完成已有文件记录，暂不导入");
        // An interrupted scan cannot establish that a previously unavailable source is healthy.
        if(completeScan || problems.Count>0) Volatile.Write(ref _sourceWarning,string.Join("；",problems));
    }
    private async Task<bool> EnsureBaselineAsync(SourceFolder source,Action discovered,CancellationToken ct)
    {
        if(_importExisting || await _store.HasBaselineAsync(source)) return true;
        if(!Directory.Exists(source.Path)) return false;
        Report("正在记录首次可用来源的已有文件；这些文件不会自动导入…");
        bool complete=true;
        foreach(var file in PathPolicy.EnumerateFiles(source.Path, ex=>{ complete=false; _log.Write("建立现有文件基线失败",ex); },ct))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var info=new FileInfo(file);
                if(!info.Exists) { complete=false; continue; }
                if(!await _store.HasUnchangedAsync(source.Id,file,info.Length,info.LastWriteTimeUtc))
                    await _store.RecordStateAsync(source.Id,file,"Skipped","首次配置选择不导入已有文件。",info.Length,info.LastWriteTimeUtc);
                discovered();
            }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { complete=false; _log.Write("建立现有文件基线失败",ex); }
        }
        ct.ThrowIfCancellationRequested();
        if(!complete || !Directory.Exists(source.Path))
        {
            Report("来源的已有文件尚未记录完整；该来源暂不导入，恢复可访问后将重试。");
            return false;
        }
        await _store.CompleteBaselineAsync(source);
        return true;
    }
    public Task ScanAsync(CancellationToken token = default) => ScanCoreAsync(token,waitForGate:false);
    private async Task ScanCoreAsync(CancellationToken token,bool waitForGate)
    {
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(token,_stop.Token);
        var ct=linked.Token;
        if(waitForGate) await _scanGate.WaitAsync(ct);
        else if(!await _scanGate.WaitAsync(0,ct)) { Report("已有扫描正在进行。"); return; }
        lock(_queueLock) _pendingRootRefreshes.Clear();
        lock(_scanStateLock) _activeScan=linked;
        int count=0,unavailable=0,accessFailures=0,baselinePending=0;
        try
        {
            ReportProgress(new(0,null,true)); Report("正在扫描来源目录…");
            await Task.Run(async () =>
            {
                // Ready sources keep receiving events even if scanning another source is cancelled.
                // Rebind even when the user cancels traversal. Only engine shutdown
                // cancels this short monitoring-health step; scanning still uses ct.
                await EnsureReadyWatchersAsync(_stop.Token,refresh:true);
                foreach(var source in _sources)
                {
                    ct.ThrowIfCancellationRequested();
                    if(!Directory.Exists(source.Path)) { unavailable++; EnsureWatcher(source); Report("来源目录暂不可用，请检查磁盘或重新检测；已有归档仍可使用。"); continue; }
                    int baselineCount=0;
                    if(!await EnsureBaselineAsync(source, () => {
                        if(++baselineCount % 100 == 0) { ReportProgress(new(baselineCount,null,true)); Report($"正在记录已有文件：{baselineCount} 个…"); }
                    },ct)) { baselinePending++; continue; }
                    ct.ThrowIfCancellationRequested();
                    // Install the watcher only after this source has a durable baseline.
                    // The full scan then covers files arriving during watcher setup.
                    EnsureWatcher(source);
                    if(!await ReplayReviewsAsync(source,ct)) { unavailable++; continue; }
                    var owner=Owner(source);
                    long forceVersion;
                    lock(_queueLock) forceVersion=_forcedRescans.GetValueOrDefault(owner);
                    bool complete=true;
                    foreach(var file in PathPolicy.EnumerateFiles(source.Path,ex=>{complete=false; accessFailures++; _log.Write("扫描目录失败",ex); Report("部分目录无法访问，请查看日志或重新选择来源。");},ct))
                    {
                        await EnqueueAsync(file,source.Id,ct,forceVersion>0 ? ContentReview.Content : ContentReview.None);
                        if(++count % 100 == 0) { ReportProgress(new(count,null,true)); Report($"正在扫描：发现 {count} 个文件，等待归档 {PendingCount} 个…"); }
                    }
                    if(complete && Directory.Exists(source.Path) && forceVersion>0)
                        lock(_queueLock) if(_forcedRescans.GetValueOrDefault(owner)==forceVersion) _forcedRescans.Remove(owner);
                }
            },_stop.Token);
            UpdateSourceWarning(unavailable,accessFailures,baselinePending,true);
            Report(SourceWarning.Length==0 ? $"扫描完成：发现 {count} 个文件，等待归档 {PendingCount} 个。"
                : $"扫描部分完成：发现 {count} 个文件，等待归档 {PendingCount} 个。{SourceWarning}。");
        }
        catch(OperationCanceledException) { UpdateSourceWarning(unavailable,accessFailures,baselinePending,false); Report("扫描已取消；已入队的任务将继续处理。"); }
        catch(Exception ex) { UpdateSourceWarning(unavailable,accessFailures,baselinePending,false); _log.Write("扫描失败",ex); Report("扫描未完成，请检查来源权限并重试。"); }
        finally { lock(_scanStateLock) if(ReferenceEquals(_activeScan,linked)) _activeScan=null; ReportProgress(new(count,null,false)); _scanGate.Release(); }
    }
    private static ReviewOwner Owner(SourceFolder source) => new(source.Id,source.Path);
    private ReviewOwner OwnerForPath(string path,string? sourceId=null)
    {
        var source=_sources.FirstOrDefault(s=>(sourceId==null || s.Id==sourceId) && PathPolicy.IsWithin(path,s.Path))
            ?? throw new InvalidOperationException("待复核路径不属于当前来源目录。");
        return Owner(source);
    }
    private void RequireContentRescan(ReviewOwner owner)
    {
        lock(_queueLock) _forcedRescans[owner]=++_eventVersion;
    }
    private async Task<bool> ReplayReviewsAsync(SourceFolder source,CancellationToken ct)
    {
        KeyValuePair<string,(ContentReview Review,long Version)>[] requests;
        lock(_queueLock) requests=_unverifiedEvents.Where(p=>PathPolicy.IsWithin(p.Key,source.Path)).ToArray();
        foreach(var request in requests)
        {
            ct.ThrowIfCancellationRequested();
            if(!Directory.Exists(source.Path)) return false;
            bool directory=Directory.Exists(request.Key);
            if(!directory && !File.Exists(request.Key))
            {
                if((request.Value.Review&ContentReview.ChangedSinceBaseline)!=0)
                {
                    // A hashless explicit path ignore still dominates a missing file.
                    if(!await _store.HasUnchangedAsync(source.Id,request.Key,0,DateTimeOffset.MinValue,verifyContent:true,changedSinceBaseline:true))
                    {
                        await _store.RecordStateAsync(source.Id,request.Key,"Failed","退出前收到变更，但来源文件已不存在；无法恢复尚未复制的内容。");
                        Changed?.Invoke(this,EventArgs.Empty);
                    }
                }
                else
                {
                    // A vanished directory/content-only candidate is not evidence
                    // of a new version of every skipped child. Recover at source scope.
                    RequireContentRescan(Owner(source));
                }
                lock(_queueLock) if(_unverifiedEvents.TryGetValue(request.Key,out var current) && current.Version==request.Value.Version)
                    _unverifiedEvents.Remove(request.Key);
                continue;
            }
            // Inherit the already remembered flags/generation without inventing
            // a new file event each time an ordinary scan replays this request.
            await EnqueueAsync(request.Key,source.Id,ct,isDirectory:directory);
        }
        return Directory.Exists(source.Path);
    }
    private (ContentReview Review,long Version) RememberReview(string path,ContentReview review)
    {
        var unresolved=_unverifiedEvents.GetValueOrDefault(path);
        if(review!=ContentReview.None)
        {
            unresolved=(unresolved.Review|review,++_eventVersion);
            _unverifiedEvents[path]=unresolved;
        }
        return unresolved;
    }
    private PendingWork NewPending(string path,ContentReview review)
    {
        var unresolved=RememberReview(path,review);
        return new() { Review=unresolved.Review,EventVersion=unresolved.Version };
    }
    private void MergePending(PendingWork work,string path,ContentReview review)
    {
        if(review==ContentReview.None) work.ScanAgain=true;
        var unresolved=RememberReview(path,review);
        work.Review|=unresolved.Review; work.EventVersion=Math.Max(work.EventVersion,unresolved.Version);
    }
    private void EnqueueEvent(string path,string sourceId,WatcherChangeTypes change,WatcherLease lease)
    {
        bool directory=Directory.Exists(path);
        // A directory's LastWrite notification is not evidence that every child
        // changed. Arrival events may recheck content, but never import baselines.
        var review=directory ? (change==WatcherChangeTypes.Changed ? ContentReview.None : ContentReview.Content)
            : ContentReview.Content|ContentReview.ChangedSinceBaseline;
        Enqueue(path,sourceId,directory,review,observedEvent:true,lease:lease);
    }
    private void Enqueue(string path,string sourceId,bool? isDirectory=null,ContentReview review=ContentReview.None,bool observedEvent=false,WatcherLease? lease=null)
    {
        if(PathPolicy.IsTemporaryOrThumbnail(path,isDirectory ?? Directory.Exists(path))) return;
        lock(_queueLock)
        {
            // Healthy retirement stops native listening, but an already dispatched
            // callback can arrive later. Keep its review while the root generation
            // still matches; actual root changes and shutdown reject every old lease.
            if(observedEvent && (!_acceptEvents || lease is null ||
                lease.RootGeneration!=_rootWatchGenerations.GetValueOrDefault(lease.SourceRoot))) return;
            if(_pending.TryGetValue(path,out var existing)) { MergePending(existing,path,review); return; }
            var work=NewPending(path,review); _pending[path]=work;
            if(!_queue.Writer.TryWrite((path,sourceId)))
            {
                if(work.Review!=ContentReview.None) _forcedRescans[OwnerForPath(path,sourceId)]=++_eventVersion;
                _pending.Remove(path); Report("任务较多；低频补扫会补齐未入队的文件。");
            }
        }
    }
    private async Task EnqueueAsync(string path,string sourceId,CancellationToken ct,ContentReview review=ContentReview.None,bool isDirectory=false)
    {
        if(PathPolicy.IsTemporaryOrThumbnail(path,isDirectory)) return;
        PendingWork work;
        lock(_queueLock)
        {
            if(_pending.TryGetValue(path,out var existing)) { MergePending(existing,path,review); return; }
            work=NewPending(path,review); _pending[path]=work;
        }
        try { await _queue.Writer.WriteAsync((path,sourceId),ct); }
        catch
        {
            lock(_queueLock) if(_pending.TryGetValue(path,out var current) && ReferenceEquals(current,work))
            {
                if(work.Review!=ContentReview.None) _forcedRescans[OwnerForPath(path,sourceId)]=++_eventVersion;
                _pending.Remove(path);
            }
            throw;
        }
    }
    // All watcher creation/replacement runs under _scanGate. Event acceptance,
    // generations and task ownership share _queueLock with review bookkeeping.
    private async Task EnsureReadyWatchersAsync(CancellationToken ct,bool refresh=false)
    {
        foreach(var source in _sources)
        {
            ct.ThrowIfCancellationRequested();
            if(refresh) RefreshParentWatcher(source);
            if(_importExisting || await _store.HasBaselineAsync(source)) EnsureWatcher(source,refresh);
        }
    }
    private void EnsureWatcher(SourceFolder source,bool refresh=false)
    {
        WatcherLease? existing;
        long generation;
        lock(_queueLock)
        {
            if(!_acceptEvents) return;
            _watchers.TryGetValue(source.Path,out existing);
            generation=_rootWatchGenerations.GetValueOrDefault(source.Path);
        }
        if(!Directory.Exists(source.Path)) { RemoveWatcher(_watchers,source.Path,invalidateRoot:true); return; }
        WatcherLease? candidate=null;
        try
        {
            PathPolicy.RejectLinks(source.Path);
            DirectoryIdentity? identity=DirectoryIdentity.TryRead(source.Path,out var before) ? before : null;
            if(existing is not null && existing.Active && existing.RootGeneration==generation && existing.Watcher.EnableRaisingEvents &&
                (!refresh || (identity is not null && identity==existing.Identity))) return;
            lock(_queueLock)
            {
                if(!_acceptEvents) return;
                if(existing is not null)
                {
                    // Native notifications queued before a replacement starts can be
                    // discarded by Dispose. Never retire a healthy known identity;
                    // unavoidable replacement carries a conservative content review.
                    _forcedRescans[Owner(source)]=++_eventVersion;
                    if(identity is not null && existing.Identity is not null && identity!=existing.Identity)
                        _rootWatchGenerations[source.Path]=_rootWatchGenerations.GetValueOrDefault(source.Path)+1;
                }
                generation=_rootWatchGenerations.GetValueOrDefault(source.Path);
            }
            var watcher=new FileSystemWatcher(source.Path) { IncludeSubdirectories=true,NotifyFilter=NotifyFilters.FileName|NotifyFilters.DirectoryName|NotifyFilters.Size|NotifyFilters.LastWrite,InternalBufferSize=32*1024 };
            candidate=new WatcherLease(watcher,source.Path,generation,identity);
            var lease=candidate;
            watcher.Created+=(_,e)=>EnqueueEvent(e.FullPath,source.Id,WatcherChangeTypes.Created,lease);
            watcher.Changed+=(_,e)=>EnqueueEvent(e.FullPath,source.Id,WatcherChangeTypes.Changed,lease);
            watcher.Renamed+=(_,e)=>EnqueueEvent(e.FullPath,source.Id,WatcherChangeTypes.Renamed,lease);
            watcher.Error+=(_,e)=>RequestRootRefresh(source,lease,isParent:false,error:e.GetException());
            // Provisional callbacks already carry this root's current generation.
            // Publishing is NOT the start of acceptance: a same-signature event
            // between Enable and publication must retain its content review.
            watcher.EnableRaisingEvents=true;
            if(identity is not null && (!DirectoryIdentity.TryRead(source.Path,out var after) || after!=identity.Value))
            {
                RequestRootRefresh(source,lease,isParent:false);
                return;
            }
            if(BeforeChildWatcherPublication is { } observer)
            {
                FileSystemWatcher? parent;
                lock(_queueLock) parent=_parentWatchers.GetValueOrDefault(source.Path)?.Watcher;
                observer(watcher,existing?.Watcher,parent);
            }
            PublishWatcher(_watchers,source.Path,lease,isParent:false);
            candidate=null;
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ArgumentException)
        { _log.Write("无法监听目录",ex); Report("来源目录暂不可监控，请检查权限或重新选择。"); }
        finally { if(candidate is not null) RetireWatcher(candidate); }
    }
    private void RefreshParentWatcher(SourceFolder source)
    {
        lock(_queueLock) if(!_acceptEvents) return;
        string? parent=Path.GetDirectoryName(source.Path);
        if(parent is null || !Directory.Exists(parent)) { RemoveWatcher(_parentWatchers,source.Path); return; }
        WatcherLease? candidate=null;
        try
        {
            PathPolicy.RejectLinks(parent);
            DirectoryIdentity? identity=DirectoryIdentity.TryRead(parent,out var before) ? before : null;
            WatcherLease? existing;
            lock(_queueLock) _parentWatchers.TryGetValue(source.Path,out existing);
            if(existing is not null && existing.Active && existing.Watcher.EnableRaisingEvents && identity is not null && identity==existing.Identity) return;
            if(existing is not null)
            {
                lock(_queueLock)
                {
                    if(!_acceptEvents) return;
                    _forcedRescans[Owner(source)]=++_eventVersion;
                    if(identity is not null && existing.Identity is not null && identity!=existing.Identity)
                        _rootWatchGenerations[source.Path]=_rootWatchGenerations.GetValueOrDefault(source.Path)+1;
                }
            }
            string leaf=Path.GetFileName(source.Path);
            var watcher=new FileSystemWatcher(parent) { IncludeSubdirectories=false,NotifyFilter=NotifyFilters.DirectoryName };
            candidate=new WatcherLease(watcher,source.Path,0,identity);
            var lease=candidate;
            bool Matches(string? name)=>string.Equals(name,leaf,StringComparison.OrdinalIgnoreCase);
            watcher.Created+=(_,e)=> { if(Matches(e.Name)) RequestRootRefresh(source,lease,isParent:true); };
            watcher.Deleted+=(_,e)=> { if(Matches(e.Name)) RequestRootRefresh(source,lease,isParent:true); };
            watcher.Renamed+=(_,e)=> { if(Matches(e.Name) || Matches(e.OldName)) RequestRootRefresh(source,lease,isParent:true); };
            watcher.Error+=(_,e)=>RequestRootRefresh(source,lease,isParent:true,error:e.GetException());
            watcher.EnableRaisingEvents=true;
            if(identity is not null && (!DirectoryIdentity.TryRead(parent,out var after) || after!=identity.Value))
            {
                RequestRootRefresh(source,lease,isParent:true);
                return;
            }
            PublishWatcher(_parentWatchers,source.Path,lease,isParent:true);
            candidate=null;
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ArgumentException)
        { _log.Write("无法监听来源目录的重建事件",ex); Report("来源目录变化暂无法监听；下次补扫会重新连接。"); }
        finally { if(candidate is not null) RetireWatcher(candidate); }
    }
    private void PublishWatcher(Dictionary<string,WatcherLease> table,string root,WatcherLease replacement,bool isParent)
    {
        WatcherLease? retired=null;
        lock(_queueLock)
        {
            if(!_acceptEvents || (!isParent && replacement.RootGeneration!=_rootWatchGenerations.GetValueOrDefault(root)))
            { replacement.Active=false; retired=replacement; }
            else
            {
                table.TryGetValue(root,out retired);
                table[root]=replacement;
                if(retired is not null) retired.Active=false;
            }
        }
        retired?.Watcher.Dispose();
    }
    private void RetireWatcher(WatcherLease lease)
    {
        lock(_queueLock) lease.Active=false;
        lease.Watcher.Dispose();
    }
    private void RemoveWatcher(Dictionary<string,WatcherLease> table,string root,bool invalidateRoot=false)
    {
        WatcherLease? lease;
        lock(_queueLock)
        {
            if(!table.Remove(root,out lease)) return;
            lease.Active=false;
            if(invalidateRoot) _rootWatchGenerations[root]=_rootWatchGenerations.GetValueOrDefault(root)+1;
        }
        lease.Watcher.Dispose();
    }
    private void DisposeWatchers()
    {
        WatcherLease[] leases;
        lock(_queueLock)
        {
            leases=_watchers.Values.Concat(_parentWatchers.Values).ToArray();
            foreach(var lease in leases) lease.Active=false;
            _watchers.Clear(); _parentWatchers.Clear();
        }
        foreach(var lease in leases) lease.Watcher.Dispose();
    }
    private void RequestRootRefresh(SourceFolder source,WatcherLease origin,bool isParent,Exception? error=null)
    {
        lock(_queueLock)
        {
            // A retired parent can still deliver an already dispatched root-name
            // event. Retain its conservative content review; obsolete Error
            // callbacks must not disable replacements or create a repair loop.
            if(!_acceptEvents || (error is not null && !origin.Active) ||
                (!isParent && (!origin.Active || origin.RootGeneration!=_rootWatchGenerations.GetValueOrDefault(source.Path)))) return;
            if(error is not null) origin.Active=false;
            // Only observed root changes/errors advance this generation. A
            // routine healthy refresh leaves old and provisional streams valid.
            _rootWatchGenerations[source.Path]=_rootWatchGenerations.GetValueOrDefault(source.Path)+1;
            _pendingRootRefreshes.Add(source.Path);
            _forcedRescans[Owner(source)]=++_eventVersion;
            StartRootRefreshLocked();
        }
        if(error is not null) _log.Write("来源监听中断；已请求重新绑定并补扫",error);
    }
    private void StartRootRefreshLocked()
    {
        if(!_acceptEvents || !_watchersReady || _pendingRootRefreshes.Count==0 || _rootRefreshTask is not null) return;
        _rootRefreshTask=Task.Run(RefreshRootsAsync);
    }
    private async Task RefreshRootsAsync()
    {
        bool failed=false;
        try
        {
            while(true)
            {
                lock(_queueLock) if(!_acceptEvents || _pendingRootRefreshes.Count==0) return;
                await ScanCoreAsync(_stop.Token,waitForGate:true);
            }
        }
        catch(OperationCanceledException) when(_stop.IsCancellationRequested) { }
        catch(Exception ex) { failed=true; _log.Write("来源监听重新绑定未完成，将在下次目录事件或补扫重试",ex); }
        finally
        {
            lock(_queueLock)
            {
                _rootRefreshTask=null;
                // Covers a request arriving after the loop saw an empty set.
                // A persistent failure must not create a tight retry loop.
                if(!failed) StartRootRefreshLocked();
            }
        }
    }
    private async Task PeriodicAsync()
    {
        try
        {
            using var timer=new PeriodicTimer(_options.RescanInterval);
            while(await timer.WaitForNextTickAsync(_stop.Token)) await ScanAsync(_stop.Token);
        }
        catch(OperationCanceledException) {}
        catch(Exception ex) { _log.Write("定时补扫失败",ex); Report("补扫服务出现错误，请重新启动应用并查看日志。"); }
    }
    private async Task WorkerAsync()
    {
        try
        {
            await foreach(var item in _queue.Reader.ReadAllAsync(_stop.Token))
            {
                while(_paused) await Task.Delay(200,_stop.Token);
                PendingWork work;
                ContentReview review;
                long coveredVersion;
                lock(_queueLock)
                {
                    if(!_pending.TryGetValue(item.Path,out var pending)) continue;
                    work=pending;
                    review=work.Review; coveredVersion=work.EventVersion;
                    work.Review=ContentReview.None; work.ScanAgain=false;
                }
                long startedVersion=coveredVersion;
                void RequestCovered(ReviewOutcome outcome)
                {
                    // Only verified bytes under the source read lock cover notifications
                    // arriving during work. Failed work consumes this queue attempt but
                    // retains its journal intent: older staged recovery may clear Failed.
                    lock(_queueLock)
                    {
                        coveredVersion=Math.Max(coveredVersion,outcome==ReviewOutcome.ContentVerified ? work.EventVersion : startedVersion);
                        if(outcome!=ReviewOutcome.RetryPending && _unverifiedEvents.TryGetValue(item.Path,out var unresolved) && unresolved.Version<=coveredVersion)
                            _unverifiedEvents.Remove(item.Path);
                    }
                }
                try
                {
                    if(Directory.Exists(item.Path))
                    {
                        foreach(var file in PathPolicy.EnumerateFiles(item.Path,ex=>{ RequireContentRescan(OwnerForPath(item.Path,item.SourceId)); _log.Write("导入移动目录失败",ex); },_stop.Token))
                            Enqueue(file,item.SourceId,isDirectory:false,review:review&ContentReview.Content);
                        RequestCovered(ReviewOutcome.Covered);
                    }
                    else await ArchiveFileCoreAsync(item.Path,item.SourceId,review,RequestCovered,_stop.Token);
                }
                catch(OperationCanceledException) when(_stop.IsCancellationRequested) { break; }
                catch(Exception ex) { _log.Write("处理队列任务失败",ex); Report("有文件未能归档；其他文件会继续处理。"); }
                finally
                {
                    lock(_queueLock) if(_pending.TryGetValue(item.Path,out var current) && ReferenceEquals(current,work))
                    {
                        bool newerEvent=work.EventVersion>coveredVersion;
                        if(!newerEvent) work.Review=ContentReview.None;
                        if((newerEvent || work.ScanAgain) && !_stop.IsCancellationRequested)
                        {
                            if(!_queue.Writer.TryWrite(item))
                            {
                                if(work.Review!=ContentReview.None) _forcedRescans[OwnerForPath(item.Path,item.SourceId)]=++_eventVersion;
                                _pending.Remove(item.Path);
                            }
                        }
                        else _pending.Remove(item.Path);
                    }
                }
            }
        }
        catch(OperationCanceledException) {}
    }
    public Task<ArchiveRecord?> ArchiveFileAsync(string sourcePath,string sourceId,CancellationToken token = default)
        => ArchiveFileCoreAsync(sourcePath,sourceId,ContentReview.None,null,token);
    private async Task<ArchiveRecord?> ArchiveFileCoreAsync(string sourcePath,string sourceId,ContentReview review,Action<ReviewOutcome>? requestCovered,CancellationToken token)
    {
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(token,_stop.Token); var ct=linked.Token;
        sourcePath=Path.GetFullPath(sourcePath);
        var source=_sources.FirstOrDefault(s=>s.Id==sourceId && PathPolicy.IsWithin(sourcePath,s.Path)) ?? throw new ArgumentException("文件不在已选择的来源目录内。");
        if(PathPolicy.IsTemporaryOrThumbnail(sourcePath,isDirectory:false)) return null;
        await _copyGate.WaitAsync(ct);
        try
        {
            PathPolicy.Validate(_root,_sources); PathPolicy.RejectLinks(sourcePath);
            var discovered=await _store.RememberDiscoveryAsync(sourceId,sourcePath);
            Exception? last=null;
            for(int attempt=0; attempt<_options.RetryCount; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                try { return await CopyStableAsync(sourcePath,source,discovered,review,requestCovered,ct); }
                catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
                {
                    last=ex;
                    if(attempt+1<_options.RetryCount) await Task.Delay(TimeSpan.FromMilliseconds(300*(1<<attempt)),ct);
                }
            }
            _log.Write("文件归档失败",last);
            await _store.RecordStateAsync(sourceId,sourcePath,"Failed",File.Exists(sourcePath)?"文件正在写入、被占用或目标不可写；下次补扫将重试。":"源文件在归档完成前消失；无法恢复尚未复制的内容。");
            // Keep the independent review intent even if recovery later clears this Failed row.
            requestCovered?.Invoke(ReviewOutcome.RetryPending);
            Changed?.Invoke(this,EventArgs.Empty); Report("部分文件未完成归档；请检查空间、权限或等待下次补扫。");
            return null;
        }
        finally { _copyGate.Release(); }
    }
    private async Task<ArchiveRecord?> CopyStableAsync(string path,SourceFolder source,DateTimeOffset discovered,ContentReview review,Action<ReviewOutcome>? requestCovered,CancellationToken ct)
    {
        var before=new FileInfo(path); if(!before.Exists) throw new FileNotFoundException("来源文件不存在。",path);
        long size=before.Length; DateTimeOffset modified=before.LastWriteTimeUtc;
        if(await _store.HasUnchangedAsync(source.Id,path,size,modified,
            verifyContent:(review&ContentReview.Content)!=0,changedSinceBaseline:(review&ContentReview.ChangedSinceBaseline)!=0))
        { requestCovered?.Invoke(ReviewOutcome.Covered); return null; }
        for(int i=0;i<_options.StableSamples;i++)
        {
            await Task.Delay(_options.StabilityInterval,ct); before.Refresh();
            if(!before.Exists || size!=before.Length || modified!=before.LastWriteTimeUtc) throw new IOException("来源文件仍在变化。");
        }
        // FileShare.Read denies concurrent write/delete handles on Windows while copying.
        await using var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,1024*1024,FileOptions.Asynchronous|FileOptions.SequentialScan);
        before.Refresh(); if(before.Length!=size || before.LastWriteTimeUtc!=modified || input.Length!=size) throw new IOException("打开时文件发生变化。");
        byte[] header=new byte[32]; int headerSize=await input.ReadAsync(header,ct); input.Position=0;
        var classification=FileClassifier.Classify(Path.GetExtension(path),header.AsSpan(0,headerSize));
        if(!_categories.Contains(classification.Category)) { requestCovered?.Invoke(ReviewOutcome.Covered); return null; }
        string directory=Path.Combine(_root,PathPolicy.SafeName(source.Id),classification.Category.ToString(),modified.ToString("yyyy-MM"));
        PathPolicy.RejectLinks(directory); Directory.CreateDirectory(directory); PathPolicy.RejectLinks(directory);
        string temporary=Path.Combine(directory,".wfd-"+Guid.NewGuid().ToString("N")+".partial");
        long? preparedId=null;
        try
        {
            string hash;
            await using(var output=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None,1024*1024,FileOptions.Asynchronous|FileOptions.WriteThrough))
            using(var hasher=IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                byte[] buffer=new byte[1024*1024]; int read;
                while((read=await input.ReadAsync(buffer,ct))>0) { hasher.AppendData(buffer,0,read); await output.WriteAsync(buffer.AsMemory(0,read),ct); }
                await output.FlushAsync(ct); output.Flush(true);
                hash=Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
            }
            before.Refresh();
            if(!before.Exists || before.Length!=size || before.LastWriteTimeUtc!=modified || new FileInfo(temporary).Length!=size) throw new IOException("复制前后来源状态不一致。");
            if(await HashAsync(temporary,ct)!=hash) throw new IOException("副本内容校验失败。");
            var same=await _store.FindContentAsync(source.Id,path,hash);
            if(same!=null && (same.Status=="Ignored" || File.Exists(same.ArchivePath)))
            {
                await _store.UpdateSignatureAsync(same.Id,size,modified); File.Delete(temporary);
                requestCovered?.Invoke(ReviewOutcome.ContentVerified); return same;
            }
            string name=PathPolicy.SafeName(Path.GetFileName(path));
            if((Path.GetExtension(name).Equals(".dat",StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(Path.GetExtension(name))) && classification.ActualExtension!=null)
                name += classification.ActualExtension;
            string destination=Path.Combine(directory,name);
            if(File.Exists(destination) && await HashAsync(destination,ct)!=hash)
                destination=Path.Combine(directory,Path.GetFileNameWithoutExtension(name)+"~"+hash[..12]+Path.GetExtension(name));
            if(File.Exists(destination) && await HashAsync(destination,ct)!=hash)
                destination=Path.Combine(directory,Path.GetFileNameWithoutExtension(name)+"~"+hash+Path.GetExtension(name));
            if(File.Exists(destination) && await HashAsync(destination,ct)!=hash) throw new IOException("目标文件名冲突，现有归档未被覆盖。");
            var record=new ArchiveRecord(0,Path.GetFileName(path),path,destination,source.Id,classification.Category,Path.GetExtension(path),size,hash,discovered,DateTimeOffset.UtcNow,modified,"Pending",classification.Note);
            preparedId=await _store.PrepareAsync(record,temporary);
            ct.ThrowIfCancellationRequested();
            // The durable Pending row precedes the atomic same-volume rename, allowing crash recovery even if the source disappears.
            PathPolicy.RejectLinks(destination);
            if(File.Exists(destination)) File.Delete(temporary); else File.Move(temporary,destination,false);
            await CompleteVerifiedAsync(record with { Id=preparedId.Value },ct);
            Changed?.Invoke(this,EventArgs.Empty);
            Report($"已归档：{record.OriginalName} · 等待 {Math.Max(0,PendingCount-1)} 个");
            requestCovered?.Invoke(ReviewOutcome.ContentVerified);
            return record with { Id=preparedId.Value,Status="Archived" };
        }
        finally
        {
            // Keep a prepared temporary file: recovery owns it after the journal is durable.
            if(preparedId==null && File.Exists(temporary)) File.Delete(temporary);
        }
    }
    private async Task CompleteVerifiedAsync(ArchiveRecord record,CancellationToken ct)
    {
        PathPolicy.RejectLinks(record.ArchivePath);
        await using var locked=new FileStream(record.ArchivePath,FileMode.Open,FileAccess.Read,FileShare.Read,1024*1024,FileOptions.Asynchronous|FileOptions.SequentialScan);
        var hash=Convert.ToHexString(await SHA256.HashDataAsync(locked,ct)).ToLowerInvariant();
        if(locked.Length!=record.Size || hash!=record.ContentHash) throw new IOException("最终副本校验失败，未标记已归档。");
        await _store.CompleteAsync(record.Id);
    }
    public static async Task<string> HashAsync(string path,CancellationToken ct=default)
    {
        await using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,1024*1024,FileOptions.Asynchronous|FileOptions.SequentialScan);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream,ct)).ToLowerInvariant();
    }
    public Task RecoverAsync(CancellationToken ct=default) => Task.Run(()=>_store.RecoverExclusivelyAsync(()=>RecoverCoreAsync(ct),ct),ct);
    private async Task RecoverCoreAsync(CancellationToken ct)
    {
        await _store.DiscardIgnoredTemporaryFilesAsync();
        var roots=await _store.ArchiveRootsAsync();
        foreach(var (record,temp) in await _store.PendingAsync())
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                // Registered prior roots remain recoverable after a settings change.
                if(!roots.Any(root=>PathPolicy.IsWithin(record.ArchivePath,root))) continue;
                PathPolicy.RejectLinks(record.ArchivePath);
                if(record.Status=="Deleting") { await _store.RetryDeletionDuringRecoveryAsync(record.Id); continue; }
                bool valid=File.Exists(record.ArchivePath) && new FileInfo(record.ArchivePath).Length==record.Size && await HashAsync(record.ArchivePath,ct)==record.ContentHash;
                if(!valid && !File.Exists(record.ArchivePath) && temp!=null && roots.Any(root=>PathPolicy.IsWithin(temp,root)) && File.Exists(temp))
                {
                    PathPolicy.RejectLinks(temp);
                    if(new FileInfo(temp).Length==record.Size && await HashAsync(temp,ct)==record.ContentHash)
                    { File.Move(temp,record.ArchivePath,false); valid=true; }
                }
                if(valid) await CompleteVerifiedAsync(record,ct);
                else await _store.SetStatusAsync(record.Id,"Failed","上次归档中断；没有通过校验的完整副本，将在来源可用时重试。");
            }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
            {
                _log.Write("恢复归档失败",ex);
                if(record.Status!="Deleting") await _store.SetStatusAsync(record.Id,"Failed","上次归档未恢复，请检查目标空间和权限。");
            }
        }
        // Orphan staging files can only be produced by this app and are not valid archives.
        var protectedTemps = (await _store.PendingAsync()).Where(p=>p.TemporaryPath!=null).Select(p=>p.TemporaryPath!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach(var root in roots) if(Directory.Exists(root)) await CleanupTemporaryFilesAsync(root,protectedTemps,ct);
    }
    private Task CleanupTemporaryFilesAsync(string directory,HashSet<string> protectedTemps,CancellationToken ct)
    {
        return Task.Run(() =>
        {
            var stack=new Stack<string>(); stack.Push(directory);
            while(stack.Count>0)
            {
                ct.ThrowIfCancellationRequested(); var dir=stack.Pop();
                try
                {
                    PathPolicy.RejectLinks(dir);
                    foreach(var file in Directory.GetFiles(dir,".wfd-*.partial")) { if(protectedTemps.Contains(file)) continue; PathPolicy.RejectLinks(file); File.Delete(file); }
                    foreach(var child in Directory.GetDirectories(dir)) if((File.GetAttributes(child)&FileAttributes.ReparsePoint)==0) stack.Push(child);
                }
                catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { _log.Write("清理遗留临时文件失败",ex); }
            }
        },ct);
    }
    private readonly object _disposeLock = new();
    private Task? _disposeTask;
    public ValueTask DisposeAsync() { lock(_disposeLock) return new ValueTask(_disposeTask ??= DisposeCoreAsync()); }
    private async Task DisposeCoreAsync()
    {
        Task? rootRefresh;
        lock(_queueLock)
        {
            _acceptEvents=false; _reviewAcceptanceClosed=true; _watchersReady=false;
            foreach(var lease in _watchers.Values.Concat(_parentWatchers.Values)) lease.Active=false;
            rootRefresh=_rootRefreshTask;
        }
        _stop.Cancel();
        try
        {
            // Never hold _scanGate while awaiting the repair task that needs it.
            if(rootRefresh!=null) try { await rootRefresh; } catch(OperationCanceledException) {}
            if(_periodic!=null) try { await _periodic; } catch(OperationCanceledException) {}
            _queue.Writer.TryComplete();
            foreach(var task in new[]{_worker,_initialScan}.OfType<Task>()) try { await task; } catch(OperationCanceledException) {}
            await _copyGate.WaitAsync(); _copyGate.Release();
            await _scanGate.WaitAsync(); _scanGate.Release();
            DisposeWatchers();
            lock(_queueLock)
            {
                if(_loadedReviewOwners is not null)
                {
                    var intents=_unverifiedEvents.Select(p=>new ReviewIntent(OwnerForPath(p.Key),ReviewScope.Path,p.Key,(ReviewFlags)p.Value.Review))
                        .Concat(_forcedRescans.Keys.Select(owner=>new ReviewIntent(owner,ReviewScope.Source,"",ReviewFlags.Content))).ToArray();
                    _shutdownReviewSnapshot=ReviewHandoffState.Combine(
                        new ReviewSnapshot(_loadedReviewOwners.ToArray(),intents),_dormantReviewSnapshot);
                }
                else if(_acceptedReviewSnapshot is not null)
                    _shutdownReviewSnapshot=ReviewHandoffState.Combine(_acceptedReviewSnapshot);
            }
            // Only the actual save failure produces a new complete handoff token.
            // Unknown failures before quiescence do not fabricate a current snapshot.
            if(_shutdownReviewSnapshot is not null)
            {
                try { await _store.ReplaceReviewSnapshotAsync(_shutdownReviewSnapshot); }
                catch
                {
                    lock(_queueLock) _unpersistedReviewState=new ReviewHandoffState(_store,_shutdownReviewSnapshot);
                    throw;
                }
                lock(_queueLock)
                {
                    _unpersistedReviewState=null;
                    _acceptedReviewSnapshot=null; _dormantReviewSnapshot=null;
                }
            }
        }
        finally
        {
            DisposeWatchers();
            _stop.Dispose(); _copyGate.Dispose(); _scanGate.Dispose();
        }
    }
}







