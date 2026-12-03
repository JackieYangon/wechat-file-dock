namespace WeChatFileDock.Core;

public enum FileCategory { Document, Image, Video, Audio, Archive, Other }
public sealed record SourceFolder(string Id, string Path, string Evidence, bool Enabled = true);
public sealed record ArchiveRecord(long Id, string OriginalName, string SourcePath, string ArchivePath,
    string SourceId, FileCategory Category, string Extension, long Size, string ContentHash,
    DateTimeOffset DiscoveredAt, DateTimeOffset ArchivedAt, DateTimeOffset SourceModifiedAt,
    string Status, string? Note);
public sealed record ArchiveQuery(string? Search = null, FileCategory? Category = null, string? SourceId = null,
    DateTimeOffset? Since = null, string Sort = "time", int Offset = 0, int Limit = 100,
    IReadOnlyList<string>? Extensions = null);
public sealed record ArchiveStatistics(long Count, long TotalBytes, long FailedCount, long IgnoredCount);
public sealed record Classification(FileCategory Category, string? ActualExtension = null, string? Note = null);
public sealed record ScanProgress(int Discovered, string? CurrentPath, bool IsScanning);
public sealed class ArchiveOptions
{
    public TimeSpan StabilityInterval { get; init; } = TimeSpan.FromSeconds(1);
    public int StableSamples { get; init; } = 3;
    public int RetryCount { get; init; } = 4;
    public TimeSpan RescanInterval { get; init; } = TimeSpan.FromMinutes(5);
}
