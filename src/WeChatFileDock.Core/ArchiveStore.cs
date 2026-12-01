using Microsoft.Data.Sqlite;
using System.Globalization;
namespace WeChatFileDock.Core;

public sealed class ArchiveStore
{
    private readonly string _connectionString;
    private readonly SemaphoreSlim _gate = new(1, 1);
    public string DatabasePath { get; }
    public ArchiveStore(string databasePath)
    {
        DatabasePath = Path.GetFullPath(databasePath);
        Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = DatabasePath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = true }.ToString();
    }
    // Microsoft.Data.Sqlite performs I/O synchronously even for its async methods.
    // Keep the entire database operation off the WinUI dispatcher thread.
    private Task<T> Run<T>(Func<SqliteConnection, Task<T>> operation) => Task.Run(async () =>
    {
        await _gate.WaitAsync();
        try { using var c = new SqliteConnection(_connectionString); await c.OpenAsync(); return await operation(c); }
        finally { _gate.Release(); }
    });
    internal static SqliteCommand Command(SqliteConnection c, string sql, params (string, object?)[] values)
    {
        var cmd = c.CreateCommand(); cmd.CommandText = sql;
        foreach (var (key, value) in values) cmd.Parameters.AddWithValue(key, value ?? DBNull.Value);
        return cmd;
    }
    public Task InitializeAsync() => Run(async c =>
    {
        using var cmd = Command(c, """
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=FULL;
            CREATE TABLE IF NOT EXISTS records (
              id INTEGER PRIMARY KEY AUTOINCREMENT, original_name TEXT NOT NULL, source_path TEXT NOT NULL COLLATE NOCASE,
              archive_path TEXT NOT NULL, source_id TEXT NOT NULL, category INTEGER NOT NULL, extension TEXT NOT NULL,
              size INTEGER NOT NULL, hash TEXT NOT NULL, discovered_ticks INTEGER NOT NULL, archived_ticks INTEGER NOT NULL,
              modified_ticks INTEGER NOT NULL, status TEXT NOT NULL, note TEXT, temp_path TEXT);
            CREATE INDEX IF NOT EXISTS records_source ON records(source_id,source_path,size,modified_ticks);
            CREATE INDEX IF NOT EXISTS records_hash ON records(source_id,source_path,hash);
            CREATE INDEX IF NOT EXISTS records_browse ON records(status,archived_ticks DESC);
            CREATE TABLE IF NOT EXISTS archive_roots(path TEXT PRIMARY KEY COLLATE NOCASE);
            CREATE TABLE IF NOT EXISTS baseline_sources(id TEXT NOT NULL,path TEXT NOT NULL COLLATE NOCASE,PRIMARY KEY(id,path));
            CREATE TABLE IF NOT EXISTS first_seen(source_id TEXT NOT NULL,path TEXT NOT NULL COLLATE NOCASE,ticks INTEGER NOT NULL,PRIMARY KEY(source_id,path));
            """);
        await cmd.ExecuteNonQueryAsync(); return true;
    });
    public Task RegisterArchiveRootAsync(string root) => Run(async c =>
    {
        using var cmd = Command(c, "INSERT OR IGNORE INTO archive_roots(path) VALUES($p)", ("$p", PathPolicy.Normalize(root)));
        await cmd.ExecuteNonQueryAsync(); return true;
    });
    internal Task<IReadOnlyList<string>> ArchiveRootsAsync() => Run<IReadOnlyList<string>>(async c =>
    {
        using var cmd=Command(c,"SELECT path FROM archive_roots"); using var r=await cmd.ExecuteReaderAsync();
        var roots=new List<string>(); while(await r.ReadAsync()) roots.Add(r.GetString(0)); return roots;
    });
    internal Task<DateTimeOffset> RememberDiscoveryAsync(string sourceId,string path) => Run(async c =>
    {
        using var cmd=Command(c,"INSERT OR IGNORE INTO first_seen(source_id,path,ticks) VALUES($id,$p,$t); SELECT ticks FROM first_seen WHERE source_id=$id AND path=$p;",("$id",sourceId),("$p",path),("$t",DateTimeOffset.UtcNow.UtcTicks));
        return new DateTimeOffset((long)(await cmd.ExecuteScalarAsync())!,TimeSpan.Zero);
    });
    internal Task<bool> HasBaselineAsync(SourceFolder source) => Run(async c =>
    {
        using var cmd = Command(c,"SELECT count(*) FROM baseline_sources WHERE id=$id AND path=$p",("$id",source.Id),("$p",PathPolicy.Normalize(source.Path)));
        return (long)(await cmd.ExecuteScalarAsync())! > 0;
    });
    internal Task CompleteBaselineAsync(SourceFolder source) => Run(async c =>
    {
        using var cmd = Command(c,"INSERT OR IGNORE INTO baseline_sources(id,path) VALUES($id,$p)",("$id",source.Id),("$p",PathPolicy.Normalize(source.Path)));
        await cmd.ExecuteNonQueryAsync(); return true;
    });
    internal Task<bool> HasUnchangedAsync(string sourceId, string path, long size, DateTimeOffset modified) => Run(async c =>
    {
        using var cmd = Command(c, "SELECT archive_path,status FROM records WHERE source_id=$sid AND source_path=$p AND size=$s AND modified_ticks=$m AND status IN ('Archived','Ignored','Skipped') ORDER BY id DESC LIMIT 1", ("$sid",sourceId),("$p",path),("$s",size),("$m",modified.UtcTicks));
        bool unchanged;
        using (var r = await cmd.ExecuteReaderAsync())
        {
            if (!await r.ReadAsync()) return false;
            unchanged = r.GetString(1) != "Archived" || File.Exists(r.GetString(0));
        }
        if (unchanged)
        {
            using var cleanup = Command(c, "DELETE FROM records WHERE source_id=$sid AND source_path=$p AND temp_path IS NULL AND status IN ('Failed','Missing','Retry')", ("$sid",sourceId),("$p",path));
            await cleanup.ExecuteNonQueryAsync();
        }
        return unchanged;
    });
    internal Task<ArchiveRecord?> FindContentAsync(string sourceId, string path, string hash) => Run(async c =>
    {
        using var cmd = Command(c, "SELECT * FROM records WHERE source_id=$sid AND source_path=$p AND hash=$h AND status IN ('Archived','Ignored') ORDER BY id DESC LIMIT 1", ("$sid",sourceId),("$p",path),("$h",hash));
        using var r = await cmd.ExecuteReaderAsync(); return await r.ReadAsync() ? Read(r) : null;
    });
    internal Task UpdateSignatureAsync(long id, long size, DateTimeOffset modified) => Run(async c =>
    {
        using var transaction = c.BeginTransaction();
        using var cmd = Command(c, """
            UPDATE records SET size=$s,modified_ticks=$m WHERE id=$id;
            DELETE FROM records WHERE temp_path IS NULL AND status IN ('Failed','Missing','Retry') AND source_id=(SELECT source_id FROM records WHERE id=$id) AND source_path=(SELECT source_path FROM records WHERE id=$id);
            """, ("$s",size),("$m",modified.UtcTicks),("$id",id)); cmd.Transaction = transaction;
        await cmd.ExecuteNonQueryAsync(); await transaction.CommitAsync(); return true;
    });
    internal Task<long> PrepareAsync(ArchiveRecord record, string temporaryPath) => Run(async c =>
    {
        using var cmd = Command(c, """
            INSERT INTO records(original_name,source_path,archive_path,source_id,category,extension,size,hash,discovered_ticks,archived_ticks,modified_ticks,status,note,temp_path)
            VALUES($name,$src,$dst,$sid,$cat,$ext,$size,$hash,$found,$arch,$mod,'Pending',$note,$temp);
            SELECT last_insert_rowid();
            """, ("$name",record.OriginalName),("$src",record.SourcePath),("$dst",record.ArchivePath),("$sid",record.SourceId),
            ("$cat",(int)record.Category),("$ext",record.Extension),("$size",record.Size),("$hash",record.ContentHash),
            ("$found",record.DiscoveredAt.UtcTicks),("$arch",record.ArchivedAt.UtcTicks),("$mod",record.SourceModifiedAt.UtcTicks),("$note",record.Note),("$temp",temporaryPath));
        return (long)(await cmd.ExecuteScalarAsync())!;
    });
    internal Task CompleteAsync(long id) => Run(async c =>
    {
        using var transaction = c.BeginTransaction();
        using var cmd = Command(c, """
            UPDATE records SET status='Archived',temp_path=NULL WHERE id=$id;
            DELETE FROM records WHERE temp_path IS NULL AND status IN ('Failed','Missing','Retry') AND source_id=(SELECT source_id FROM records WHERE id=$id) AND source_path=(SELECT source_path FROM records WHERE id=$id);
            """, ("$id",id)); cmd.Transaction = transaction;
        await cmd.ExecuteNonQueryAsync(); await transaction.CommitAsync(); return true;
    });
    internal Task RecordStateAsync(string sourceId, string path, string status, string? note, long size = 0, DateTimeOffset? modified = null) => Run(async c =>
    {
        using var cmd = Command(c, """
            DELETE FROM records WHERE source_id=$sid AND source_path=$src AND temp_path IS NULL AND status IN ('Failed','Skipped');
            INSERT INTO records(original_name,source_path,archive_path,source_id,category,extension,size,hash,discovered_ticks,archived_ticks,modified_ticks,status,note)
            VALUES($name,$src,'',$sid,5,$ext,$size,'',$now,0,$mod,$status,$note);
            """, ("$sid",sourceId),("$src",path),("$name",Path.GetFileName(path)),("$ext",Path.GetExtension(path)),("$size",size),
            ("$now",DateTimeOffset.UtcNow.UtcTicks),("$mod",(modified ?? DateTimeOffset.MinValue).UtcTicks),("$status",status),("$note",note));
        await cmd.ExecuteNonQueryAsync(); return true;
    });
    internal Task SetStatusAsync(long id, string status, string? note) => Run(async c =>
    {
        using var cmd = Command(c,"UPDATE records SET status=$s,note=$n WHERE id=$id",("$s",status),("$n",note),("$id",id)); await cmd.ExecuteNonQueryAsync(); return true;
    });
    internal Task<List<(ArchiveRecord Record, string? TemporaryPath)>> PendingAsync() => Run(async c =>
    {
        using var cmd = Command(c,"SELECT * FROM records WHERE status IN ('Pending','Deleting') OR temp_path IS NOT NULL");
        using var r = await cmd.ExecuteReaderAsync(); var rows = new List<(ArchiveRecord,string?)>();
        while (await r.ReadAsync()) rows.Add((Read(r), r.IsDBNull(14) ? null : r.GetString(14)));
        return rows;
    });
    public Task<IReadOnlyList<ArchiveRecord>> QueryAsync(ArchiveQuery? query = null) => Run<IReadOnlyList<ArchiveRecord>>(async c =>
    {
        query ??= new();
        string sort = query.Sort switch { "name" => "original_name COLLATE NOCASE ASC", "size" => "size DESC", _ => "archived_ticks DESC" };
        using var cmd = Command(c, "SELECT * FROM records WHERE status IN ('Archived','Failed','Missing') " +
            "AND ($search IS NULL OR instr(lower(original_name),lower($search))>0) AND ($cat IS NULL OR category=$cat) " +
            "AND ($sid IS NULL OR source_id=$sid) AND ($since IS NULL OR archived_ticks >= $since) ORDER BY " + sort + ",id DESC LIMIT $limit OFFSET $offset",
            ("$search",string.IsNullOrWhiteSpace(query.Search) ? null : query.Search),("$cat",query.Category.HasValue ? (int)query.Category.Value : null),
            ("$sid",query.SourceId),("$since",query.Since?.UtcTicks),("$limit",Math.Clamp(query.Limit,1,1000)),("$offset",Math.Max(query.Offset,0)));
        using var r = await cmd.ExecuteReaderAsync(); var result = new List<ArchiveRecord>();
        while(await r.ReadAsync()) { var record = Read(r); if(record.Status=="Archived" && !File.Exists(record.ArchivePath)) record = record with { Status="Missing",Note="归档副本已不在原位置，请检查磁盘或重新导入。" }; result.Add(record); }
        return result;
    });
    public Task<ArchiveStatistics> StatisticsAsync() => Run(async c =>
    {
        long count=0,bytes=0,failed=0,ignored=0;
        using(var files=Command(c,"SELECT archive_path,max(size),count(*) FROM records WHERE status='Archived' GROUP BY archive_path"))
        using(var r=await files.ExecuteReaderAsync())
        {
            while(await r.ReadAsync())
                if(File.Exists(r.GetString(0))) { count+=r.GetInt64(2); bytes+=r.GetInt64(1); }
                else failed+=r.GetInt64(2);
        }
        using(var states=Command(c,"SELECT status,count(*) FROM records WHERE status IN ('Failed','Missing','Ignored') GROUP BY status"))
        using(var r=await states.ExecuteReaderAsync())
            while(await r.ReadAsync()) { if(r.GetString(0)=="Ignored") ignored+=r.GetInt64(1); else failed+=r.GetInt64(1); }
        return new ArchiveStatistics(count,bytes,failed,ignored);
    });
    public Task DeleteAsync(long id) => Run(async c =>
    {
        string archivePath;
        using(var get=Command(c,"SELECT archive_path FROM records WHERE id=$id",("$id",id))) archivePath = (string?)await get.ExecuteScalarAsync() ?? throw new FileNotFoundException("找不到此归档记录。");
        if (!string.IsNullOrEmpty(archivePath))
        {
            bool allowed=false;
            using(var roots=Command(c,"SELECT path FROM archive_roots")) using(var r=await roots.ExecuteReaderAsync()) while(await r.ReadAsync()) allowed |= PathPolicy.IsWithin(archivePath,r.GetString(0));
            if(!allowed) throw new IOException("副本路径不在已登记的归档目录中，已拒绝删除。");
            PathPolicy.RejectLinks(archivePath);
            using(var mark=Command(c,"UPDATE records SET status='Deleting' WHERE archive_path=$p",("$p",archivePath))) await mark.ExecuteNonQueryAsync();
            try { if(File.Exists(archivePath)) File.Delete(archivePath); }
            catch
            {
                using var revert=Command(c,"UPDATE records SET status='Archived' WHERE archive_path=$p AND status='Deleting'",("$p",archivePath));
                await revert.ExecuteNonQueryAsync(); throw;
            }
            using(var mark=Command(c,"UPDATE records SET status='Ignored',note='用户删除了归档副本。' WHERE archive_path=$p",("$p",archivePath))) await mark.ExecuteNonQueryAsync();
        }
        else { using var mark=Command(c,"UPDATE records SET status='Ignored' WHERE id=$id",("$id",id)); await mark.ExecuteNonQueryAsync(); }
        return true;
    });
    public Task ReimportIgnoredAsync() => Run(async c =>
    {
        using var cmd=Command(c,"UPDATE records SET status='Retry' WHERE status IN ('Ignored','Skipped','Missing','Failed')"); await cmd.ExecuteNonQueryAsync(); return true;
    });
    private static ArchiveRecord Read(SqliteDataReader r) => new(r.GetInt64(0),r.GetString(1),r.GetString(2),r.GetString(3),r.GetString(4),
        (FileCategory)r.GetInt32(5),r.GetString(6),r.GetInt64(7),r.GetString(8),new DateTimeOffset(r.GetInt64(9),TimeSpan.Zero),
        new DateTimeOffset(r.GetInt64(10),TimeSpan.Zero),new DateTimeOffset(r.GetInt64(11),TimeSpan.Zero),r.GetString(12),r.IsDBNull(13)?null:r.GetString(13));
}






