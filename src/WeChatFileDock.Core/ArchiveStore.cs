using Microsoft.Data.Sqlite;
using System.Globalization;
namespace WeChatFileDock.Core;

public sealed partial class ArchiveStore
{
    private readonly string _connectionString;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _recoveryGate = new(1, 1);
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
        try
        {
            using var c = new SqliteConnection(_connectionString); await c.OpenAsync();
            // Match PathPolicy for every connection, including non-ASCII Windows names.
            // SQLite's built-in NOCASE handles ASCII letters only.
            c.CreateCollation("WFD_PATH", (left, right) => StringComparer.OrdinalIgnoreCase.Compare(left, right));
            return await operation(c);
        }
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
            CREATE INDEX IF NOT EXISTS records_source_windows_path ON records(source_id,source_path COLLATE WFD_PATH,size,modified_ticks);
            CREATE INDEX IF NOT EXISTS records_hash_windows_path ON records(source_id,source_path COLLATE WFD_PATH,hash);
            CREATE INDEX IF NOT EXISTS records_browse ON records(status,archived_ticks DESC);
            CREATE TABLE IF NOT EXISTS archive_roots(path TEXT PRIMARY KEY COLLATE NOCASE);
            CREATE TABLE IF NOT EXISTS baseline_sources(id TEXT NOT NULL,path TEXT NOT NULL COLLATE NOCASE,PRIMARY KEY(id,path));
            CREATE TABLE IF NOT EXISTS first_seen(source_id TEXT NOT NULL,path TEXT NOT NULL COLLATE NOCASE,ticks INTEGER NOT NULL,PRIMARY KEY(source_id,path));
            CREATE INDEX IF NOT EXISTS baseline_windows_path ON baseline_sources(id,path COLLATE WFD_PATH);
            CREATE INDEX IF NOT EXISTS first_seen_windows_path ON first_seen(source_id,path COLLATE WFD_PATH,ticks);
            CREATE TABLE IF NOT EXISTS source_roots(path TEXT PRIMARY KEY COLLATE NOCASE,source_id TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS review_intents (
              source_id TEXT NOT NULL, source_root TEXT NOT NULL COLLATE WFD_PATH,
              scope INTEGER NOT NULL, path TEXT NOT NULL COLLATE WFD_PATH, flags INTEGER NOT NULL,
              PRIMARY KEY(source_id,source_root,scope,path),
              CHECK ((scope=0 AND path='' AND flags=1) OR (scope=1 AND path<>'' AND flags IN (1,3))));
            """);
        await cmd.ExecuteNonQueryAsync(); return true;
    });
    internal Task<ReviewSnapshot> LoadReviewSnapshotAsync(IReadOnlyList<SourceFolder> sources)
    {
        // Offline enabled roots still own their journal. Do not derive ownership
        // from watcher installation or Directory.Exists.
        var owners=sources.Where(source=>source.Enabled)
            .Select(source=>NormalizeReviewOwner(new(source.Id,source.Path)))
            .Distinct(ReviewOwner.Comparer).ToArray();
        return Run(async c =>
        {
            using var transaction=c.BeginTransaction();
            var intents=new List<ReviewIntent>();
            foreach(var owner in owners)
            {
                using var command=Command(c,"SELECT scope,path,flags FROM review_intents WHERE source_id=$id AND source_root=$root COLLATE WFD_PATH",
                    ("$id",owner.SourceId),("$root",owner.SourceRoot));
                command.Transaction=transaction;
                using var reader=await command.ExecuteReaderAsync();
                while(await reader.ReadAsync())
                    intents.Add(NormalizeReviewIntent(new(owner,(ReviewScope)reader.GetInt32(0),reader.GetString(1),(ReviewFlags)reader.GetInt32(2))));
            }
            await transaction.CommitAsync();
            return new ReviewSnapshot(owners,intents.ToArray());
        });
    }
    internal Task ReplaceReviewSnapshotAsync(ReviewSnapshot snapshot)
    {
        // Validate and copy the entire attempted snapshot before any DELETE. The
        // transaction then replaces only owners this engine successfully loaded.
        var owners=snapshot.LoadedOwners.Select(NormalizeReviewOwner).Distinct(ReviewOwner.Comparer).ToArray();
        var owned=new HashSet<ReviewOwner>(owners,ReviewOwner.Comparer);
        var intents=snapshot.Intents.Select(NormalizeReviewIntent).ToArray();
        if(intents.Any(intent=>!owned.Contains(intent.Owner)))
            throw new ArgumentException("复核意图不属于本次已加载的来源。",nameof(snapshot));
        if(owners.Length==0) return Task.CompletedTask;
        return Run(async c =>
        {
            using var transaction=c.BeginTransaction();
            foreach(var owner in owners)
            {
                using var remove=Command(c,"DELETE FROM review_intents WHERE source_id=$id AND source_root=$root COLLATE WFD_PATH",
                    ("$id",owner.SourceId),("$root",owner.SourceRoot));
                remove.Transaction=transaction; await remove.ExecuteNonQueryAsync();
            }
            foreach(var intent in intents)
            {
                using var insert=Command(c,"""
                    INSERT INTO review_intents(source_id,source_root,scope,path,flags) VALUES($id,$root,$scope,$path,$flags)
                    ON CONFLICT(source_id,source_root,scope,path) DO UPDATE SET flags=review_intents.flags | excluded.flags;
                    """,("$id",intent.Owner.SourceId),("$root",intent.Owner.SourceRoot),("$scope",(int)intent.Scope),("$path",intent.Path),("$flags",(int)intent.Flags));
                insert.Transaction=transaction; await insert.ExecuteNonQueryAsync();
            }
            await transaction.CommitAsync(); return true;
        });
    }
    private static ReviewOwner NormalizeReviewOwner(ReviewOwner owner)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner.SourceId);
        return owner with { SourceRoot=PathPolicy.Normalize(owner.SourceRoot) };
    }
    private static ReviewIntent NormalizeReviewIntent(ReviewIntent intent)
    {
        var owner=NormalizeReviewOwner(intent.Owner);
        if(intent.Scope==ReviewScope.Source)
        {
            if(intent.Path!="" || intent.Flags!=ReviewFlags.Content)
                throw new ArgumentException("来源级复核只能保存完整来源的内容复核请求。",nameof(intent));
            return intent with { Owner=owner };
        }
        if(intent.Scope!=ReviewScope.Path || !Path.IsPathFullyQualified(intent.Path) ||
            (intent.Flags!=ReviewFlags.Content && intent.Flags!=(ReviewFlags.Content|ReviewFlags.ChangedSinceBaseline)))
            throw new ArgumentException("路径复核的范围、标志或路径无效。",nameof(intent));
        var path=PathPolicy.Normalize(intent.Path);
        if(!PathPolicy.IsWithin(path,owner.SourceRoot))
            throw new ArgumentException("复核路径不在指定来源内。",nameof(intent));
        return intent with { Owner=owner,Path=path };
    }
    /// <summary>
    /// Keeps a folder's identity across discovery, manual selection and removal/re-addition.
    /// Old aliases are migrated as metadata only; archived files and ignore/baseline states remain intact.
    /// </summary>
    public Task<IReadOnlyList<SourceFolder>> ResolveSourcesAsync(IEnumerable<SourceFolder> sources, IEnumerable<SourceFolder>? previousSources = null)
    {
        var requested = sources.ToArray();
        var previous = previousSources?.ToArray() ?? [];
        return Run<IReadOnlyList<SourceFolder>>(async c =>
        {
            using var transaction = c.BeginTransaction();
            var resolved = new List<SourceFolder>(requested.Length);
            foreach (var source in requested)
            {
                var path = PathPolicy.Normalize(source.Path);
                var key = path.ToUpperInvariant();
                string? stableId;
                using (var lookup = Command(c, "SELECT source_id FROM source_roots WHERE path=$path", ("$path", key)))
                {
                    lookup.Transaction = transaction;
                    stableId = await lookup.ExecuteScalarAsync() as string;
                }
                var newMapping = stableId is null;
                stableId ??= string.IsNullOrWhiteSpace(source.Id) ? SourceIdentity.FromPath(path) : source.Id;
                var aliases = new HashSet<string>(SourceIdentity.LegacyIds(path), StringComparer.Ordinal) { source.Id, stableId };
                foreach (var prior in previous)
                    if (PathPolicy.Normalize(prior.Path).Equals(path, StringComparison.OrdinalIgnoreCase)) aliases.Add(prior.Id);
                // Old opt-out baselines explicitly store their source root, so they also
                // identify historical aliases that are no longer present in settings.json.
                using (var baselines = Command(c, "SELECT id FROM baseline_sources WHERE path=$path COLLATE WFD_PATH", ("$path", path)))
                {
                    baselines.Transaction = transaction;
                    using var reader = await baselines.ExecuteReaderAsync();
                    while (await reader.ReadAsync()) aliases.Add(reader.GetString(0));
                }
                var prefix = Path.EndsInDirectorySeparator(path) ? path : path + Path.DirectorySeparatorChar;
                if (newMapping)
                {
                    // A legacy discovery ID includes the account folder's original casing.
                    // Capture the actual stored spelling before moving aliases with exact-ID SQL.
                    foreach (var alias in aliases.ToArray())
                    {
                        using var spellings = Command(c, """
                            SELECT DISTINCT source_id FROM records
                              WHERE source_id=$alias COLLATE WFD_PATH AND (source_path=$path COLLATE WFD_PATH OR substr(source_path,1,length($prefix))=$prefix COLLATE WFD_PATH)
                            UNION SELECT source_id FROM first_seen
                              WHERE source_id=$alias COLLATE WFD_PATH AND (path=$path COLLATE WFD_PATH OR substr(path,1,length($prefix))=$prefix COLLATE WFD_PATH);
                            """, ("$alias", alias), ("$path", path), ("$prefix", prefix));
                        spellings.Transaction = transaction;
                        using var reader = await spellings.ExecuteReaderAsync();
                        while (await reader.ReadAsync()) aliases.Add(reader.GetString(0));
                    }
                }
                foreach (var alias in aliases)
                {
                    if (alias.Equals(stableId, StringComparison.Ordinal)) continue;
                    // Prefix comparison uses substr rather than LIKE: '%' and '_' in a
                    // folder name are literal, and the separator excludes sibling roots.
                    // Scope every migration to this root even if an old ID was reused elsewhere.
                    using var migrate = Command(c, """
                        UPDATE records SET source_id=$stable
                          WHERE source_id=$alias AND (source_path=$path COLLATE WFD_PATH OR substr(source_path,1,length($prefix))=$prefix COLLATE WFD_PATH);
                        INSERT INTO first_seen(source_id,path,ticks)
                          SELECT $stable,path,ticks FROM first_seen
                          WHERE source_id=$alias AND (path=$path COLLATE WFD_PATH OR substr(path,1,length($prefix))=$prefix COLLATE WFD_PATH)
                          ON CONFLICT(source_id,path) DO UPDATE SET ticks=min(first_seen.ticks,excluded.ticks);
                        DELETE FROM first_seen
                          WHERE source_id=$alias AND (path=$path COLLATE WFD_PATH OR substr(path,1,length($prefix))=$prefix COLLATE WFD_PATH);
                        INSERT OR IGNORE INTO baseline_sources(id,path)
                          SELECT $stable,path FROM baseline_sources WHERE id=$alias AND path=$path COLLATE WFD_PATH;
                        DELETE FROM baseline_sources WHERE id=$alias AND path=$path COLLATE WFD_PATH;
                        """, ("$stable", stableId), ("$alias", alias), ("$path", path), ("$prefix", prefix));
                    migrate.Transaction = transaction;
                    await migrate.ExecuteNonQueryAsync();
                }
                using (var remember = Command(c, "INSERT OR IGNORE INTO source_roots(path,source_id) VALUES($path,$id)", ("$path", key), ("$id", stableId)))
                {
                    remember.Transaction = transaction;
                    await remember.ExecuteNonQueryAsync();
                }
                resolved.Add(source with { Id = stableId, Path = path });
            }
            await transaction.CommitAsync();
            return resolved;
        });
    }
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
        // Older NOCASE keys may contain several Unicode spellings of the same path.
        // Retain their earliest timestamp without creating further aliases or rewriting history.
        using var cmd=Command(c,"""
            INSERT OR IGNORE INTO first_seen(source_id,path,ticks)
              SELECT $id,$p,$t WHERE NOT EXISTS(SELECT 1 FROM first_seen WHERE source_id=$id AND path=$p COLLATE WFD_PATH);
            SELECT min(ticks) FROM first_seen WHERE source_id=$id AND path=$p COLLATE WFD_PATH;
            """,("$id",sourceId),("$p",path),("$t",DateTimeOffset.UtcNow.UtcTicks));
        return new DateTimeOffset((long)(await cmd.ExecuteScalarAsync())!,TimeSpan.Zero);
    });
    internal Task<bool> HasBaselineAsync(SourceFolder source) => Run(async c =>
    {
        using var cmd = Command(c,"SELECT count(*) FROM baseline_sources WHERE id=$id AND path=$p COLLATE WFD_PATH",("$id",source.Id),("$p",PathPolicy.Normalize(source.Path)));
        return (long)(await cmd.ExecuteScalarAsync())! > 0;
    });
    internal Task CompleteBaselineAsync(SourceFolder source) => Run(async c =>
    {
        using var cmd = Command(c,"INSERT OR IGNORE INTO baseline_sources(id,path) SELECT $id,$p WHERE NOT EXISTS(SELECT 1 FROM baseline_sources WHERE id=$id AND path=$p COLLATE WFD_PATH)",("$id",source.Id),("$p",PathPolicy.Normalize(source.Path)));
        await cmd.ExecuteNonQueryAsync(); return true;
    });
    internal Task<bool> HasUnchangedAsync(string sourceId, string path, long size, DateTimeOffset modified,
        bool verifyContent=false,bool changedSinceBaseline=false) => Run(async c =>
    {
        // A deleted task that never produced a copy has no reliable content signature.
        // Its explicit ignore applies to the source path until the user requests reimport.
        using var cmd = Command(c, """
            SELECT archive_path,status,hash,
              EXISTS(SELECT 1 FROM records WHERE source_id=$sid AND source_path=$p COLLATE WFD_PATH
                AND temp_path IS NULL AND status IN ('Failed','Retry'))
            FROM records WHERE source_id=$sid AND source_path=$p COLLATE WFD_PATH
              AND ((status='Ignored' AND archive_path='' AND hash='')
                OR (size=$s AND modified_ticks=$m AND status IN ('Archived','Ignored','Skipped')))
            ORDER BY (status='Ignored' AND archive_path='' AND hash='') DESC,id DESC LIMIT 1
            """, ("$sid",sourceId),("$p",path),("$s",size),("$m",modified.UtcTicks));
        bool unchanged;
        using (var r = await cmd.ExecuteReaderAsync())
        {
            if (!await r.ReadAsync()) return false;
            string archivePath=r.GetString(0),status=r.GetString(1),hash=r.GetString(2);
            bool pathIgnored=status=="Ignored" && archivePath.Length==0 && hash.Length==0;
            if(!pathIgnored)
            {
                // A failed event review must survive restart: an older matching signature
                // cannot erase the failure before the source content has been checked.
                if(r.GetInt64(3)!=0) return false;
                if(verifyContent && (status=="Archived" || (status=="Ignored" && hash.Length>0))) return false;
                if(changedSinceBaseline && status=="Skipped") return false;
            }
            unchanged = status != "Archived" || File.Exists(archivePath);
        }
        if (unchanged)
        {
            using var cleanup = Command(c, "DELETE FROM records WHERE source_id=$sid AND source_path=$p COLLATE WFD_PATH AND temp_path IS NULL AND status IN ('Failed','Missing','Retry')", ("$sid",sourceId),("$p",path));
            await cleanup.ExecuteNonQueryAsync();
        }
        return unchanged;
    });
    internal Task<ArchiveRecord?> FindContentAsync(string sourceId, string path, string hash) => Run(async c =>
    {
        using var cmd = Command(c, "SELECT * FROM records WHERE source_id=$sid AND source_path=$p COLLATE WFD_PATH AND hash=$h AND status IN ('Archived','Ignored') ORDER BY id DESC LIMIT 1", ("$sid",sourceId),("$p",path),("$h",hash));
        using var r = await cmd.ExecuteReaderAsync(); return await r.ReadAsync() ? Read(r) : null;
    });
    internal Task UpdateSignatureAsync(long id, long size, DateTimeOffset modified) => Run(async c =>
    {
        using var transaction = c.BeginTransaction();
        using var cmd = Command(c, """
            UPDATE records SET size=$s,modified_ticks=$m WHERE id=$id;
            DELETE FROM records WHERE temp_path IS NULL AND status IN ('Failed','Missing','Retry') AND source_id=(SELECT source_id FROM records WHERE id=$id) AND source_path=(SELECT source_path FROM records WHERE id=$id) COLLATE WFD_PATH;
            """, ("$s",size),("$m",modified.UtcTicks),("$id",id)); cmd.Transaction = transaction;
        await cmd.ExecuteNonQueryAsync(); await transaction.CommitAsync(); return true;
    });
    internal Task<long> PrepareAsync(ArchiveRecord record, string temporaryPath) => Run(async c =>
    {
        await EnsureMigrationAllowsMutationAsync(c);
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
            DELETE FROM records WHERE temp_path IS NULL AND status IN ('Failed','Missing','Retry') AND source_id=(SELECT source_id FROM records WHERE id=$id) AND source_path=(SELECT source_path FROM records WHERE id=$id) COLLATE WFD_PATH;
            """, ("$id",id)); cmd.Transaction = transaction;
        await cmd.ExecuteNonQueryAsync(); await transaction.CommitAsync(); return true;
    });
    internal Task RecordStateAsync(string sourceId, string path, string status, string? note, long size = 0, DateTimeOffset? modified = null) => Run(async c =>
    {
        using var cmd = Command(c, """
            DELETE FROM records WHERE source_id=$sid AND source_path=$src COLLATE WFD_PATH AND temp_path IS NULL AND status IN ('Failed','Skipped');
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
        using var cmd = Command(c,"SELECT * FROM records WHERE status IN ('Pending','Deleting') OR (temp_path IS NOT NULL AND status<>'Ignored')");
        using var r = await cmd.ExecuteReaderAsync(); var rows = new List<(ArchiveRecord,string?)>();
        while (await r.ReadAsync()) rows.Add((Read(r), r.IsDBNull(14) ? null : r.GetString(14)));
        return rows;
    });
    public Task<IReadOnlyList<ArchiveRecord>> QueryAsync(ArchiveQuery? query = null) => Run<IReadOnlyList<ArchiveRecord>>(async c =>
    {
        query ??= new();
        string sort = query.Sort switch { "name" => "original_name COLLATE NOCASE ASC", "size" => "size DESC", _ => "archived_ticks DESC" };
        var extensions = query.Extensions?.Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim()).Select(value => value.StartsWith('.') ? value : "." + value)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray() ?? [];
        // Only parameter names enter SQL. Filtering happens before paging and
        // uses the stored original extension, without changing archived files.
        string formatFilter = extensions.Length == 0 ? "" : "AND extension COLLATE NOCASE IN (" +
            string.Join(",", Enumerable.Range(0, extensions.Length).Select(index => "$ext" + index)) + ") ";
        using var cmd = Command(c, "SELECT * FROM records WHERE status IN ('Archived','Failed','Missing') " +
            "AND ($search IS NULL OR instr(lower(original_name),lower($search))>0) AND ($cat IS NULL OR category=$cat) " +
            "AND ($sid IS NULL OR source_id=$sid) AND ($since IS NULL OR archived_ticks >= $since) " + formatFilter + "ORDER BY " + sort + ",id DESC LIMIT $limit OFFSET $offset",
            ("$search",string.IsNullOrWhiteSpace(query.Search) ? null : query.Search),("$cat",query.Category.HasValue ? (int)query.Category.Value : null),
            ("$sid",query.SourceId),("$since",query.Since?.UtcTicks),("$limit",Math.Clamp(query.Limit,1,1000)),("$offset",Math.Max(query.Offset,0)));
        for (int index = 0; index < extensions.Length; index++) cmd.Parameters.AddWithValue("$ext" + index, extensions[index]);
        using var r = await cmd.ExecuteReaderAsync(); var result = new List<ArchiveRecord>();
        while(await r.ReadAsync()) { var record = Read(r); if(record.Status=="Archived" && !File.Exists(record.ArchivePath)) record = record with { Status="Missing",Note="归档副本已不在原位置，请检查磁盘或重新导入。" }; result.Add(record); }
        return result;
    });
    public Task<ArchiveStatistics> StatisticsAsync() => Run(async c =>
    {
        long count=0,bytes=0,failed=0,ignored=0;
        using(var files=Command(c,"SELECT archive_path,max(size),count(*) FROM records WHERE status='Archived' GROUP BY archive_path COLLATE WFD_PATH"))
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
    public async Task DeleteAsync(long id)
    {
        await _recoveryGate.WaitAsync();
        try { await Run(async c=> { await EnsureMigrationAllowsMutationAsync(c); return true; }); await DeleteCoreAsync(id); }
        finally { _recoveryGate.Release(); }
    }
    internal async Task RecoverExclusivelyAsync(Func<Task> recovery,CancellationToken ct)
    {
        await _recoveryGate.WaitAsync(ct);
        try { if(await MigrationDefersRecoveryAsync()) return; await recovery(); }
        finally { _recoveryGate.Release(); }
    }
    // Recovery already owns the deletion/recovery gate when retrying a durable delete intent.
    internal Task RetryDeletionDuringRecoveryAsync(long id) => DeleteCoreAsync(id);
    private Task DeleteCoreAsync(long id) => Run(async c =>
    {
        string archivePath;
        using(var get=Command(c,"SELECT archive_path FROM records WHERE id=$id",("$id",id))) archivePath = (string?)await get.ExecuteScalarAsync() ?? throw new FileNotFoundException("找不到此归档记录。");
        var affected=new List<(long Id,string Status,string? TemporaryPath)>();
        using(var get=Command(c,string.IsNullOrEmpty(archivePath) ? "SELECT id,status,temp_path FROM records WHERE id=$id" : "SELECT id,status,temp_path FROM records WHERE archive_path=$p COLLATE WFD_PATH",("$id",id),("$p",archivePath)))
        using(var r=await get.ExecuteReaderAsync())
            while(await r.ReadAsync()) affected.Add((r.GetInt64(0),r.GetString(1),r.IsDBNull(2)?null:r.GetString(2)));
        if (!string.IsNullOrEmpty(archivePath))
        {
            bool allowed=false;
            using(var roots=Command(c,"SELECT path FROM archive_roots")) using(var r=await roots.ExecuteReaderAsync()) while(await r.ReadAsync()) allowed |= PathPolicy.IsWithin(archivePath,r.GetString(0));
            if(!allowed) throw new IOException("副本路径不在已登记的归档目录中，已拒绝删除。");
            PathPolicy.RejectLinks(archivePath);
            using(var mark=Command(c,"UPDATE records SET status='Deleting' WHERE archive_path=$p COLLATE WFD_PATH",("$p",archivePath))) await mark.ExecuteNonQueryAsync();
            try { if(File.Exists(archivePath)) File.Delete(archivePath); }
            catch
            {
                using var transaction=c.BeginTransaction();
                foreach(var previous in affected)
                {
                    using var revert=Command(c,"UPDATE records SET status=$status WHERE id=$id AND status='Deleting'",("$status",previous.Status),("$id",previous.Id));
                    revert.Transaction=transaction; await revert.ExecuteNonQueryAsync();
                }
                await transaction.CommitAsync(); throw;
            }
            using(var mark=Command(c,"UPDATE records SET status='Ignored',temp_path=NULL,note='用户删除了归档副本。' WHERE archive_path=$p COLLATE WFD_PATH",("$p",archivePath))) await mark.ExecuteNonQueryAsync();
        }
        else { using var mark=Command(c,"UPDATE records SET status='Ignored',temp_path=NULL WHERE id=$id",("$id",id)); await mark.ExecuteNonQueryAsync(); }
        await CleanupDetachedTemporaryFilesAsync(c,affected.Where(p=>p.TemporaryPath!=null).Select(p=>p.TemporaryPath!));
        return true;
    });
    internal Task DiscardIgnoredTemporaryFilesAsync() => Run(async c =>
    {
        // Older versions could leave a recoverable temporary path on an ignored row.
        var paths=new List<string>();
        using(var get=Command(c,"SELECT temp_path FROM records WHERE status='Ignored' AND temp_path IS NOT NULL"))
        using(var r=await get.ExecuteReaderAsync()) while(await r.ReadAsync()) paths.Add(r.GetString(0));
        using(var clear=Command(c,"UPDATE records SET temp_path=NULL WHERE status='Ignored' AND temp_path IS NOT NULL")) await clear.ExecuteNonQueryAsync();
        await CleanupDetachedTemporaryFilesAsync(c,paths);
        return true;
    });
    private static async Task CleanupDetachedTemporaryFilesAsync(SqliteConnection c,IEnumerable<string> paths)
    {
        var roots=new List<string>();
        using(var get=Command(c,"SELECT path FROM archive_roots"))
        using(var r=await get.ExecuteReaderAsync()) while(await r.ReadAsync()) roots.Add(r.GetString(0));
        foreach(var path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            using(var refs=Command(c,"SELECT count(*) FROM records WHERE temp_path=$p COLLATE WFD_PATH OR archive_path=$p COLLATE WFD_PATH",("$p",path)))
                if((long)(await refs.ExecuteScalarAsync())!>0) continue;
            try
            {
                var name=Path.GetFileName(path);
                if(!name.StartsWith(".wfd-",StringComparison.OrdinalIgnoreCase) || !name.EndsWith(".partial",StringComparison.OrdinalIgnoreCase) || !roots.Any(root=>PathPolicy.IsWithin(path,root))) continue;
                PathPolicy.RejectLinks(path);
                if(File.Exists(path)) File.Delete(path);
            }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // The ignored state is already durable. A locked orphan can be removed
                // by normal recovery cleanup after its handle is released.
            }
        }
    }
    public async Task ReimportIgnoredAsync()
    {
        await _recoveryGate.WaitAsync();
        try
        {
            await Run(async c=>
            {
                await EnsureMigrationAllowsMutationAsync(c);
                using var cmd=Command(c,"UPDATE records SET status='Retry' WHERE status IN ('Ignored','Skipped','Missing','Failed')");
                await cmd.ExecuteNonQueryAsync(); return true;
            });
        }
        finally { _recoveryGate.Release(); }
    }
    private static ArchiveRecord Read(SqliteDataReader r) => new(r.GetInt64(0),r.GetString(1),r.GetString(2),r.GetString(3),r.GetString(4),
        (FileCategory)r.GetInt32(5),r.GetString(6),r.GetInt64(7),r.GetString(8),new DateTimeOffset(r.GetInt64(9),TimeSpan.Zero),
        new DateTimeOffset(r.GetInt64(10),TimeSpan.Zero),new DateTimeOffset(r.GetInt64(11),TimeSpan.Zero),r.GetString(12),r.IsDBNull(13)?null:r.GetString(13));
}
