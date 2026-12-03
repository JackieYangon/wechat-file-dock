using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WeChatFileDock.App.Services;
using WeChatFileDock.Core;
using WeChatFileDock.Core.Updates;

namespace WeChatFileDock.App;

public partial class App
{
    private readonly UpdatePreferencesStore _updatePreferencesStore = new();
    private readonly GitHubUpdateClient _updateClient = new();
    private readonly PortableUpdateInstaller _updateInstaller = new();
    private readonly CancellationTokenSource _updateLifetime = new();
    private UpdatePreferences? _updatePreferences;
    private DispatcherTimer? _updateTimer;
    private bool _checkingUpdate;
    private Action? _afterSafeShutdown;
    public event EventHandler? UpdateStatusChanged;
    public string UpdateStatus { get; private set; } = "检查正式版本，确认后才会下载并更新。";
    public static Version CurrentVersion => typeof(App).Assembly.GetName().Version ?? new Version(0, 0, 0);
    public static string CurrentVersionText => CurrentVersion.ToString(3);

    public bool AutomaticUpdateChecks
    {
        get
        {
            EnsureUpdatePreferences();
            return _updatePreferences?.AutomaticChecks == true;
        }
    }

    private void EnsureUpdatePreferences()
    {
        if (_updatePreferences is not null) return;
        try { _updatePreferences = _updatePreferencesStore.Load(); }
        catch (Exception ex)
        {
            Diagnostics.Write("Read update preferences failed", ex);
            SetUpdateStatus("无法读取更新设置。可稍后重新检查，文件归档不受影响。");
        }
    }

    public void SetAutomaticUpdateChecks(bool enabled)
    {
        EnsureUpdatePreferences();
        if (_updatePreferences is null) throw new IOException("更新设置暂时不可读，请稍后重试。");
        var next = new UpdatePreferences { AutomaticChecks = enabled, LastAttemptUtc = _updatePreferences.LastAttemptUtc, LastPromptedVersion = _updatePreferences.LastPromptedVersion };
        _updatePreferencesStore.Save(next);
        _updatePreferences = next;
        SetUpdateStatus(enabled ? "已开启每天自动检查；落后至少 3 个正式版本时提醒。" : "已关闭自动检查，仍可手动检查更新。");
    }

    private void SetUpdateStatus(string message)
    {
        UpdateStatus = message;
        UpdateStatusChanged?.Invoke(this, EventArgs.Empty);
    }

    private void StartUpdateChecks()
    {
        EnsureUpdatePreferences();
        _updateTimer = new DispatcherTimer { Interval = TimeSpan.FromHours(1) };
        _updateTimer.Tick += async (_, _) => await CheckForUpdatesAsync(manual: false);
        _updateTimer.Start();
        _ = CheckAfterStartupAsync();
    }

    private async Task CheckAfterStartupAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(10), _updateLifetime.Token);
            await CheckForUpdatesAsync(manual: false);
        }
        catch (OperationCanceledException) { }
    }

    public async Task CheckForUpdatesAsync(Window? owner = null, bool manual = true)
    {
        if (_exiting || _checkingUpdate) return;
        EnsureUpdatePreferences();
        if (_updatePreferences is null || (!manual && !_updatePreferences.ShouldCheck(DateTimeOffset.UtcNow))) return;
        _checkingUpdate = true;
        try
        {
            // Persist before the request so failures and restarts do not cause a
            // request loop. This file is independent of archive/window settings.
            var attempted = new UpdatePreferences { AutomaticChecks = _updatePreferences.AutomaticChecks, LastAttemptUtc = DateTimeOffset.UtcNow, LastPromptedVersion = _updatePreferences.LastPromptedVersion };
            _updatePreferencesStore.Save(attempted);
            _updatePreferences = attempted;
            SetUpdateStatus("正在检查更新…");
            var release = await _updateClient.CheckAsync(CurrentVersion, _updateLifetime.Token);
            if (_exiting) return;
            if (release is null) { SetUpdateStatus($"当前 v{CurrentVersionText} 已是最新正式版。"); return; }
            SetUpdateStatus($"发现 {release.Tag}，当前 v{CurrentVersionText}，相差 {release.NewerReleaseCount} 个正式版本。");
            if (!manual && (!_updatePreferences.AutomaticChecks || release.NewerReleaseCount < 3 || _updatePreferences.LastPromptedVersion == release.Tag)) return;
            if (_dock?.Library.IsDragging == true || _manager?.Library.IsDragging == true) return;

            if (owner?.Content is not FrameworkElement { XamlRoot: not null })
            {
                if (_dock is null) return;
                _dock.ShowDock();
                owner = _dock;
            }
            if (owner.Content is not FrameworkElement content || content.XamlRoot is null) return;
            if (!manual)
            {
                _updatePreferences.LastPromptedVersion = release.Tag;
                _updatePreferencesStore.Save(_updatePreferences);
            }
            var confirmation = new ContentDialog
            {
                XamlRoot = content.XamlRoot,
                Title = $"更新到 {release.Tag}？",
                Content = $"当前版本 v{CurrentVersionText}，有 {release.NewerReleaseCount} 个更新的正式版本。\n\n将下载约 {release.Size / 1024d / 1024d:F1} MB，校验后保存归档任务、关闭程序并更新重启。设置和已归档文件会保留。",
                PrimaryButtonText = "下载并重启更新", SecondaryButtonText = "查看版本说明", CloseButtonText = "稍后",
                DefaultButton = ContentDialogButton.Close
            };
            var decision = await confirmation.ShowAsync();
            if (decision == ContentDialogResult.Secondary)
            {
                Process.Start(new ProcessStartInfo(release.PageUri.AbsoluteUri) { UseShellExecute = true });
                return;
            }
            // No package request, filesystem preparation, or helper launch can
            // occur until the user presses the explicit confirmation button.
            if (decision != ContentDialogResult.Primary || _exiting) return;
            await DownloadAndUpdateAsync(release, content.XamlRoot);
        }
        catch (OperationCanceledException) { if (!_exiting) SetUpdateStatus("已取消更新，当前版本继续运行。"); }
        catch (Exception ex)
        {
            Diagnostics.Write("Update operation failed", ex);
            if (!_exiting) SetUpdateStatus("更新未完成：" + ex.Message);
        }
        finally { _checkingUpdate = false; }
    }

    private async Task DownloadAndUpdateAsync(UpdateRelease release, XamlRoot xamlRoot)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(_updateLifetime.Token);
        var status = new TextBlock { Text = "正在下载更新…", TextWrapping = TextWrapping.Wrap };
        var bar = new ProgressBar { Minimum = 0, Maximum = 100, Value = 0 };
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(status); panel.Children.Add(bar);
        var progressDialog = new ContentDialog { XamlRoot = xamlRoot, Title = $"下载 {release.Tag}", Content = panel, CloseButtonText = "取消" };
        progressDialog.CloseButtonClick += (_, _) => cancel.Cancel();
        var shown = progressDialog.ShowAsync().AsTask();
        var workRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WeChatFileDockUpdates");
        var work = Path.Combine(workRoot, Guid.NewGuid().ToString("N"));
        bool handedToHelper = false;
        bool dialogHidden = false;
        Process? helper = null;
        try
        {
            Directory.CreateDirectory(work);
            var progress = new Progress<double>(fraction => { bar.Value = Math.Clamp(fraction * 100, 0, 100); status.Text = $"正在下载更新… {bar.Value:F0}%"; });
            var zip = await _updateClient.DownloadAsync(release, work, progress, cancel.Token);
            status.Text = "正在校验并准备更新…"; bar.IsIndeterminate = true;
            using var parent = Process.GetCurrentProcess();
            var plan = await _updateInstaller.PrepareAsync(zip, release.Sha256, release.Version, AppContext.BaseDirectory,
                work, SettingsStore.DataDirectory, Environment.ProcessId, parent.StartTime.ToUniversalTime().Ticks, cancel.Token);
            cancel.Token.ThrowIfCancellationRequested();
            if (_dock?.Library.IsDragging == true || _manager?.Library.IsDragging == true)
                throw new InvalidOperationException("请结束文件拖放后再重试更新。");
            progressDialog.Hide(); dialogHidden = true; await shown;

            var start = new ProcessStartInfo(plan.StagedExePath) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(plan.StagedExePath)! };
            start.ArgumentList.Add("--apply-update"); start.ArgumentList.Add(plan.ManifestPath);
            start.ArgumentList.Add("--data-dir"); start.ArgumentList.Add(SettingsStore.DataDirectory);
            helper = Process.Start(start) ?? throw new IOException("无法启动更新程序。");
            var wait = Stopwatch.StartNew();
            while (!PortableUpdateInstaller.IsHelperReady(plan) && wait.Elapsed < TimeSpan.FromSeconds(15))
            {
                if (helper.HasExited) throw new IOException("更新程序未能启动，请查看诊断日志。");
                await Task.Delay(100, cancel.Token);
            }
            if (!PortableUpdateInstaller.IsHelperReady(plan)) throw new IOException("更新程序响应超时，当前版本继续运行。");
            cancel.Token.ThrowIfCancellationRequested();
            if (_dock?.Library.IsDragging == true || _manager?.Library.IsDragging == true)
                throw new InvalidOperationException("请结束文件拖放后再重试更新。");
            handedToHelper = true;
            _afterSafeShutdown = () => PortableUpdateInstaller.ApproveShutdown(plan);
            SetUpdateStatus("正在保存归档任务，完成后将更新并重启…");
            await ExitAsync();
        }
        finally
        {
            try
            {
                if (!dialogHidden) progressDialog.Hide();
                await shown;
            }
            finally
            {
                try
                {
                    if (!handedToHelper)
                    {
                        // Only our unapproved helper is stopped. The absence of
                        // the shutdown gate prevents installation changes.
                        try
                        {
                            if (helper is { HasExited: false })
                            {
                                try { helper.Kill(); }
                                catch (InvalidOperationException) when (helper.HasExited) { }
                                await helper.WaitForExitAsync();
                            }
                        }
                        catch (Exception ex) { Diagnostics.Write("Unapproved update helper cleanup failed", ex); }
                        CleanOwnedUpdateWork(workRoot, work);
                    }
                }
                finally { helper?.Dispose(); }
            }
        }
    }

    private static void CleanOwnedUpdateWork(string root, string directory)
    {
        try
        {
            if (!Directory.Exists(directory)) return;
            var full = Path.GetFullPath(directory);
            if (!string.Equals(Path.GetDirectoryName(full), Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase) ||
                !Guid.TryParseExact(Path.GetFileName(full), "N", out _)) return;
            PathPolicy.RejectLinks(full);
            if (Directory.EnumerateFileSystemEntries(full, "*", SearchOption.AllDirectories).Any(path => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)) return;
            Directory.Delete(full, recursive: true);
        }
        catch (Exception ex) { Diagnostics.Write("Could not remove unused update download", ex); }
    }
}
