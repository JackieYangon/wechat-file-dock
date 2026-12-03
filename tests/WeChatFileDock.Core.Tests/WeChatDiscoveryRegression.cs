using System.Diagnostics;
using System.Text;
using WeChatFileDock.Core;

internal static class WeChatDiscoveryRegression
{
    private const string HintName = "98ae43cd6a1870deb10154bfed5f9eb6.ini";

    public static async Task ConfiguredLocationWins()
    {
        using var fixture = new OwnedFixture();
        fixture.Modern(Path.Combine(fixture.Documents, "xwechat_files", "stale-account"));
        fixture.Modern(Path.Combine(fixture.Profile, "xwechat_files", "older-account"));
        var custom = Path.Combine(fixture.Root, "Custom 中文 保存位置");
        var expected = fixture.Modern(Path.Combine(custom, "xwechat_files", "current-account"));
        await File.WriteAllTextAsync(fixture.Hint, custom, new UTF8Encoding(false));
        await File.WriteAllTextAsync(Path.Combine(fixture.Configuration, "other.ini"), "non-path setting");
        var found = await fixture.Discovery.DiscoverAsync();
        RequirePaths(found, expected);
        Require(found.All(source => source.Enabled && source.Id == SourceIdentity.FromPath(source.Path) &&
            source.Evidence.Contains("微信保存位置") && source.Evidence.Contains("子目录")),
            "Configured sources were not automatically enabled with stable identities and recursive descriptions.");
    }

    public static async Task HintFormatsAndFallback()
    {
        using var fixture = new OwnedFixture();
        var defaults = fixture.Modern(Path.Combine(fixture.Documents, "xwechat_files", "default-account"));
        var customRoot = Path.Combine(fixture.Root, "Custom 中文", "xwechat_files");
        var expected = fixture.Modern(Path.Combine(customRoot, "custom-account"));
        foreach (var encoding in new Encoding[] { new UTF8Encoding(false, true), new UTF8Encoding(true, true),
            new UnicodeEncoding(false, true, true), new UnicodeEncoding(true, true, true) })
        {
            var bytes = encoding.GetPreamble().Concat(encoding.GetBytes(customRoot + "\r\n")).ToArray();
            await File.WriteAllBytesAsync(fixture.Hint, bytes);
            RequirePaths(await fixture.Discovery.DiscoverAsync(), expected);
        }
        var invalid = new[]
        {
            Encoding.UTF8.GetBytes("relative-path"), Encoding.UTF8.GetBytes(customRoot + "\nsecond-path"),
            new byte[] { 0xC3, 0x28 }, Encoding.UTF8.GetBytes(new string('X', 4097)),
            Encoding.UTF8.GetBytes(Path.Combine(fixture.Root, "missing-storage")),
            Encoding.UTF8.GetBytes(fixture.Root), // Exists, but only contains deeply nested unrelated accounts.
            new UTF32Encoding(false, true, true).GetPreamble().Concat(new UTF32Encoding(false, true, true).GetBytes(customRoot)).ToArray()
        };
        foreach (var bytes in invalid)
        {
            await File.WriteAllBytesAsync(fixture.Hint, bytes);
            RequirePaths(await fixture.Discovery.DiscoverAsync(), defaults);
        }
        await File.WriteAllTextAsync(fixture.Hint, customRoot);
        if (OperatingSystem.IsWindows())
        {
            using var blocked = new FileStream(fixture.Hint, FileMode.Open, FileAccess.Read, FileShare.None);
            RequirePaths(await fixture.Discovery.DiscoverAsync(), defaults);
        }
        File.Delete(fixture.Hint);
        RequirePaths(await fixture.Discovery.DiscoverAsync(), defaults);
    }

    public static async Task ExplicitScopesRemainBounded()
    {
        using var fixture = new OwnedFixture();
        var parent = Path.Combine(fixture.Root, "Selected parent");
        var storage = Path.Combine(parent, "xwechat_files");
        var account = Path.Combine(storage, "chosen-account");
        var expected = fixture.Modern(account);
        Directory.CreateDirectory(Path.Combine(account, "msg", "migrate", "config"));
        var other = Path.Combine(fixture.Root, "Other configured");
        fixture.Modern(Path.Combine(other, "xwechat_files", "unselected-account"));
        await File.WriteAllTextAsync(fixture.Hint, other);
        foreach (var scope in new[] { parent, storage, account, Path.Combine(account, "msg") })
            RequirePaths(await fixture.Discovery.DiscoverAsync([scope]), expected);
        foreach (var leaf in expected) RequirePaths(await fixture.Discovery.DiscoverAsync([leaf]), [leaf]);
        var duplicateScopes = expected.Concat(new[] { parent, storage, account, Path.Combine(account, "msg"), storage + Path.DirectorySeparatorChar });
        var combined = await fixture.Discovery.DiscoverAsync(duplicateScopes);
        RequirePaths(combined, expected);
        Require(combined.Select(source => source.Id).Distinct().Count() == expected.Length, "Duplicate paths acquired different source identities.");
        PathPolicy.Validate(Path.Combine(fixture.Root, "Archive"), combined);
        Require((await fixture.Discovery.DiscoverAsync([])).Count == 0, "An explicitly empty scope fell back to host discovery.");

        var legacy = Path.Combine(fixture.Root, "Legacy", "WeChat Files", "old-account", "FileStorage");
        var oldLeaves = new[] { "File", "Image", "Video", "Voice" }.Select(name => Path.Combine(legacy, name)).ToArray();
        foreach (var path in oldLeaves) Directory.CreateDirectory(path);
        RequirePaths(await fixture.Discovery.DiscoverAsync([Path.GetDirectoryName(Path.GetDirectoryName(legacy)!)!]), oldLeaves);
        RequirePaths(await fixture.Discovery.DiscoverAsync([legacy]), oldLeaves);
        RequirePaths(await fixture.Discovery.DiscoverAsync([oldLeaves[0]]), [oldLeaves[0]]);
    }

    public static async Task NestedAttachmentsArchiveAndWatch()
    {
        using var fixture = new OwnedFixture();
        var account = Path.Combine(fixture.Documents, "xwechat_files", "nested-account");
        var sources = fixture.Modern(account);
        var samples = new Dictionary<string, byte[]>
        {
            [Path.Combine(sources[0], "2026-12", "paper.pdf")] = Encoding.ASCII.GetBytes("%PDF-1.7 synthetic document"),
            [Path.Combine(sources[1], "2026-12", "video.mp4")] = new byte[] { 0, 0, 0, 24, 102, 116, 121, 112, 105, 115, 111, 109, 0 },
            [Path.Combine(sources[1], "2026-12", "cover.jpg")] = new byte[] { 255, 216, 255, 224, 1, 2, 3 },
            [Path.Combine(sources[2], "synthetic-hash", "2026-12", "Img", "image.dat")] = new byte[] { 137, 80, 78, 71, 13, 10, 26, 10, 1 },
            [Path.Combine(sources[2], "synthetic-hash", "2026-12", "Rec", "unknown.dat")] = new byte[] { 1, 3, 5, 7, 9 },
            [Path.Combine(sources[2], "synthetic-hash", "2026-12", "V", "nested.mp4")] = new byte[] { 0, 0, 0, 24, 102, 116, 121, 112, 105, 115, 111, 109, 4 }
        };
        foreach (var sample in samples) await Write(sample.Key, sample.Value);
        await Write(Path.Combine(account, "msg", "migrate", "config", "unrelated.txt"), Encoding.UTF8.GetBytes("not an attachment"));
        var discovered = await fixture.Discovery.DiscoverAsync();
        RequirePaths(discovered, sources);
        var store = new ArchiveStore(Path.Combine(fixture.Root, "index.sqlite"));
        var options = new ArchiveOptions { StabilityInterval = TimeSpan.FromMilliseconds(10), StableSamples = 1, RetryCount = 2, RescanInterval = TimeSpan.FromHours(1) };
        await using (var engine = new ArchiveEngine(store, Path.Combine(fixture.Root, "Archive"), discovered, options: options))
        {
            var initialScanCompleted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var scanStarted = false;
            engine.ScanProgressChanged += (_, progress) =>
            {
                if (progress.IsScanning) scanStarted = true;
                else if (scanStarted) initialScanCompleted.TrySetResult(true);
            };
            await engine.StartAsync();
            await initialScanCompleted.Task.WaitAsync(TimeSpan.FromSeconds(12));
            await WaitForCount(store, samples.Count);
            var rows = await store.QueryAsync();
            foreach (var row in rows)
                Require(samples.TryGetValue(row.SourcePath, out var expected) && (await File.ReadAllBytesAsync(row.ArchivePath)).SequenceEqual(expected),
                    "Nested attachment was omitted, changed, or replaced by an unrelated source.");
            Require(rows.Single(row => row.OriginalName == "image.dat").Category == FileCategory.Image, "Recognized nested image was not classified from its header.");
            Require(rows.Single(row => row.OriginalName == "unknown.dat").Category == FileCategory.Other, "Unknown cache bytes were advertised as a decoded image.");
            var arrived = Path.Combine(sources[0], "2027-01", "new-date.txt");
            await Write(arrived, Encoding.UTF8.GetBytes("New month arrived through the existing recursive watcher."));
            await WaitForCount(store, samples.Count + 1);
            var added = (await store.QueryAsync()).Single(row => row.SourcePath == arrived);
            Require(await ArchiveEngine.HashAsync(arrived) == added.ContentHash, "A new date directory was not monitored recursively.");
        }
    }

    public static async Task LinkedCandidatesAreSkipped()
    {
        using var fixture = new OwnedFixture();
        var account = Path.Combine(fixture.Root, "selected-account");
        var msg = Path.Combine(account, "msg");
        var valid = Path.Combine(msg, "video");
        Directory.CreateDirectory(valid);
        var outside = Path.Combine(fixture.Root, "outside-source");
        Directory.CreateDirectory(outside);
        var link = Path.Combine(msg, "file");
        if (OperatingSystem.IsWindows())
        {
            var start = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in new[] { "/c", "mklink", "/J", link, outside }) start.ArgumentList.Add(argument);
            using var child = Process.Start(start)!;
            var output = child.StandardOutput.ReadToEndAsync(); var error = child.StandardError.ReadToEndAsync();
            await child.WaitForExitAsync(); await output; await error;
            Require(child.ExitCode == 0, "Could not create the owned directory-junction fixture.");
        }
        else Directory.CreateSymbolicLink(link, outside);
        try
        {
            RequirePaths(await fixture.Discovery.DiscoverAsync([account]), [valid]);
            Require((await fixture.Discovery.DiscoverAsync([link])).Count == 0, "A directly supplied linked leaf was followed.");
            await File.WriteAllTextAsync(fixture.Hint, link);
            var defaults = fixture.Modern(Path.Combine(fixture.Documents, "xwechat_files", "default-account"));
            RequirePaths(await fixture.Discovery.DiscoverAsync(), defaults);
        }
        finally { Directory.Delete(link); }
    }

    private static async Task Write(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, bytes);
    }
    private static async Task WaitForCount(ArchiveStore store, int count)
    {
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(12))
        {
            if ((await store.QueryAsync()).Count == count) return;
            await Task.Delay(25);
        }
        throw new Exception("Nested discovery fixture did not archive the expected file count: " + count);
    }
    private static void RequirePaths(IReadOnlyList<SourceFolder> found, string[] expected)
        => Require(found.Count == expected.Length && found.Select(source => source.Path).ToHashSet(StringComparer.OrdinalIgnoreCase)
            .SetEquals(expected.Select(PathPolicy.Normalize)), "Discovered sources differ from the requested storage scope.");
    private static void Require(bool condition, string message) { if (!condition) throw new Exception(message); }

    private sealed class OwnedFixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "wechat-discovery-tests-" + Guid.NewGuid().ToString("N"));
        public string Documents => Path.Combine(Root, "Documents");
        public string Profile => Path.Combine(Root, "Profile");
        public string Configuration => Path.Combine(Root, "Config");
        public string Hint => Path.Combine(Configuration, HintName);
        public DiscoveryService Discovery => new(Documents, Profile, Configuration);
        public OwnedFixture() { Directory.CreateDirectory(Documents); Directory.CreateDirectory(Profile); Directory.CreateDirectory(Configuration); }
        public string[] Modern(string account)
        {
            var result = new[] { "file", "video", "attach" }.Select(name => Path.Combine(account, "msg", name)).ToArray();
            foreach (var path in result) Directory.CreateDirectory(path);
            return result;
        }
        public void Dispose()
        {
            var full = Path.GetFullPath(Root);
            if (Path.GetDirectoryName(full) != Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) ||
                !Path.GetFileName(full).StartsWith("wechat-discovery-tests-", StringComparison.Ordinal)) throw new InvalidOperationException("Unexpected fixture cleanup path.");
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(full, true);
        }
    }
}
