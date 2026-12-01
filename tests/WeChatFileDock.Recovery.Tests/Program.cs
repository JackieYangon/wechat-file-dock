using System.Diagnostics;
using System.ComponentModel;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using WeChatFileDock.Core;

if (args.Length == 3 && args[0] is "--copy" or "--recover")
{
    var childRoot = Path.GetFullPath(args[1]);
    ValidateFixture(childRoot, args[2]);
    try { await RunChild(args[0], childRoot, args[2]); }
    catch (Exception ex)
    {
        var error = new { Stage = args[0], Error = ex.ToString(), SqliteErrorCode = (ex as SqliteException)?.SqliteErrorCode,
            SqliteExtendedErrorCode = (ex as SqliteException)?.SqliteExtendedErrorCode };
        await File.WriteAllTextAsync(Path.Combine(Path.GetDirectoryName(childRoot)!, args[0].TrimStart('-') + "-error.json"),
            JsonSerializer.Serialize(error, new JsonSerializerOptions { WriteIndented = true }));
        Environment.ExitCode = 1;
    }
    return;
}
if (args.Length != 3 || args[0] != "--run" || !int.TryParse(args[2], out var sizeMiB) || sizeMiB is < 64 or > 512)
    throw new ArgumentException("Use scripts/stress-copy.ps1, or --run <new result directory> <size MiB, 64..512>.");

var harnessRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(args[1]));
PathPolicy.RejectLinks(harnessRoot);
if (Directory.Exists(harnessRoot) || File.Exists(harnessRoot)) throw new IOException("The result directory must not exist. Existing data is never reused.");
Directory.CreateDirectory(harnessRoot);
var owner = Guid.NewGuid().ToString("N");
var fixture = Path.Combine(harnessRoot, "fixture-" + owner);
var sourceDirectory = Path.Combine(fixture, "source");
var archive = Path.Combine(fixture, "archive");
var source = Path.Combine(sourceDirectory, "真实复制 中断样本.bin");
long sourceBytes = sizeMiB * 1024L * 1024;
var result = new Dictionary<string, object?> { ["Test"] = "real ArchiveEngine process termination during copy", ["SourceBytes"] = sourceBytes,
    ["Fixture"] = fixture, ["StartedUtc"] = DateTimeOffset.UtcNow, ["Runtime"] = RuntimeInformation.FrameworkDescription,
    ["OS"] = RuntimeInformation.OSDescription, ["DiskFullOrAclVerified"] = false, ["PowerLossVerified"] = false };
Process? ownedChild = null;
try
{
    if (new DriveInfo(Path.GetPathRoot(fixture)!).AvailableFreeSpace < sourceBytes * 2 + 1024L * 1024 * 1024)
        throw new IOException("Insufficient space for two sample copies plus a 1 GiB reserve.");
    Directory.CreateDirectory(fixture);
    await File.WriteAllTextAsync(Path.Combine(fixture, ".fixture-owner"), owner);
    Directory.CreateDirectory(sourceDirectory); Directory.CreateDirectory(archive);
    // The parent creates the file with a reusable 1 MiB buffer. No file-sized allocation.
    var buffer = new byte[1024 * 1024];
    new Random(20261201).NextBytes(buffer);
    await using (var stream = new FileStream(source, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024, FileOptions.SequentialScan))
    {
        for (int block = 0; block < sizeMiB; block++) await stream.WriteAsync(buffer);
        await stream.FlushAsync(); stream.Flush(true);
    }
    var expectedHash = await ArchiveEngine.HashAsync(source);
    result["SourceSha256Before"] = expectedHash;
    result["CoreDllSha256"] = await ArchiveEngine.HashAsync(typeof(ArchiveEngine).Assembly.Location);
    ownedChild = StartChild("--copy", fixture, owner);
    result["KilledPid"] = ownedChild.Id;
    result["KilledProcessStartUtc"] = ownedChild.StartTime.ToUniversalTime();
    var deadline = Stopwatch.StartNew();
    string? observedPartial = null;
    long observedLength = 0;
    while (deadline.Elapsed < TimeSpan.FromSeconds(45) && !ownedChild.HasExited)
    {
        foreach (var path in Directory.GetFiles(archive, ".wfd-*.partial", SearchOption.AllDirectories))
        {
            try
            {
                var length = new FileInfo(path).Length;
                if (length > 0 && length < sourceBytes) { observedPartial = path; observedLength = length; break; }
            }
            catch (IOException) { }
        }
        if (observedPartial is not null) break;
        await Task.Delay(5);
    }
    if (observedPartial is null || ownedChild.HasExited)
    {
        if (ownedChild.HasExited && ownedChild.ExitCode != 0) throw new IOException("Copy child failed before an incomplete copy was observed.");
        throw new MissedWindowException("No incomplete live staging file observed.");
    }
    result["ObservedPartialBytesBeforeKill"] = observedLength;
    result["CopyObservationMilliseconds"] = deadline.ElapsedMilliseconds;
    // Kill only the exact child Process instance created above; no image-name matching.
    try { ownedChild.Kill(entireProcessTree: false); }
    catch (InvalidOperationException) when (ownedChild.HasExited) { throw new MissedWindowException("Copy child exited before termination."); }
    catch (Win32Exception) when (ownedChild.HasExited) { throw new MissedWindowException("Copy child exited before termination."); }
    await ownedChild.WaitForExitAsync();
    result["KilledChildExitCode"] = ownedChild.ExitCode;
    long remainingLength = File.Exists(observedPartial) ? new FileInfo(observedPartial).Length : 0;
    result["PartialBytesAfterKill"] = remainingLength;
    if (remainingLength <= 0 || remainingLength >= sourceBytes) throw new MissedWindowException("Termination did not leave an incomplete staging file; no pass claimed.");
    result["KillWindowHit"] = true;
    ownedChild.Dispose(); ownedChild = null;

    // The fresh process owns the first database open after termination, just as an
    // actual app restart does. It checks the pre-recovery records before changing them.
    // Its memory excludes parent fixture generation.
    ownedChild = StartChild("--recover", fixture, owner);
    result["RecoveryPid"] = ownedChild.Id;
    long peakPrivate = 0, peakWorkingSet = 0, osPeakWorkingSet = 0;
    int samples = 0;
    var recoveryClock = Stopwatch.StartNew();
    while (!ownedChild.HasExited)
    {
        if (recoveryClock.Elapsed > TimeSpan.FromMinutes(3)) throw new TimeoutException("Recovery child exceeded 3 minutes.");
        try
        {
            ownedChild.Refresh();
            peakPrivate = Math.Max(peakPrivate, ownedChild.PrivateMemorySize64);
            peakWorkingSet = Math.Max(peakWorkingSet, ownedChild.WorkingSet64);
            osPeakWorkingSet = Math.Max(osPeakWorkingSet, ownedChild.PeakWorkingSet64);
            samples++;
        }
        catch (InvalidOperationException) when (ownedChild.HasExited) { break; }
        catch (Win32Exception) when (ownedChild.HasExited) { break; }
        await Task.Delay(10);
    }
    await ownedChild.WaitForExitAsync();
    result["RecoveryExitCode"] = ownedChild.ExitCode;
    result["RecoveryDurationMilliseconds"] = recoveryClock.ElapsedMilliseconds;
    result["MemorySamples"] = samples;
    result["PeakPrivateBytesSampled"] = peakPrivate;
    result["PeakWorkingSetBytesSampled"] = peakWorkingSet;
    result["PeakWorkingSetBytesOsReported"] = osPeakWorkingSet;
    if (ownedChild.ExitCode != 0) throw new IOException("Recovery child failed.");
    result["ArchivedRowsBeforeRecovery"] = 0; // Asserted in the recovery child.
    ownedChild.Dispose(); ownedChild = null;
    var afterRecovery = await new ArchiveStore(Path.Combine(fixture, "index.sqlite")).QueryAsync();
    if (afterRecovery.Count != 1 || afterRecovery[0].Status != "Archived") throw new IOException("Recovery did not produce exactly one Archived row.");
    var sourceAfter = await ArchiveEngine.HashAsync(source);
    var archiveHash = await ArchiveEngine.HashAsync(afterRecovery[0].ArchivePath);
    if (sourceAfter != expectedHash || archiveHash != expectedHash) throw new IOException("Source or archive hash mismatch.");
    if (Directory.GetFiles(archive, ".wfd-*.partial", SearchOption.AllDirectories).Length != 0) throw new IOException("Staging files leaked after recovery.");
    result["SourceSha256After"] = sourceAfter; result["ArchiveSha256"] = archiveHash;
    result["ArchivedRowsAfterRecovery"] = afterRecovery.Count;
    result["SourceUnchanged"] = true; result["NoPartialFilesAfterRecovery"] = true;
    result["Outcome"] = "PASS";
}
catch (MissedWindowException ex)
{
    result["Outcome"] = "NOT_HIT"; result["Error"] = ex.Message; Environment.ExitCode = 2;
}
catch (Exception ex)
{
    result["Outcome"] = "FAIL"; result["Error"] = ex.ToString(); Environment.ExitCode = 1;
    if (ex is SqliteException sqlite) { result["SqliteErrorCode"] = sqlite.SqliteErrorCode; result["SqliteExtendedErrorCode"] = sqlite.SqliteExtendedErrorCode; }
}
finally
{
    try
    {
        if (ownedChild is not null)
        {
            if (!ownedChild.HasExited) { ownedChild.Kill(entireProcessTree: false); await ownedChild.WaitForExitAsync(); }
            ownedChild.Dispose();
        }
        SqliteConnection.ClearAllPools();
        if (result.GetValueOrDefault("Outcome") as string == "FAIL")
        {
            // Retain only small synthetic database evidence, never the large sample.
            foreach (var name in new[] { "index.sqlite", "index.sqlite-wal", "index.sqlite-shm" })
            {
                var file = Path.Combine(fixture, name);
                if (File.Exists(file) && new FileInfo(file).Length <= 16 * 1024 * 1024)
                    File.Copy(file, Path.Combine(harnessRoot, "failure-" + name));
            }
        }
        if (!string.Equals(Path.GetDirectoryName(fixture), harnessRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Cleanup escaped the result directory.");
        if (Directory.Exists(fixture))
        {
            ValidateFixture(fixture, owner);
            DeleteOwnedTree(fixture);
        }
    }
    catch (Exception ex) { result["CleanupError"] = ex.ToString(); result["Outcome"] = "FAIL"; Environment.ExitCode = 1; }
    result["FinishedUtc"] = DateTimeOffset.UtcNow;
    result["FixtureRemoved"] = !Directory.Exists(fixture);
    var json = JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true });
    await File.WriteAllTextAsync(Path.Combine(harnessRoot, "result.json"), json);
    Console.WriteLine(json);
}

static Process StartChild(string mode, string root, string owner)
{
    var info = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
    if (Path.GetFileNameWithoutExtension(Environment.ProcessPath!).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) info.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
    info.ArgumentList.Add(mode); info.ArgumentList.Add(root); info.ArgumentList.Add(owner);
    var process = Process.Start(info) ?? throw new IOException("Child process did not start.");
    _ = process.Handle;
    return process;
}

static async Task RunChild(string mode, string root, string owner)
{
    ValidateFixture(root, owner);
    var source = Path.Combine(root, "source", "真实复制 中断样本.bin");
    var archive = Path.Combine(root, "archive");
    var store = new ArchiveStore(Path.Combine(root, "index.sqlite"));
    await store.InitializeAsync();
    await using var engine = new ArchiveEngine(store, archive, [new SourceFolder("stress", Path.Combine(root, "source"), "isolated generated fixture")],
        options: new ArchiveOptions { StableSamples = 1, StabilityInterval = TimeSpan.FromMilliseconds(5), RetryCount = 1, RescanInterval = TimeSpan.FromMinutes(10) });
    if (mode == "--copy")
    {
        await engine.StartAsync();
        var clock = Stopwatch.StartNew();
        while (!(await store.QueryAsync()).Any(row => row.Status == "Archived"))
        {
            if (clock.Elapsed > TimeSpan.FromMinutes(2)) throw new TimeoutException("Initial copy did not complete.");
            await Task.Delay(20);
        }
    }
    else
    {
        if ((await store.QueryAsync()).Any(row => row.Status == "Archived")) throw new IOException("Interrupted copy was falsely marked Archived.");
        await engine.RecoverAsync();
        if (Directory.GetFiles(archive, ".wfd-*.partial", SearchOption.AllDirectories).Length != 0) throw new IOException("Recovery did not clean orphaned staging.");
        if ((await store.QueryAsync()).Any(row => row.Status == "Archived")) throw new IOException("Incomplete bytes became Archived during recovery.");
        var record = await engine.ArchiveFileAsync(source, "stress");
        if (record?.Status != "Archived") throw new IOException("Fresh copy after recovery failed.");
    }
}

static void ValidateFixture(string root, string owner)
{
    if (!Guid.TryParseExact(owner, "N", out _) || Path.GetFileName(root) != "fixture-" + owner)
        throw new IOException("Invalid owned fixture identifier.");
    PathPolicy.RejectLinks(root);
    if (File.ReadAllText(Path.Combine(root, ".fixture-owner")) != owner) throw new IOException("Fixture ownership marker does not match.");
}

static void DeleteOwnedTree(string root)
{
    // Enumerate one level at a time so a linked descendant is never followed.
    PathPolicy.RejectLinks(root);
    foreach (var entry in Directory.GetFileSystemEntries(root))
    {
        var attributes = File.GetAttributes(entry);
        if ((attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Cleanup refused a linked fixture entry.");
        if ((attributes & FileAttributes.Directory) != 0) DeleteOwnedTree(entry);
        else File.Delete(entry);
    }
    Directory.Delete(root);
}

sealed class MissedWindowException(string message) : Exception(message);
