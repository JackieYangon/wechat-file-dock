using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using WeChatFileDock.Core.Updates;

internal static class PortableUpdateRegression
{
    private static readonly string[] Required = ["WeChatFileDock.exe", "WeChatFileDock.dll", "WeChatFileDock.pri",
        "WeChatFileDock.runtimeconfig.json", "WeChatFileDock.deps.json", "hostfxr.dll", "hostpolicy.dll", "coreclr.dll",
        "Microsoft.UI.Xaml.dll", "e_sqlite3.dll"];

    public static async Task InstallsCompletePackagePreservingData()
    {
        using var fixture = new UpdateFixture();
        var plan = await fixture.Prepare();
        var manifest = PortableUpdateInstaller.ReadManifest(plan.ManifestPath);
        Require(!File.Exists(manifest.ReadyGatePath), "Preparation authorized replacement without confirmation.");
        Require(!PortableUpdateInstaller.IsHelperReady(plan), "A helper was reported ready before it started.");
        await File.WriteAllTextAsync(manifest.HelperReadyPath, manifest.ReadyToken);
        Require(PortableUpdateInstaller.IsHelperReady(plan), "Valid helper readiness was ignored.");
        PortableUpdateInstaller.ApproveShutdown(plan);
        await fixture.Installer().ApplyAsync(plan.ManifestPath);
        foreach (var file in fixture.Package)
            Require(File.ReadAllText(Path.Combine(fixture.Install, file.Key.Replace('/', Path.DirectorySeparatorChar))) == file.Value,
                "A package file was not replaced: " + file.Key);
        fixture.AssertUserFiles();
        var receipt = PortableUpdateInstaller.ReadAppliedReceipt(plan.ManifestPath);
        Require(receipt.State == "Applied" && receipt.Version == "0.2.0" && receipt.HelperPid == Environment.ProcessId,
            "Successful update did not publish its helper identity and target version.");
        Require(File.ReadAllText(Path.Combine(manifest.BackupDirectory, "WeChatFileDock.exe")) == "old:WeChatFileDock.exe",
            "Original program backup was not retained.");
        await Throws(() => fixture.Installer().ApplyAsync(plan.ManifestPath), "A completed transaction ran twice.");
    }

    public static async Task RequiresConfirmationAndUntamperedPayload()
    {
        using var fixture = new UpdateFixture();
        var plan = await fixture.Prepare();
        var manifest = PortableUpdateInstaller.ReadManifest(plan.ManifestPath);
        await Throws(() => fixture.Installer().ApplyAsync(plan.ManifestPath), "An update without a parent ready gate was applied.");
        fixture.AssertOriginal();
        await File.WriteAllTextAsync(manifest.ReadyGatePath, new string('0', 64));
        await Throws(() => fixture.Installer().ApplyAsync(plan.ManifestPath), "A mismatched confirmation token was accepted.");
        fixture.AssertOriginal();
        await File.WriteAllTextAsync(manifest.ReadyGatePath, manifest.ReadyToken);
        await File.WriteAllTextAsync(Path.Combine(manifest.StagingDirectory, "coreclr.dll"), "changed-after-verification");
        await Throws(() => fixture.Installer().ApplyAsync(plan.ManifestPath), "A modified staged runtime was accepted.");
        fixture.AssertOriginal();
        Require(!PortableUpdateInstaller.IsApplied(plan.ManifestPath), "A rejected update was marked applied.");
    }

    public static async Task RollsBackEveryModifiedFile()
    {
        using var fixture = new UpdateFixture();
        var plan = await fixture.Prepare();
        await fixture.Authorize(plan);
        int writes = 0;
        await Throws(() => fixture.Installer(count => { writes = count; if (count == 4) throw new IOException("Owned commit fault"); })
            .ApplyAsync(plan.ManifestPath), "The injected partial-copy failure was ignored.");
        Require(writes == 4, "The regression did not reach a partially committed package.");
        fixture.AssertOriginal();
        fixture.AssertUserFiles();
        Require(!File.Exists(Path.Combine(fixture.Install, "aaa-new-file.txt")), "Rollback left a newly created package file.");
        Require(!Directory.Exists(Path.Combine(fixture.Install, "new-content")), "Rollback left its newly created directory.");
        Require(!PortableUpdateInstaller.IsApplied(plan.ManifestPath), "A rolled-back update was marked applied.");
        var manifest = PortableUpdateInstaller.ReadManifest(plan.ManifestPath);
        Require(File.Exists(Path.Combine(manifest.TransactionDirectory, "journal.json")) && Directory.Exists(manifest.BackupDirectory),
            "Rollback deleted its recovery material.");
    }

    public static async Task LockedRuntimeLeavesOriginalPackageIntact()
    {
        using var fixture = new UpdateFixture();
        var plan = await fixture.Prepare();
        await fixture.Authorize(plan);
        using (var locked = new FileStream(Path.Combine(fixture.Install, "WeChatFileDock.dll"), FileMode.Open, FileAccess.Read, FileShare.Read))
            await Throws(() => fixture.Installer().ApplyAsync(plan.ManifestPath), "A runtime already loaded by another instance was overwritten.");
        fixture.AssertOriginal();
        fixture.AssertUserFiles();
        Require(!File.Exists(Path.Combine(fixture.Install, "aaa-new-file.txt")), "Failed destination preflight left a placeholder file.");
        Require(!Directory.Exists(Path.Combine(fixture.Install, "new-content")), "Failed destination preflight left a placeholder directory.");
    }

    public static async Task RejectsDangerousZipPaths()
    {
        using var fixture = new UpdateFixture();
        foreach (var bad in new[] { "../escape.txt", "nested/../../escape.txt", "C:/escape.txt", "/escape.txt", "\\\\server\\share\\escape",
            "nested/file.txt:stream", "nested/./file.txt", "nested/trailing. ", "NUL.txt", "COM1.bin", "settings.json", "index.sqlite-wal",
            "Logs/stolen.txt", "Archive/stolen.txt", "Updates/stolen.txt", ".git/config", ".codex/auth.json", ".aws/credentials" })
        {
            var zip = fixture.Zip(new Dictionary<string, string> { [bad] = "untrusted" });
            await Throws(() => fixture.Prepare(zip), "Unsafe archive path was accepted: " + bad);
        }
        var duplicate = fixture.Zip([new("docs/a.txt", "a"), new("DOCS/a.txt", "b")]);
        await Throws(() => fixture.Prepare(duplicate), "Case-insensitive duplicate entries were accepted.");
        var conflict = fixture.Zip([new("docs", "file"), new("docs/a.txt", "nested")]);
        await Throws(() => fixture.Prepare(conflict), "A file/directory prefix collision was accepted.");
        var linked = fixture.Zip([new("link", "outside")], entry => entry.ExternalAttributes = unchecked((int)0xA1FF0000));
        await Throws(() => fixture.Prepare(linked), "A ZIP symbolic link was accepted.");
        var reparse = fixture.Zip([new("link", "outside")], entry => entry.ExternalAttributes = (int)FileAttributes.ReparsePoint);
        await Throws(() => fixture.Prepare(reparse), "A ZIP reparse entry was accepted.");
        Require(!File.Exists(Path.Combine(fixture.Root, "escape.txt")), "ZIP extraction escaped its staging directory.");
        fixture.AssertOriginal();
    }

    public static async Task RejectsInvalidPackagesAndLocations()
    {
        using var fixture = new UpdateFixture();
        var zip = fixture.Zip(fixture.Package);
        using var current = Process.GetCurrentProcess();
        await Throws(() => fixture.Installer().PrepareAsync(zip, new string('0', 64), new Version(0, 2, 0), fixture.Install,
            fixture.Work, fixture.Profile, current.Id, current.StartTime.ToUniversalTime().Ticks), "A bad ZIP digest was accepted.");
        await Throws(() => fixture.Prepare(zip, new Version(0, 1, 0)), "An equal version was accepted.");
        await Throws(() => fixture.Prepare(zip, new Version(0, 0, 9)), "A downgrade was accepted.");
        await Throws(() => fixture.Prepare(zip, new Version(0, 3, 0)), "An unexpected program product version was accepted.");
        var incomplete = fixture.Package.Where(file => file.Key != "WeChatFileDock.pri");
        await Throws(() => fixture.Prepare(fixture.Zip(incomplete)), "A package without its XAML PRI was accepted.");
        string digest = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(zip)));
        await Throws(() => fixture.Installer().PrepareAsync(zip, digest, new Version(0, 2, 0), fixture.Install,
            Path.Combine(fixture.Install, "work"), fixture.Profile, current.Id, current.StartTime.ToUniversalTime().Ticks),
            "A staging directory inside the installation was accepted.");
        await Throws(() => fixture.Installer().PrepareAsync(zip, digest, new Version(0, 2, 0), fixture.Install,
            fixture.Work, Path.Combine(fixture.Install, "user-data"), current.Id, current.StartTime.ToUniversalTime().Ticks),
            "An installation containing profile data was accepted.");
        fixture.AssertOriginal();
    }

    public static async Task BoundsZipExpansionAndFileCount()
    {
        using var fixture = new UpdateFixture();
        var zip = fixture.Zip([new("oversized.bin", "small")]);
        var bytes = File.ReadAllBytes(zip);
        bool patched = false;
        for (int offset = 0; offset < bytes.Length - 46; offset++)
        {
            if (BitConverter.ToUInt32(bytes, offset) != 0x02014b50) continue;
            BitConverter.GetBytes((uint)PortableUpdateInstaller.MaximumExpandedBytes + 1).CopyTo(bytes, offset + 24);
            patched = true; break;
        }
        Require(patched, "Could not prepare a synthetic oversized ZIP header.");
        File.WriteAllBytes(zip, bytes);
        await Throws(() => fixture.Prepare(zip), "A ZIP declaring more than 1 GiB expanded data was accepted.");
        var many = fixture.Zip(Enumerable.Range(0, PortableUpdateInstaller.MaximumEntries + 1)
            .Select(index => new KeyValuePair<string, string>("entry-" + index + ".txt", "")));
        await Throws(() => fixture.Prepare(many), "A ZIP with too many entries was accepted.");
        fixture.AssertOriginal();
    }

    public static Task InstallationLockDoesNotMutateOnProbe()
    {
        using var fixture = new UpdateFixture();
        string path = PortableUpdateInstaller.InstallationLockPath(fixture.Install);
        Require(!PortableUpdateInstaller.IsInstallationLocked(fixture.Install) && !File.Exists(path), "Normal startup created an update lock file.");
        using (PortableUpdateInstaller.AcquireInstallationLock(fixture.Install))
        {
            Require(PortableUpdateInstaller.IsInstallationLocked(fixture.Install), "A held update lock was invisible to normal startup.");
            bool refused = false;
            try { using var second = PortableUpdateInstaller.AcquireInstallationLock(fixture.Install); }
            catch (IOException) { refused = true; }
            Require(refused, "Two helpers obtained the same installation lock.");
        }
        Require(!PortableUpdateInstaller.IsInstallationLocked(fixture.Install), "A stale lock filename blocked later startup.");
        return Task.CompletedTask;
    }

    private static async Task Throws(Func<Task> action, string message)
    {
        try { await action(); }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException) { return; }
        throw new Exception(message);
    }
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

    private sealed class UpdateFixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "wfd-portable-update-" + Guid.NewGuid().ToString("N"));
        public string Install => Path.Combine(Root, "installed app 中文");
        public string Work => Path.Combine(Root, "work");
        public string Profile => Path.Combine(Root, "profile");
        public Dictionary<string, string> Package { get; } = Required.ToDictionary(name => name, name => "new:" + name);
        private readonly Dictionary<string, string> _original = Required.ToDictionary(name => name, name => "old:" + name);
        public UpdateFixture()
        {
            Directory.CreateDirectory(Install); Directory.CreateDirectory(Work); Directory.CreateDirectory(Profile);
            foreach (var original in _original) File.WriteAllText(Path.Combine(Install, original.Key), original.Value);
            Package.Add("aaa-new-file.txt", "new-owned-file");
            Package.Add("new-content/nested.txt", "new-owned-directory");
            File.WriteAllText(Path.Combine(Install, "user-note.txt"), "user-owned-note");
            File.WriteAllText(Path.Combine(Install, "settings.json"), "user-owned-settings");
            Directory.CreateDirectory(Path.Combine(Install, "Archive"));
            File.WriteAllText(Path.Combine(Install, "Archive", "kept.pdf"), "user-owned-archive");
            File.WriteAllText(Path.Combine(Profile, "index.sqlite"), "user-owned-database");
        }
        public PortableUpdateInstaller Installer(Action<int>? afterWrite = null) => new(path =>
            Path.GetDirectoryName(path)!.Equals(Install, StringComparison.OrdinalIgnoreCase) ? new Version(0, 1, 0) : new Version(0, 2, 0),
            (_, _) => Task.CompletedTask, afterWrite);
        public async Task<UpdatePlan> Prepare(string? zip = null, Version? target = null)
        {
            zip ??= Zip(Package);
            using var current = Process.GetCurrentProcess();
            return await Installer().PrepareAsync(zip, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(zip))), target ?? new Version(0, 2, 0),
                Install, Work, Profile, current.Id, current.StartTime.ToUniversalTime().Ticks);
        }
        public Task Authorize(UpdatePlan plan)
        {
            var manifest = PortableUpdateInstaller.ReadManifest(plan.ManifestPath);
            return File.WriteAllTextAsync(manifest.ReadyGatePath, manifest.ReadyToken);
        }
        public string Zip(IEnumerable<KeyValuePair<string, string>> files, Action<ZipArchiveEntry>? configure = null)
        {
            string path = Path.Combine(Work, "package-" + Guid.NewGuid().ToString("N") + ".zip");
            using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
            using var archive = new ZipArchive(output, ZipArchiveMode.Create);
            foreach (var file in files)
            {
                var entry = archive.CreateEntry(file.Key, CompressionLevel.Fastest);
                configure?.Invoke(entry);
                using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
                writer.Write(file.Value);
            }
            return path;
        }
        public void AssertOriginal()
        {
            foreach (var file in _original) Require(File.ReadAllText(Path.Combine(Install, file.Key)) == file.Value,
                "An unsuccessful update changed an installed file: " + file.Key);
        }
        public void AssertUserFiles()
        {
            Require(File.ReadAllText(Path.Combine(Install, "user-note.txt")) == "user-owned-note", "An unknown user file changed.");
            Require(File.ReadAllText(Path.Combine(Install, "settings.json")) == "user-owned-settings", "User settings changed.");
            Require(File.ReadAllText(Path.Combine(Install, "Archive", "kept.pdf")) == "user-owned-archive", "An archived attachment changed.");
            Require(File.ReadAllText(Path.Combine(Profile, "index.sqlite")) == "user-owned-database", "The profile database changed.");
        }
        public void Dispose()
        {
            if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
        }
    }
}
