using Microsoft.Data.Sqlite;
using System.Text.Json;
namespace WeChatFileDock.Core;

public sealed partial class ArchiveStore
{
    internal async Task<T> MigrationExclusiveAsync<T>(Func<Task<T>> action,CancellationToken cancellationToken)
    {
        await _recoveryGate.WaitAsync(cancellationToken);
        try { return await action(); }
        finally { _recoveryGate.Release(); }
    }
    private static async Task EnsureMigrationAllowsMutationAsync(SqliteConnection connection)
    {
        using(var exists=Command(connection,"SELECT count(*) FROM sqlite_master WHERE type='table' AND name='archive_migration'"))
            if((long)(await exists.ExecuteScalarAsync())! == 0) return;
        using var state=Command(connection,"SELECT state FROM archive_migration WHERE singleton=1");
        string? value=await state.ExecuteScalarAsync() as string;
        if(value is "Preparing" or "Switched" or "RollingBack") throw new IOException("正在迁移归档，请等待位置保存完成后再修改文件。");
    }
    private Task<bool> MigrationDefersRecoveryAsync() => Run(async c=>
    {
        using(var exists=Command(c,"SELECT count(*) FROM sqlite_master WHERE type='table' AND name='archive_migration'"))
            if((long)(await exists.ExecuteScalarAsync())! == 0) return false;
        using var state=Command(c,"SELECT state FROM archive_migration WHERE singleton=1");
        string? value=await state.ExecuteScalarAsync() as string;
        if(value is "Preparing" or "RollingBack") throw new IOException("归档位置迁移尚未恢复，请先恢复迁移记录。");
        return value=="Switched";
    });
    internal Task EnsureMigrationSchemaAsync() => Run(async c=>
    {
        using var command=Command(c,"""
            CREATE TABLE IF NOT EXISTS archive_migration(singleton INTEGER PRIMARY KEY CHECK(singleton=1),id TEXT NOT NULL,state TEXT NOT NULL,previous_root TEXT NOT NULL,target_root TEXT NOT NULL,missing_files INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS archive_migration_roots(path TEXT PRIMARY KEY COLLATE WFD_PATH);
            CREATE TABLE IF NOT EXISTS archive_migration_records(id INTEGER PRIMARY KEY,json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS archive_migration_files(old_path TEXT PRIMARY KEY COLLATE WFD_PATH,json TEXT NOT NULL);
            """); await command.ExecuteNonQueryAsync(); return true;
    });
    internal Task<IReadOnlyList<(ArchiveRecord Record,string? TemporaryPath)>> MigrationRecordsAsync() => Run<IReadOnlyList<(ArchiveRecord,string?)>>(async c=>
    {
        using var command=Command(c,"SELECT * FROM records ORDER BY id"); using var reader=await command.ExecuteReaderAsync();
        var records=new List<(ArchiveRecord,string?)>();
        while(await reader.ReadAsync()) records.Add((Read(reader),reader.IsDBNull(14)?null:reader.GetString(14)));
        return records;
    });
    internal Task<MigrationJournal?> ReadMigrationAsync() => Run<MigrationJournal?>(async c=>
    {
        string id,state,previous,target; int missing;
        using(var command=Command(c,"SELECT id,state,previous_root,target_root,missing_files FROM archive_migration WHERE singleton=1"))
        using(var reader=await command.ExecuteReaderAsync())
        {
            if(!await reader.ReadAsync()) return null;
            id=reader.GetString(0); state=reader.GetString(1); previous=reader.GetString(2); target=reader.GetString(3); missing=reader.GetInt32(4);
        }
        var roots=new List<string>(); var records=new List<MigrationRow>(); var files=new List<MigrationFile>();
        using(var command=Command(c,"SELECT path FROM archive_migration_roots")) using(var reader=await command.ExecuteReaderAsync())
            while(await reader.ReadAsync()) roots.Add(reader.GetString(0));
        using(var command=Command(c,"SELECT json FROM archive_migration_records ORDER BY id")) using(var reader=await command.ExecuteReaderAsync())
            while(await reader.ReadAsync()) records.Add(JsonSerializer.Deserialize<MigrationRow>(reader.GetString(0)) ?? throw new IOException("归档迁移记录损坏。"));
        using(var command=Command(c,"SELECT json FROM archive_migration_files ORDER BY old_path")) using(var reader=await command.ExecuteReaderAsync())
            while(await reader.ReadAsync()) files.Add(JsonSerializer.Deserialize<MigrationFile>(reader.GetString(0)) ?? throw new IOException("归档迁移文件记录损坏。"));
        return new MigrationJournal(id,state,previous,target,missing,roots,records,files);
    });
    internal Task CreateMigrationAsync(MigrationJournal journal) => Run(async c=>
    {
        using var transaction=c.BeginTransaction();
        using(var command=Command(c,"INSERT INTO archive_migration(singleton,id,state,previous_root,target_root,missing_files) VALUES(1,$id,'Preparing',$old,$new,$missing)",("$id",journal.Id),("$old",journal.PreviousRoot),("$new",journal.TargetRoot),("$missing",journal.MissingFiles)))
        { command.Transaction=transaction; await command.ExecuteNonQueryAsync(); }
        foreach(var root in journal.Roots)
        {
            using var command=Command(c,"INSERT INTO archive_migration_roots(path) VALUES($p)",("$p",root)); command.Transaction=transaction; await command.ExecuteNonQueryAsync();
        }
        foreach(var row in journal.Rows)
        {
            using var command=Command(c,"INSERT INTO archive_migration_records(id,json) VALUES($id,$json)",("$id",row.Record.Id),("$json",JsonSerializer.Serialize(row))); command.Transaction=transaction; await command.ExecuteNonQueryAsync();
        }
        foreach(var file in journal.Files)
        {
            using var command=Command(c,"INSERT INTO archive_migration_files(old_path,json) VALUES($path,$json)",("$path",file.OldPath),("$json",JsonSerializer.Serialize(file))); command.Transaction=transaction; await command.ExecuteNonQueryAsync();
        }
        await transaction.CommitAsync(); return true;
    });
    internal Task UpdateMigrationFileAsync(MigrationFile file) => Run(async c=>
    {
        using var command=Command(c,"UPDATE archive_migration_files SET json=$json WHERE old_path=$path COLLATE WFD_PATH",("$json",JsonSerializer.Serialize(file)),("$path",file.OldPath)); await command.ExecuteNonQueryAsync(); return true;
    });
    internal Task SwitchMigrationPathsAsync(MigrationJournal journal) => Run(async c=>
    {
        using var transaction=c.BeginTransaction();
        foreach(var row in journal.Rows)
        {
            using var command=Command(c,"UPDATE records SET archive_path=$archive,temp_path=$temp WHERE id=$id",("$id",row.Record.Id),("$archive",row.NewArchivePath),("$temp",row.NewTemporaryPath)); command.Transaction=transaction;
            if(await command.ExecuteNonQueryAsync()!=1) throw new IOException("迁移期间归档记录发生变化，已停止切换。");
        }
        using(var command=Command(c,"DELETE FROM archive_roots; INSERT INTO archive_roots(path) VALUES($root); UPDATE archive_migration SET state='Switched' WHERE singleton=1 AND id=$id",("$root",journal.TargetRoot),("$id",journal.Id)))
        { command.Transaction=transaction; await command.ExecuteNonQueryAsync(); }
        await transaction.CommitAsync(); return true;
    });
    internal Task CommitMigrationAsync(string id) => Run(async c=>
    {
        using var command=Command(c,"UPDATE archive_migration SET state='Committed' WHERE singleton=1 AND id=$id AND state='Switched'",("$id",id));
        if(await command.ExecuteNonQueryAsync()!=1) throw new IOException("归档迁移状态已变化，不能确认。"); return true;
    });
    internal Task RestoreMigrationAsync(MigrationJournal journal) => Run(async c=>
    {
        using var transaction=c.BeginTransaction();
        foreach(var row in journal.Rows)
        {
            var r=row.Record;
            using var command=Command(c,"""
                INSERT OR REPLACE INTO records(id,original_name,source_path,archive_path,source_id,category,extension,size,hash,discovered_ticks,archived_ticks,modified_ticks,status,note,temp_path)
                VALUES($id,$name,$source,$archive,$sid,$category,$extension,$size,$hash,$discovered,$archived,$modified,$status,$note,$temp)
                """,("$id",r.Id),("$name",r.OriginalName),("$source",r.SourcePath),("$archive",r.ArchivePath),("$sid",r.SourceId),("$category",(int)r.Category),("$extension",r.Extension),("$size",r.Size),("$hash",r.ContentHash),("$discovered",r.DiscoveredAt.UtcTicks),("$archived",r.ArchivedAt.UtcTicks),("$modified",r.SourceModifiedAt.UtcTicks),("$status",r.Status),("$note",r.Note),("$temp",row.TemporaryPath));
            command.Transaction=transaction; await command.ExecuteNonQueryAsync();
        }
        using(var clear=Command(c,"DELETE FROM archive_roots")) { clear.Transaction=transaction; await clear.ExecuteNonQueryAsync(); }
        foreach(var root in journal.Roots)
        {
            using var command=Command(c,"INSERT INTO archive_roots(path) VALUES($root)",("$root",root)); command.Transaction=transaction; await command.ExecuteNonQueryAsync();
        }
        using(var command=Command(c,"UPDATE archive_migration SET state='RolledBackCleanup' WHERE singleton=1 AND id=$id",("$id",journal.Id))) { command.Transaction=transaction; await command.ExecuteNonQueryAsync(); }
        await transaction.CommitAsync(); return true;
    });
    internal Task ClearMigrationAsync(string id) => Run(async c=>
    {
        using var transaction=c.BeginTransaction();
        using var command=Command(c,"""
            DELETE FROM archive_migration_files;
            DELETE FROM archive_migration_records;
            DELETE FROM archive_migration_roots;
            DELETE FROM archive_migration WHERE singleton=1 AND id=$id;
            """,("$id",id)); command.Transaction=transaction; await command.ExecuteNonQueryAsync(); await transaction.CommitAsync(); return true;
    });
}
