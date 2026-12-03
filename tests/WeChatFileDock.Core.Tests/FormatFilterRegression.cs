using WeChatFileDock.Core;

internal static class FormatFilterRegression
{
    public static async Task CombinesFiltersBeforePaging()
    {
        await using var fixture = await Fixture.Create();
        var recent = new DateTimeOffset(2026, 1, 2, 12, 0, 0, TimeSpan.Zero);
        await Add(fixture, "report-a.PDF", FileCategory.Document, ".PDF", "primary", recent);
        await Add(fixture, "report-b.pdf", FileCategory.Document, ".pdf", "primary", recent);
        await Add(fixture, "report-c.docx", FileCategory.Document, ".docx", "primary", recent);
        await Add(fixture, "report-d.pdf", FileCategory.Image, ".pdf", "primary", recent);
        await Add(fixture, "report-e.pdf", FileCategory.Document, ".pdf", "other", recent);
        await Add(fixture, "report-f.pdf", FileCategory.Document, ".pdf", "primary", recent.AddDays(-2));
        await Add(fixture, "notes.pdf", FileCategory.Document, ".pdf", "primary", recent);
        await Add(fixture, "clip.MP4", FileCategory.Video, ".MP4", "primary", recent);
        await Add(fixture, "clip.mkv", FileCategory.Video, ".mkv", "primary", recent);

        var result = await fixture.Store.QueryAsync(new ArchiveQuery(
            Search: "report", Category: FileCategory.Document, SourceId: "primary", Since: recent.AddDays(-1),
            Sort: "name", Offset: 1, Limit: 1, Extensions: [".pdf"]));
        Require(result.Count == 1 && result[0].OriginalName == "report-b.pdf",
            "Format was applied after pagination or lost category/search/source/date constraints.");
        result = await fixture.Store.QueryAsync(new ArchiveQuery(Category: FileCategory.Video, Extensions: [".mp4", ".mkv"], Sort: "name"));
        Require(result.Select(row => row.OriginalName).Order().SequenceEqual(new[] { "clip.MP4", "clip.mkv" }.Order()),
            "Video formats did not match both requested extensions case-insensitively.");
        Require((await fixture.Store.QueryAsync()).Count == 9, "Default all-formats query changed.");
    }

    public static async Task NormalizesAndParameterizesExtensions()
    {
        await using var fixture = await Fixture.Create();
        var stamp = DateTimeOffset.UtcNow;
        await Add(fixture, "one.PDF", FileCategory.Document, ".PDF", "primary", stamp);
        await Add(fixture, "two.docx", FileCategory.Document, ".docx", "primary", stamp);
        await Add(fixture, "three.jpg", FileCategory.Image, ".jpg", "primary", stamp);
        await Add(fixture, "four.jpeg", FileCategory.Image, ".jpeg", "primary", stamp);
        await Add(fixture, "cache.dat", FileCategory.Image, ".dat", "primary", stamp, "cache.dat.png");

        var result = await fixture.Store.QueryAsync(new ArchiveQuery(Extensions: [" PDF ", ".pdf", ".DOCX"]));
        Require(result.Count == 2 && result.All(row => row.Category == FileCategory.Document),
            "Format names were not normalized or duplicate format choices duplicated records.");
        result = await fixture.Store.QueryAsync(new ArchiveQuery(Category: FileCategory.Image, Extensions: [".jpg", ".jpeg"]));
        Require(result.Count == 2, "A grouped image format did not match both filename extensions.");
        Require((await fixture.Store.QueryAsync(new ArchiveQuery(Extensions: [".png"]))).Count == 0,
            "Format filtering silently changed original DAT format to an archive filename suffix.");
        Require((await fixture.Store.QueryAsync(new ArchiveQuery(Extensions: [".pdf') OR 1=1 --"]))).Count == 0,
            "An extension value was interpreted as SQL.");
        Require((await fixture.Store.QueryAsync(new ArchiveQuery(Extensions: []))).Count == 5,
            "Empty format selection did not restore all formats or a prior query changed stored records.");
    }

    private static async Task Add(Fixture fixture, string name, FileCategory category, string extension,
        string sourceId, DateTimeOffset stamp, string? archiveName = null)
    {
        string path = Path.Combine(fixture.Archive, archiveName ?? name);
        await File.WriteAllTextAsync(path, "Synthetic format-query fixture: " + name);
        var record = new ArchiveRecord(0, name, Path.Combine(fixture.Source, name), path, sourceId, category,
            extension, new FileInfo(path).Length, await ArchiveEngine.HashAsync(path), stamp, stamp, stamp, "Pending", null);
        long id = await fixture.Store.PrepareAsync(record, path + ".partial");
        await fixture.Store.CompleteAsync(id);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
