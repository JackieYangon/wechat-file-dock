namespace WeChatFileDock.Core;

public sealed record ArchiveMigrationProgress(string Stage,int CompletedFiles,int TotalFiles,long CopiedBytes,long TotalBytes,string? CurrentFile);
public sealed record ArchiveMigrationRecoveryResult(string ArchiveRoot,bool Recovered,int CleanupPendingFiles);
public sealed record ArchiveMigrationCommitResult(int MigratedFiles,int MissingFiles,int CleanupPendingFiles);

internal sealed record MigrationRow(ArchiveRecord Record,string? TemporaryPath,string NewArchivePath,string? NewTemporaryPath);
internal sealed record MigrationFile(string OldPath,string NewPath,string StagingPath,string Hash,long Size,
    bool Reused,string OldIdentity="",string NewIdentity="",bool Installed=false,bool Cleaned=false);
internal sealed record MigrationJournal(string Id,string State,string PreviousRoot,string TargetRoot,int MissingFiles,
    IReadOnlyList<string> Roots,IReadOnlyList<MigrationRow> Rows,IReadOnlyList<MigrationFile> Files);

/// <summary>A prepared migration retains its old files until explicit service confirmation.</summary>
public sealed class ArchiveMigrationTransaction : IAsyncDisposable
{
    private readonly ArchiveMigrationService _service;
    private readonly string _id;
    private readonly SemaphoreSlim _lifecycle=new(1,1);
    internal ArchiveMigrationTransaction(ArchiveMigrationService service,MigrationJournal journal)
    { _service=service; _id=journal.Id; PreviousRoot=journal.PreviousRoot; TargetRoot=journal.TargetRoot; MissingFiles=journal.MissingFiles; }
    public string PreviousRoot { get; }
    public string TargetRoot { get; }
    public int MissingFiles { get; }
    public bool IsCommitted { get; private set; }
    public bool IsCompleted { get; private set; }
    public async Task<ArchiveMigrationCommitResult> CommitAsync(CancellationToken cancellationToken=default)
    {
        await _lifecycle.WaitAsync(cancellationToken);
        try
        {
            if(IsCompleted) throw new InvalidOperationException("归档迁移已经结束。");
            return await _service.CommitAsync(_id,()=> { IsCommitted=true; IsCompleted=true; },cancellationToken);
        }
        finally { _lifecycle.Release(); }
    }
    public async Task RollbackAsync(CancellationToken cancellationToken=default)
    {
        await _lifecycle.WaitAsync(cancellationToken);
        try
        {
            if(IsCommitted) throw new InvalidOperationException("归档迁移已经确认，不能回滚。");
            if(IsCompleted) return;
            await _service.RollbackAsync(_id,cancellationToken); IsCompleted=true;
        }
        finally { _lifecycle.Release(); }
    }
    public async ValueTask DisposeAsync() { if(!IsCompleted) await RollbackAsync(); }
}
