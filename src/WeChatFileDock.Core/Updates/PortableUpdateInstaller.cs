using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace WeChatFileDock.Core.Updates;

public sealed record UpdatePlan(string ManifestPath, string StagedExePath);
public sealed record PortableUpdateFile(string RelativePath, long Length, string Sha256);
public sealed record PortableUpdateApplied(string State, string Version, DateTimeOffset CompletedUtc, int HelperPid, long HelperStartUtcTicks);
public sealed record PortableUpdateManifest
{
    public int FormatVersion { get; init; } = 1;
    public required string TransactionDirectory { get; init; }
    public required string StagingDirectory { get; init; }
    public required string InstallDirectory { get; init; }
    public required string BackupDirectory { get; init; }
    public required string DataDirectory { get; init; }
    public required string CurrentVersion { get; init; }
    public required string TargetVersion { get; init; }
    public required string ReadyGatePath { get; init; }
    public required string HelperReadyPath { get; init; }
    public required string ReadyToken { get; init; }
    public required int ParentPid { get; init; }
    public required long ParentStartUtcTicks { get; init; }
    public required IReadOnlyList<PortableUpdateFile> Files { get; init; }
}

/// <summary>A prepared, explicitly authorized update. This class never downloads, launches or exits an application.</summary>
public sealed class PortableUpdateInstaller
{
    public const long MaximumExpandedBytes = 1024L * 1024 * 1024;
    public const int MaximumEntries = 10_000;
    public const string ApplicationName = "WeChatFileDock.exe";
    private const string ManifestName = "update-plan.json";
    private static readonly string[] RequiredFiles = [ApplicationName, "WeChatFileDock.dll", "WeChatFileDock.pri",
        "WeChatFileDock.runtimeconfig.json", "WeChatFileDock.deps.json", "hostfxr.dll", "hostpolicy.dll", "coreclr.dll",
        "Microsoft.UI.Xaml.dll", "e_sqlite3.dll"];
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly Func<string, Version> _versionReader;
    private readonly Func<PortableUpdateManifest, CancellationToken, Task> _waitForParent;
    private readonly Action<int>? _afterWrite;

    public PortableUpdateInstaller() : this(ReadProductVersion, WaitForParentExitAsync) { }
    // Tests use synthetic files and inject only process/version observations and a commit fault.
    internal PortableUpdateInstaller(Func<string, Version> versionReader,
        Func<PortableUpdateManifest, CancellationToken, Task> waitForParent, Action<int>? afterWrite = null)
        => (_versionReader, _waitForParent, _afterWrite) = (versionReader, waitForParent, afterWrite);

    public static string InstallationLockPath(string installDirectory) => Path.Combine(NormalizeDirectory(installDirectory), ".wfd-update.lock");

    /// <summary>Hold for the entire replacement. Normal startup may acquire and immediately release as a busy check.
    /// The file's existence is not a lock; only the exclusive handle is. Do not delete this coordination file.</summary>
    public static IDisposable AcquireInstallationLock(string installDirectory)
    {
        var path = InstallationLockPath(installDirectory);
        PathPolicy.RejectLinks(path);
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    public static bool IsInstallationLocked(string installDirectory)
    {
        var path = InstallationLockPath(installDirectory);
        PathPolicy.RejectLinks(path);
        try { using var probe = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None); return false; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch (IOException) { return true; }
    }

    public static bool IsHelperReady(UpdatePlan plan)
    {
        var manifest = ReadManifest(plan.ManifestPath);
        try { VerifyGate(manifest.HelperReadyPath, manifest.ReadyToken); return true; }
        catch (IOException) { return false; } // The helper may still be flushing its readiness token.
        catch (InvalidDataException) { return false; }
    }

    public static void ApproveShutdown(UpdatePlan plan)
    {
        var manifest = ReadManifest(plan.ManifestPath);
        using var current = Process.GetCurrentProcess();
        if (manifest.ParentPid != current.Id || manifest.ParentStartUtcTicks != current.StartTime.ToUniversalTime().Ticks)
            throw new InvalidOperationException("只有发起此次更新的进程可以确认退出。");
        VerifyGate(manifest.HelperReadyPath, manifest.ReadyToken);
        PathPolicy.RejectLinks(manifest.ReadyGatePath);
        using var output = new FileStream(manifest.ReadyGatePath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        output.Write(System.Text.Encoding.UTF8.GetBytes(manifest.ReadyToken));
        output.Flush(true);
    }

    public static PortableUpdateApplied ReadAppliedReceipt(string manifestPath)
    {
        var manifest = ReadManifest(manifestPath);
        var path = Path.Combine(manifest.TransactionDirectory, "applied.json");
        PathPolicy.RejectLinks(path);
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length is <= 0 or > 4096) throw new InvalidDataException("更新完成记录无效。");
        var receipt = JsonSerializer.Deserialize<PortableUpdateApplied>(input) ?? throw new InvalidDataException("更新完成记录为空。");
        if (receipt.State != "Applied" || receipt.Version != manifest.TargetVersion) throw new InvalidDataException("更新未成功完成。");
        ValidateParent(receipt.HelperPid, receipt.HelperStartUtcTicks);
        return receipt;
    }

    public static bool IsApplied(string manifestPath)
    {
        try { _ = ReadAppliedReceipt(manifestPath); return true; }
        catch (FileNotFoundException) { return false; }
        catch (InvalidDataException) { return false; }
        catch (JsonException) { return false; }
    }

    public async Task<UpdatePlan> PrepareAsync(string zipPath, string sha256, Version targetVersion,
        string installDirectory, string workDirectory, string dataDirectory, int parentPid, long parentStartUtcTicks,
        CancellationToken cancellationToken = default)
    {
        var install = NormalizeDirectory(installDirectory);
        var work = NormalizeDirectory(workDirectory);
        var data = NormalizeDirectory(dataDirectory);
        ValidateLocations(install, work, data);
        ValidateParent(parentPid, parentStartUtcTicks);
        ValidateHash(sha256);
        if (!Directory.Exists(install)) throw new DirectoryNotFoundException("找不到当前程序目录。");
        using (AcquireInstallationLock(install)) { } // Also proves the destination is writable before extraction.
        var current = _versionReader(Path.Combine(install, ApplicationName));
        if (NormalizeVersion(targetVersion) <= NormalizeVersion(current)) throw new InvalidDataException("更新版本必须高于当前版本。");
        var zip = Path.GetFullPath(zipPath);
        PathPolicy.RejectLinks(zip);
        await using var input = new FileStream(zip, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        if (input.Length <= 0 || input.Length > MaximumExpandedBytes) throw new InvalidDataException("更新压缩包大小不符合要求。");
        var actualHash = Convert.ToHexString(await SHA256.HashDataAsync(input, cancellationToken));
        if (!actualHash.Equals(sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("更新压缩包校验失败。");
        input.Position = 0;
        Directory.CreateDirectory(work);
        PathPolicy.RejectLinks(work);
        var transaction = Path.Combine(work, "update-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(transaction);
        try
        {
            var staging = Path.Combine(transaction, "staged");
            Directory.CreateDirectory(staging);
            var files = await ExtractAsync(input, staging, cancellationToken);
            ValidateRequiredFiles(files);
            if (NormalizeVersion(_versionReader(Path.Combine(staging, ApplicationName))) != NormalizeVersion(targetVersion))
                throw new InvalidDataException("压缩包中的程序版本与发布版本不符。");
            var manifest = new PortableUpdateManifest
            {
                TransactionDirectory = transaction, StagingDirectory = staging, InstallDirectory = install,
                BackupDirectory = Path.Combine(transaction, "backup"), DataDirectory = data,
                CurrentVersion = current.ToString(), TargetVersion = targetVersion.ToString(),
                ReadyGatePath = Path.Combine(transaction, "parent-ready"), HelperReadyPath = Path.Combine(transaction, "helper-ready"),
                ReadyToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), ParentPid = parentPid,
                ParentStartUtcTicks = parentStartUtcTicks, Files = files
            };
            var manifestPath = Path.Combine(transaction, ManifestName);
            await WriteNewJsonAsync(manifestPath, manifest, cancellationToken);
            return new(manifestPath, Path.Combine(staging, ApplicationName));
        }
        catch
        {
            TryRemoveOwnedDirectory(transaction);
            throw;
        }
    }

    public static PortableUpdateManifest ReadManifest(string manifestPath)
    {
        var path = Path.GetFullPath(manifestPath);
        PathPolicy.RejectLinks(path);
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length is <= 0 or > 16 * 1024 * 1024) throw new InvalidDataException("更新计划大小不符合要求。");
        var manifest = JsonSerializer.Deserialize<PortableUpdateManifest>(input) ?? throw new InvalidDataException("更新计划为空。");
        ValidateManifest(path, manifest);
        return manifest;
    }

    public async Task ApplyAsync(string manifestPath, CancellationToken cancellationToken = default)
    {
        var manifest = ReadManifest(manifestPath);
        var appliedPath = Path.Combine(manifest.TransactionDirectory, "applied.json");
        var journalPath = Path.Combine(manifest.TransactionDirectory, "journal.json");
        if (File.Exists(appliedPath) || File.Exists(journalPath) || Directory.Exists(manifest.BackupDirectory))
            throw new InvalidOperationException("该更新计划已运行，请保留恢复文件并重新检查更新。");
        await _waitForParent(manifest, cancellationToken);
        VerifyGate(manifest.ReadyGatePath, manifest.ReadyToken);
        using var installationLock = AcquireInstallationLock(manifest.InstallDirectory);
        ValidateLocations(manifest.InstallDirectory, manifest.TransactionDirectory, manifest.DataDirectory);
        if (NormalizeVersion(_versionReader(Path.Combine(manifest.InstallDirectory, ApplicationName))) != NormalizeVersion(Version.Parse(manifest.CurrentVersion)))
            throw new InvalidDataException("当前程序已改变，请重新检查更新。");
        if (NormalizeVersion(_versionReader(Path.Combine(manifest.StagingDirectory, ApplicationName))) != NormalizeVersion(Version.Parse(manifest.TargetVersion)))
            throw new InvalidDataException("待更新程序的版本已改变。");
        await VerifyStagedFilesAsync(manifest, cancellationToken);

        var opened = new List<TargetFile>();
        var createdDirectories = new List<string>();
        bool writesStarted = false;
        try
        {
            Directory.CreateDirectory(manifest.BackupDirectory);
            // Obtain every destination handle before changing existing bytes. Another running
            // copy (including a different profile) causes this preflight to fail unchanged.
            foreach (var file in manifest.Files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var destination = ChildPath(manifest.InstallDirectory, file.RelativePath);
                PathPolicy.RejectLinks(destination);
                CreateParents(destination, manifest.InstallDirectory, createdDirectories);
                if (Directory.Exists(destination)) throw new IOException("更新文件位置已被目录占用。");
                bool existed = File.Exists(destination);
                var stream = new FileStream(destination, existed ? FileMode.Open : FileMode.CreateNew,
                    FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.Asynchronous);
                opened.Add(new TargetFile(file, destination, stream, existed,
                    existed ? File.GetLastWriteTimeUtc(destination) : default));
            }
            foreach (var target in opened.Where(target => target.Existed))
            {
                var backup = ChildPath(manifest.BackupDirectory, target.File.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                await using var output = new FileStream(backup, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
                await target.Stream.CopyToAsync(output, cancellationToken);
                await output.FlushAsync(cancellationToken);
                output.Flush(true);
                target.Stream.Position = 0;
            }
            await WriteNewJsonAsync(journalPath, opened.Select(target => new { target.File.RelativePath, target.Existed }).ToArray(), cancellationToken);
            writesStarted = true;
            int count = 0;
            foreach (var target in opened)
            {
                cancellationToken.ThrowIfCancellationRequested();
                target.Modified = true;
                await using var source = OpenStaged(manifest, target.File);
                await CopyVerifiedAsync(source, target.Stream, target.File, cancellationToken);
                target.Stream.SetLength(target.File.Length);
                target.Stream.Flush(true);
                _afterWrite?.Invoke(++count);
            }
            using var helper = Process.GetCurrentProcess();
            var pendingReceipt = Path.Combine(manifest.TransactionDirectory, "applied.pending");
            await WriteNewJsonAsync(pendingReceipt, new PortableUpdateApplied("Applied", manifest.TargetVersion, DateTimeOffset.UtcNow,
                helper.Id, helper.StartTime.ToUniversalTime().Ticks), cancellationToken);
            File.Move(pendingReceipt, appliedPath); // Publish only a fully flushed success receipt.
        }
        catch (Exception error)
        {
            var recoveryErrors = new List<Exception>();
            if (writesStarted)
            {
                foreach (var target in opened.Where(target => target.Existed && target.Modified).Reverse())
                {
                    try
                    {
                        var backup = ChildPath(manifest.BackupDirectory, target.File.RelativePath);
                        PathPolicy.RejectLinks(backup);
                        await using var saved = new FileStream(backup, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
                        target.Stream.Position = 0;
                        await saved.CopyToAsync(target.Stream, CancellationToken.None);
                        target.Stream.SetLength(saved.Length);
                        target.Stream.Flush(true);
                    }
                    catch (Exception recoveryError) { recoveryErrors.Add(recoveryError); }
                }
            }
            foreach (var target in opened)
            {
                try
                {
                    target.Stream.Dispose();
                    PathPolicy.RejectLinks(target.Path);
                    if (!target.Existed) File.Delete(target.Path);
                    else if (target.Modified) File.SetLastWriteTimeUtc(target.Path, target.LastWriteUtc);
                }
                catch (Exception recoveryError) { recoveryErrors.Add(recoveryError); }
            }
            foreach (var directory in createdDirectories.AsEnumerable().Reverse())
            {
                try { PathPolicy.RejectLinks(directory); if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory); }
                catch (Exception recoveryError) { recoveryErrors.Add(recoveryError); }
            }
            if (recoveryErrors.Count > 0)
                throw new AggregateException("更新失败且部分文件未能恢复，请保留更新目录中的备份和日志。", new[] { error }.Concat(recoveryErrors));
            throw;
        }
        finally { foreach (var target in opened) target.Stream.Dispose(); }
    }

    private static async Task WaitForParentExitAsync(PortableUpdateManifest manifest, CancellationToken cancellationToken)
    {
        using var parent = Process.GetProcessById(manifest.ParentPid);
        if (parent.StartTime.ToUniversalTime().Ticks != manifest.ParentStartUtcTicks)
            throw new InvalidOperationException("更新发起进程的身份不符。");
        // Pin the original process handle before telling the parent it may exit.
        _ = parent.Handle;
        await File.WriteAllTextAsync(manifest.HelperReadyPath, manifest.ReadyToken, cancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        await parent.WaitForExitAsync(timeout.Token);
        if (parent.ExitCode != 0) throw new InvalidOperationException("原程序未能正常保存并退出，已取消更新。");
    }

    private static void VerifyGate(string path, string token)
    {
        PathPolicy.RejectLinks(path);
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length != 64) throw new InvalidDataException("更新尚未获得关闭程序后的确认。");
        using var reader = new StreamReader(input);
        if (!reader.ReadToEnd().Equals(token, StringComparison.Ordinal)) throw new InvalidDataException("更新确认不匹配。");
    }

    private static async Task<IReadOnlyList<PortableUpdateFile>> ExtractAsync(Stream input, string staging, CancellationToken cancellationToken)
    {
        using var archive = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
        if (archive.Entries.Count is 0 or > MaximumEntries) throw new InvalidDataException("更新压缩包文件数量不符合要求。");
        var names = new Dictionary<string, (string Spelling, bool Directory)>(StringComparer.OrdinalIgnoreCase);
        var explicitNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entries = new List<(ZipArchiveEntry Entry, string Path, bool Directory)>();
        long total = 0;
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var mode = (entry.ExternalAttributes >> 16) & 0xF000;
            if (mode is not (0 or 0x4000 or 0x8000) || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("更新压缩包不能包含链接或特殊文件。");
            bool directory = entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\') || mode == 0x4000 ||
                (entry.ExternalAttributes & (int)FileAttributes.Directory) != 0;
            string relative = ValidateRelativePath(directory ? entry.FullName.TrimEnd('/', '\\') : entry.FullName);
            if (!explicitNames.Add(relative)) throw new InvalidDataException("更新压缩包存在重复路径。");
            RegisterPath(names, relative, directory);
            if (entry.Length < 0 || (directory && entry.Length != 0) || entry.Length > MaximumExpandedBytes - total)
                throw new InvalidDataException("更新压缩包解压大小超出限制。");
            total += entry.Length;
            entries.Add((entry, relative, directory));
        }
        var files = new List<PortableUpdateFile>();
        foreach (var entry in entries)
        {
            var destination = ChildPath(staging, entry.Path);
            PathPolicy.RejectLinks(destination);
            if (entry.Directory) { Directory.CreateDirectory(destination); continue; }
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
            await using var source = entry.Entry.Open();
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = new byte[81920];
            long copied = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
            {
                if (read > entry.Entry.Length - copied) throw new InvalidDataException("更新压缩包的实际文件大小不符。");
                copied += read;
                hash.AppendData(buffer, 0, read);
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            }
            if (copied != entry.Entry.Length) throw new InvalidDataException("更新压缩包中的文件不完整。");
            files.Add(new(entry.Path, copied, Convert.ToHexString(hash.GetHashAndReset())));
        }
        return files.OrderBy(file => file.RelativePath, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static void RegisterPath(Dictionary<string, (string Spelling, bool Directory)> names, string path, bool directory)
    {
        var parts = path.Split('/');
        for (int i = 0; i < parts.Length; i++)
        {
            var prefix = string.Join('/', parts.Take(i + 1));
            bool isDirectory = i < parts.Length - 1 || directory;
            if (names.TryGetValue(prefix, out var previous))
            {
                if (previous.Spelling != prefix || previous.Directory != isDirectory)
                    throw new InvalidDataException("更新压缩包存在文件、目录或大小写路径冲突。");
            }
            else names.Add(prefix, (prefix, isDirectory));
        }
    }

    private static string ValidateRelativePath(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 512) throw new InvalidDataException("更新文件路径无效。");
        string path = value.Replace('\\', '/');
        var parts = path.Split('/');
        foreach (var part in parts)
        {
            if (part.Length == 0 || part is "." or ".." || part.EndsWith(' ') || part.EndsWith('.') ||
                part.Any(c => c < 32 || c is '<' or '>' or ':' or '"' or '|' or '?' or '*') || IsReserved(part))
                throw new InvalidDataException("更新压缩包包含不允许覆盖的路径。");
            var stem = part.Split('.')[0].ToUpperInvariant();
            if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
                (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && stem[3] is >= '1' and <= '9' or '¹' or '²' or '³'))
                throw new InvalidDataException("更新压缩包包含设备路径。");
        }
        return path;
    }

    private static bool IsReserved(string part) => part.Equals("Logs", StringComparison.OrdinalIgnoreCase) ||
        part.Equals("Archive", StringComparison.OrdinalIgnoreCase) || part.Equals("Updates", StringComparison.OrdinalIgnoreCase) ||
        part.StartsWith("settings.json", StringComparison.OrdinalIgnoreCase) || part.StartsWith("index.sqlite", StringComparison.OrdinalIgnoreCase) ||
        part.StartsWith(".git", StringComparison.OrdinalIgnoreCase) || part.StartsWith(".env", StringComparison.OrdinalIgnoreCase) ||
        part.Equals(".codex", StringComparison.OrdinalIgnoreCase) || part.Equals(".agents", StringComparison.OrdinalIgnoreCase) ||
        part.Equals(".aws", StringComparison.OrdinalIgnoreCase) || part.Equals(".ssh", StringComparison.OrdinalIgnoreCase) ||
        part.Equals(".azure", StringComparison.OrdinalIgnoreCase) || part.StartsWith(".wfd-update", StringComparison.OrdinalIgnoreCase);

    private static string ChildPath(string root, string relative)
    {
        var validated = ValidateRelativePath(relative);
        var path = Path.GetFullPath(Path.Combine(root, validated.Replace('/', Path.DirectorySeparatorChar)));
        if (!PathPolicy.IsWithin(path, root) || path.Equals(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("更新文件越过允许目录。");
        return path;
    }

    private static string NormalizeDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) throw new InvalidDataException("更新目录必须是完整路径。");
        var normalized = PathPolicy.Normalize(path);
        if (normalized.Equals(PathPolicy.Normalize(Path.GetPathRoot(normalized)!), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("不能将磁盘根目录用于更新。");
        PathPolicy.RejectLinks(normalized);
        return normalized;
    }

    private static void ValidateLocations(string install, string work, string data)
    {
        install = NormalizeDirectory(install); work = NormalizeDirectory(work); data = NormalizeDirectory(data);
        if (Overlaps(install, work) || Overlaps(install, data) || PathPolicy.IsWithin(data, work))
            throw new InvalidDataException("更新目录不能包含程序或用户数据，程序目录也不能包含用户数据。");
    }
    private static bool Overlaps(string first, string second) => PathPolicy.IsWithin(first, second) || PathPolicy.IsWithin(second, first);
    private static void ValidateParent(int pid, long ticks)
    {
        if (pid <= 0 || ticks <= DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks) throw new InvalidDataException("更新发起进程信息无效。");
    }
    private static void ValidateHash(string hash)
    {
        if (hash is null || hash.Length != 64 || !hash.All(Uri.IsHexDigit)) throw new InvalidDataException("SHA256 校验值无效。");
    }
    private static Version NormalizeVersion(Version version) => new(version.Major, version.Minor, Math.Max(0, version.Build), Math.Max(0, version.Revision));
    private static Version ReadProductVersion(string path)
    {
        PathPolicy.RejectLinks(path);
        if (!File.Exists(path)) throw new FileNotFoundException("缺少程序文件。", path);
        var value = FileVersionInfo.GetVersionInfo(path).ProductVersion?.Split('+')[0];
        return Version.TryParse(value, out var version) ? version : throw new InvalidDataException("无法验证程序产品版本。");
    }
    private static void ValidateRequiredFiles(IReadOnlyList<PortableUpdateFile> files)
    {
        foreach (var required in RequiredFiles)
            if (!files.Any(file => file.RelativePath.Equals(required, StringComparison.OrdinalIgnoreCase) && file.Length > 0))
                throw new InvalidDataException("更新压缩包缺少必需文件：" + required);
    }
    private static void ValidateManifest(string manifestPath, PortableUpdateManifest manifest)
    {
        if (manifest.FormatVersion != 1 || manifest.Files is null || manifest.Files.Count is 0 or > MaximumEntries)
            throw new InvalidDataException("更新计划格式无效。");
        var transaction = NormalizeDirectory(manifest.TransactionDirectory);
        var name = Path.GetFileName(transaction);
        if (!name.StartsWith("update-", StringComparison.Ordinal) || !Guid.TryParseExact(name[7..], "N", out _) ||
            !manifestPath.Equals(Path.Combine(transaction, ManifestName), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(manifest.StagingDirectory, Path.Combine(transaction, "staged"), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(manifest.BackupDirectory, Path.Combine(transaction, "backup"), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(manifest.ReadyGatePath, Path.Combine(transaction, "parent-ready"), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(manifest.HelperReadyPath, Path.Combine(transaction, "helper-ready"), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("更新计划的目录关系无效。");
        ValidateLocations(manifest.InstallDirectory, transaction, manifest.DataDirectory);
        PathPolicy.RejectLinks(manifest.StagingDirectory);
        PathPolicy.RejectLinks(manifest.BackupDirectory);
        PathPolicy.RejectLinks(manifest.HelperReadyPath);
        PathPolicy.RejectLinks(manifest.ReadyGatePath);
        ValidateParent(manifest.ParentPid, manifest.ParentStartUtcTicks);
        ValidateHash(manifest.ReadyToken);
        if (!Version.TryParse(manifest.CurrentVersion, out var current) || !Version.TryParse(manifest.TargetVersion, out var target) ||
            NormalizeVersion(target) <= NormalizeVersion(current)) throw new InvalidDataException("更新计划的版本无效。");
        var names = new Dictionary<string, (string Spelling, bool Directory)>(StringComparer.OrdinalIgnoreCase);
        var duplicates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long length = 0;
        foreach (var file in manifest.Files)
        {
            if (file is null) throw new InvalidDataException("更新文件清单无效。");
            var relative = ValidateRelativePath(file.RelativePath);
            if (relative != file.RelativePath || !duplicates.Add(relative)) throw new InvalidDataException("更新文件清单路径重复。");
            RegisterPath(names, relative, false);
            ValidateHash(file.Sha256);
            if (file.Length < 0 || file.Length > MaximumExpandedBytes - length) throw new InvalidDataException("更新文件清单大小无效。");
            length += file.Length;
        }
        ValidateRequiredFiles(manifest.Files);
    }

    private static FileStream OpenStaged(PortableUpdateManifest manifest, PortableUpdateFile file)
    {
        var path = ChildPath(manifest.StagingDirectory, file.RelativePath);
        PathPolicy.RejectLinks(path);
        var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        if (input.Length != file.Length) { input.Dispose(); throw new InvalidDataException("待更新文件大小已改变。"); }
        return input;
    }
    private static async Task VerifyStagedFilesAsync(PortableUpdateManifest manifest, CancellationToken cancellationToken)
    {
        foreach (var file in manifest.Files)
        {
            await using var source = OpenStaged(manifest, file);
            if (!Convert.ToHexString(await SHA256.HashDataAsync(source, cancellationToken)).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("待更新文件校验失败。");
        }
    }
    private static async Task CopyVerifiedAsync(Stream source, Stream destination, PortableUpdateFile file, CancellationToken cancellationToken)
    {
        destination.Position = 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long copied = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (read > file.Length - copied) throw new InvalidDataException("待更新文件大小已改变。");
            hash.AppendData(buffer, 0, read); copied += read;
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
        if (copied != file.Length || !Convert.ToHexString(hash.GetHashAndReset()).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("更新过程中源文件发生了变化。");
    }
    private static async Task WriteNewJsonAsync<T>(string path, T value, CancellationToken cancellationToken)
    {
        PathPolicy.RejectLinks(path);
        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
        await JsonSerializer.SerializeAsync(output, value, Json, cancellationToken);
        await output.FlushAsync(cancellationToken);
        output.Flush(true);
    }
    private static void CreateParents(string path, string root, List<string> created)
    {
        var missing = new Stack<string>();
        var parent = Path.GetDirectoryName(path)!;
        while (!parent.Equals(root, StringComparison.OrdinalIgnoreCase) && !Directory.Exists(parent))
        {
            missing.Push(parent); parent = Path.GetDirectoryName(parent)!;
        }
        while (missing.TryPop(out var directory))
        {
            PathPolicy.RejectLinks(directory); Directory.CreateDirectory(directory); created.Add(directory);
        }
    }
    private static void TryRemoveOwnedDirectory(string directory)
    {
        try
        {
            PathPolicy.RejectLinks(directory);
            var pending = new Stack<string>(); pending.Push(directory);
            while (pending.TryPop(out var current))
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(current))
                {
                    if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0) return;
                    if (Directory.Exists(entry)) pending.Push(entry);
                }
            }
            Directory.Delete(directory, recursive: true);
        }
        catch { /* Leave recovery material when cleanup cannot safely finish. */ }
    }
    private sealed class TargetFile(PortableUpdateFile file, string path, FileStream stream, bool existed, DateTime lastWriteUtc)
    {
        public PortableUpdateFile File { get; } = file;
        public string Path { get; } = path;
        public FileStream Stream { get; } = stream;
        public bool Existed { get; } = existed;
        public DateTime LastWriteUtc { get; } = lastWriteUtc;
        public bool Modified { get; set; }
    }
}
