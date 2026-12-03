using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml.Media.Imaging;
using WeChatFileDock.App.Native;
using WeChatFileDock.App.Services;
using WeChatFileDock.Core;
using Windows.Storage;

namespace WeChatFileDock.App.ViewModels;

public abstract class ObservableModel : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Notify([CallerMemberName] string? property = null) => PropertyChanged?.Invoke(this, new(property));
}
public sealed class FileItemViewModel(ArchiveRecord record) : ObservableModel
{
    private static readonly ThumbnailService Thumbnails = new();
    public ArchiveRecord Record { get; } = record;
    public long Id => Record.Id;
    public string Name => Record.OriginalName;
    public string Detail => Record.Status == "Archived" ? $"{FormatSize(Record.Size)} · 归档 {Record.ArchivedAt.LocalDateTime:MM-dd HH:mm}" : $"{FormatSize(Record.Size)} · 待处理";
    public string Note => Record.Status == "Archived" ? Record.Note ?? "已归档" : Record.Note ?? "副本不可用";
    public string Glyph => Record.Category switch { FileCategory.Image => "\uEB9F", FileCategory.Video => "\uE714", FileCategory.Audio => "\uE8D6", FileCategory.Archive => "\uF012", _ => "\uE8A5" };
    public StorageFile? StorageFile { get; private set; }
    private BitmapImage? _thumbnail;
    public BitmapImage? Thumbnail { get => _thumbnail; private set { _thumbnail = value; Notify(); } }
    public bool Available => Record.Status == "Archived" && File.Exists(Record.ArchivePath);
    public async Task PrepareFileAsync()
    {
        if (!Available) return;
        try { StorageFile = await Windows.Storage.StorageFile.GetFileFromPathAsync(Record.ArchivePath); }
        catch (Exception ex) { Diagnostics.Write("File handle unavailable", ex); }
    }
    public async Task LoadThumbnailAsync()
    {
        if (Available && Thumbnail is null) Thumbnail = await Thumbnails.GetAsync(Record.ArchivePath);
    }
    public static string FormatSize(long bytes) => bytes >= 1_073_741_824 ? $"{bytes / 1_073_741_824d:0.0} GB" : bytes >= 1_048_576 ? $"{bytes / 1_048_576d:0.0} MB" : bytes >= 1024 ? $"{bytes / 1024d:0.0} KB" : $"{bytes} B";
}
public sealed class LibraryViewModel(AppServices services) : ObservableModel
{
    public ObservableCollection<FileItemViewModel> Files { get; } = [];
    public string Search { get; set; } = "";
    public FileCategory? Category { get; set; }
    public IReadOnlyList<string>? Extensions { get; set; }
    public string? SourceId { get; set; }
    public DateTimeOffset? Since { get; set; }
    public string Sort { get; set; } = "time";
    public int Page { get; set; }
    public bool IsDragging { get; set; }
    private bool _refreshing;
    private string _summary = "";
    public string Summary { get => _summary; private set { _summary = value; Notify(); } }
    private string _status = "";
    public string Status { get => _status; private set { _status = value; Notify(); } }
    private ArchiveQuery CurrentQuery() => new(Search, Category, SourceId, Since, Sort, Page * 80, 80, Extensions);
    public async Task RefreshAsync(Func<bool>? canReplaceRows = null)
    {
        if (_refreshing || IsDragging || canReplaceRows?.Invoke() == false) return;
        if (!services.IsInitialized)
        {
            Status = "正在准备归档索引…";
            return;
        }
        _refreshing = true;
        try
        {
            var query = CurrentQuery();
            var records = await services.Store.QueryAsync(query);
            var stats = await services.Store.StatisticsAsync();
            Summary = $"{stats.Count} 个归档 · {FileItemViewModel.FormatSize(stats.TotalBytes)}" + (stats.FailedCount > 0 ? $" · {stats.FailedCount} 个待处理" : "");
            Status = services.Status;
            if (IsDragging || canReplaceRows?.Invoke() == false || query != CurrentQuery()) return;
            var unchanged = Files.Count == records.Count && Files.Zip(records).All(pair => pair.First.Record == pair.Second);
            if (unchanged) return;
            var rows = records.Select(r => new FileItemViewModel(r)).ToList();
            await Task.WhenAll(rows.Select(r => r.PrepareFileAsync()));
            // Selection or filters may have changed while storage handles were loading.
            if (IsDragging || canReplaceRows?.Invoke() == false || query != CurrentQuery()) return;
            Files.Clear();
            foreach (var row in rows) Files.Add(row);
        }
        catch (Exception ex) { Diagnostics.Write("Library refresh failed", ex); Status = "读取列表失败，请查看诊断日志"; }
        finally { _refreshing = false; }
    }
}
