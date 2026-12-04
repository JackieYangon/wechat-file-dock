using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using WeChatFileDock.App.Native;
using WeChatFileDock.App.Services;
using WeChatFileDock.App.ViewModels;
using WeChatFileDock.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.System;
using Windows.UI.Core;

namespace WeChatFileDock.App.Views;

public sealed partial class LibraryControl : UserControl
{
    private AppServices? _services;
    public LibraryViewModel? ViewModel { get; private set; }
    public bool IsDragging => ViewModel?.IsDragging == true;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly DispatcherTimer _searchTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private bool _updatingFormats;
    public LibraryControl()
    {
        InitializeComponent();
        _timer.Tick += async (_, _) => await RefreshAsync();
        _searchTimer.Tick += async (_, _) => { _searchTimer.Stop(); await RefreshAsync(); };
        Loaded += async (_, _) => { _timer.Start(); await RefreshAsync(); };
        Unloaded += (_, _) => { _timer.Stop(); _searchTimer.Stop(); };
    }
    public void Configure(AppServices services, bool management = false)
    {
        _services = services;
        ViewModel = new LibraryViewModel(services);
        FileList.ItemsSource = ViewModel.Files;
        AdvancedFilters.Visibility = management ? Visibility.Visible : Visibility.Collapsed;
        ReloadFormats();
        ReloadSources();
    }
    public void ReloadSources()
    {
        if (_services is null) return;
        var choices = new List<SourceChoice> { new(null, "全部来源") };
        choices.AddRange(_services.Settings.Sources.Select(s => new SourceChoice(s.Id, new DirectoryInfo(s.Path).Name + " · " + s.Path)));
        SourceBox.ItemsSource = choices;
        SourceBox.SelectedIndex = 0;
    }
    public async Task RefreshAsync()
    {
        if (ViewModel is null) return;
        // Do not replace row objects while the user is selecting, opening a menu, or dragging.
        if (FileList.SelectedItems.Count > 0 || ViewModel.IsDragging) { StatusText.Text = _services?.Status + " · Esc 取消选择并刷新"; return; }
        await ViewModel.RefreshAsync(() => FileList.SelectedItems.Count == 0);
        SummaryText.Text = ViewModel.Summary;
        StatusText.Text = ViewModel.Status;
        EmptyState.Visibility = ViewModel.Files.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        PageText.Text = (ViewModel.Page + 1).ToString();
    }
    private void SearchChanged(object sender, TextChangedEventArgs e)
    {
        if (ViewModel is null) return;
        FileList.SelectedItems.Clear(); ViewModel.Search = SearchBox.Text;
        ViewModel.Page = 0;
        _searchTimer.Stop(); _searchTimer.Start();
    }
    private async void FilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ViewModel is null || _updatingFormats) return;
        FileList.SelectedItems.Clear(); ViewModel.Category = CategoryBox.SelectedIndex <= 0 ? null : (FileCategory)(CategoryBox.SelectedIndex - 1);
        if (ReferenceEquals(sender, CategoryBox)) ReloadFormats();
        ViewModel.Extensions = (FormatBox.SelectedItem as FormatChoice)?.Extensions;
        ViewModel.Sort = SortBox.SelectedIndex switch { 1 => "name", 2 => "size", _ => "time" };
        ViewModel.SourceId = (SourceBox.SelectedItem as SourceChoice)?.Id;
        ViewModel.Since = TimeBox.SelectedIndex switch { 1 => DateTimeOffset.UtcNow.AddDays(-1), 2 => DateTimeOffset.UtcNow.AddDays(-7), 3 => DateTimeOffset.UtcNow.AddDays(-30), _ => null };
        ViewModel.Page = 0;
        await RefreshAsync();
    }
    private void ReloadFormats()
    {
        if (ViewModel is null) return;
        _updatingFormats = true;
        try
        {
            var choices = new List<FormatChoice> { new("全部格式", null) };
            foreach (var group in CommonFormats.Where(group => ViewModel.Category is null || group.Category == ViewModel.Category))
                choices.AddRange(group.Choices);
            FormatBox.ItemsSource = choices;
            FormatBox.SelectedIndex = 0;
            ViewModel.Extensions = null;
        }
        finally { _updatingFormats = false; }
    }
    private async void PreviousPage(object sender, RoutedEventArgs e) { if (ViewModel is not null) { FileList.SelectedItems.Clear(); ViewModel.Page = Math.Max(0, ViewModel.Page - 1); await RefreshAsync(); } }
    private async void NextPage(object sender, RoutedEventArgs e) { if (ViewModel?.Files.Count == 80) { FileList.SelectedItems.Clear(); ViewModel.Page++; await RefreshAsync(); } }
    private List<FileItemViewModel> Selected() => FileList.SelectedItems.Cast<FileItemViewModel>().ToList();
    private void FileListRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        // ContextFlyout opens automatically, but a right tap does not select its
        // row. Keep a selected group intact; otherwise target only the hit row.
        // Keyboard context requests do not raise RightTapped and keep selection.
        for (var element = e.OriginalSource as DependencyObject; element is not null && element != FileList;
            element = VisualTreeHelper.GetParent(element))
        {
            if (element is not ListViewItem container) continue;
            if (FileList.ItemFromContainer(container) is FileItemViewModel row && !FileList.SelectedItems.Contains(row))
            {
                FileList.SelectedItems.Clear();
                FileList.SelectedItems.Add(row);
            }
            break;
        }
        // Leave the gesture unhandled so the built-in context flyout can open.
    }
    private string[] SelectedPaths()
    {
        var rows = Selected();
        if (rows.Count == 0) throw new InvalidOperationException("请先选择文件。");
        if (rows.Any(r => !r.Available)) throw new IOException("所选文件中有尚未完成或已丢失的归档副本，请查看状态。");
        return rows.Select(r => r.Record.ArchivePath).ToArray();
    }
    private void FilesDragStarting(object sender, DragItemsStartingEventArgs e)
    {
        try
        {
            var rows = e.Items.Cast<FileItemViewModel>().ToArray();
            if (rows.Length == 0 || rows.Any(r => !r.Available || r.StorageFile is null)) throw new IOException("文件暂不可拖出，请等待归档完成或重新导入。");
            ViewModel!.IsDragging = true;
            e.Data.RequestedOperation = DataPackageOperation.Copy;
            e.Data.SetStorageItems(rows.Select(r => (IStorageItem)r.StorageFile!), true);
        }
        catch (Exception ex) { e.Cancel = true; if (ViewModel is not null) ViewModel.IsDragging = false; ShowMessage(ex.Message); }
    }
    private async void DragCompleted(ListViewBase sender, DragItemsCompletedEventArgs args) { if (ViewModel is not null) ViewModel.IsDragging = false; await RefreshAsync(); }
    private async void ContainerChanged(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (!args.InRecycleQueue && args.Item is FileItemViewModel row) await row.LoadThumbnailAsync();
    }
    private void OpenDoubleTapped(object sender, DoubleTappedRoutedEventArgs e) => OpenSelected();
    private void OpenClicked(object sender, RoutedEventArgs e) => OpenSelected();
    private void OpenSelected() => Run(() => { var paths = SelectedPaths(); FileInteractionService.Open(paths[0]); });
    private async void CopyClicked(object sender, RoutedEventArgs e) => await CopyAsync();
    private async Task CopyAsync() { try { await FileInteractionService.CopyFilesAsync(SelectedPaths()); ShowMessage("已复制文件，可在目标应用中粘贴。"); } catch (Exception ex) { ShowMessage(ex.Message); Diagnostics.Write("Copy file failed", ex); } }
    private void CopyPathClicked(object sender, RoutedEventArgs e) => Run(() => { FileInteractionService.CopyPaths(SelectedPaths()); ShowMessage("已复制归档路径。"); });
    private void RevealClicked(object sender, RoutedEventArgs e) => Run(() => FileInteractionService.Reveal(SelectedPaths()[0]));
    private async void DeleteClicked(object sender, RoutedEventArgs e)
    {
        if (_services is null || IsDragging) return;
        if (_services.IsMigrating) { ShowMessage("正在迁移归档，请完成后再删除副本。"); return; }
        var rows = Selected();
        if (rows.Count == 0) { ShowMessage("请先选择文件。"); return; }
        var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = "删除归档副本？", Content = $"将删除选中的 {rows.Count} 个归档记录及其副本，微信源文件不会被修改。指向同一物理副本的其他记录也会一并移除。同一来源文件将被忽略，直到在设置中点击“重新导入已忽略文件”。", PrimaryButtonText = "删除副本", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        try { await _services.DeleteArchivesAsync(rows.Select(row => row.Id)); FileList.SelectedItems.Clear(); await RefreshAsync(); ShowMessage("已删除归档副本，来源文件保持不变。"); }
        catch (Exception ex) { ShowMessage(ex is InvalidOperationException ? ex.Message : "删除未完成，请查看日志后重试。"); Diagnostics.Write("Delete archive failed", ex); }
    }
    private async void ListKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.C && Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down)) { e.Handled = true; await CopyAsync(); }
        if (e.Key == VirtualKey.Escape) { FileList.SelectedItems.Clear(); await RefreshAsync(); e.Handled = true; }
        if (e.Key == VirtualKey.Enter) { e.Handled = true; OpenSelected(); }
    }
    private void Run(Action action) { try { action(); } catch (Exception ex) { ShowMessage(ex.Message); Diagnostics.Write("File action failed", ex); } }
    public void ShowMessage(string message) { MessageText.Text = message; MessageText.Visibility = Visibility.Visible; }
    private sealed record SourceChoice(string? Id, string Label);
    private sealed record FormatChoice(string Label, IReadOnlyList<string>? Extensions);
    private static readonly (FileCategory Category, FormatChoice[] Choices)[] CommonFormats =
    [
        (FileCategory.Document, [
            new("PDF (.pdf)", [".pdf"]), new("Word (.doc)", [".doc"]), new("Word (.docx)", [".docx"]),
            new("Excel (.xls)", [".xls"]), new("Excel (.xlsx)", [".xlsx"]),
            new("PowerPoint (.ppt)", [".ppt"]), new("PowerPoint (.pptx)", [".pptx"]),
            new("文本 (.txt)", [".txt"]), new("CSV (.csv)", [".csv"]), new("Markdown (.md)", [".md"]),
            new("RTF (.rtf)", [".rtf"]), new("JSON (.json)", [".json"]), new("XML (.xml)", [".xml"]),
            new("HTML (.html / .htm)", [".html", ".htm"])]),
        (FileCategory.Image, [
            new("JPG (.jpg / .jpeg)", [".jpg", ".jpeg"]), new("PNG (.png)", [".png"]),
            new("GIF (.gif)", [".gif"]), new("WebP (.webp)", [".webp"]), new("BMP (.bmp)", [".bmp"]),
            new("TIFF (.tif / .tiff)", [".tif", ".tiff"])]),
        (FileCategory.Video, [
            new("MP4 (.mp4)", [".mp4"]), new("AVI (.avi)", [".avi"]), new("MKV (.mkv)", [".mkv"]),
            new("MOV (.mov)", [".mov"]), new("WebM (.webm)", [".webm"]), new("M4V (.m4v)", [".m4v"])]),
        (FileCategory.Audio, [
            new("MP3 (.mp3)", [".mp3"]), new("M4A (.m4a)", [".m4a"]), new("WAV (.wav)", [".wav"]),
            new("FLAC (.flac)", [".flac"]), new("OGG (.ogg)", [".ogg"]), new("AAC (.aac)", [".aac"])]),
        (FileCategory.Archive, [
            new("ZIP (.zip)", [".zip"]), new("RAR (.rar)", [".rar"]), new("7Z (.7z)", [".7z"]),
            new("TAR (.tar)", [".tar"]), new("GZIP (.gz)", [".gz"])]),
        (FileCategory.Other, [new("DAT (.dat)", [".dat"]), new("BIN (.bin)", [".bin"])])
    ];
}
