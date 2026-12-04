using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
namespace WeChatFileDock.Core;

/// <summary>
/// Moves only indexed archive files. The engine must be stopped before preparation,
/// and its successor must stay paused until confirmation. Settings are owned by the caller.
/// </summary>
public sealed class ArchiveMigrationService
{
    private readonly ArchiveStore _store;
    private IReadOnlyList<SourceFolder> _sources=[];
    private IProgress<ArchiveMigrationProgress>? _progress;
    public ArchiveMigrationService(ArchiveStore store) { _store=store; }

    public async Task<bool> NeedsMigrationAsync(string targetRoot)
    {
        var target=Key(targetRoot);
        return (await _store.MigrationRecordsAsync()).Any(row=>
            (!string.IsNullOrEmpty(row.Record.ArchivePath) && !Within(row.Record.ArchivePath,target)) ||
            (!string.IsNullOrEmpty(row.TemporaryPath) && !Within(row.TemporaryPath,target)));
    }
    public Task<ArchiveMigrationRecoveryResult> RecoverAsync(string configuredRoot,IReadOnlyList<SourceFolder> sources,
        IProgress<ArchiveMigrationProgress>? progress=null,CancellationToken cancellationToken=default,
        Func<string,Task>? persistArchiveRoot=null) => Task.Run(()=>
        _store.MigrationExclusiveAsync(async ()=>
        {
            _sources=sources.ToArray(); _progress=progress;
            await _store.EnsureMigrationSchemaAsync();
            var journal=await _store.ReadMigrationAsync();
            if(journal==null) return new ArchiveMigrationRecoveryResult(configuredRoot,false,0);
            ValidateJournal(journal,sources);
            if(journal.State=="Committed")
            {
                if(persistArchiveRoot!=null) await persistArchiveRoot(journal.TargetRoot);
                return new ArchiveMigrationRecoveryResult(journal.TargetRoot,true,await CleanupAsync(journal,true,cancellationToken));
            }
            if(journal.State!="RolledBackCleanup") await RestoreAsync(journal,cancellationToken);
            journal=await RequiredJournal(journal.Id);
            if(persistArchiveRoot!=null) await persistArchiveRoot(journal.PreviousRoot);
            return new ArchiveMigrationRecoveryResult(journal.PreviousRoot,true,await CleanupAsync(journal,false,cancellationToken));
        },cancellationToken),cancellationToken);

    public Task<ArchiveMigrationTransaction> PrepareAsync(string previousRoot,string targetRoot,IReadOnlyList<SourceFolder> sources,
        IProgress<ArchiveMigrationProgress>? progress=null,CancellationToken cancellationToken=default) => Task.Run(()=>
        _store.MigrationExclusiveAsync(async ()=>
        {
            _sources=sources.ToArray(); _progress=progress;
            await _store.EnsureMigrationSchemaAsync();
            var existing=await _store.ReadMigrationAsync();
            if(existing!=null)
            {
                ValidateJournal(existing,sources);
                if(existing.State is not ("Committed" or "RolledBackCleanup")) throw new IOException("存在尚未恢复的归档迁移，请先重新启动应用完成恢复。");
                if(await CleanupAsync(existing,existing.State=="Committed",cancellationToken)>0)
                    throw new IOException("上一轮迁移仍有副本待清理，请关闭占用文件后重试。");
            }
            var journal=await BuildPlanAsync(previousRoot,targetRoot,sources,cancellationToken);
            await _store.CreateMigrationAsync(journal);
            try
            {
                int complete=0; long copied=0,total=journal.Files.Sum(file=>file.Size);
                foreach(var original in journal.Files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var file=original;
                    Report("复制归档",complete,journal.Files.Count,copied,total,Path.GetFileName(file.OldPath));
                    if(file.Reused)
                    {
                        await RequireContentAsync(file.NewPath,file.Hash,file.Size,cancellationToken);
                        file=file with { Installed=true };
                        await _store.UpdateMigrationFileAsync(file);
                    }
                    else
                    {
                        file=await CopyAsync(file,bytes=>Report("复制归档",complete,journal.Files.Count,copied+bytes,total,Path.GetFileName(file.OldPath)),cancellationToken);
                    }
                    copied+=file.Size; complete++;
                }
                cancellationToken.ThrowIfCancellationRequested();
                Report("更新索引",complete,journal.Files.Count,copied,total,null);
                journal=await RequiredJournal(journal.Id);
                await _store.SwitchMigrationPathsAsync(journal);
                return new ArchiveMigrationTransaction(this,journal with { State="Switched" });
            }
            catch
            {
                // Preparation never removes an old file. Restore the durable snapshot
                // even after cancellation, then clean only files whose identity we own.
                var current=await _store.ReadMigrationAsync();
                if(current!=null)
                {
                    await RestoreAsync(current,CancellationToken.None);
                    await CleanupAsync(await RequiredJournal(current.Id),false,CancellationToken.None);
                }
                throw;
            }
        },cancellationToken),cancellationToken);

    internal Task<ArchiveMigrationCommitResult> CommitAsync(string id,Action committed,CancellationToken ct) => Task.Run(()=>
        _store.MigrationExclusiveAsync(async ()=>
        {
            var journal=await RequiredJournal(id);
            if(journal.State!="Switched") throw new IOException("归档迁移尚未完成索引切换。");
            ValidateJournal(journal,_sources);
            foreach(var file in journal.Files) { ct.ThrowIfCancellationRequested(); await RequireContentAsync(file.NewPath,file.Hash,file.Size,ct); }
            ct.ThrowIfCancellationRequested();
            await _store.CommitMigrationAsync(id);
            committed(); // After this durable marker, errors must never request rollback.
            int pending;
            try { pending=await CleanupAsync(journal with { State="Committed" },true,ct); }
            catch { pending=Math.Max(1,journal.Files.Count(file=>!file.Cleaned)); }
            return new ArchiveMigrationCommitResult(journal.Files.Count(file=>!Equal(file.OldPath,file.NewPath)),journal.MissingFiles,pending);
        },ct),ct);

    internal Task RollbackAsync(string id,CancellationToken ct) => Task.Run(()=>_store.MigrationExclusiveAsync(async ()=>
    {
        var journal=await _store.ReadMigrationAsync();
        if(journal==null) return true;
        if(journal.Id!=id || journal.State=="Committed") throw new IOException("归档迁移状态已变化，不能回滚已确认的位置。");
        ValidateJournal(journal,_sources);
        if(journal.State!="RolledBackCleanup") await RestoreAsync(journal,ct);
        await CleanupAsync(await RequiredJournal(id),false,ct); return true;
    },ct),ct);

    private async Task<MigrationJournal> BuildPlanAsync(string previousRoot,string targetRoot,IReadOnlyList<SourceFolder> sources,CancellationToken ct)
    {
        previousRoot=PathPolicy.Normalize(previousRoot); targetRoot=PathPolicy.Normalize(targetRoot);
        _=Key(previousRoot); _=Key(targetRoot);
        var roots=(await _store.ArchiveRootsAsync()).DistinctBy(Key,StringComparer.OrdinalIgnoreCase).ToArray();
        ValidateRoots(targetRoot,roots,sources);
        PathPolicy.RejectLinks(targetRoot);
        if(File.Exists(targetRoot)) throw new IOException("归档位置必须是文件夹。");
        var originalRows=await _store.MigrationRecordsAsync();
        var references=new Dictionary<string,List<(long Size,string Hash)>>(StringComparer.OrdinalIgnoreCase);
        foreach(var row in originalRows)
        {
            foreach(var path in new[]{row.Record.ArchivePath,row.TemporaryPath}.Where(path=>!string.IsNullOrEmpty(path)))
            {
                ValidateOwnedPath(path!,roots,sources,originalRows.Select(r=>r.Record.SourcePath));
                var key=Key(path!);
                if(!references.TryGetValue(key,out var list)) references[key]=list=[];
                bool ownsBytes=row.Record.Status is not ("Ignored" or "Skipped") && (row.Record.Status!="Retry" || row.TemporaryPath!=null);
                if(ownsBytes) list.Add((row.Record.Size,row.Record.ContentHash));
            }
        }
        var checkedRoots=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var inspections=new Dictionary<string,(string Hash,long Size,string Identity)>(StringComparer.OrdinalIgnoreCase);
        var absent=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int inspected=0;
        foreach(var pair in references)
        {
            ct.ThrowIfCancellationRequested();
            if(pair.Value.Count==0) { absent.Add(pair.Key); continue; } // Tombstones do not own later user replacements.
            var root=OwningRoot(pair.Key,roots);
            if(checkedRoots.Add(Key(root))) ArchiveMigrationFileIo.RequireAccessibleRoot(root);
            if(!ArchiveMigrationFileIo.Exists(pair.Key))
            {
                ArchiveMigrationFileIo.RequireAccessibleRoot(root); absent.Add(pair.Key); continue;
            }
            var info=await ArchiveMigrationFileIo.InspectAsync(pair.Key,ct);
            foreach(var expected in pair.Value.Where(value=>!string.IsNullOrEmpty(value.Hash)))
                if(expected.Size!=info.Size || !expected.Hash.Equals(info.Hash,StringComparison.OrdinalIgnoreCase))
                    throw new IOException("归档副本与索引校验不一致，已保留原文件并停止迁移："+pair.Key);
            inspections[pair.Key]=info;
            Report("检查归档",++inspected,references.Count,0,0,Path.GetFileName(pair.Key));
        }
        var id=Guid.NewGuid().ToString("N");
        var mapping=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        // Reserve every current-target reference, including missing files, before
        // placing historical files. A missing hash-B row must never point at hash-A bytes.
        var reserved=references.Keys.Where(path=>Within(path,targetRoot)).Select(Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var files=new List<MigrationFile>();
        // Existing bytes reserve their destinations before genuinely missing references.
        foreach(var path in inspections.Keys.Concat(absent))
        {
            ct.ThrowIfCancellationRequested();
            bool present=inspections.TryGetValue(path,out var info);
            string relative=Path.GetRelativePath(Key(OwningRoot(path,roots)),Key(path));
            string proposed=Path.Combine(targetRoot,relative);
            string destination=Equal(path,proposed) ? path : await ChooseDestinationAsync(proposed,path,present?info.Hash:null,present?info.Size:0,reserved,ct);
            if(!Within(destination,targetRoot)) throw new IOException("归档迁移目标超出所选目录。");
            PathPolicy.RejectLinks(destination);
            mapping[path]=destination; reserved.Add(Key(destination));
            if(present)
            {
                bool reused=Equal(path,destination) || ArchiveMigrationFileIo.Exists(destination);
                string staging=Path.Combine(Path.GetDirectoryName(destination)!,".wfd-migrate-"+id+"-"+files.Count+".partial");
                files.Add(new MigrationFile(path,destination,staging,info.Hash,info.Size,reused,info.Identity));
            }
        }
        var rows=originalRows.Select(row=>new MigrationRow(row.Record,row.TemporaryPath,
            string.IsNullOrEmpty(row.Record.ArchivePath)?row.Record.ArchivePath:mapping[Key(row.Record.ArchivePath)],
            string.IsNullOrEmpty(row.TemporaryPath)?row.TemporaryPath:mapping[Key(row.TemporaryPath)])).ToArray();
        int missing=originalRows.Where(row=>!string.IsNullOrEmpty(row.Record.ArchivePath) && row.Record.Status is not ("Ignored" or "Skipped") &&
            absent.Contains(Key(row.Record.ArchivePath)) && (string.IsNullOrEmpty(row.TemporaryPath)||absent.Contains(Key(row.TemporaryPath))))
            .Select(row=>Key(row.Record.ArchivePath)).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        return new MigrationJournal(id,"Preparing",previousRoot,targetRoot,missing,roots,rows,files);
    }
    private async Task<MigrationFile> CopyAsync(MigrationFile file,Action<long> progress,CancellationToken ct)
    {
        PathPolicy.RejectLinks(file.OldPath); PathPolicy.RejectLinks(file.NewPath);
        Directory.CreateDirectory(Path.GetDirectoryName(file.NewPath)!); PathPolicy.RejectLinks(file.NewPath);
        await using var input=new FileStream(file.OldPath,FileMode.Open,FileAccess.Read,FileShare.Read,1024*1024,FileOptions.Asynchronous|FileOptions.SequentialScan);
        if(input.Length!=file.Size || ArchiveMigrationFileIo.Identity(input.SafeFileHandle)!=file.OldIdentity) throw new IOException("原归档在迁移前发生变化。");
        await using(var output=new FileStream(file.StagingPath,FileMode.CreateNew,FileAccess.Write,FileShare.None,1024*1024,FileOptions.Asynchronous|FileOptions.WriteThrough))
        {
            file=file with { NewIdentity=ArchiveMigrationFileIo.Identity(output.SafeFileHandle) };
            await _store.UpdateMigrationFileAsync(file); // Durable ownership before moving a staging file into place.
            using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer=new byte[1024*1024]; long copied=0; int count;
            while((count=await input.ReadAsync(buffer,ct))>0)
            {
                await output.WriteAsync(buffer.AsMemory(0,count),ct); hash.AppendData(buffer,0,count); copied+=count; progress(copied);
            }
            await output.FlushAsync(ct); output.Flush(true);
            if(copied!=file.Size || Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant()!=file.Hash)
                throw new IOException("归档复制校验失败，原副本保持不变。");
        }
        await RequireContentAsync(file.StagingPath,file.Hash,file.Size,ct);
        PathPolicy.RejectLinks(file.NewPath);
        File.Move(file.StagingPath,file.NewPath,false);
        file=file with { Installed=true }; await _store.UpdateMigrationFileAsync(file);
        return file;
    }
    private async Task RestoreAsync(MigrationJournal journal,CancellationToken ct)
    {
        if(journal.State=="Committed") throw new IOException("已确认的迁移不能回滚。");
        if(journal.State=="Switched")
        {
            // No old file was deleted by this transaction. Do not restore an index
            // onto externally removed or changed old bytes; retain the valid new index.
            foreach(var file in journal.Files) { ct.ThrowIfCancellationRequested(); await RequireContentAsync(file.OldPath,file.Hash,file.Size,ct); }
        }
        Report("回滚迁移",0,journal.Files.Count,0,0,null);
        await _store.RestoreMigrationAsync(journal);
    }
    private async Task<int> CleanupAsync(MigrationJournal journal,bool committed,CancellationToken ct)
    {
        int pending=0,completed=0;
        foreach(var original in journal.Files)
        {
            if(original.Cleaned) { completed++; continue; }
            bool clean=true;
            try
            {
                ct.ThrowIfCancellationRequested();
                if(committed)
                {
                    if(!Equal(original.OldPath,original.NewPath))
                    {
                        ArchiveMigrationFileIo.RequireAccessibleRoot(OwningRoot(original.OldPath,journal.Roots));
                        FileStream? replacement=null;
                        try { replacement=await OpenReplacementAsync(journal,original,ct); }
                        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
                        {
                            // A later explicit library deletion supersedes the need to
                            // retain a replacement, but only for every original owner.
                            if(!await IsExplicitlyDeletedAsync(journal,original)) throw;
                        }
                        await using(replacement)
                            clean=await ArchiveMigrationFileIo.DeleteOwnedAsync(original.OldPath,original.OldIdentity,original.Hash,original.Size,ct);
                    }
                }
                else if(!original.Reused)
                {
                    if(!string.IsNullOrEmpty(original.NewIdentity)) ArchiveMigrationFileIo.RequireAccessibleRoot(journal.TargetRoot);
                    // A rename may have completed just before a crash, before Installed was saved.
                    // Stable file identity distinguishes our renamed file from a concurrent user's file.
                    if(ArchiveMigrationFileIo.Exists(original.NewPath))
                    {
                        var current=await ArchiveMigrationFileIo.InspectAsync(original.NewPath,ct);
                        if(current.Identity==original.NewIdentity)
                            clean=await ArchiveMigrationFileIo.DeleteOwnedAsync(original.NewPath,original.NewIdentity,original.Hash,original.Size,ct);
                    }
                    if(ArchiveMigrationFileIo.Exists(original.StagingPath))
                        clean &= await ArchiveMigrationFileIo.DeleteOwnedAsync(original.StagingPath,original.NewIdentity,null,0,ct);
                }
                if(clean) await _store.UpdateMigrationFileAsync(original with { Cleaned=true });
            }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or SqliteException or OperationCanceledException or ArgumentException or NotSupportedException) { clean=false; }
            if(!clean) pending++; else completed++;
            Report(committed?"清理旧副本":"回滚迁移",completed,journal.Files.Count,0,0,Path.GetFileName(original.OldPath));
        }
        if(pending==0)
        {
            try { await _store.ClearMigrationAsync(journal.Id); }
            catch(Exception ex) when(ex is SqliteException or IOException or UnauthorizedAccessException) { pending=1; }
        }
        return pending;
    }
    private static async Task<string> ChooseDestinationAsync(string proposed,string oldPath,string? hash,long size,HashSet<string> reserved,CancellationToken ct)
    {
        string extension=Path.GetExtension(proposed), stem=Path.GetFileNameWithoutExtension(proposed),directory=Path.GetDirectoryName(proposed)!;
        string suffix=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Key(oldPath).ToUpperInvariant())))[..10].ToLowerInvariant();
        for(int attempt=0;attempt<100;attempt++)
        {
            string path=attempt==0?proposed:Path.Combine(directory,stem+"~"+(hash?[..12] ?? "missing")+"-"+suffix+(attempt==1?"":"-"+attempt)+extension);
            PathPolicy.RejectLinks(path);
            if(reserved.Contains(Key(path))) continue;
            if(Directory.Exists(path)) continue;
            if(!ArchiveMigrationFileIo.Exists(path)) return path;
            if(hash!=null)
            {
                var existing=await ArchiveMigrationFileIo.InspectAsync(path,ct);
                if(existing.Size==size && existing.Hash==hash) return path;
            }
        }
        throw new IOException("目标目录存在过多同名冲突，原归档未被覆盖。");
    }
    private async Task<bool> IsExplicitlyDeletedAsync(MigrationJournal journal,MigrationFile file)
    {
        var owners=journal.Rows.Where(row=>
            row.Record.Status is not ("Ignored" or "Skipped") && (row.Record.Status!="Retry" || row.TemporaryPath!=null) &&
            ((!string.IsNullOrEmpty(row.Record.ArchivePath) && Equal(row.Record.ArchivePath,file.OldPath)) || (!string.IsNullOrEmpty(row.TemporaryPath) && Equal(row.TemporaryPath,file.OldPath)))).ToArray();
        if(owners.Length==0) return false;
        var current=(await _store.MigrationRecordsAsync()).ToDictionary(row=>row.Record.Id);
        return owners.All(owner=>current.TryGetValue(owner.Record.Id,out var row) &&
            row.Record.Status=="Ignored" && row.Record.Size==file.Size &&
            row.Record.ContentHash.Equals(file.Hash,StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrEmpty(row.Record.ArchivePath) && !string.IsNullOrEmpty(owner.NewArchivePath) && Equal(row.Record.ArchivePath,owner.NewArchivePath));
    }
    private static async Task<FileStream> OpenReplacementAsync(MigrationJournal journal,MigrationFile file,CancellationToken ct)
    {
        // Normal engine recovery may rename a migrated Pending staging file after
        // confirmation. Its corresponding final path remains a valid replacement.
        var candidates=new[]{file.NewPath}.Concat(journal.Rows.Where(row=>
            !string.IsNullOrEmpty(row.NewTemporaryPath) && Equal(row.NewTemporaryPath,file.NewPath) &&
            row.Record.Size==file.Size && row.Record.ContentHash.Equals(file.Hash,StringComparison.OrdinalIgnoreCase))
            .Select(row=>row.NewArchivePath)).Where(path=>!string.IsNullOrEmpty(path)).Distinct(StringComparer.OrdinalIgnoreCase);
        Exception? last=null;
        foreach(var path in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if(!Within(path,journal.TargetRoot)) throw new IOException("迁移恢复的最终路径超出目标目录。");
            try { return await OpenVerifiedAsync(path,file.Hash,file.Size,ct); }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { last=ex; }
        }
        throw new IOException("新的归档副本暂不可验证，旧副本继续保留。",last);
    }
    private static async Task<FileStream> OpenVerifiedAsync(string path,string hash,long size,CancellationToken ct)
    {
        PathPolicy.RejectLinks(path);
        var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,1024*1024,FileOptions.Asynchronous|FileOptions.SequentialScan);
        try
        {
            if(stream.Length!=size || Convert.ToHexString(await SHA256.HashDataAsync(stream,ct)).ToLowerInvariant()!=hash)
                throw new IOException("新的归档副本暂不可验证，旧副本继续保留。"+path);
            return stream;
        }
        catch { await stream.DisposeAsync(); throw; }
    }
    private static async Task RequireContentAsync(string path,string hash,long size,CancellationToken ct)
    {
        var info=await ArchiveMigrationFileIo.InspectAsync(path,ct);
        if(info.Size!=size || info.Hash!=hash) throw new IOException("归档副本校验失败，迁移尚未确认："+path);
    }
    private static void ValidateRoots(string target,IReadOnlyList<string> roots,IReadOnlyList<SourceFolder> sources)
    {
        _=Key(target); PathPolicy.RejectLinks(target);
        foreach(var source in sources)
        {
            var protectedSource=source with { Enabled=true };
            PathPolicy.Validate(target,[protectedSource]);
            foreach(var root in roots) PathPolicy.Validate(root,[protectedSource]);
        }
        foreach(var root in roots)
        {
            _=Key(root); PathPolicy.RejectLinks(root);
            if(!Equal(root,target) && (Within(root,target)||Within(target,root)))
                throw new ArgumentException("新的归档位置不能与历史归档目录互相包含，请选择独立文件夹。");
        }
    }
    private static void ValidateOwnedPath(string path,IReadOnlyList<string> roots,IReadOnlyList<SourceFolder> sources,IEnumerable<string> sourcePaths)
    {
        _=Key(path); PathPolicy.RejectLinks(path);
        if(!roots.Any(root=>Within(path,root) && !Equal(path,root))) throw new IOException("归档索引含有未登记目录中的路径，已停止迁移："+path);
        if(sources.Any(source=>Within(path,source.Path)) || sourcePaths.Any(source=>!string.IsNullOrEmpty(source)&&Equal(path,source)))
            throw new IOException("归档索引路径与来源文件重叠，已拒绝移动来源文件。");
    }
    private static void ValidateJournal(MigrationJournal journal,IReadOnlyList<SourceFolder> sources)
    {
        ValidateRoots(journal.TargetRoot,journal.Roots,sources);
        var sourcePaths=journal.Rows.Select(row=>row.Record.SourcePath).ToArray();
        foreach(var file in journal.Files)
        {
            ValidateOwnedPath(file.OldPath,journal.Roots,sources,sourcePaths);
            if(!Within(file.NewPath,journal.TargetRoot)||!Within(file.StagingPath,journal.TargetRoot) || Equal(file.NewPath,journal.TargetRoot))
                throw new IOException("归档迁移记录中的目标路径无效。");
            PathPolicy.RejectLinks(file.NewPath); PathPolicy.RejectLinks(file.StagingPath);
        }
    }
    private async Task<MigrationJournal> RequiredJournal(string id)
    {
        var journal=await _store.ReadMigrationAsync();
        return journal!=null && journal.Id==id ? journal : throw new IOException("归档迁移记录不存在或已经变化。");
    }
    private void Report(string stage,int completed,int total,long copied,long bytes,string? file)
    { try { _progress?.Report(new(stage,completed,total,copied,bytes,file)); } catch { /* Progress callbacks never change transaction outcomes. */ } }
    private static string Key(string path)=>PathPolicy.OverlapComparisonKey(path);
    private static bool Equal(string first,string second)=>Key(first).Equals(Key(second),StringComparison.OrdinalIgnoreCase);
    private static bool Within(string child,string parent)=>PathPolicy.IsWithin(Key(child),Key(parent));
    private static string OwningRoot(string path,IReadOnlyList<string> roots)=>roots.Where(root=>Within(path,root)).OrderByDescending(root=>Key(root).Length).First();
}
