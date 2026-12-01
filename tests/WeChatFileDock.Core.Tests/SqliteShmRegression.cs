using System.IO.MemoryMappedFiles;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using WeChatFileDock.Core;

// SQLite Windows VFS regression: https://sqlite.org/src/info/7c103a0b7d
// The test deliberately keeps an independent SHM mapping alive without a SQLite
// connection or DMS lock. Native open/close avoids managed connection pooling.
internal static class SqliteShmRegression
{
    public static Task Run()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("The mapped SHM regression requires the Windows VFS.");

        var parent = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "sqlite-shm-fixtures"));
        PathPolicy.RejectLinks(parent);
        Directory.CreateDirectory(parent);
        var owner = Guid.NewGuid().ToString("N");
        var fixture = Path.GetFullPath(Path.Combine(parent, owner));
        if (!PathPolicy.IsWithin(fixture, parent) || fixture == parent || Directory.Exists(fixture) || File.Exists(fixture))
            throw new IOException("The SQLite regression fixture must be a new owned directory.");
        Directory.CreateDirectory(fixture);
        var marker = Path.Combine(fixture, ".fixture-owner");
        using (var stream = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var writer = new StreamWriter(stream)) writer.Write(owner);

        try
        {
            // Optional negative control: point only this test at an older DLL.
            // The normal suite always checks the native dependency in its output.
            var nativePath = Environment.GetEnvironmentVariable("WFD_SQLITE_SHM_TEST_DLL");
            bool negativeControl = !string.IsNullOrWhiteSpace(nativePath);
            if (string.IsNullOrWhiteSpace(nativePath))
            {
                var rid = "win-" + RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
                nativePath = Path.Combine(AppContext.BaseDirectory, "runtimes", rid, "native", "e_sqlite3.dll");
                if (!File.Exists(nativePath)) nativePath = Path.Combine(AppContext.BaseDirectory, "e_sqlite3.dll");
            }
            nativePath = Path.GetFullPath(nativePath);
            using var native = new NativeSqlite(nativePath);
            string expectedVersion = negativeControl ? "3.53.4" : "3.54.1";
            if (native.Version != expectedVersion) throw new Exception($"SQLite regression expected {expectedVersion}, loaded {native.Version} from {nativePath}.");
            using var dllStream = File.OpenRead(nativePath);
            Console.WriteLine($"SQLITE SHM path={nativePath}; version={native.Version}; sourceid={native.SourceId}; sha256={Convert.ToHexString(SHA256.HashData(dllStream))}");

            var database = Path.Combine(fixture, "probe.sqlite");
            string[] expected = ["1|hello 中文", "2|second row", "3|"];
            using (var db = native.Open(database, create: true))
            {
                db.Query("PRAGMA journal_mode=WAL; CREATE TABLE probe(id INTEGER PRIMARY KEY, payload TEXT NOT NULL); " +
                         "INSERT INTO probe VALUES(1,'hello 中文'),(2,'second row'),(3,'');").RequireSuccess();
                db.PersistWal();
                AssertRows(db.Query("SELECT id,payload FROM probe ORDER BY id;"), expected);
            }

            var shm = database + "-shm";
            if (new FileInfo(shm).Length != 32768) throw new Exception("Expected the bounded 32 KiB SHM fixture.");
            var observations = new List<QueryResult>();
            using (var stream = new FileStream(shm, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
            using (var mapping = MemoryMappedFile.CreateFromFile(stream, null, 0, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, true))
            using (var view = mapping.CreateViewAccessor())
            {
                for (int attempt = 1; attempt <= 3; attempt++)
                {
                    using var db = native.Open(database);
                    db.PersistWal(); // Keep this exact SHM file for all three opens.
                    var result = db.Query("SELECT id,payload FROM probe ORDER BY id;");
                    observations.Add(result);
                    Console.WriteLine($"SQLITE SHM mapped attempt={attempt}: {result.Diagnostic}");
                    if (result.Code == 0) AssertRows(result, expected);
                }
            }

            // Verify data after unmapping even in the old-version negative control.
            using (var db = native.Open(database))
            {
                AssertRows(db.Query("SELECT id,payload FROM probe ORDER BY id;"), expected);
                AssertRows(db.Query("PRAGMA integrity_check;"), ["ok"]);
            }
            Console.WriteLine("SQLITE SHM mapping released: original rows unchanged; integrity_check=ok.");
            foreach (var result in observations) result.RequireSuccess();
        }
        finally
        {
            PathPolicy.RejectLinks(fixture);
            if (!PathPolicy.IsWithin(fixture, parent) || fixture == parent || File.ReadAllText(marker) != owner)
                throw new IOException("Refusing to clean an unowned SQLite regression fixture.");
            // Delete only this fixture's known files, never recursively or by wildcard.
            foreach (var name in new[] { "probe.sqlite", "probe.sqlite-wal", "probe.sqlite-shm" })
            {
                var path = Path.GetFullPath(Path.Combine(fixture, name));
                if (!PathPolicy.IsWithin(path, fixture)) throw new IOException("Unsafe SQLite fixture cleanup path.");
                PathPolicy.RejectLinks(path);
                File.Delete(path);
            }
            File.Delete(marker);
            Directory.Delete(fixture, recursive: false);
        }
        return Task.CompletedTask;
    }

    private static void AssertRows(QueryResult result, string[] expected)
    {
        result.RequireSuccess();
        if (!result.Rows.SequenceEqual(expected)) throw new Exception("SQLite regression changed the original table contents.");
    }

    private sealed record QueryResult(int Code, int ExtendedCode, int SystemError, int FileControlCode, int MainFileError, string? Message, string[] Rows)
    {
        public string Diagnostic => $"rc={Code}, extended={ExtendedCode}, system_errno={SystemError}, file_control_rc={FileControlCode}, main_last_errno={MainFileError}";
        public void RequireSuccess()
        {
            if (Code != 0) throw new Exception($"SQLite mapped-SHM query failed: {Diagnostic}; {Message}");
        }
    }

    private sealed class NativeSqlite : IDisposable
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetModuleFileName(IntPtr module, StringBuilder fileName, int size);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr TextFunction();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int OpenFunction([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out IntPtr db, int flags, IntPtr vfs);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ResultFunction(IntPtr db);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int RowCallback(IntPtr state, int count, IntPtr values, IntPtr names);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ExecFunction(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, RowCallback callback, IntPtr state, out IntPtr error);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FileControlFunction(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int operation, ref int value);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void FreeFunction(IntPtr memory);

        private readonly IntPtr _library;
        private readonly OpenFunction _open;
        private readonly ResultFunction _close, _systemError, _extendedError;
        private readonly ExecFunction _exec;
        private readonly FileControlFunction _fileControl;
        private readonly FreeFunction _free;
        public string Version { get; }
        public string SourceId { get; }

        public NativeSqlite(string path)
        {
            _library = NativeLibrary.Load(path);
            try
            {
                var loadedPath = new StringBuilder(32768);
                uint length = GetModuleFileName(_library, loadedPath, loadedPath.Capacity);
                if (length == 0 || length >= loadedPath.Capacity) throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot identify the loaded SQLite DLL.");
                if (!Path.GetFullPath(loadedPath.ToString()).Equals(Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
                    throw new Exception($"SQLite module path differs from the requested test DLL: {loadedPath}.");
                T Function<T>(string name) where T : Delegate => Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(_library, name));
                Version = Marshal.PtrToStringUTF8(Function<TextFunction>("sqlite3_libversion")())!;
                SourceId = Marshal.PtrToStringUTF8(Function<TextFunction>("sqlite3_sourceid")())!;
                _open = Function<OpenFunction>("sqlite3_open_v2");
                _close = Function<ResultFunction>("sqlite3_close");
                _systemError = Function<ResultFunction>("sqlite3_system_errno");
                _extendedError = Function<ResultFunction>("sqlite3_extended_errcode");
                _exec = Function<ExecFunction>("sqlite3_exec");
                _fileControl = Function<FileControlFunction>("sqlite3_file_control");
                _free = Function<FreeFunction>("sqlite3_free");
            }
            catch { NativeLibrary.Free(_library); throw; }
        }

        public Connection Open(string path, bool create = false)
        {
            int rc = _open(path, out var db, create ? 6 : 2, IntPtr.Zero);
            if (rc == 0) return new Connection(this, db);
            int system = _systemError(db);
            if (db != IntPtr.Zero) _close(db);
            throw new Exception($"SQLite fixture open failed: rc={rc}, system_errno={system}.");
        }
        public void Dispose() => NativeLibrary.Free(_library);

        public sealed class Connection(NativeSqlite native, IntPtr handle) : IDisposable
        {
            public void PersistWal()
            {
                int persist = 1;
                int rc = native._fileControl(handle, "main", 10, ref persist); // SQLITE_FCNTL_PERSIST_WAL
                if (rc != 0) throw new Exception($"Could not preserve the SHM fixture: rc={rc}.");
            }
            public QueryResult Query(string sql)
            {
                var rows = new List<string>();
                Exception? callbackError = null;
                RowCallback callback = (_, count, values, _) =>
                {
                    try
                    {
                        var row = new string[count];
                        for (int i = 0; i < count; i++) row[i] = Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(values, i * IntPtr.Size)) ?? "NULL";
                        rows.Add(string.Join('|', row));
                        return 0;
                    }
                    catch (Exception ex) { callbackError = ex; return 1; }
                };
                int rc = native._exec(handle, sql, callback, IntPtr.Zero, out var message);
                // Capture from the failing connection before disposal, more SQL,
                // or native-message deallocation can change the diagnostic state.
                int system = native._systemError(handle);
                int extended = native._extendedError(handle);
                int fileError = -1;
                int fileRc = native._fileControl(handle, "main", 4, ref fileError); // SQLITE_FCNTL_LAST_ERRNO
                try
                {
                    if (callbackError != null) throw new Exception("Failed to read SQLite regression rows.", callbackError);
                    return new(rc, extended, system, fileRc, fileError, Marshal.PtrToStringUTF8(message), rows.ToArray());
                }
                finally { if (message != IntPtr.Zero) native._free(message); GC.KeepAlive(callback); }
            }
            public void Dispose()
            {
                int rc = native._close(handle);
                if (rc != 0) throw new Exception($"SQLite fixture close failed: rc={rc}.");
            }
        }
    }
}
