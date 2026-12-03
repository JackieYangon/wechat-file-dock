using System.Diagnostics;
using WeChatFileDock.Core;
using WeChatFileDock.Core.Updates;

namespace WeChatFileDock.App.Services;

internal static class UpdateBootstrap
{
    public static int RunHelper(string[] args)
    {
        var applied = false;
        try
        {
            if (args.Length != 4) throw new ArgumentException("更新助手启动参数不完整，请在程序内重新检查更新。");
            var manifestPath = RequiredPath(args, "--apply-update");
            var dataDirectory = RequiredPath(args, "--data-dir");
            PortableUpdateManifest manifest;
            // ReadManifest and ApplyAsync both read the plan. Keep its bytes pinned
            // until replacement completes so both use the same validated profile.
            using (var plan = new FileStream(manifestPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                manifest = PortableUpdateInstaller.ReadManifest(manifestPath);
                if (!SamePath(AppContext.BaseDirectory, manifest.StagingDirectory))
                    throw new InvalidOperationException("更新助手必须从已校验的新版本完整目录启动。");
                if (!SamePath(dataDirectory, manifest.DataDirectory) || !SamePath(SettingsStore.DataDirectory, manifest.DataDirectory))
                    throw new InvalidOperationException("更新使用的配置目录与原程序不一致，已取消更新。");
                Diagnostics.Write("Portable update helper validated; waiting for the original process to exit normally");
                new PortableUpdateInstaller().ApplyAsync(manifestPath).GetAwaiter().GetResult();
                applied = true;
            }

            var start = new ProcessStartInfo(Path.Combine(manifest.InstallDirectory, PortableUpdateInstaller.ApplicationName))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = manifest.InstallDirectory
            };
            foreach (var argument in new[] { "--data-dir", dataDirectory, "--update-completed", manifestPath })
                start.ArgumentList.Add(argument);
            using var restarted = Process.Start(start) ?? throw new IOException("无法重新打开更新后的程序。");
            Diagnostics.Write("Portable update applied; updated application launched");
            return 0;
        }
        catch (Exception error)
        {
            var message = applied
                ? "更新已完成，但无法重新打开程序。请从原目录启动微信文件坞。"
                : "未能完成更新。请保留更新材料，并在原程序中重新检查更新。";
            StartupFailure.Report(error, "Portable update helper failed", operationMessage: message + "\n" + error.Message);
            return 1;
        }
    }

    public static bool WaitForInstallation(bool showDialog = true)
    {
        var wait = Stopwatch.StartNew();
        while (PortableUpdateInstaller.IsInstallationLocked(AppContext.BaseDirectory))
        {
            if (wait.Elapsed >= TimeSpan.FromMilliseconds(800))
            {
                StartupFailure.Report(new IOException("Portable update replacement is in progress."),
                    "Application startup deferred during update", showDialog,
                    "微信文件坞正在更新，请稍后重新打开。更新完成后程序会自动启动。");
                return false;
            }
            Thread.Sleep(100);
        }
        return true;
    }

    public static async Task CleanupCompletedAsync(string[] args)
    {
        if (!args.Contains("--update-completed")) return;
        try
        {
            // The caller has already opened the updated UI successfully. Do not
            // block that UI while waiting for the staged helper or deleting files.
            await Task.Run(async () =>
            {
                var manifestPath = RequiredPath(args, "--update-completed");
                var manifest = PortableUpdateInstaller.ReadManifest(manifestPath);
                var receipt = PortableUpdateInstaller.ReadAppliedReceipt(manifestPath);
                if (!SamePath(AppContext.BaseDirectory, manifest.InstallDirectory) ||
                    !SamePath(RequiredPath(args, "--data-dir"), manifest.DataDirectory) ||
                    !SamePath(SettingsStore.DataDirectory, manifest.DataDirectory))
                    throw new InvalidOperationException("The completed update does not match this installation and profile.");

                var executable = Path.Combine(AppContext.BaseDirectory, PortableUpdateInstaller.ApplicationName);
                PathPolicy.RejectLinks(executable);
                var productVersion = FileVersionInfo.GetVersionInfo(executable).ProductVersion?.Split('+')[0];
                if (!Version.TryParse(productVersion, out var currentVersion) ||
                    Comparable(currentVersion) != Comparable(Version.Parse(manifest.TargetVersion)))
                    throw new InvalidOperationException("The running application does not match the completed update version.");

                var work = Path.GetDirectoryName(PathPolicy.Normalize(manifest.TransactionDirectory))
                    ?? throw new InvalidOperationException("The completed update has no work directory.");
                var allowed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WeChatFileDockUpdates");
                var directoryName = Path.GetFileName(work);
                if (!SamePath(Path.GetDirectoryName(work) ?? "", allowed) ||
                    !(Guid.TryParseExact(directoryName, "N", out _) || Guid.TryParseExact(directoryName, "D", out _)))
                    throw new InvalidOperationException("Update cleanup is restricted to its private GUID work directory.");

                await WaitForHelperExitAsync(receipt);
                // Verify the final absolute deletion target and every entry without
                // following junctions. Failed or foreign update material stays put.
                PathPolicy.RejectLinks(work);
                var transactions = Directory.GetDirectories(work);
                if (transactions.Length != 1 || !SamePath(transactions[0], manifest.TransactionDirectory))
                    throw new InvalidOperationException("The work directory contains another or unexpected transaction.");
                RejectLinkedEntries(work);
                Directory.Delete(work, recursive: true);
                Diagnostics.Write("Completed portable update material cleaned after the updated application launched");
            });
        }
        catch (Exception error)
        {
            // Cleanup is optional; preserve remaining material and keep the newly
            // started application usable if another process still holds a file.
            Diagnostics.Write("Completed update material retained; cleanup was not safe or available", error);
        }
    }

    private static async Task WaitForHelperExitAsync(PortableUpdateApplied receipt)
    {
        if (receipt.HelperPid == Environment.ProcessId)
            throw new InvalidOperationException("The update helper cannot clean its own running directory.");
        Process helper;
        try { helper = Process.GetProcessById(receipt.HelperPid); }
        catch (ArgumentException) { return; } // The exact helper has already exited.
        using (helper)
        {
            if (helper.HasExited) return;
            if (helper.StartTime.ToUniversalTime().Ticks != receipt.HelperStartUtcTicks) return; // Reused PID.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await helper.WaitForExitAsync(timeout.Token);
        }
    }

    private static void RejectLinkedEntries(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var directory))
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Update cleanup found a symbolic link or directory junction.");
                if ((attributes & FileAttributes.Directory) != 0) pending.Push(entry);
            }
        }
    }

    private static Version Comparable(Version version)
        => new(version.Major, version.Minor, Math.Max(0, version.Build), Math.Max(0, version.Revision));

    private static string RequiredPath(string[] args, string option)
    {
        var index = Array.IndexOf(args, option);
        if (index < 0 || args.Count(argument => argument == option) != 1 || index + 1 >= args.Length ||
            string.IsNullOrWhiteSpace(args[index + 1]) || args[index + 1].StartsWith("--", StringComparison.Ordinal) ||
            !Path.IsPathFullyQualified(args[index + 1]))
            throw new ArgumentException("更新助手缺少有效的绝对路径参数：" + option);
        return PathPolicy.Normalize(args[index + 1]);
    }

    private static bool SamePath(string first, string second)
        => PathPolicy.Normalize(first).Equals(PathPolicy.Normalize(second), StringComparison.OrdinalIgnoreCase);
}
