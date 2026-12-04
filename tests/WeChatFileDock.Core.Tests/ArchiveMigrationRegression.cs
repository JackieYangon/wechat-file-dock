using WeChatFileDock.Core;

internal static class ArchiveMigrationRegression
{
    public static IReadOnlyList<(string Name,Func<Task> Run)> Cases { get; } =
    [
        ("archive migration moves all historical roots and preserves shared metadata",MovesHistoricalRoots),
        ("archive migration preserves conflicting user targets and reuses equal contents",TargetCollisions),
        ("archive migration rollback preserves pending files despite successor recovery",PendingRollback),
        ("archive migration consolidates historical roots without changing selected root",ConsolidatesSameRoot),
        ("archive migration recovers unconfirmed index switches to the previous root",RecoversUnconfirmedSwitch),
        ("archive migration committed cleanup survives locks and restart",CommittedCleanupRetry),
        ("archive migration cancellation restores index and removes only owned staging",Cancellation),
        ("archive migration never deletes a user-modified rollback target",RollbackKeepsChangedTarget),
        ("archive migration distinguishes missing copies from unavailable roots",MissingAndOfflineRoots),
        ("archive migration rejects source and nested-root overlaps",RejectsDangerousPaths),
        ("archive migration uses the deepest historical root for relative paths",DeepestHistoricalRoot),
        ("archive migration serializes deletion and defers engine recovery",MutationSerialization),
        ("archive migration keeps a valid new index when old rollback media disappear",UnavailableRollbackRetainsNewIndex),
        ("archive migration rejects corrupt copies before switching any index",RejectsCorruptCopies),
        ("archive migration reserves missing current-root names before historical copies",MissingCurrentRootCollision),
        ("archive migration never cleans its last valid copy while new storage is unavailable",DeferredCleanupRequiresReplacement),
        ("archive migration retains cleanup intent while the old root is offline",DeferredCleanupOldRootOffline),
        ("archive migration recovery retains its journal until settings persistence succeeds",RecoverySettingsAcknowledgment),
        ("archive migration preserves tombstones when deleted names are reused",ReusedDeletedNames),
        ("archive migration cleans old pending staging after its replacement becomes final",PendingCleanupAfterRecovery),
        ("archive migration honors explicit deletion during deferred old-file cleanup",ExplicitDeletionDuringCleanup),
    ];

    public static async Task MovesHistoricalRoots()
    {
        await using var f=await Fixture.Create(); await f.StopEngine();
        string historical=Path.Combine(f.Root,"historical"),target=Path.Combine(f.Root,"destination");
        Directory.CreateDirectory(historical); await f.Store.RegisterArchiveRootAsync(historical);
        var a=await Add(f,f.Archive,"docs/中文 空格.txt","first");
        var shared=await Add(f,f.Archive,"docs/中文 空格.txt","first",name:"same-reference.txt");
        var b=await Add(f,historical,"video/file.bin","second");
        var ignored=await Add(f,historical,"ignored.txt","ignored"); await f.Store.DeleteAsync(ignored.Id);
        var original=(await f.Store.MigrationRecordsAsync()).ToDictionary(row=>row.Record.Id);
        string source=await f.Write("source-sentinel.txt","untouched source"),unindexed=Path.Combine(historical,"user-not-indexed.txt");
        await File.WriteAllTextAsync(unindexed,"untouched user file");
        var service=new ArchiveMigrationService(f.Store); Check(await service.NeedsMigrationAsync(target),"Historical files not detected");
        await using var tx=await service.PrepareAsync(f.Archive,target,f.Sources);
        var switched=await f.Store.MigrationRecordsAsync();
        Check(switched.All(row=>row.Record.ArchivePath.Length==0 || PathPolicy.IsWithin(row.Record.ArchivePath,target)),"A historical root was omitted");
        foreach(var row in switched)
        {
            var old=original[row.Record.Id];
            Check(row.Record with { ArchivePath=old.Record.ArchivePath } == old.Record && row.TemporaryPath==old.TemporaryPath,"Metadata/state/history changed");
        }
        Check(switched.Single(row=>row.Record.Id==a.Id).Record.ArchivePath==switched.Single(row=>row.Record.Id==shared.Id).Record.ArchivePath,"Shared copy migrated twice");
        Check(File.Exists(a.ArchivePath)&&File.Exists(b.ArchivePath),"Old copies removed before confirmation");
        var result=await tx.CommitAsync();
        Check(result.MigratedFiles==2 && result.MissingFiles==0 && result.CleanupPendingFiles==0,"Unexpected migration accounting");
        Check(!File.Exists(a.ArchivePath)&&!File.Exists(b.ArchivePath),"Confirmed old copies were not cleaned");
        Check(await File.ReadAllTextAsync(source)=="untouched source"&&await File.ReadAllTextAsync(unindexed)=="untouched user file","Source/unindexed user file touched");
        Check(!await service.NeedsMigrationAsync(target),"Completed index still needs migration");
    }
    public static async Task TargetCollisions()
    {
        await using var f=await Fixture.Create(); await f.StopEngine(); string target=Path.Combine(f.Root,"destination"); Directory.CreateDirectory(target);
        var differing=await Add(f,f.Archive,"same.txt","archive contents"); var equal=await Add(f,f.Archive,"equal.txt","identical");
        string userTarget=Path.Combine(target,"same.txt"),equalTarget=Path.Combine(target,"equal.txt");
        await File.WriteAllTextAsync(userTarget,"user contents"); await File.WriteAllTextAsync(equalTarget,"identical");
        await using var tx=await new ArchiveMigrationService(f.Store).PrepareAsync(f.Archive,target,f.Sources);
        var rows=await f.Store.QueryAsync();
        Check(rows.Single(r=>r.Id==differing.Id).ArchivePath!=userTarget,"Differing user target was reused");
        Check(rows.Single(r=>r.Id==equal.Id).ArchivePath==equalTarget,"Equal user target was not reused");
        await tx.RollbackAsync();
        Check(await File.ReadAllTextAsync(userTarget)=="user contents"&&await File.ReadAllTextAsync(equalTarget)=="identical","Rollback deleted pre-existing user target");
        Check(Directory.GetFiles(target,"*",SearchOption.AllDirectories).Length==2,"Rollback leaked its own complete file");
    }
    public static async Task PendingRollback()
    {
        await using var f=await Fixture.Create(); await f.StopEngine(); var target=Path.Combine(f.Root,"destination");
        var pending=await AddPending(f,f.Archive,"pending.txt","pending bytes");
        var deleting=await Add(f,f.Archive,"deleting.txt","delete later"); await f.Store.SetStatusAsync(deleting.Id,"Deleting","durable delete intent");
        var originals=await f.Store.MigrationRecordsAsync();
        await using var tx=await new ArchiveMigrationService(f.Store).PrepareAsync(f.Archive,target,f.Sources);
        await using(var successor=new ArchiveEngine(f.Store,target,f.Sources)) { successor.Pause(); await successor.StartAsync(); await successor.RecoverAsync(); }
        Check(File.Exists(pending.Temp)&&File.Exists(deleting.ArchivePath),"Successor recovery removed old rollback files");
        Check((await f.Store.PendingAsync()).Any(row=>row.Record.Id==pending.Record.Id&&row.Record.Status=="Pending"),"Unconfirmed migration allowed pending mutation");
        await tx.RollbackAsync();
        var restored=await f.Store.MigrationRecordsAsync();
        foreach(var old in originals) Check(restored.Single(row=>row.Record.Id==old.Record.Id)==old,"Rollback did not restore Pending/Deleting snapshot");
        Check(File.Exists(pending.Temp)&&File.Exists(deleting.ArchivePath),"Rollback originals not retained");
    }
    public static async Task ConsolidatesSameRoot()
    {
        await using var f=await Fixture.Create(); await f.StopEngine();
        string history=Path.Combine(f.Root,"history"); Directory.CreateDirectory(history); await f.Store.RegisterArchiveRootAsync(history);
        var stable=await Add(f,f.Archive,"stable.txt","stay"); var old=await Add(f,history,"old.txt","move");
        var pending=await AddPending(f,f.Archive,"pending.txt","stay pending");
        var service=new ArchiveMigrationService(f.Store);
        Check(await service.NeedsMigrationAsync(f.Archive),"Same-root consolidation not detected");
        await using(var tx=await service.PrepareAsync(f.Archive,f.Archive,f.Sources))
        {
            await using(var successor=new ArchiveEngine(f.Store,f.Archive,f.Sources)) { await successor.RecoverAsync(); }
            Check(File.Exists(pending.Temp),"Same-root pending moved before confirmation");
            var result=await tx.CommitAsync(); Check(result.MigratedFiles==1,"Stable current-root files were counted as moves");
        }
        Check(File.Exists(stable.ArchivePath)&&File.Exists(pending.Temp)&&!File.Exists(old.ArchivePath),"Same-root cleanup removed current files");
        await using var engine=new ArchiveEngine(f.Store,f.Archive,f.Sources); await engine.RecoverAsync();
        Check((await f.Store.QueryAsync()).Single(row=>row.Id==pending.Record.Id).Status=="Archived","Pending did not recover after confirmation");
    }
    public static async Task RecoversUnconfirmedSwitch()
    {
        await using var f=await Fixture.Create(); await f.StopEngine(); var original=await Add(f,f.Archive,"reboot.txt","reboot bytes"); string target=Path.Combine(f.Root,"new");
        var service=new ArchiveMigrationService(f.Store); var tx=await service.PrepareAsync(f.Archive,target,f.Sources);
        string moved=(await f.Store.QueryAsync()).Single().ArchivePath;
        // Drop the live transaction without Dispose, as at an abrupt process boundary.
        var reopened=new ArchiveStore(f.Db); await reopened.InitializeAsync();
        var recovery=await new ArchiveMigrationService(reopened).RecoverAsync(target,f.Sources);
        Check(recovery.Recovered&&recovery.ArchiveRoot==f.Archive&&recovery.CleanupPendingFiles==0,"Unconfirmed settings/new index did not recover to old root");
        Check((await reopened.QueryAsync()).Single()==original&&File.Exists(original.ArchivePath)&&!File.Exists(moved),"Restart rollback lost old data or leaked new owned copy");
        await tx.DisposeAsync();
    }
    public static async Task CommittedCleanupRetry()
    {
        await using var f=await Fixture.Create(); await f.StopEngine(); var old=await Add(f,f.Archive,"locked.txt","retained until cleanup"); string target=Path.Combine(f.Root,"new");
        var service=new ArchiveMigrationService(f.Store); await using var tx=await service.PrepareAsync(f.Archive,target,f.Sources);
        using(var held=new FileStream(old.ArchivePath,FileMode.Open,FileAccess.Read,FileShare.Read))
        {
            var result=await tx.CommitAsync();
            Check(tx.IsCommitted&&tx.IsCompleted&&result.CleanupPendingFiles==1,"Locked cleanup incorrectly failed/rolled back commit");
            await tx.DisposeAsync(); Check(PathPolicy.IsWithin((await f.Store.QueryAsync()).Single().ArchivePath,target),"Dispose rolled back a committed migration");
            await Throws<IOException>(()=>service.PrepareAsync(target,Path.Combine(f.Root,"another"),f.Sources),"New migration discarded pending cleanup");
        }
        var recovery=await new ArchiveMigrationService(f.Store).RecoverAsync(f.Archive,f.Sources);
        Check(recovery.ArchiveRoot==target&&recovery.CleanupPendingFiles==0&&!File.Exists(old.ArchivePath),"Committed restart did not finish old cleanup");
    }
    public static async Task Cancellation()
    {
        await using var f=await Fixture.Create(); await f.StopEngine(); var old=await Add(f,f.Archive,"large.txt",new string('x',3*1024*1024)); string target=Path.Combine(f.Root,"new");
        using var cancel=new CancellationTokenSource();
        var progress=new InlineProgress(p=> { if(p.Stage=="复制归档"&&p.CopiedBytes>0) cancel.Cancel(); });
        await Throws<OperationCanceledException>(()=>new ArchiveMigrationService(f.Store).PrepareAsync(f.Archive,target,f.Sources,progress,cancel.Token),"Migration ignored cancellation");
        Check((await f.Store.QueryAsync()).Single()==old&&File.Exists(old.ArchivePath),"Cancellation changed old index/data");
        Check(!Directory.Exists(target)||Directory.GetFiles(target,"*",SearchOption.AllDirectories).Length==0,"Cancellation leaked owned partial copies");
    }
    public static async Task RollbackKeepsChangedTarget()
    {
        await using var f=await Fixture.Create(); await f.StopEngine(); var old=await Add(f,f.Archive,"edited.txt","original"); string target=Path.Combine(f.Root,"new");
        await using var tx=await new ArchiveMigrationService(f.Store).PrepareAsync(f.Archive,target,f.Sources);
        string changed=(await f.Store.QueryAsync()).Single().ArchivePath; await File.WriteAllTextAsync(changed,"user changed this copy");
        await Throws<IOException>(()=>tx.CommitAsync(),"Changed target committed without validation");
        await tx.RollbackAsync();
        Check((await f.Store.QueryAsync()).Single()==old&&await File.ReadAllTextAsync(changed)=="user changed this copy","Rollback deleted user modifications");
        Check((await f.Store.ReadMigrationAsync())?.State=="RolledBackCleanup","Outstanding safe cleanup was not durable");
    }
    public static async Task MissingAndOfflineRoots()
    {
        await using var f=await Fixture.Create(); await f.StopEngine(); var old=await Add(f,f.Archive,"missing.txt","no longer present"); File.Delete(old.ArchivePath);
        string target=Path.Combine(f.Root,"new"); await using(var tx=await new ArchiveMigrationService(f.Store).PrepareAsync(f.Archive,target,f.Sources))
        {
            Check(tx.MissingFiles==1&&(await f.Store.QueryAsync()).Single().Status=="Missing","Missing archive was presented as a successful copy");
            await tx.RollbackAsync();
        }
        string offline=f.Archive+"-offline"; Directory.Move(f.Archive,offline);
        try { await Throws<IOException>(()=>new ArchiveMigrationService(f.Store).PrepareAsync(f.Archive,target,f.Sources),"Unavailable historical root treated as empty/missing files"); }
        finally { Directory.Move(offline,f.Archive); }
        Check((await f.Store.MigrationRecordsAsync()).Single().Record.ArchivePath==old.ArchivePath,"Offline root changed stored paths");
    }
    public static async Task RejectsDangerousPaths()
    {
        await using var f=await Fixture.Create(); await f.StopEngine(); await Add(f,f.Archive,"safe.txt","safe"); var service=new ArchiveMigrationService(f.Store);
        await Throws<ArgumentException>(()=>service.PrepareAsync(f.Archive,Path.Combine(f.Archive,"nested"),f.Sources),"Nested target accepted");
        await Throws<ArgumentException>(()=>service.PrepareAsync(f.Archive,Path.Combine(f.Source,"archive"),f.Sources),"Source-overlapping target accepted");
        await Throws<ArgumentException>(()=>service.PrepareAsync(f.Archive,Path.Combine(f.Root,"new"),[new SourceFolder("unsafe",f.Archive,"test")]),"Old archive accepted as new source");
        string source=await f.Write("source.txt","source must never move");
        var r=new ArchiveRecord(0,"source.txt",source,source,"account",FileCategory.Document,".txt",new FileInfo(source).Length,await ArchiveEngine.HashAsync(source),DateTimeOffset.UtcNow,DateTimeOffset.UtcNow,DateTimeOffset.UtcNow,"Pending",null);
        await f.Store.PrepareAsync(r,source+".partial");
        await Throws<IOException>(()=>service.PrepareAsync(f.Archive,Path.Combine(f.Root,"new"),f.Sources),"Unregistered source-like archive path moved");
        Check(File.Exists(source),"Safety rejection touched source");
    }
    public static async Task DeepestHistoricalRoot()
    {
        await using var f=await Fixture.Create(); await f.StopEngine(); string nested=Path.Combine(f.Archive,"nested"); Directory.CreateDirectory(nested); await f.Store.RegisterArchiveRootAsync(nested);
        var r=await Add(f,nested,"nested-root-file.txt","content"); string target=Path.Combine(f.Root,"new");
        await using var tx=await new ArchiveMigrationService(f.Store).PrepareAsync(f.Archive,target,f.Sources);
        Check((await f.Store.QueryAsync()).Single().ArchivePath==Path.Combine(target,"nested-root-file.txt"),"Relative path used outer historical root");
        await tx.CommitAsync(); Check(!File.Exists(r.ArchivePath),"Nested-root original not cleaned");
    }
    public static async Task MutationSerialization()
    {
        await using var f=await Fixture.Create(); await f.StopEngine(); var r=await Add(f,f.Archive,"serial.txt","content"); string target=Path.Combine(f.Root,"new");
        var reached=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool once=false;
        var progress=new InlineProgress(p=> { if(p.Stage=="复制归档"&&!once) {once=true; reached.SetResult(); release.Task.GetAwaiter().GetResult();} });
        var prepare=new ArchiveMigrationService(f.Store).PrepareAsync(f.Archive,target,f.Sources,progress);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var delete=f.Store.DeleteAsync(r.Id); var recover=f.Engine.RecoverAsync();
        await Task.Delay(80); Check(!delete.IsCompleted&&!recover.IsCompleted,"Delete/recovery interleaved while copying"); release.SetResult();
        await using var tx=await prepare; await Throws<IOException>(async()=>await delete,"Deletion was allowed before confirmation"); await recover;
        Check(File.Exists(r.ArchivePath),"Concurrent mutation removed old copy"); await tx.RollbackAsync();
    }
    public static async Task UnavailableRollbackRetainsNewIndex()
    {
        await using var f=await Fixture.Create(); await f.StopEngine(); var old=await Add(f,f.Archive,"offline.txt","content"); string target=Path.Combine(f.Root,"new");
        var service=new ArchiveMigrationService(f.Store); var tx=await service.PrepareAsync(f.Archive,target,f.Sources); string destination=(await f.Store.QueryAsync()).Single().ArchivePath;
        string offline=f.Archive+"-offline"; Directory.Move(f.Archive,offline);
        try
        {
            await Throws<IOException>(()=>tx.RollbackAsync(),"Unavailable rollback media were silently referenced");
            Check(File.Exists(destination)&&(await f.Store.QueryAsync()).Single().ArchivePath==destination,"Failed rollback left index pointing at missing old bytes");
        }
        finally { Directory.Move(offline,f.Archive); }
        await tx.RollbackAsync(); await tx.DisposeAsync(); Check(File.Exists(old.ArchivePath),"Rollback retry lost original");
    }
    public static async Task RejectsCorruptCopies()
    {
        await using var f=await Fixture.Create(); await f.StopEngine(); var old=await Add(f,f.Archive,"corrupt.txt","original"); await File.WriteAllTextAsync(old.ArchivePath,"changed without index");
        await Throws<IOException>(()=>new ArchiveMigrationService(f.Store).PrepareAsync(f.Archive,Path.Combine(f.Root,"new"),f.Sources),"Corrupt indexed archive migrated as valid");
        Check((await f.Store.QueryAsync()).Single().ArchivePath==old.ArchivePath,"Corrupt rejection switched index");
    }
    public static async Task MissingCurrentRootCollision()
    {
        await using var f=await Fixture.Create(); await f.StopEngine();
        var missing=await Add(f,f.Archive,"same.txt","hash B missing"); File.Delete(missing.ArchivePath);
        string history=Path.Combine(f.Root,"history"); Directory.CreateDirectory(history); await f.Store.RegisterArchiveRootAsync(history);
        var existing=await Add(f,history,"same.txt","hash A existing");
        await using var tx=await new ArchiveMigrationService(f.Store).PrepareAsync(f.Archive,f.Archive,f.Sources);
        var rows=await f.Store.QueryAsync(); var a=rows.Single(r=>r.Id==existing.Id); var b=rows.Single(r=>r.Id==missing.Id);
        Check(a.ArchivePath!=b.ArchivePath && b.Status=="Missing" && !File.Exists(b.ArchivePath),"Missing hash-B record now points at historical hash-A bytes");
        Check(await File.ReadAllTextAsync(a.ArchivePath)=="hash A existing","Historical collision lost content"); await tx.CommitAsync();
    }
    public static async Task DeferredCleanupRequiresReplacement()
    {
        await using var f=await Fixture.Create(); await f.StopEngine(); var old=await Add(f,f.Archive,"last-copy.txt","must survive"); string target=Path.Combine(f.Root,"new");
        var service=new ArchiveMigrationService(f.Store); await using var tx=await service.PrepareAsync(f.Archive,target,f.Sources);
        using(var held=new FileStream(old.ArchivePath,FileMode.Open,FileAccess.Read,FileShare.Read))
            Check((await tx.CommitAsync()).CleanupPendingFiles==1,"Failed to retain a committed cleanup fixture");
        string unavailable=target+"-offline"; Directory.Move(target,unavailable);
        try
        {
            var result=await service.RecoverAsync(target,f.Sources);
            Check(result.CleanupPendingFiles==1&&File.Exists(old.ArchivePath),"Recovery deleted last accessible copy while destination was offline");
        }
        finally { Directory.Move(unavailable,target); }
        string newPath=(await f.Store.QueryAsync()).Single().ArchivePath; await File.WriteAllTextAsync(newPath,"damaged replacement");
        Check((await service.RecoverAsync(target,f.Sources)).CleanupPendingFiles==1&&File.Exists(old.ArchivePath),"Recovery deleted old bytes after destination corruption");
        await File.WriteAllTextAsync(newPath,"must survive");
        Check((await service.RecoverAsync(target,f.Sources)).CleanupPendingFiles==0&&!File.Exists(old.ArchivePath),"Verified replacement did not allow safe cleanup retry");
    }
    public static async Task DeferredCleanupOldRootOffline()
    {
        await using var f=await Fixture.Create(); await f.StopEngine(); var old=await Add(f,f.Archive,"offline-old.txt","bytes"); string target=Path.Combine(f.Root,"new");
        var service=new ArchiveMigrationService(f.Store); await using var tx=await service.PrepareAsync(f.Archive,target,f.Sources);
        using(var held=new FileStream(old.ArchivePath,FileMode.Open,FileAccess.Read,FileShare.Read)) await tx.CommitAsync();
        string unavailable=f.Archive+"-offline"; Directory.Move(f.Archive,unavailable);
        try { Check((await service.RecoverAsync(target,f.Sources)).CleanupPendingFiles==1&&(await f.Store.ReadMigrationAsync())!=null,"Offline old root was mistaken for cleaned files"); }
        finally { Directory.Move(unavailable,f.Archive); }
        Check((await service.RecoverAsync(target,f.Sources)).CleanupPendingFiles==0&&!File.Exists(old.ArchivePath),"Returning old media did not retry cleanup");
    }
    public static async Task RecoverySettingsAcknowledgment()
    {
        await using var f=await Fixture.Create(); await f.StopEngine(); var old=await Add(f,f.Archive,"save-settings.txt","bytes"); string target=Path.Combine(f.Root,"new");
        var service=new ArchiveMigrationService(f.Store); var tx=await service.PrepareAsync(f.Archive,target,f.Sources);
        string diskSetting=target;
        await Throws<IOException>(()=>service.RecoverAsync(target,f.Sources,persistArchiveRoot:_=>throw new IOException("synthetic settings save failure")),"Settings persistence failure was swallowed");
        Check((await f.Store.ReadMigrationAsync())?.State=="RolledBackCleanup"&&diskSetting==target,"Recovery erased the only durable root decision before settings save");
        var recovered=await new ArchiveMigrationService(f.Store).RecoverAsync(diskSetting,f.Sources,persistArchiveRoot:root=> {diskSetting=root; return Task.CompletedTask;});
        Check(diskSetting==f.Archive&&recovered.ArchiveRoot==f.Archive&&(await f.Store.ReadMigrationAsync())==null,"Recovery failed to retry durable root acknowledgment");
        Check((await f.Store.QueryAsync()).Single()==old,"Acknowledged recovery lost original index"); await tx.DisposeAsync();
    }
    public static async Task ReusedDeletedNames()
    {
        await using var f=await Fixture.Create(); await f.StopEngine();
        var ignored=await Add(f,f.Archive,"reused.txt","old ignored hash"); await f.Store.DeleteAsync(ignored.Id);
        var active=await Add(f,f.Archive,"reused.txt","new archived hash");
        var orphan=await Add(f,f.Archive,"user-now.txt","deleted archive"); await f.Store.DeleteAsync(orphan.Id); await File.WriteAllTextAsync(orphan.ArchivePath,"later user file");
        string target=Path.Combine(f.Root,"new"); await using var tx=await new ArchiveMigrationService(f.Store).PrepareAsync(f.Archive,target,f.Sources);
        var rows=await f.Store.MigrationRecordsAsync();
        Check(rows.Single(row=>row.Record.Id==ignored.Id).Record.Status=="Ignored","Ignored history changed");
        Check(await File.ReadAllTextAsync(rows.Single(row=>row.Record.Id==active.Id).Record.ArchivePath)=="new archived hash","Live replacement failed old tombstone hash validation");
        await tx.CommitAsync();
        Check(await File.ReadAllTextAsync(orphan.ArchivePath)=="later user file","Migration claimed a later user file through a tombstone");
    }
    public static async Task PendingCleanupAfterRecovery()
    {
        await using var f=await Fixture.Create(); await f.StopEngine(); var pending=await AddPending(f,f.Archive,"pending-final.txt","pending content"); string target=Path.Combine(f.Root,"new");
        var service=new ArchiveMigrationService(f.Store); await using var tx=await service.PrepareAsync(f.Archive,target,f.Sources);
        using(var held=new FileStream(pending.Temp,FileMode.Open,FileAccess.Read,FileShare.Read))
        {
            Check((await tx.CommitAsync()).CleanupPendingFiles==1,"Old pending lock did not defer cleanup");
            await using var successor=new ArchiveEngine(f.Store,target,f.Sources); await successor.RecoverAsync();
            Check((await f.Store.QueryAsync()).Single().Status=="Archived","Migrated Pending did not become final");
        }
        Check((await service.RecoverAsync(target,f.Sources)).CleanupPendingFiles==0&&!File.Exists(pending.Temp),"Cleanup could not follow staged replacement into its final path");
    }
    public static async Task ExplicitDeletionDuringCleanup()
    {
        await using var f=await Fixture.Create(); await f.StopEngine();
        var first=await Add(f,f.Archive,"shared-delete.txt","delete explicitly");
        var second=await Add(f,f.Archive,"shared-delete.txt","delete explicitly",name:"shared-reference.txt");
        string target=Path.Combine(f.Root,"new"); var service=new ArchiveMigrationService(f.Store);
        await using var tx=await service.PrepareAsync(f.Archive,target,f.Sources);
        using(var held=new FileStream(first.ArchivePath,FileMode.Open,FileAccess.Read,FileShare.Read))
        {
            Check((await tx.CommitAsync()).CleanupPendingFiles==1,"Shared cleanup was not deferred");
            await f.Store.DeleteAsync(first.Id);
            Check((await f.Store.StatisticsAsync()).IgnoredCount==2,"Explicit deletion did not cover every shared owner");
        }
        var result=await service.RecoverAsync(target,f.Sources);
        Check(result.CleanupPendingFiles==0&&!File.Exists(first.ArchivePath)&&(await f.Store.ReadMigrationAsync())==null,"Explicit deletion could not finish owned old cleanup");
        Check((await f.Store.MigrationRecordsAsync()).Where(row=>row.Record.Id==first.Id||row.Record.Id==second.Id).All(row=>row.Record.Status=="Ignored"),"Cleanup resurrected user-deleted records");
    }
    private static async Task<ArchiveRecord> Add(Fixture fixture,string root,string relative,string content,string? name=null)
    {
        string path=Path.Combine(root,relative.Replace('/',Path.DirectorySeparatorChar)); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if(!File.Exists(path)) await File.WriteAllTextAsync(path,content);
        var stamp=new DateTimeOffset(2026,1,2,3,4,5,TimeSpan.Zero);
        var record=new ArchiveRecord(0,name??Path.GetFileName(path),Path.Combine(fixture.Source,name??relative),path,"account",FileCategory.Document,Path.GetExtension(path),new FileInfo(path).Length,await ArchiveEngine.HashAsync(path),stamp,stamp.AddMinutes(1),stamp.AddDays(-2),"Pending","history marker");
        long id=await fixture.Store.PrepareAsync(record,path+".partial"); await fixture.Store.CompleteAsync(id); return record with {Id=id,Status="Archived"};
    }
    private static async Task<(ArchiveRecord Record,string Temp)> AddPending(Fixture fixture,string root,string name,string content)
    {
        string final=Path.Combine(root,name),temp=Path.Combine(root,".wfd-"+Guid.NewGuid().ToString("N")+".partial"); await File.WriteAllTextAsync(temp,content);
        var stamp=DateTimeOffset.UtcNow;
        var record=new ArchiveRecord(0,name,Path.Combine(fixture.Source,name),final,"account",FileCategory.Document,Path.GetExtension(name),new FileInfo(temp).Length,await ArchiveEngine.HashAsync(temp),stamp,stamp,stamp,"Pending","pending history");
        long id=await fixture.Store.PrepareAsync(record,temp); return (record with {Id=id},temp);
    }
    private static async Task Throws<T>(Func<Task> action,string message) where T:Exception
    { try { await action(); } catch(T) { return; } throw new InvalidOperationException(message); }
    private static void Check(bool value,string message) { if(!value) throw new InvalidOperationException(message); }
    private sealed class InlineProgress(Action<ArchiveMigrationProgress> action) : IProgress<ArchiveMigrationProgress>
    { public void Report(ArchiveMigrationProgress value)=>action(value); }
}
