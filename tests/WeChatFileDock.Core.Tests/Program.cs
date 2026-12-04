using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using WeChatFileDock.Core;
using WeChatFileDock.Core.Updates;

if(args.Length>0 && args[0]=="--crash") { await CrashChild(args[1],args[2]); return; }
var tests=new List<(string Name,Func<Task> Run)>
{
    ("copy persists after source deletion and restart",CopySurvivesSourceDeletion),
    ("real signatures classify media and encrypted DAT stays unsupported",MediaClassification),
    ("duplicate events and same-name different contents are safe",CollisionAndDedup),
    ("source edits retain both archived versions",SourceVersions),
    ("delete tombstone prevents resurrection; explicit reimport restores",DeleteAndReimport),
    ("ASCII source case aliases retain ignore across timestamp changes",()=>SourcePathCaseRegression.DeletedAlias("Shared.txt","shared.txt")),
    ("Unicode source case aliases retain ignore across timestamp changes",()=>SourcePathCaseRegression.DeletedAlias("Ä.txt","ä.txt")),
    ("Unicode source case aliases do not retain stale failure records",SourcePathCaseRegression.FailureAliases),
    ("Unicode first-seen aliases preserve the earliest historical timestamp",SourcePathCaseRegression.FirstSeenAliases),
    ("Unicode source-root aliases reuse the existing opt-out baseline",SourcePathCaseRegression.BaselineAliases),
    ("continuous writer and temporary lock are retried",ConcurrentWriter),
    ("cancelled copying does not publish a partial file",Cancellation),
    ("renamed download and moved directory are watched",WatcherRenameAndMove),
    ("pause keeps archives readable and resume drains queue",PauseResume),
    ("source failure does not stop later files",FailureIsolation),
    ("archive path nesting and links are rejected",PathSafety),
    ("bounded candidate discovery handles old/new layouts and accounts",Discovery),
    ("linked discovery candidate does not hide valid sibling folders",DiscoveryFailureIsolation),
    ("configured WeChat storage takes priority over default locations",WeChatDiscoveryRegression.ConfiguredLocationWins),
    ("WeChat storage hints validate encodings and fall back safely",WeChatDiscoveryRegression.HintFormatsAndFallback),
    ("explicit WeChat discovery scopes remain bounded",WeChatDiscoveryRegression.ExplicitScopesRemainBounded),
    ("discovered attachment roots archive deep folders and new months",WeChatDiscoveryRegression.NestedAttachmentsArchiveAndWatch),
    ("WeChat discovery skips linked candidates without losing siblings",WeChatDiscoveryRegression.LinkedCandidatesAreSkipped),
    ("source identities merge historical aliases without reviving ignored files",SourceIdentityMigration),
    ("restored source clears obsolete failures without duplicate copies",RecoveredSourceClearsFailure),
    ("source retries preserve other recoverable staged versions",SourceRetryPreservesStagedVersion),
    ("filters pagination and statistics return correct records",QueryAndStatistics),
    ("format filters combine with category search source and date before paging",FormatFilterRegression.CombinesFiltersBeforePaging),
    ("format filters normalize extensions and parameterize unusual values",FormatFilterRegression.NormalizesAndParameterizesExtensions),
    ("release manifest checks avoid anonymous API quota",UpdateCheckRegression.ManifestCheckAvoidsAnonymousApi),
    ("release manifest redirects stay in official releases",UpdateCheckRegression.ManifestRedirectsStayInOfficialRelease),
    ("release manifest schema rejects untrusted fields",UpdateCheckRegression.ManifestSchemaRejectsUntrustedFields),
    ("only missing release manifests use API compatibility fallback",UpdateCheckRegression.OnlyMissingManifestUsesApiFallback),
    ("release manifest transfer is bounded and cancellable",UpdateCheckRegression.ManifestTransferIsBoundedAndCancelable),
    ("update metadata checks never download packages",UpdateCheckRegression.LatestCheckNeverDownloads),
    ("update checks count stable versions across release pages",UpdateCheckRegression.CountsStableVersionsAcrossPages),
    ("update checks reject untrusted release metadata",UpdateCheckRegression.RejectsUntrustedReleaseMetadata),
    ("update metadata failures remain bounded",UpdateCheckRegression.MetadataFailuresAreBounded),
    ("update downloads commit only verified packages",UpdateCheckRegression.DownloadsOnlyVerifiedPackage),
    ("corrupt update downloads never commit",UpdateCheckRegression.CorruptDownloadsNeverCommit),
    ("cancelled update download removes only its own partial",UpdateCheckRegression.CancellationOnlyRemovesOwnedPartial),
    ("update downloads reject unsafe destination paths",UpdateCheckRegression.RejectsUnsafeDownloadTargets),
    ("portable updates preserve user files while replacing the package",PortableUpdateRegression.InstallsCompletePackagePreservingData),
    ("portable updates require confirmation and unchanged payload",PortableUpdateRegression.RequiresConfirmationAndUntamperedPayload),
    ("portable update failures roll back every modified file",PortableUpdateRegression.RollsBackEveryModifiedFile),
    ("a locked runtime prevents portable update changes",PortableUpdateRegression.LockedRuntimeLeavesOriginalPackageIntact),
    ("portable updates reject dangerous ZIP paths",PortableUpdateRegression.RejectsDangerousZipPaths),
    ("portable updates reject invalid versions and directory overlaps",PortableUpdateRegression.RejectsInvalidPackagesAndLocations),
    ("portable ZIP expansion and file counts stay bounded",PortableUpdateRegression.BoundsZipExpansionAndFileCount),
    ("portable update lock probes do not create installation files",PortableUpdateRegression.InstallationLockDoesNotMutateOnProbe),
    ("first-run opt-out does not skip offline new files on restart",BaselineRestart),
    ("first offline source establishes opt-out baseline before monitoring",FirstOfflineBaseline),
    ("returning source with baseline imports files received while offline",EstablishedBaselineOfflineReturn),
    ("cancelling a scan keeps later sources monitored",CancelledScanKeepsOtherWatchers),
    ("scan summaries retain access failures until a healthy rescan",ScanFailureSummary),
    ("crash during copy cleans uncommitted staging",()=>CrashRecovery("copy")),
    ("crash after durable journal recovers without source",()=>CrashRecovery("prepared")),
    ("crash after rename commits index without duplicate",()=>CrashRecovery("renamed")),
    ("failed final rename preserves recoverable staged data",RecoveryFailurePreservesTemp),
    ("zero-length document and Unicode filenames round trip",UnicodeAndEmpty),
    ("thumbnail and temporary files are excluded",ExcludedFiles),
    ("thumbnail suffixes preserve ordinary documents and exclude known cache files",ThumbnailFilterRegression.DirectDocuments),
    ("initial scans and rescans retain ordinary directories with thumbnail or temporary suffixes",ThumbnailFilterRegression.InitialScanAndRescan),
    ("moved ordinary directories archive through watcher events without a rescan",ThumbnailFilterRegression.DirectoryArrival),
    ("real file events retain replacements and edits with unchanged size and timestamp",FileEventRecheckRegression.SameSignatureEvents),
    ("event content review preserves hashed ignores and explicit path ignores",FileEventRecheckRegression.IgnoreRules),
    ("file changes cross the opt-out baseline while ordinary scans and duplicate events stay bounded",FileEventRecheckRegression.BaselineAndOrdinaryScan),
    ("cancelled full-queue scans retain merged change events for a content rescan",FileEventRecheckRegression.CancelledScanRetainsMergedEvent),
    ("failed same-signature event reviews recover after restart without another event",FileEventRecheckRegression.FailedReviewSurvivesRestart),
    ("normal exit retains observed paused changes without importing skipped siblings",ReviewJournalRegression.PausedExitRetainsEvents),
    ("review journal snapshots isolate loaded owners across roots and Windows case aliases",ReviewJournalStoreRegression.OwnerIsolation),
    ("review journal replacement rolls back atomically on write failure",ReviewJournalStoreRegression.AtomicReplacement),
    ("validation disposal and partial startup preserve unconsumed review ownership",ReviewJournalRegression.ValidationAndPartialStartKeepJournal),
    ("recovering an older Pending archive does not acknowledge a newer source review",ReviewJournalRegression.OldPendingPreservesNewReview),
    ("failed content review survives later recovery of an older staged version",ReviewJournalRegression.FailedReviewSurvivesOlderRecovery),
    ("journal replay reports missing files but retains offline-root intent",ReviewJournalRegression.MissingFileAndOfflineRoot),
    ("source review keeps same-ID roots and skipped baselines separate",ReviewJournalRegression.SourceScopeKeepsRootsAndBaselinesSeparate),
    ("journal replay starts in the background with bounded queue backpressure",ReviewJournalRegression.ReplayUsesBackgroundBackpressure),
    ("engine journal save failure propagates and preserves the previous snapshot",ReviewJournalRegression.EngineSaveFailurePropagates),
    ("failed journal save hands observed content to a successor without duplicates",ReviewHandoffRegression.FailedSaveReplaysObservedChange),
    ("handoff rejects other stores and survives startup failure before journal load",ReviewHandoffRegression.IdentityAndPreloadFailure),
    ("handoff carries dormant owners through repeated failure and partial startup",ReviewHandoffRegression.DormantOwnersSurviveRepeatedFailure),
    ("shared physical copy deletion ignores all references",SharedCopyDeletion),
    ("ASCII case-equivalent archive paths share deletion and byte accounting",()=>CaseEquivalentArchivePaths("Shared.txt","shared.txt")),
    ("non-ASCII case-equivalent archive paths share deletion and byte accounting",()=>CaseEquivalentArchivePaths("Ä.txt","ä.txt")),
    ("case-equivalent temporary references preserve shared staged files",CaseEquivalentTemporaryReferences),
    ("failed deletion preserves visible archived records",FailedDeletion),
    ("deleting an unsigned failed task ignores its path until reimport",DeletedFailedTaskStaysIgnored),
    ("failed shared-copy deletion restores every prior state",FailedDeletionPreservesPriorStates),
    ("deleted staging stays ignored without deleting shared recovery data",DeletedStagingStaysIgnored),
    ("interrupted deletion remains pending while its file is locked",DeletingRecoveryRetriesDeletion),
    ("pending journal recovers after archive location changes",OldRootRecovery),
    ("active startup scan is cancellable without stopping monitor",CancelStartupScan),
    ("cancelled opt-out baseline does not import unconfirmed old files",CancelBaseline),
    ("unwritable destination failure retains earlier archives",DestinationFailure),
    ("missing archived file is reported accurately",MissingArchive),
    ("overlapping sources and drive-root ancestry are rejected",SourceOverlap),
};
tests.AddRange(ArchiveMigrationRegression.Cases);
if(OperatingSystem.IsWindows())
{
    tests.Insert(0,("WAL opens with a mapped SHM file and retains original table data",SqliteShmRegression.Run));
    tests.Add(("device path aliases cannot bypass directory overlap validation",DevicePathValidationRegression.LocalAliases));
    tests.Add(("device namespace grammar preserves ordinary identity and UNC boundaries",DevicePathValidationRegression.NamespaceGrammar));
    tests.Add(("root recreation rebinds live watchers without periodic scanning",RootWatcherRebindRegression.RootRecreationUsesEvents));
    tests.Add(("an actual scan refreshes bindings after parent replacement",RootWatcherRebindRegression.ParentReplacementRefreshesOnActualScan));
    tests.Add(("provisional watcher events preserve same-signature content before publication",RootWatcherRebindRegression.ProvisionalWatcherPreservesContentReview));
    tests.Add(("healthy watcher retirement retains already dispatched same-signature changes",RootWatcherRebindRegression.HealthyRetirementKeepsDispatchedEvents));
    tests.Add(("healthy parent retirement retains already dispatched root changes",RootWatcherRebindRegression.HealthyParentRetirementKeepsRootEvents));
    tests.Add(("healthy scan retains native notifications awaiting dispatch",RootWatcherRebindRegression.HealthyScanPreservesUndispatchedNativeEvents));
}
else Console.WriteLine("SKIP mapped SHM, device-path and root-watcher regressions: Windows required (not counted as passed).");
int failures=0;
foreach(var (name,run) in tests)
{
    try { await run(); Console.WriteLine("PASS " + name); }
    catch(Exception ex) { failures++; Console.WriteLine("FAIL " + name + "\n" + ex); }
}
Console.WriteLine($"RESULT {tests.Count-failures}/{tests.Count} passed");
Environment.ExitCode=failures==0?0:1;

static void Check(bool condition,string message) { if(!condition) throw new Exception(message); }
static async Task WaitUntil(Func<Task<bool>> predicate,string message,int milliseconds=12000)
{
    var sw=Stopwatch.StartNew(); while(sw.ElapsedMilliseconds<milliseconds) { if(await predicate()) return; await Task.Delay(50); }
    throw new Exception("Timed out: " + message);
}
static async Task CopySurvivesSourceDeletion()
{
    await using var f=await Fixture.Create(); string file=await f.Write("方案 中文.txt","content survives");
    var record=await f.Engine.ArchiveFileAsync(file,"account"); Check(record?.Status=="Archived","No complete copy");
    File.Delete(file); Check(await File.ReadAllTextAsync(record!.ArchivePath)=="content survives","Source deletion affected archive");
    var reopened=new ArchiveStore(f.Db); await reopened.InitializeAsync(); var rows=await reopened.QueryAsync();
    Check(rows.Count==1 && rows[0].ArchivePath!=file && rows[0].ContentHash==await ArchiveEngine.HashAsync(rows[0].ArchivePath),"Index/hash not durable");
}
static async Task MediaClassification()
{
    await using var f=await Fixture.Create();
    var signatures=new (string,byte[],FileCategory)[]
    {
        ("image.png",new byte[]{137,80,78,71,13,10,26,10,0,0,0,0},FileCategory.Image),
        ("photo.dat",new byte[]{255,216,255,224,0,0,0,0},FileCategory.Image),
        ("movie.mp4",new byte[]{0,0,0,24,102,116,121,112,105,115,111,109,0,0,0,0},FileCategory.Video),
        ("paper.pdf",Encoding.ASCII.GetBytes("%PDF-1.7 test"),FileCategory.Document),
        ("encrypted.dat",new byte[]{1,3,5,7,9,11},FileCategory.Other)
    };
    foreach(var (name,bytes,category) in signatures)
    {
        var path=Path.Combine(f.Source,name); await File.WriteAllBytesAsync(path,bytes);
        var r=await f.Engine.ArchiveFileAsync(path,"account"); Check(r?.Category==category,"Wrong category " + name);
        if(name=="encrypted.dat") Check(r!.ArchivePath.EndsWith(".dat") && r.Note!.Contains("未解码"),"Encrypted DAT advertised as image");
        if(name=="photo.dat") Check(r!.OriginalName=="photo.dat" && r.ArchivePath.EndsWith(".dat.jpg"),"Detected DAT lost original name");
    }
    Check(FileClassifier.Classify(".jpg",new byte[]{1,2,3}).Category==FileCategory.Other,"Bad JPG blindly trusted");
}
static async Task CollisionAndDedup()
{
    await using var f=await Fixture.Create(); var a=await f.Write("first/report.txt","alpha"); var b=await f.Write("second/report.txt","beta");
    var one=await f.Engine.ArchiveFileAsync(a,"account"); var two=await f.Engine.ArchiveFileAsync(b,"account");
    for(int i=0;i<5;i++) await f.Engine.ArchiveFileAsync(a,"account");
    Check(one!.ArchivePath!=two!.ArchivePath,"Collision overwrote copy");
    Check(await File.ReadAllTextAsync(one.ArchivePath)=="alpha" && await File.ReadAllTextAsync(two.ArchivePath)=="beta","Collision content lost");
    Check((await f.Store.StatisticsAsync()).Count==2,"Duplicate events create duplicate index");
}
static async Task SourceVersions()
{
    await using var f=await Fixture.Create(); var p=await f.Write("report.txt","version A"); var a=await f.Engine.ArchiveFileAsync(p,"account");
    await File.WriteAllTextAsync(p,"version B longer"); var b=await f.Engine.ArchiveFileAsync(p,"account");
    Check(a!.ArchivePath!=b!.ArchivePath && File.Exists(a.ArchivePath),"Prior revision overwritten");
    Check((await f.Store.QueryAsync()).Count==2,"Both revisions not retained");
}
static async Task DeleteAndReimport()
{
    await using var f=await Fixture.Create(); var p=await f.Write("delete.txt","keep source"); var r=await f.Engine.ArchiveFileAsync(p,"account");
    await f.Store.DeleteAsync(r!.Id); Check(File.Exists(p) && !File.Exists(r.ArchivePath),"Deletion touched source");
    await f.Engine.ArchiveFileAsync(p,"account"); Check((await f.Store.QueryAsync()).Count==0,"Tombstone resurrected");
    await f.Store.ReimportIgnoredAsync(); var restored=await f.Engine.ArchiveFileAsync(p,"account");
    Check(restored?.Status=="Archived" && File.Exists(restored.ArchivePath),"Explicit reimport failed");
}
static async Task ConcurrentWriter()
{
    await using var f=await Fixture.Create(); var p=Path.Combine(f.Source,"writing.txt");
    var writer=new FileStream(p,FileMode.Create,FileAccess.Write,FileShare.ReadWrite);
    await writer.WriteAsync(Encoding.UTF8.GetBytes("first")); await writer.FlushAsync();
    var task=f.Engine.ArchiveFileAsync(p,"account");
    await Task.Delay(130); await writer.WriteAsync(Encoding.UTF8.GetBytes(" second")); await writer.FlushAsync();
    Check((await f.Store.StatisticsAsync()).Count==0,"Published while writer held handle");
    await Task.Delay(150); await writer.DisposeAsync();
    var r=await task; Check(r?.Status=="Archived" && await File.ReadAllTextAsync(r.ArchivePath)=="first second","Writer retry failed");
}
static async Task Cancellation()
{
    await using var f=await Fixture.Create(); var p=await f.Write("cancel.txt",new string('x',1024*1024));
    using var cancel=new CancellationTokenSource(15);
    try { await f.Engine.ArchiveFileAsync(p,"account",cancel.Token); throw new Exception("Cancellation ignored"); } catch(OperationCanceledException) {}
    Check((await f.Store.StatisticsAsync()).Count==0,"Cancelled job shown complete");
    Check(!Directory.GetFiles(f.Archive,"*.partial",SearchOption.AllDirectories).Any(),"Cancelled unprepared temp leaked");
}
static async Task WatcherRenameAndMove()
{
    await using var f=await Fixture.Create(); await f.Engine.StartAsync();
    var temp=await f.Write("received.part","finished"); await Task.Delay(150); File.Move(temp,Path.Combine(f.Source,"received.txt"));
    var outside=Path.Combine(f.Root,"move-me"); Directory.CreateDirectory(outside); await File.WriteAllTextAsync(Path.Combine(outside,"inside.txt"),"moved");
    Directory.Move(outside,Path.Combine(f.Source,"batch"));
    await WaitUntil(async()=> (await f.Store.StatisticsAsync()).Count==2,"rename/directory move watcher");
    Check((await f.Store.QueryAsync()).All(r=>r.Status=="Archived"),"Watcher produced nonfinal records");
}
static async Task PauseResume()
{
    await using var f=await Fixture.Create(); await f.Engine.StartAsync(); f.Engine.Pause(); var p=await f.Write("paused.txt","queued");
    await Task.Delay(200); Check((await f.Store.StatisticsAsync()).Count==0,"Paused archive processed");
    f.Engine.Resume(); await WaitUntil(async()=> (await f.Store.StatisticsAsync()).Count==1,"resume");
}
static async Task FailureIsolation()
{
    await using var f=await Fixture.Create(new ArchiveOptions {StabilityInterval=TimeSpan.FromMilliseconds(10),StableSamples=1,RetryCount=1});
    await f.Engine.ArchiveFileAsync(Path.Combine(f.Source,"gone.txt"),"account");
    var p=await f.Write("works.txt","good"); var r=await f.Engine.ArchiveFileAsync(p,"account");
    Check(r?.Status=="Archived" && (await f.Store.StatisticsAsync()).FailedCount==1,"Failure stopped next file or was hidden");
}
static async Task PathSafety()
{
    await using var f=await Fixture.Create();
    foreach(var root in new[]{f.Source,Path.Combine(f.Source,"archive"),f.Root})
    { try { PathPolicy.Validate(root,f.Sources); throw new Exception("Overlap accepted"); } catch(ArgumentException) {} }
    var link=Path.Combine(f.Root,"source-link");
    var start=new ProcessStartInfo("cmd.exe") { UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true };
    start.ArgumentList.Add("/c"); start.ArgumentList.Add("mklink"); start.ArgumentList.Add("/J"); start.ArgumentList.Add(link); start.ArgumentList.Add(f.Source);
    using var child=Process.Start(start)!; await child.WaitForExitAsync();
    Check(child.ExitCode==0,"Could not create junction fixture");
    try { PathPolicy.Validate(f.Archive,new[]{new SourceFolder("link",link,"test")}); throw new Exception("Junction accepted"); } catch(IOException) {}
    Directory.Delete(link); // delete the junction itself, never its target
}
static async Task Discovery()
{
    await using var f=await Fixture.Create(); string candidates=Path.Combine(f.Root,"candidates");
    Directory.CreateDirectory(Path.Combine(candidates,"account-one","FileStorage","File"));
    Directory.CreateDirectory(Path.Combine(candidates,"account-two","msg","attach"));
    var found=await new DiscoveryService().DiscoverAsync(new[]{candidates}); var own=found.Where(s=>s.Path.StartsWith(candidates,StringComparison.OrdinalIgnoreCase)).ToArray();
    Check(own.Length==2 && own.All(s=>s.Enabled && s.Evidence.Contains("微信")),"Recognized attachment folders were not selected automatically");
    Check(own.Select(s=>s.Id).Distinct().Count()==2,"Account IDs collided");
}
static async Task QueryAndStatistics()
{
    await using var f=await Fixture.Create();
    foreach(var (n,t) in new[]{("gamma.txt","123"),("alpha.txt","1"),("beta.txt","12")}) { var p=await f.Write(n,t); await f.Engine.ArchiveFileAsync(p,"account"); }
    var page=await f.Store.QueryAsync(new ArchiveQuery(Sort:"name",Offset:1,Limit:1)); Check(page.Count==1 && page[0].OriginalName=="beta.txt","Paging/sort wrong");
    Check((await f.Store.QueryAsync(new ArchiveQuery(Search:"amm",Category:FileCategory.Document,SourceId:"account"))).Count==1,"Filters wrong");
    Check((await f.Store.QueryAsync(new ArchiveQuery(Since:DateTimeOffset.UtcNow.AddDays(1)))).Count==0,"Time filter wrong");
    var stats=await f.Store.StatisticsAsync(); Check(stats.Count==3 && stats.TotalBytes==6,"Statistics wrong");
}
static async Task DiscoveryFailureIsolation()
{
    await using var f=await Fixture.Create();
    string candidates=Path.Combine(f.Root,"discovery-isolation");
    string linked=Path.Combine(candidates,"FileStorage","File");
    string validSibling=Path.Combine(candidates,"FileStorage","Image");
    string validAccount=Path.Combine(candidates,"another-account","msg","file");
    Directory.CreateDirectory(validSibling); Directory.CreateDirectory(validAccount);
    var start=new ProcessStartInfo("cmd.exe") { UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true };
    start.ArgumentList.Add("/c"); start.ArgumentList.Add("mklink"); start.ArgumentList.Add("/J"); start.ArgumentList.Add(linked); start.ArgumentList.Add(f.Source);
    using var child=Process.Start(start)!; await child.WaitForExitAsync();
    Check(child.ExitCode==0,"Could not create isolated discovery junction");
    try
    {
        var found=await new DiscoveryService().DiscoverAsync(new[]{candidates});
        var paths=found.Select(s=>s.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Check(!paths.Contains(linked),"Discovery followed a linked candidate");
        Check(paths.Contains(validSibling) && paths.Contains(validAccount),"One rejected candidate hid valid sibling folders or accounts");
    }
    finally { Directory.Delete(linked); }
}
static async Task SourceIdentityMigration()
{
    await using var f=await Fixture.Create();
    var candidates=Path.Combine(f.Root,"candidates");
    var account=Path.Combine(candidates,"Account%_中文😀");
    var source=Path.Combine(account,"FileStorage","File");
    Directory.CreateDirectory(source);
    var hash=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source.ToUpperInvariant()))).ToLowerInvariant();
    var legacyAuto=new SourceFolder(PathPolicy.SafeName(Path.GetFileName(account))+"-"+hash[..8],source,"legacy automatic");
    var legacyManual=new SourceFolder(hash[..12],source,"legacy manual");
    var legacyBaseline=new SourceFolder("historical-baseline-id",source,"legacy baseline");
    var discovered=(await new DiscoveryService().DiscoverAsync([candidates])).Single(s=>s.Path==source);
    Check(discovered.Id==SourceIdentity.FromPath(source) && discovered.Id==legacyManual.Id,"Discovery and manual selection generated different path identities");
    Check(SourceIdentity.FromPath(source.ToUpperInvariant()+Path.DirectorySeparatorChar)==discovered.Id,"Path identity changed with casing or trailing separator");
    var kept=Path.Combine(source,"keep.txt"); var ignored=Path.Combine(source,"deleted.txt"); var skipped=Path.Combine(source,"opt-out.txt");
    await File.WriteAllTextAsync(kept,"keep this archived copy");
    await File.WriteAllTextAsync(ignored,"do not resurrect after re-adding the source");
    await File.WriteAllTextAsync(skipped,"first-run opt-out remains in force");
    ArchiveRecord keptRecord;
    var options=new ArchiveOptions {StabilityInterval=TimeSpan.FromMilliseconds(5),StableSamples=1,RetryCount=1};
    await using(var oldEngine=new ArchiveEngine(f.Store,f.Archive,[legacyAuto],options:options))
    {
        keptRecord=(await oldEngine.ArchiveFileAsync(kept,legacyAuto.Id))!;
        var deleted=(await oldEngine.ArchiveFileAsync(ignored,legacyAuto.Id))!;
        await f.Store.DeleteAsync(deleted.Id);
    }
    var info=new FileInfo(skipped);
    await f.Store.RecordStateAsync(legacyBaseline.Id,skipped,"Skipped","legacy opt-out",info.Length,info.LastWriteTimeUtc);
    await f.Store.CompleteBaselineAsync(legacyBaseline);
    var earliest=await f.Store.RememberDiscoveryAsync(legacyAuto.Id,skipped);
    await Task.Delay(5);
    var later=await f.Store.RememberDiscoveryAsync(legacyManual.Id,skipped);
    Check(later>=earliest,"Fixture discovery timestamps are invalid");

    // '%'/'_' are literal path characters. Reused IDs in this sibling root must not move.
    var sibling=Path.Combine(candidates,"AccountAX中文😀","FileStorage","File");
    Directory.CreateDirectory(sibling);
    var siblingSource=legacyBaseline with { Path=sibling };
    var siblingFile=Path.Combine(sibling,"unrelated.txt");
    await File.WriteAllTextAsync(siblingFile,"another source root");
    var siblingInfo=new FileInfo(siblingFile);
    await f.Store.RecordStateAsync(siblingSource.Id,siblingFile,"Skipped","unrelated baseline",siblingInfo.Length,siblingInfo.LastWriteTimeUtc);
    await f.Store.CompleteBaselineAsync(siblingSource);
    var siblingSeen=await f.Store.RememberDiscoveryAsync(siblingSource.Id,siblingFile);

    var resolved=(await f.Store.ResolveSourcesAsync([legacyManual with { Path=source.ToUpperInvariant()+Path.DirectorySeparatorChar }])).Single();
    Check(await f.Store.HasBaselineAsync(resolved),"Historical same-root opt-out baseline was lost");
    Check(await f.Store.HasUnchangedAsync(resolved.Id,skipped,info.Length,info.LastWriteTimeUtc),"Skipped alias state was not migrated");
    Check(await f.Store.RememberDiscoveryAsync(resolved.Id,skipped)==earliest,"Alias migration lost the earliest discovery timestamp");
    Check(await f.Store.HasBaselineAsync(siblingSource) && await f.Store.HasUnchangedAsync(siblingSource.Id,siblingFile,siblingInfo.Length,siblingInfo.LastWriteTimeUtc),"Migration swallowed a different root reusing an old source ID");
    Check(await f.Store.RememberDiscoveryAsync(siblingSource.Id,siblingFile)==siblingSeen,"Migration changed a sibling root's discovery time");

    var next=(await f.Store.ResolveSourcesAsync([legacyAuto with { Id="new-requested-alias" }])).Single();
    Check(next.Id==resolved.Id,"Removing and re-adding a mapped root changed its stable identity");
    await using(var newEngine=new ArchiveEngine(f.Store,f.Archive,[next],options:options))
    {
        Check(await newEngine.ArchiveFileAsync(ignored,next.Id) is null,"Previously ignored file was resurrected by a new source alias");
        Check(await newEngine.ArchiveFileAsync(skipped,next.Id) is null,"Re-adding a source imported an opted-out file");
        Check(await newEngine.ArchiveFileAsync(kept,next.Id) is null,"Source migration duplicated an existing archive");
    }
    var rows=await f.Store.QueryAsync(); var stats=await f.Store.StatisticsAsync();
    Check(rows.Count==1 && rows[0].Id==keptRecord.Id && rows[0].ArchivePath==keptRecord.ArchivePath && rows[0].SourceId==resolved.Id,"Migration moved files or discarded archive history");
    Check(stats.Count==1 && stats.IgnoredCount==1 && await File.ReadAllTextAsync(keptRecord.ArchivePath)=="keep this archived copy","Migration changed archive contents or ignore intent");
}
static async Task RecoveredSourceClearsFailure()
{
    foreach(bool changedTimestamp in new[]{false,true})
    {
        await using var f=await Fixture.Create(new ArchiveOptions {StabilityInterval=TimeSpan.FromMilliseconds(5),StableSamples=1,RetryCount=1});
        var path=await f.Write("returns.txt","same content");
        var original=(await f.Engine.ArchiveFileAsync(path,"account"))!;
        File.Delete(path); await f.Engine.ArchiveFileAsync(path,"account");
        Check((await f.Store.StatisticsAsync()).FailedCount==1,"Missing source was not recorded as a failure");
        await File.WriteAllTextAsync(path,"same content");
        File.SetLastWriteTimeUtc(path,original.SourceModifiedAt.UtcDateTime.AddMinutes(changedTimestamp?1:0));
        await f.Engine.ArchiveFileAsync(path,"account");
        var rows=await f.Store.QueryAsync(); var stats=await f.Store.StatisticsAsync();
        Check(rows.Count==1 && rows[0].Id==original.Id && rows[0].Status=="Archived","Recovered source retained a stale failure or created a duplicate record");
        Check(stats.Count==1 && stats.FailedCount==0 && stats.TotalBytes==original.Size,"Recovered source still contributes to pending statistics");
        Check(await File.ReadAllTextAsync(original.ArchivePath)=="same content","Recovery changed the archived content");
    }
}
static async Task SourceRetryPreservesStagedVersion()
{
    foreach(var retry in new[]{"unchanged","same-content","new-content","failed-source"})
    {
        await using var f=await Fixture.Create(new ArchiveOptions {StabilityInterval=TimeSpan.FromMilliseconds(5),StableSamples=1,RetryCount=1});
        var source=await f.Write("versions.txt","original A");
        var original=(await f.Engine.ArchiveFileAsync(source,"account"))!;
        string temp=Path.Combine(f.Archive,".wfd-staged-version.partial"),destination=Path.Combine(f.Archive,"blocked-version.txt");
        await File.WriteAllTextAsync(temp,"recoverable B"); Directory.CreateDirectory(destination);
        var staged=original with { Id=0,ArchivePath=destination,Size=new FileInfo(temp).Length,ContentHash=await ArchiveEngine.HashAsync(temp),SourceModifiedAt=original.SourceModifiedAt.AddMinutes(1),Status="Pending" };
        long stagedId=await f.Store.PrepareAsync(staged,temp);
        await f.Engine.RecoverAsync();
        Check((await f.Store.PendingAsync()).Any(p=>p.Record.Id==stagedId && p.Record.Status=="Failed") && File.Exists(temp),"Fixture did not retain the blocked staged version");

        if(retry=="new-content") await File.WriteAllTextAsync(source,"new version C");
        if(retry is "same-content" or "new-content") File.SetLastWriteTimeUtc(source,original.SourceModifiedAt.UtcDateTime.AddMinutes(2));
        if(retry=="failed-source") File.Delete(source);
        await f.Engine.ArchiveFileAsync(source,"account");
        Check((await f.Store.PendingAsync()).Any(p=>p.Record.Id==stagedId && p.TemporaryPath==temp),retry+" erased the recovery journal for another source version");
        Check(File.Exists(temp),retry+" removed the durable staging file");

        Directory.Delete(destination); await f.Engine.RecoverAsync();
        var recovered=(await f.Store.QueryAsync()).Single(r=>r.Id==stagedId);
        Check(recovered.Status=="Archived" && await File.ReadAllTextAsync(recovered.ArchivePath)=="recoverable B",retry+" lost the previously staged version during recovery");
        Check(await File.ReadAllTextAsync(original.ArchivePath)=="original A","Recovery modified the original archived version");
        Check((await f.Store.StatisticsAsync()).Count==(retry=="new-content"?3:2),"Recovered versions were duplicated or hidden");
    }
}
static async Task BaselineRestart()
{
    await using var f=await Fixture.Create(); await f.Write("old.txt","old"); await f.Engine.StartAsync(false);
    await Task.Delay(250); Check((await f.Store.StatisticsAsync()).Count==0,"Baseline imported old files");
    await f.StopEngine(); await f.Write("while-offline.txt","new");
    f.NewEngine(); await f.Engine.StartAsync(false);
    await WaitUntil(async()=> (await f.Store.StatisticsAsync()).Count==1,"offline file after opt-out baseline");
    Check((await f.Store.QueryAsync())[0].OriginalName=="while-offline.txt","Old file baseline not preserved");
}
static async Task FirstOfflineBaseline()
{
    await using var f=await Fixture.Create(new ArchiveOptions {StabilityInterval=TimeSpan.FromMilliseconds(5),StableSamples=1,RetryCount=1,RescanInterval=TimeSpan.FromMinutes(10)});
    await f.Write("old.txt","existing before setup");
    string offline=Path.Combine(f.Root,"offline-source"); Directory.Move(f.Source,offline);
    await f.Engine.StartAsync(false);
    await WaitUntil(()=>Task.FromResult(!f.Engine.CurrentScanProgress.IsScanning),"initial offline scan");
    Check(!await f.Store.HasBaselineAsync(f.Sources[0]),"Offline source was falsely marked baselined");
    Directory.Move(offline,f.Source); await f.Engine.ScanAsync();
    Check(await f.Store.HasBaselineAsync(f.Sources[0]),"Returning source was queued without first recording its opt-out baseline");
    await f.Write("new.txt","arrived after baseline");
    await WaitUntil(async()=> (await f.Store.QueryAsync()).Any(r=>r.OriginalName=="new.txt" && r.Status=="Archived"),"watcher after delayed baseline");
    var rows=await f.Store.QueryAsync();
    Check(rows.Count==1 && rows[0].OriginalName=="new.txt","Previously offline old files ignored the import-existing opt-out");
}
static async Task EstablishedBaselineOfflineReturn()
{
    await using var f=await Fixture.Create(new ArchiveOptions {StabilityInterval=TimeSpan.FromMilliseconds(5),StableSamples=1,RetryCount=1,RescanInterval=TimeSpan.FromMinutes(10)});
    await f.Write("old.txt","old"); await f.Engine.StartAsync(false);
    await WaitUntil(()=>Task.FromResult(!f.Engine.CurrentScanProgress.IsScanning && f.Engine.PendingCount==0),"initial baseline scan");
    string offline=Path.Combine(f.Root,"offline-source"); Directory.Move(f.Source,offline);
    await f.Engine.ScanAsync();
    await File.WriteAllTextAsync(Path.Combine(offline,"while-offline.txt"),"received offline");
    Directory.Move(offline,f.Source); await f.Engine.ScanAsync();
    await WaitUntil(async()=> (await f.Store.StatisticsAsync()).Count==1,"existing baseline source return");
    Check((await f.Store.QueryAsync()).Single().OriginalName=="while-offline.txt","Restoring an established source rebuilt its baseline and swallowed a new file");
}
static async Task CancelledScanKeepsOtherWatchers()
{
    await using var f=await Fixture.Create();
    for(int i=0;i<150;i++) await f.Write($"old-{i}.txt","old");
    string later=Path.Combine(f.Root,"later-source"); Directory.CreateDirectory(later);
    await using var engine=new ArchiveEngine(f.Store,f.Archive,f.Sources.Concat(new[]{new SourceFolder("later",later,"isolated test fixture")}).ToArray(),
        options:new ArchiveOptions {StabilityInterval=TimeSpan.FromMilliseconds(1),StableSamples=1,RetryCount=1,RescanInterval=TimeSpan.FromMinutes(10)});
    bool cancelled=false;
    engine.ScanProgressChanged+=(_,p)=>{ if(p.IsScanning && p.Discovered>=100 && !cancelled) { cancelled=true; engine.CancelScan(); } };
    await engine.StartAsync();
    await WaitUntil(()=>Task.FromResult(cancelled && !engine.CurrentScanProgress.IsScanning),"multi-source startup scan cancellation");
    await File.WriteAllTextAsync(Path.Combine(later,"new-after-cancel.txt"),"still monitored");
    await WaitUntil(async()=> (await f.Store.QueryAsync(new ArchiveQuery(SourceId:"later"))).Any(r=>r.Status=="Archived"),"later source watcher after cancellation");
}
static async Task ScanFailureSummary()
{
    await using var f=await Fixture.Create();
    for(int i=0;i<100;i++) await f.Write($"item-{i}.txt","file");
    await f.Write("nested/inside.txt","nested file");
    string nested=Path.Combine(f.Source,"nested"),unavailable=Path.Combine(f.Root,"unavailable-nested");
    bool moved=false;
    string lastStatus="";
    f.Engine.StatusChanged+=(_,status)=>lastStatus=status;
    f.Engine.ScanProgressChanged+=(_,p)=>{
        if(p.IsScanning && p.Discovered>=100 && !moved) { Directory.Move(nested,unavailable); moved=true; }
    };
    await f.Engine.ScanAsync();
    Check(moved && lastStatus.Contains("扫描部分完成") && lastStatus.Contains("1 处路径访问失败"),"Ordinary scan completion hid a directory access failure");
    Check(f.Engine.SourceWarning.Contains("路径访问失败"),"Scan did not retain its source warning");
    Directory.Move(unavailable,nested); await f.Engine.ScanAsync();
    Check(f.Engine.SourceWarning.Length==0 && lastStatus.StartsWith("扫描完成") && !lastStatus.Contains("访问失败"),"A healthy complete scan retained stale source warnings");
}
static async Task CrashChild(string phase,string root)
{
    string archive=Path.Combine(root,"archive"),source=Path.Combine(root,"source"),db=Path.Combine(root,"index.db");
    Directory.CreateDirectory(archive); Directory.CreateDirectory(source);
    var store=new ArchiveStore(db); await store.InitializeAsync(); await store.RegisterArchiveRootAsync(archive);
    string src=Path.Combine(source,"crash.txt"),temp=Path.Combine(archive,".wfd-test.partial"),dst=Path.Combine(archive,"crash.txt");
    await File.WriteAllTextAsync(src,"recover this content");
    if(phase=="copy") { await File.WriteAllTextAsync(temp,"incomplete"); Environment.Exit(71); return; }
    File.Copy(src,temp); var record=new ArchiveRecord(0,"crash.txt",src,dst,"account",FileCategory.Document,".txt",new FileInfo(src).Length,await ArchiveEngine.HashAsync(src),DateTimeOffset.UtcNow,DateTimeOffset.UtcNow,File.GetLastWriteTimeUtc(src),"Pending",null);
    await store.PrepareAsync(record,temp);
    if(phase=="renamed") File.Move(temp,dst);
    Environment.Exit(71); // abrupt subprocess exit intentionally bypasses engine disposal
}
static async Task CrashRecovery(string phase)
{
    await using var f=await Fixture.Create();
    var psi=new ProcessStartInfo(Environment.ProcessPath!) {UseShellExecute=false,CreateNoWindow=true};
    if(Path.GetFileNameWithoutExtension(Environment.ProcessPath!).Equals("dotnet",StringComparison.OrdinalIgnoreCase)) psi.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
    psi.ArgumentList.Add("--crash"); psi.ArgumentList.Add(phase); psi.ArgumentList.Add(f.Root);
    using var child=Process.Start(psi)!; await child.WaitForExitAsync(); Check(child.ExitCode==71,"Crash helper failed");
    foreach(var source in Directory.GetFiles(f.Source)) File.Delete(source);
    await f.Engine.RecoverAsync(); var rows=await f.Store.QueryAsync();
    if(phase=="copy") Check(rows.Count==0 && !File.Exists(Path.Combine(f.Archive,".wfd-test.partial")),"Uncommitted partial leaked");
    else { Check(rows.Count==1 && rows[0].Status=="Archived","Recovery index not committed"); Check(await File.ReadAllTextAsync(rows[0].ArchivePath)=="recover this content","Recovery lost bytes"); }
}
static async Task RecoveryFailurePreservesTemp()
{
    await using var f=await Fixture.Create(); string temp=Path.Combine(f.Archive,".wfd-preserve.partial"),dst=Path.Combine(f.Archive,"conflict");
    await File.WriteAllTextAsync(temp,"durable pending"); Directory.CreateDirectory(dst);
    var r=new ArchiveRecord(0,"file.txt",Path.Combine(f.Source,"gone.txt"),dst,"account",FileCategory.Document,".txt",new FileInfo(temp).Length,await ArchiveEngine.HashAsync(temp),DateTimeOffset.UtcNow,DateTimeOffset.UtcNow,DateTimeOffset.UtcNow,"Pending",null);
    await f.Store.PrepareAsync(r,temp); await f.Engine.RecoverAsync(); Check(File.Exists(temp),"Recoverable staging deleted after transient commit failure");
    Directory.Delete(dst); await f.Engine.RecoverAsync(); Check(File.Exists(dst) && (await f.Store.QueryAsync()).Any(x=>x.Status=="Archived"),"Retry did not recover preserved staging");
}
static async Task UnicodeAndEmpty()
{
    await using var f=await Fixture.Create(); var p=await f.Write("文档 空格 é.txt",""); var r=await f.Engine.ArchiveFileAsync(p,"account");
    Check(r?.Status=="Archived" && new FileInfo(r.ArchivePath).Length==0 && r.OriginalName=="文档 空格 é.txt","Unicode/empty document corrupted");
}
static async Task ExcludedFiles()
{
    await using var f=await Fixture.Create();
    foreach(var name in new[]{"file.tmp","file.part","Thumb/picture.jpg","preview_thumb.jpg","Cache/video.mp4"}) { var p=await f.Write(name,"cache"); await f.Engine.ArchiveFileAsync(p,"account"); }
    Check((await f.Store.QueryAsync()).Count==0,"Temporary/thumbnail files archived as attachments");
}

static async Task SharedCopyDeletion()
{
    await using var f=await Fixture.Create(); var p=await f.Write("a/same.txt","same"); var q=await f.Write("b/same.txt","same");
    var a=await f.Engine.ArchiveFileAsync(p,"account"); var b=await f.Engine.ArchiveFileAsync(q,"account");
    Check(a!.ArchivePath==b!.ArchivePath,"Same target content not deduplicated");
    await f.Store.DeleteAsync(a.Id); await f.Engine.ArchiveFileAsync(p,"account"); await f.Engine.ArchiveFileAsync(q,"account");
    Check((await f.Store.StatisticsAsync()).IgnoredCount==2 && !File.Exists(a.ArchivePath),"Shared reference resurrected deleted copy");
}
static async Task CaseEquivalentArchivePaths(string upperName,string lowerName)
{
    await using var f=await Fixture.Create();
    string firstSource=await f.Write("first/"+upperName,"same physical archive"),secondSource=await f.Write("second/"+lowerName,"same physical archive");
    File.SetLastWriteTimeUtc(secondSource,File.GetLastWriteTimeUtc(firstSource));
    var first=(await f.Engine.ArchiveFileAsync(firstSource,"account"))!;
    var second=(await f.Engine.ArchiveFileAsync(secondSource,"account"))!;
    Check(!first.ArchivePath.Equals(second.ArchivePath,StringComparison.Ordinal) && first.ArchivePath.Equals(second.ArchivePath,StringComparison.OrdinalIgnoreCase),"Fixture paths were not case variants");
    Check(File.Exists(first.ArchivePath) && File.Exists(second.ArchivePath) && Directory.GetFiles(f.Archive,"*",SearchOption.AllDirectories).Length==1,"Case variants did not resolve to one physical file on this filesystem");
    Check(await ArchiveEngine.HashAsync(first.ArchivePath)==first.ContentHash && await ArchiveEngine.HashAsync(second.ArchivePath)==first.ContentHash,"Case variants did not expose the same archived content");
    var before=await f.Store.StatisticsAsync();
    Check(before.Count==2 && before.TotalBytes==first.Size,"Case variants counted one physical archive's bytes more than once");
    using(var locked=new FileStream(first.ArchivePath,FileMode.Open,FileAccess.Read,FileShare.Read))
    {
        try { await f.Store.DeleteAsync(second.Id); throw new Exception("Locked case-alias deletion unexpectedly succeeded"); } catch(IOException) {}
        Check((await f.Store.QueryAsync()).Count(r=>r.Status=="Archived")==2,"Failed case-alias deletion did not restore both references");
    }
    await f.Store.DeleteAsync(first.Id);
    var deleted=await f.Store.StatisticsAsync();
    Check(deleted.Count==0 && deleted.TotalBytes==0 && deleted.FailedCount==0 && deleted.IgnoredCount==2,"Deletion did not ignore every case-equivalent reference");
    Check(!File.Exists(first.ArchivePath) && !File.Exists(second.ArchivePath),"Deleting one alias did not remove their shared physical file");
    await f.Engine.ArchiveFileAsync(firstSource,"account"); await f.Engine.ArchiveFileAsync(secondSource,"account");
    var reopened=new ArchiveStore(f.Db); await reopened.InitializeAsync();
    Check((await reopened.QueryAsync()).Count==0 && (await reopened.StatisticsAsync()).IgnoredCount==2 && Directory.GetFiles(f.Archive,"*",SearchOption.AllDirectories).Length==0,"A case-equivalent reference resurrected the deleted physical archive");
    Check(await ArchiveEngine.HashAsync(firstSource)==first.ContentHash && await ArchiveEngine.HashAsync(secondSource)==first.ContentHash,"Case-alias deletion changed a source file");
}
static async Task CaseEquivalentTemporaryReferences()
{
    foreach(var names in new[]{("Shared","shared"),("Ä","ä")})
    {
        await using var f=await Fixture.Create();
        string source=await f.Write("staging.txt","shared durable staging");
        string firstTemp=Path.Combine(f.Archive,".wfd-"+names.Item1+".partial"),secondTemp=Path.Combine(f.Archive,".wfd-"+names.Item2+".partial");
        File.Copy(source,firstTemp);
        Check(File.Exists(secondTemp) && Directory.GetFiles(f.Archive).Length==1,"Staging aliases were not one physical file");
        var first=new ArchiveRecord(0,"staging.txt",source,Path.Combine(f.Archive,"deleted.txt"),"account",FileCategory.Document,".txt",new FileInfo(firstTemp).Length,await ArchiveEngine.HashAsync(firstTemp),DateTimeOffset.UtcNow,DateTimeOffset.UtcNow,File.GetLastWriteTimeUtc(source),"Pending",null);
        long firstId=await f.Store.PrepareAsync(first,firstTemp); await f.Store.SetStatusAsync(firstId,"Failed","Visible failed staging fixture");
        string retained=Path.Combine(f.Archive,"retained.txt");
        long secondId=await f.Store.PrepareAsync(first with {SourcePath=Path.Combine(f.Source,"other.txt"),ArchivePath=retained},secondTemp);
        await f.Store.DeleteAsync(firstId);
        Check(File.Exists(firstTemp) && File.Exists(secondTemp),"Deleting a staged alias removed another active record's case-equivalent temporary file");
        await f.Engine.RecoverAsync();
        var rows=await f.Store.QueryAsync();
        Check(rows.Count==1 && rows[0].Id==secondId && rows[0].Status=="Archived" && await ArchiveEngine.HashAsync(retained)==first.ContentHash,"Case-equivalent shared staging did not recover intact");
        Check((await f.Store.StatisticsAsync()).IgnoredCount==1,"Recovery revived the deleted staged record");
    }
}
static async Task FailedDeletion()
{
    await using var f=await Fixture.Create(); var p=await f.Write("locked-delete.txt","preserve"); var r=await f.Engine.ArchiveFileAsync(p,"account");
    using(var locked=new FileStream(r!.ArchivePath,FileMode.Open,FileAccess.Read,FileShare.Read))
    {
        try { await f.Store.DeleteAsync(r.Id); throw new Exception("Locked file was deleted"); } catch(IOException) {}
        Check((await f.Store.QueryAsync()).Single().Status=="Archived","Failed delete hid archive record");
    }
    await f.Store.DeleteAsync(r.Id); Check(!File.Exists(r.ArchivePath),"Delete retry failed");
}
static async Task DeletedFailedTaskStaysIgnored()
{
    await using var f=await Fixture.Create(new ArchiveOptions {StabilityInterval=TimeSpan.FromMilliseconds(1),StableSamples=1,RetryCount=1});
    string source=await f.Write("blocked.txt","file still exists"),blocker=Path.Combine(f.Archive,"account","Document");
    Directory.CreateDirectory(Path.GetDirectoryName(blocker)!); await File.WriteAllTextAsync(blocker,"blocks archive directory");
    await f.Engine.ArchiveFileAsync(source,"account");
    var failed=(await f.Store.QueryAsync()).Single();
    Check(failed.Status=="Failed" && failed.ArchivePath.Length==0 && failed.ContentHash.Length==0,"Fixture did not create a failed task without a copy");
    await f.Store.DeleteAsync(failed.Id); File.Delete(blocker);
    await f.Engine.ArchiveFileAsync(source,"account");
    Check((await f.Store.QueryAsync()).Count==0 && (await f.Store.StatisticsAsync()).IgnoredCount==1,"Destination recovery reimported a deleted failed task");
    await File.WriteAllTextAsync(source,"modified source must remain ignored");
    File.SetLastWriteTimeUtc(source,DateTime.UtcNow.AddMinutes(1)); await f.Engine.ArchiveFileAsync(source,"account");
    Check((await f.Store.QueryAsync()).Count==0,"A source edit bypassed the explicit path ignore");
    await f.Store.ReimportIgnoredAsync(); var recovered=await f.Engine.ArchiveFileAsync(source,"account");
    Check(recovered?.Status=="Archived" && await File.ReadAllTextAsync(recovered.ArchivePath)=="modified source must remain ignored","Explicit reimport did not release the path ignore");
    Check((await f.Store.StatisticsAsync()).IgnoredCount==0,"Explicit reimport retained the old path ignore");
}
static async Task FailedDeletionPreservesPriorStates()
{
    await using var f=await Fixture.Create();
    var a=await f.Write("a/same.txt","same content"); var first=(await f.Engine.ArchiveFileAsync(a,"account"))!;
    await f.Store.DeleteAsync(first.Id);
    var b=await f.Write("b/same.txt","same content"); File.SetLastWriteTimeUtc(b,first.SourceModifiedAt.UtcDateTime);
    var second=(await f.Engine.ArchiveFileAsync(b,"account"))!;
    Check(first.ArchivePath==second.ArchivePath,"Fixture did not reuse the physical archive path");
    string temp=Path.Combine(f.Archive,".wfd-failed-delete.partial"); File.Copy(second.ArchivePath,temp);
    long failedId=await f.Store.PrepareAsync(second with {Id=0,SourcePath=Path.Combine(f.Source,"failed.txt"),Status="Pending"},temp);
    await f.Store.SetStatusAsync(failedId,"Failed","Prior recoverable failure");
    using(var locked=new FileStream(second.ArchivePath,FileMode.Open,FileAccess.Read,FileShare.Read))
    {
        try { await f.Store.DeleteAsync(second.Id); throw new Exception("Locked deletion unexpectedly succeeded"); } catch(IOException) {}
    }
    var rows=await f.Store.QueryAsync(); var stats=await f.Store.StatisticsAsync();
    Check(stats.Count==1 && stats.IgnoredCount==1 && stats.FailedCount==1,"Failed deletion changed archived, ignored or failed record counts");
    Check(rows.All(r=>r.Id!=first.Id) && rows.Single(r=>r.Id==failedId).Status=="Failed","Failed deletion resurrected an ignored row or promoted a failed row");
    Check(File.Exists(temp) && (await f.Store.PendingAsync()).Any(p=>p.Record.Id==failedId && p.TemporaryPath==temp),"Failed deletion discarded a recoverable staged file");
}
static async Task DeletedStagingStaysIgnored()
{
    foreach(var deletion in new[]{"current","legacy-ignored","interrupted"})
    foreach(bool shared in new[]{false,true})
    {
        await using var f=await Fixture.Create();
        string source=await f.Write("staged.txt","recoverable staged content");
        string temp=Path.Combine(f.Archive,".wfd-deleted.partial"),target=Path.Combine(f.Archive,"blocked.txt");
        File.Copy(source,temp); Directory.CreateDirectory(target);
        var record=new ArchiveRecord(0,"staged.txt",source,target,"account",FileCategory.Document,".txt",new FileInfo(temp).Length,await ArchiveEngine.HashAsync(temp),DateTimeOffset.UtcNow,DateTimeOffset.UtcNow,File.GetLastWriteTimeUtc(source),"Pending",null);
        long id=await f.Store.PrepareAsync(record,temp); await f.Engine.RecoverAsync();
        Check((await f.Store.QueryAsync()).Single().Status=="Failed","Fixture did not create a visible failed staged record");
        string otherTarget=Path.Combine(f.Archive,"other.txt");
        long otherId=shared ? await f.Store.PrepareAsync(record with {SourcePath=Path.Combine(f.Source,"other.txt"),ArchivePath=otherTarget},temp) : 0;
        if(deletion=="current") await f.Store.DeleteAsync(id);
        else await f.Store.SetStatusAsync(id,deletion=="legacy-ignored"?"Ignored":"Deleting","Simulated durable state from an earlier process");
        if(shared) Check(File.Exists(temp),"Deleting one row removed another pending record's staged content");
        Directory.Delete(target); File.Delete(source); await f.Engine.RecoverAsync();
        var stats=await f.Store.StatisticsAsync(); var rows=await f.Store.QueryAsync();
        Check(!File.Exists(target) && rows.All(r=>r.Id!=id) && stats.IgnoredCount==1,"Recovery resurrected an explicitly deleted staged file: "+deletion);
        Check(stats.Count==(shared?1:0),"Recovery lost or duplicated a shared staged reference");
        if(shared) Check(rows.Single().Id==otherId && await File.ReadAllTextAsync(otherTarget)=="recoverable staged content","Another valid staged reference was damaged");
        Check(!File.Exists(temp),"Unreferenced ignored staging was never cleaned");
    }
}
static async Task DeletingRecoveryRetriesDeletion()
{
    await using var f=await Fixture.Create();
    string source=await f.Write("delete-after-crash.txt","preserve source");
    var record=(await f.Engine.ArchiveFileAsync(source,"account"))!;
    await f.Store.SetStatusAsync(record.Id,"Deleting","Simulated interruption after durable delete intent");
    using(var locked=new FileStream(record.ArchivePath,FileMode.Open,FileAccess.Read,FileShare.Read))
    {
        await f.Engine.RecoverAsync();
        Check((await f.Store.PendingAsync()).Any(p=>p.Record.Id==record.Id && p.Record.Status=="Deleting"),"A locked deletion lost its durable delete intent");
    }
    await f.Engine.RecoverAsync();
    Check(!File.Exists(record.ArchivePath) && File.Exists(source) && (await f.Store.StatisticsAsync()).IgnoredCount==1,"Recovery did not retry the interrupted deletion safely");
}
static async Task OldRootRecovery()
{
    await using var f=await Fixture.Create(); var temp=Path.Combine(f.Archive,".wfd-old.partial"); var target=Path.Combine(f.Archive,"old.txt");
    await File.WriteAllTextAsync(temp,"old root journal");
    var r=new ArchiveRecord(0,"old.txt",Path.Combine(f.Source,"gone.txt"),target,"account",FileCategory.Document,".txt",new FileInfo(temp).Length,await ArchiveEngine.HashAsync(temp),DateTimeOffset.UtcNow,DateTimeOffset.UtcNow,DateTimeOffset.UtcNow,"Pending",null);
    await f.Store.PrepareAsync(r,temp); var newRoot=Path.Combine(f.Root,"new-archive"); Directory.CreateDirectory(newRoot); await f.Store.RegisterArchiveRootAsync(newRoot);
    await using var newEngine=new ArchiveEngine(f.Store,newRoot,f.Sources); await newEngine.RecoverAsync();
    Check(File.Exists(target) && (await f.Store.QueryAsync()).Single().Status=="Archived","Old root journal abandoned");
}
static async Task CancelStartupScan()
{
    await using var f=await Fixture.Create(); for(int i=0;i<250;i++) await f.Write($"old-{i}.txt","old");
    f.Engine.Pause(); bool cancelled=false;
    f.Engine.ScanProgressChanged += (_,p)=>{ if(p.IsScanning && p.Discovered>=100 && !cancelled) {cancelled=true; f.Engine.CancelScan();} };
    await f.Engine.StartAsync(); await WaitUntil(()=>Task.FromResult(cancelled && !f.Engine.CurrentScanProgress.IsScanning),"startup cancellation");
    Check(f.Engine.IsRunning && f.Engine.PendingCount<250,"Cancellation stopped monitor or ignored scan");
}
static async Task CancelBaseline()
{
    await using var f=await Fixture.Create(); for(int i=0;i<150;i++) await f.Write($"old-{i}.txt","old");
    f.Engine.ScanProgressChanged += (_,p)=>{ if(p.IsScanning && p.Discovered>=100) f.Engine.CancelScan(); };
    await f.Engine.StartAsync(false);
    Check(!f.Engine.IsRunning && !f.Engine.CurrentScanProgress.IsScanning && (await f.Store.StatisticsAsync()).Count==0,"Cancelled baseline accidentally imported old files");
}
static async Task DestinationFailure()
{
    await using var f=await Fixture.Create(new ArchiveOptions {StabilityInterval=TimeSpan.FromMilliseconds(5),StableSamples=1,RetryCount=1});
    var good=await f.Write("good.txt","already archived"); var r=await f.Engine.ArchiveFileAsync(good,"account");
    var blocked=Path.Combine(f.Archive,"account","Other"); await File.WriteAllTextAsync(blocked,"directory blocked by file");
    var bad=await f.Write("unknown.bin","unknown"); await f.Engine.ArchiveFileAsync(bad,"account");
    Check(File.Exists(r!.ArchivePath) && (await f.Store.StatisticsAsync()).FailedCount==1,"Target failure damaged archive or disappeared");
    File.Delete(blocked); var recovered=await f.Engine.ArchiveFileAsync(bad,"account"); Check(recovered?.Status=="Archived","Destination retry did not recover");
}
static async Task MissingArchive()
{
    await using var f=await Fixture.Create(); var p=await f.Write("missing.txt","content"); var r=await f.Engine.ArchiveFileAsync(p,"account"); File.Delete(r!.ArchivePath);
    Check((await f.Store.QueryAsync()).Single().Status=="Missing","Missing copy shown archived");
    var s=await f.Store.StatisticsAsync(); Check(s.Count==0 && s.TotalBytes==0 && s.FailedCount==1,"Missing copy counted as stored bytes");
}
static async Task SourceOverlap()
{
    await using var f=await Fixture.Create();
    Check(PathPolicy.IsWithin(f.Source,Path.GetPathRoot(f.Source)!),"Drive root ancestry boundary broken");
    try { PathPolicy.Validate(f.Archive,new[]{new SourceFolder("a",f.Source,"test"),new SourceFolder("b",Path.Combine(f.Source,"nested"),"test")}); throw new Exception("Nested sources accepted"); } catch(ArgumentException) {}
}

sealed class Fixture : IAsyncDisposable
{
    public string Root {get;} = Path.Combine(Path.GetTempPath(),"WeChatFileDock-tests",Guid.NewGuid().ToString("N"));
    public string Source=>Path.Combine(Root,"source"); public string Archive=>Path.Combine(Root,"archive"); public string Db=>Path.Combine(Root,"index.db");
    public ArchiveStore Store {get;private set;}=null!; public ArchiveEngine Engine {get;private set;}=null!;
    public IReadOnlyList<SourceFolder> Sources=>new[]{new SourceFolder("account",Source,"isolated test fixture")};
    private bool _stopped;
    private ArchiveOptions _options=new() { StabilityInterval=TimeSpan.FromMilliseconds(25),StableSamples=2,RetryCount=4,RescanInterval=TimeSpan.FromSeconds(2) };
    public static async Task<Fixture> Create(ArchiveOptions? options=null)
    {
        var f=new Fixture(); if(options!=null) f._options=options;
        Directory.CreateDirectory(f.Source); Directory.CreateDirectory(f.Archive);
        f.Store=new ArchiveStore(f.Db); await f.Store.InitializeAsync(); await f.Store.RegisterArchiveRootAsync(f.Archive); f.NewEngine(); return f;
    }
    public void NewEngine() { Engine=new ArchiveEngine(Store,Archive,Sources,options:_options); _stopped=false; }
    public async Task StopEngine() { if(!_stopped) { await Engine.DisposeAsync(); _stopped=true; } }
    public async Task<string> Write(string relative,string text)
    {
        string path=Path.Combine(Source,relative.Replace('/',Path.DirectorySeparatorChar)); Directory.CreateDirectory(Path.GetDirectoryName(path)!); await File.WriteAllTextAsync(path,text); return path;
    }
    public async ValueTask DisposeAsync()
    {
        await StopEngine(); Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        string allowed=Path.GetFullPath(Path.Combine(Path.GetTempPath(),"WeChatFileDock-tests"));
        if(!PathPolicy.IsWithin(Root,allowed) || Root==allowed) throw new Exception("Unsafe test cleanup path");
        // Only this generated isolated fixture is removed. Real WeChat locations are never touched.
        if(Directory.Exists(Root)) Directory.Delete(Root,true);
    }
}


