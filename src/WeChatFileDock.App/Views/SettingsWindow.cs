using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Win32;
using WeChatFileDock.App.Native;
using WeChatFileDock.App.Services;
using WeChatFileDock.App.ViewModels;
using WeChatFileDock.Core;
using Windows.Storage.Pickers;

namespace WeChatFileDock.App.Views;

public sealed class SettingsWindow : Window
{
    private readonly AppServices _services;
    private readonly StackPanel _sources = new() { Spacing = 6 };
    private readonly List<(SourceFolder Source, CheckBox Check)> _sourceRows = [];
    private readonly TextBox _archive = new() { IsReadOnly = true, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _message = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
    private readonly TextBlock _stats = new() { FontSize = 12, Opacity = .7 };
    private readonly ProgressBar _progress = new() { IsIndeterminate = true, Visibility = Visibility.Collapsed };
    private readonly CheckBox _import = new() { Content = "首次配置时导入来源目录中已有的文件" };
    private readonly CheckBox _pin = new() { Content = "悬浮窗置顶" };
    private readonly CheckBox _show = new() { Content = "启动后显示悬浮窗" };
    private readonly CheckBox _startup = new() { Content = "登录 Windows 后自动启动（默认关闭）" };
    private readonly Slider _transparency = new() { Minimum = 0, Maximum = 100, StepFrequency = 1, Header = "背景透明度" };
    private readonly List<(FileCategory Category, CheckBox Check)> _types = [];
    private readonly List<Button> _buttons = [];
    private readonly Button _saveButton;
    private CancellationTokenSource? _scanCancellation;
    private readonly AcrylicService _acrylic;
    private bool _busy;
    public SettingsWindow(AppServices services)
    {
        _services = services;
        Title = services.Settings.SetupComplete ? "设置 · 微信文件坞" : "开始使用 · 微信文件坞";
        var root = new Grid();
        var panel = new StackPanel { Spacing = 14, Padding = new Thickness(24) };
        root.Children.Add(new ScrollViewer { Content = panel, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        panel.Children.Add(new TextBlock { Text = "收到的文件，留在手边。", FontSize = 26, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        panel.Children.Add(new TextBlock { Text = "文件会复制到独立归档目录。清理微信记录或退出微信，不会删除已归档的副本。", TextWrapping = TextWrapping.Wrap, Opacity = .75 });
        panel.Children.Add(Heading("1  微信文件目录"));
        panel.Children.Add(new TextBlock { Text = "自动读取微信保存位置，连接文件、视频和附件目录，并扫描下面的月份等子目录。检测不到时，可选择保存位置或手动添加附件目录。", TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = .65 });
        panel.Children.Add(_sources);
        var sourceButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        sourceButtons.Children.Add(Button("重新检测", async () => await DiscoverAsync()));
        sourceButtons.Children.Add(Button("添加目录…", async () => await AddFolderAsync()));
        sourceButtons.Children.Add(Button("从上级目录检测…", async () => { var p = await PickFolderAsync(); if (p is not null) await DiscoverAsync([p]); }));
        panel.Children.Add(sourceButtons);
        panel.Children.Add(Heading("2  选择独立归档位置"));
        _archive.Text = services.Settings.ArchiveRoot;
        panel.Children.Add(_archive);
        panel.Children.Add(Button("更改归档位置…", async () => { var p = await PickFolderAsync(); if (p is not null) _archive.Text = p; }));
        panel.Children.Add(new TextBlock { Text = "保存后会把已有归档（包括以前位置中的副本）统一迁移到此处。迁移时暂时停止监控，复制并校验成功后再清理旧副本；微信中的原文件不变。请确保新位置空间充足。来源与归档目录不能相同、互相包含或经过目录链接。", TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = .65 });
        _import.IsChecked = services.Settings.ImportExisting;
        panel.Children.Add(_import);
        panel.Children.Add(Heading("3  归档这些类型"));
        var typePanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var labels = new[] { "文档", "图片", "视频", "音频", "压缩包", "其他" };
        foreach (var category in Enum.GetValues<FileCategory>()) { var check = new CheckBox { Content = labels[(int)category], IsChecked = services.Settings.Categories.Contains(category) }; _types.Add((category, check)); typePanel.Children.Add(check); }
        panel.Children.Add(typePanel);
        panel.Children.Add(Heading("悬浮窗"));
        _transparency.Value = services.Settings.Transparency;
        _transparency.ValueChanged += (_, _) => { _acrylic?.SetTransparency(_transparency.Value); ((App)Application.Current).PreviewTransparency(_transparency.Value); };
        panel.Children.Add(_transparency);
        panel.Children.Add(new TextBlock { Text = "0：不透明背景　·　100：最大桌面透出。文字和文件缩略图始终保持清晰。系统关闭透明效果时会使用单色背景。", TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = .65 });
        _pin.IsChecked = services.Settings.AlwaysOnTop; _show.IsChecked = services.Settings.ShowOnLaunch; _startup.IsChecked = services.Settings.RunAtLogin;
        panel.Children.Add(_pin); panel.Children.Add(_show); panel.Children.Add(_startup);
        panel.Children.Add(Heading("软件更新"));
        var app = (App)Application.Current;
        panel.Children.Add(new TextBlock { Text = "当前版本 v" + App.CurrentVersionText, FontSize = 12 });
        var automaticUpdates = new CheckBox { Content = "每天自动检查更新", IsChecked = app.AutomaticUpdateChecks };
        bool updatingCheck = false;
        RoutedEventHandler updatePreference = (_, _) =>
        {
            if (updatingCheck) return;
            try { app.SetAutomaticUpdateChecks(automaticUpdates.IsChecked == true); }
            catch (Exception ex)
            {
                updatingCheck = true; automaticUpdates.IsChecked = app.AutomaticUpdateChecks; updatingCheck = false;
                _message.Text = "无法保存更新设置：" + ex.Message;
            }
        };
        automaticUpdates.Checked += updatePreference; automaticUpdates.Unchecked += updatePreference;
        panel.Children.Add(automaticUpdates);
        panel.Children.Add(new TextBlock { Text = "落后至少 3 个正式版本时提醒；只有点击“下载并重启更新”后才会下载和更新。", FontSize = 12, Opacity = .65, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(Button("检查更新", async () => await app.CheckForUpdatesAsync(this)));
        var updateStatus = new TextBlock { Text = app.UpdateStatus, FontSize = 12, TextWrapping = TextWrapping.Wrap };
        EventHandler statusChanged = (_, _) => updateStatus.Text = app.UpdateStatus;
        app.UpdateStatusChanged += statusChanged;
        Closed += (_, _) => app.UpdateStatusChanged -= statusChanged;
        panel.Children.Add(updateStatus);
        panel.Children.Add(Heading("归档与诊断"));
        panel.Children.Add(_stats);
        var operations = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        operations.Children.Add(Button("重新扫描", ScanAsync));
        operations.Children.Add(Button("取消扫描", () => { _scanCancellation?.Cancel(); _services.Engine?.CancelScan(); _message.Text = "已请求取消当前扫描，已归档文件保持不变。"; return Task.CompletedTask; }));
        operations.Children.Add(Button("暂停 / 恢复", () => { services.TogglePause(); _message.Text = services.Status; return Task.CompletedTask; }));
        panel.Children.Add(operations);
        panel.Children.Add(Button("重新导入已忽略文件", async () => { await services.ReimportIgnoredAsync(); await ScanAsync(); }));
        panel.Children.Add(Button("打开诊断日志", () => { Directory.CreateDirectory(Diagnostics.DirectoryPath); Process.Start(new ProcessStartInfo(Diagnostics.DirectoryPath) { UseShellExecute = true }); return Task.CompletedTask; }));
        panel.Children.Add(new TextBlock { Text = "配置与索引：" + SettingsStore.DataDirectory + "\n时间字段为本地发现 / 归档 / 文件修改时间，不是聊天发送时间。", FontSize = 11, Opacity = .6, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(_progress); panel.Children.Add(_message);
        _saveButton = Button(services.Settings.SetupComplete ? "保存设置" : "开始归档", SaveAsync);
        panel.Children.Add(_saveButton);
        Content = root;
        _acrylic = new AcrylicService(this, root, services.Settings.Transparency);
        WindowPlacementHelper.Restore(this, null, null, 690, 800);
        foreach (var source in services.Settings.Sources) AddSource(source);
        EventHandler migrationChanged = (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            UpdateBusyState();
            if (_services.IsMigrating) _message.Text = _services.Status;
        });
        services.Changed += migrationChanged;
        Closed += (_, _) => services.Changed -= migrationChanged;
        Closed += (_, _) => { _scanCancellation?.Cancel(); _acrylic.Dispose(); ((App)Application.Current).RestoreAppearance(); };
        root.Loaded += async (_, _) => { try { await UpdateStatisticsAsync(); if (_sourceRows.Count == 0) await DiscoverAsync(); } catch (Exception ex) { Diagnostics.Write("Settings loading failed", ex); _message.Text = "无法读取归档信息，请查看诊断日志。来源目录仍可手动配置。"; } };
    }
    private static TextBlock Heading(string text) => new() { Text = text, FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 0) };
    private Button Button(string text, Func<Task> action)
    {
        var button = new Button { Content = text };
        _buttons.Add(button);
        button.Click += async (_, _) => { if (_services.IsMigrating) { _message.Text = _services.Status; return; } try { await action(); } catch (OperationCanceledException) { _message.Text = "扫描已取消，已归档的文件保持不变。"; } catch (Exception ex) { Diagnostics.Write(text + " failed", ex); _message.Text = ex is InvalidOperationException or ArgumentException ? ex.Message : "操作未完成。请检查目录权限、可用空间，或打开诊断日志。"; } };
        return button;
    }
    private void UpdateBusyState()
    {
        bool editingEnabled = !_busy && !_services.IsMigrating;
        foreach (var button in _buttons) button.IsEnabled = editingEnabled;
        _saveButton.IsEnabled = editingEnabled;
        foreach (var row in _sourceRows) row.Check.IsEnabled = editingEnabled;
        foreach (var type in _types) type.Check.IsEnabled = editingEnabled;
        _import.IsEnabled = _pin.IsEnabled = _show.IsEnabled = _startup.IsEnabled = _transparency.IsEnabled = editingEnabled;
        _progress.Visibility = _busy || _services.IsMigrating || _scanCancellation is not null ? Visibility.Visible : Visibility.Collapsed;
        if (_services.IsMigrating && _services.MigrationProgress is { TotalFiles: > 0 } progress)
        {
            _progress.IsIndeterminate = false;
            _progress.Maximum = progress.TotalFiles;
            _progress.Value = Math.Clamp(progress.CompletedFiles, 0, progress.TotalFiles);
        }
        else _progress.IsIndeterminate = true;
    }
    private void AddSource(SourceFolder source)
    {
        if (_sourceRows.Any(s => s.Source.Path.Equals(source.Path, StringComparison.OrdinalIgnoreCase))) return;
        var row = new Grid(); row.ColumnDefinitions.Add(new ColumnDefinition()); row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var description = new StackPanel { Spacing = 3 };
        description.Children.Add(new TextBlock { Text = source.Path, TextWrapping = TextWrapping.Wrap, FontSize = 12 });
        description.Children.Add(new TextBlock { Text = source.Evidence + (Directory.Exists(source.Path) ? "" : " · 目录暂不可用"), TextWrapping = TextWrapping.Wrap, FontSize = 11, Opacity = .6 });
        var check = new CheckBox { Content = description, IsChecked = source.Enabled, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        var remove = new Button { Content = "移除", Padding = new Thickness(8, 4, 8, 4), VerticalAlignment = VerticalAlignment.Top };
        remove.Click += (_, _) => { if (_busy || _services.IsMigrating) return; _sources.Children.Remove(row); _sourceRows.RemoveAll(s => ReferenceEquals(s.Check, check)); };
        Grid.SetColumn(remove, 1); row.Children.Add(check); row.Children.Add(remove); _sources.Children.Add(row); _sourceRows.Add((source, check));
    }
    private async Task DiscoverAsync(IEnumerable<string>? extra = null)
    {
        if (_busy) return;
        _busy = true; UpdateBusyState();
        try
        {
            var found = await new DiscoveryService().DiscoverAsync(extra);
            if (found.Count == 0) _message.Text = "未能自动找到微信附件目录。请添加微信的保存位置或具体附件目录。";
            else AddDiscoveredSources(found);
        }
        finally { _busy = false; UpdateBusyState(); }
    }
    private void AddDiscoveredSources(IReadOnlyList<SourceFolder> found)
    {
        int added = 0;
        foreach (var source in found)
        {
            // Keep both enabled and unchecked choices. A discovered child (or
            // parent) must not introduce overlap or re-enable a user's scope.
            if (_sourceRows.Any(row => PathPolicy.IsWithin(source.Path, row.Source.Path) || PathPolicy.IsWithin(row.Source.Path, source.Path))) continue;
            AddSource(source);
            added++;
        }
        _message.Text = added == 0
            ? "检测到的目录与已有来源重合，已保留原有目录和勾选状态。"
            : $"已添加 {added} 个微信附件目录并选中，包含下级日期目录。" +
                (added < found.Count ? "其余目录与已有来源重合，保留原有目录和勾选状态。" : "");
    }
    private async Task AddFolderAsync()
    {
        var p = await PickFolderAsync(); if (p is null) return;
        p = PathPolicy.Normalize(p);
        var found = await new DiscoveryService().DiscoverAsync([p]);
        if (found.Count > 0)
        {
            AddDiscoveredSources(found);
            return;
        }
        AddSource(new SourceFolder(SourceIdentity.FromPath(p), p, "手动选择 · 请仅选择附件目录", true));
    }
    private async Task<string?> PickFolderAsync()
    {
        var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        return (await picker.PickSingleFolderAsync())?.Path;
    }
    private async Task SaveAsync()
    {
        if (_busy || _services.IsMigrating) return;
        var categories = _types.Where(t => t.Check.IsChecked == true).Select(t => t.Category).ToList();
        if (categories.Count == 0) throw new InvalidOperationException("请至少选择一种文件类型。");
        var old = _services.Settings;
        var settings = new DockSettings { SetupComplete = true, ArchiveRoot = _archive.Text, Sources = _sourceRows.Select(s => s.Source with { Enabled = s.Check.IsChecked == true }).ToList(), Categories = categories, ImportExisting = _import.IsChecked == true, Transparency = _transparency.Value, AlwaysOnTop = _pin.IsChecked == true, ShowOnLaunch = _show.IsChecked == true, RunAtLogin = _startup.IsChecked == true, X = old.X, Y = old.Y, Width = old.Width, Height = old.Height };
        _busy = true; UpdateBusyState();
        try
        {
            await _services.ApplyAsync(settings);
            try
            {
                using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
                if (settings.RunAtLogin) key.SetValue("WeChatFileDock", $"\"{Environment.ProcessPath}\" --background"); else key.DeleteValue("WeChatFileDock", false);
            }
            catch (Exception ex)
            {
                settings.RunAtLogin = old.RunAtLogin;
                SettingsStore.Save(settings);
                Diagnostics.Write("Startup registration failed", ex);
                _message.Text = "归档设置已保存，但无法更改登录启动项。请检查组织策略或权限后重试。";
                return;
            }
            _message.Text = _services.Engine?.IsRunning == true
                ? _services.Engine.IsPaused ? "设置已保存，归档保持暂停。可以关闭此窗口。" : "设置已保存，后台归档已启动。可以关闭此窗口。"
                : "设置已保存，基线扫描已取消。请再次开始归档以启动监控。";
            if (_services.ArchiveMigrationSummary.Length > 0) _message.Text = _services.ArchiveMigrationSummary + "\n" + _message.Text;
            await UpdateStatisticsAsync();
        }
        finally { _busy = false; UpdateBusyState(); }
    }
    private async Task ScanAsync()
    {
        if (_scanCancellation is not null) return;
        _scanCancellation = new CancellationTokenSource(); _progress.Visibility = Visibility.Visible;
        var engine = _services.Engine;
        EventHandler<ScanProgress> progress = (_, p) => DispatcherQueue.TryEnqueue(() =>
        {
            if (_scanCancellation is not null && ReferenceEquals(_services.Engine, engine) && p.IsScanning && engine?.CurrentScanProgress.IsScanning == true)
                _message.Text = $"扫描发现 {p.Discovered} 个文件 · {engine?.PendingCount ?? 0} 个等待处理";
        });
        if (engine is not null) engine.ScanProgressChanged += progress;
        try { await _services.ScanAsync(_scanCancellation.Token); _message.Text = _services.Status; await UpdateStatisticsAsync(); }
        finally { if (engine is not null) engine.ScanProgressChanged -= progress; _scanCancellation.Dispose(); _scanCancellation = null; UpdateBusyState(); }
    }
    private async Task UpdateStatisticsAsync()
    {
        var stats = await _services.Store.StatisticsAsync();
        _stats.Text = $"{stats.Count} 个归档 · {FileItemViewModel.FormatSize(stats.TotalBytes)} · {stats.FailedCount} 个待处理 · {stats.IgnoredCount} 个忽略标记";
    }
}
