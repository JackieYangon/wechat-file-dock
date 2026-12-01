using System.Diagnostics;
using System.Text;
using WeChatFileDock.Core;

internal static class ThumbnailFilterRegression
{
    private static readonly ArchiveOptions Options = new()
    {
        StabilityInterval = TimeSpan.FromMilliseconds(10), StableSamples = 1, RetryCount = 2,
        // A periodic scan must not hide a missed directory arrival event.
        RescanInterval = TimeSpan.FromHours(1)
    };

    public static async Task DirectDocuments()
    {
        await using var fixture = await Fixture.Create(Options);
        var expected = new Dictionary<string, byte[]>
        {
            ["report_t.txt"] = Encoding.UTF8.GetBytes("An ordinary document whose name ends in t."),
            ["report_thumb.pdf"] = Pdf("An ordinary document whose name ends in thumb."),
            ["notes_t"] = Encoding.UTF8.GetBytes("An ordinary extensionless attachment.")
        };
        foreach (var sample in expected)
        {
            var path = await WriteAsync(fixture.Source, sample.Key, sample.Value);
            var row = await fixture.Engine.ArchiveFileAsync(path, "account");
            Require(row?.Status == "Archived", "Attachment name was mistaken for a thumbnail: " + sample.Key);
        }
        foreach (var sample in ExcludedSamples())
        {
            var path = await WriteAsync(fixture.Source, sample.Key, sample.Value);
            Require(await fixture.Engine.ArchiveFileAsync(path, "account") == null,
                "Known temporary/thumbnail file was archived: " + sample.Key);
        }
        await AssertArchivedAsync(fixture, expected);
    }

    public static async Task InitialScanAndRescan()
    {
        await using var fixture = await Fixture.Create(Options);
        var expected = new Dictionary<string, byte[]>
        {
            ["report_t.txt"] = Encoding.UTF8.GetBytes("Root document must be scanned."),
            ["report_thumb.pdf"] = Pdf("Root PDF must be scanned."),
            ["project_t/inside.txt"] = Encoding.UTF8.GetBytes("Ordinary t directory."),
            ["project_thumb/inside.txt"] = Encoding.UTF8.GetBytes("Ordinary thumb directory."),
            ["project_thumb.jpg/inside.txt"] = Encoding.UTF8.GetBytes("Directory with an image-looking name."),
            ["pending.part/inside.txt"] = Encoding.UTF8.GetBytes("Directory with a temporary-looking extension."),
            ["history.log/inside.txt"] = Encoding.UTF8.GetBytes("Directory with a log-looking extension.")
        };
        foreach (var sample in expected.Concat(ExcludedSamples()))
            await WriteAsync(fixture.Source, sample.Key, sample.Value);

        await fixture.Engine.StartAsync();
        await WaitForArchivesAsync(fixture, expected.Count);
        await AssertArchivedAsync(fixture, expected);

        await fixture.Engine.ScanAsync();
        Require(fixture.Engine.CurrentScanProgress.Discovered == expected.Count,
            "A full rescan pruned an ordinary directory or admitted an excluded file.");
        await WaitForArchivesAsync(fixture, expected.Count);
        await AssertArchivedAsync(fixture, expected);
    }

    public static async Task DirectoryArrival()
    {
        await using var fixture = await Fixture.Create(Options);
        var expected = new Dictionary<string, byte[]>
        {
            ["arriving_t/inside.txt"] = Encoding.UTF8.GetBytes("Moved t directory attachment."),
            ["arriving_thumb.jpg/inside.pdf"] = Pdf("Moved image-looking directory attachment."),
            ["arriving.part/inside.txt"] = Encoding.UTF8.GetBytes("Moved temporary-looking directory attachment.")
        };
        var incoming = Path.Combine(fixture.Root, "incoming");
        foreach (var sample in expected) await WriteAsync(incoming, sample.Key, sample.Value);
        foreach (var directory in new[] { "arriving_t", "arriving_thumb.jpg", "arriving.part" })
        {
            await WriteAsync(incoming, directory + "/preview_thumb.jpg", Jpeg());
            await WriteAsync(incoming, directory + "/download.part", Encoding.UTF8.GetBytes("incomplete"));
        }
        await WriteAsync(incoming, "Cache/hidden.txt", Encoding.UTF8.GetBytes("Known cache directory remains excluded."));
        await fixture.Engine.StartAsync();
        await WaitForArchivesAsync(fixture, 0);
        foreach (var directory in new[] { "arriving_t", "arriving_thumb.jpg", "arriving.part", "Cache" })
            Directory.Move(Path.Combine(incoming, directory), Path.Combine(fixture.Source, directory));

        // Only directory arrival events can deliver these already-written files;
        // the next periodic scan is an hour away and no explicit scan runs here.
        await WaitForArchivesAsync(fixture, expected.Count);
        await AssertArchivedAsync(fixture, expected);
    }

    private static Dictionary<string, byte[]> ExcludedSamples() => new()
    {
        ["preview_thumb.jpg"] = Jpeg(), ["preview_t.PNG"] = Png(), ["preview_thumb.dat"] = Jpeg(),
        ["Thumb/picture.jpg"] = Jpeg(), ["Thumbnails/picture.jpg"] = Jpeg(),
        ["Cache/document.txt"] = Encoding.UTF8.GetBytes("Known cache."),
        ["download.tmp"] = Encoding.UTF8.GetBytes("incomplete"),
        ["download.part"] = Encoding.UTF8.GetBytes("incomplete"),
        ["download.partial"] = Encoding.UTF8.GetBytes("incomplete"),
        ["database.db"] = Encoding.UTF8.GetBytes("database control"),
        ["activity.log"] = Encoding.UTF8.GetBytes("log control")
    };

    private static async Task<string> WriteAsync(string root, string relative, byte[] content)
    {
        var path = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, content);
        return path;
    }

    private static async Task AssertArchivedAsync(Fixture fixture, Dictionary<string, byte[]> expected)
    {
        var rows = await fixture.Store.QueryAsync(new ArchiveQuery(Limit: 100));
        Require(rows.Count == expected.Count, "Unexpected archive count; an attachment was missed or a cache file was admitted.");
        foreach (var sample in expected)
        {
            var path = Path.GetFullPath(Path.Combine(fixture.Source, sample.Key));
            var row = rows.SingleOrDefault(r => r.SourcePath.Equals(path, StringComparison.OrdinalIgnoreCase));
            Require(row != null && File.Exists(row.ArchivePath), "Missing archived attachment: " + sample.Key);
            var content = await File.ReadAllBytesAsync(row!.ArchivePath);
            Require(sample.Value.SequenceEqual(content), "Archived bytes changed: " + sample.Key);
        }
    }

    private static async Task WaitForArchivesAsync(Fixture fixture, int count)
    {
        var timer = Stopwatch.StartNew();
        int quiet = 0;
        while (timer.Elapsed < TimeSpan.FromSeconds(10))
        {
            quiet = (await fixture.Store.StatisticsAsync()).Count == count && fixture.Engine.PendingCount == 0 &&
                    !fixture.Engine.CurrentScanProgress.IsScanning ? quiet + 1 : 0;
            if (quiet >= 3) return;
            await Task.Delay(50);
        }
        throw new Exception("Timed out waiting for " + count + " archived attachments.");
    }

    private static byte[] Pdf(string text) => Encoding.ASCII.GetBytes("%PDF-1.7\n% " + text + "\n%%EOF\n");
    private static byte[] Jpeg() => [0xff, 0xd8, 0xff, 0xe0, 0x00, 0x10, 0x4a, 0x46, 0x49, 0x46];
    private static byte[] Png() => [137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 0];
    private static void Require(bool condition, string message) { if (!condition) throw new Exception(message); }
}
