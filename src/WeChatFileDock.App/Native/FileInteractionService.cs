using System.Diagnostics;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace WeChatFileDock.App.Native;

/// <summary>Every operation receives a completed archive path, never a WeChat source path.</summary>
public static class FileInteractionService
{
    public static void Open(string archivePath)
    {
        EnsureFile(archivePath);
        Process.Start(new ProcessStartInfo(archivePath) { UseShellExecute = true });
    }

    public static void Reveal(string archivePath)
    {
        EnsureFile(archivePath);
        // Windows filenames cannot contain quotes; no shell interprets this argument.
        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{Path.GetFullPath(archivePath)}\"") { UseShellExecute = true });
    }

    public static async Task PopulatePackageAsync(DataPackage package, IEnumerable<string> archivePaths)
    {
        var paths = archivePaths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (paths.Length == 0) throw new InvalidOperationException("请先选择已归档的文件。");
        var items = new List<IStorageItem>(paths.Length);
        foreach (var path in paths)
        {
            EnsureFile(path);
            items.Add(await StorageFile.GetFileFromPathAsync(Path.GetFullPath(path)));
        }
        package.RequestedOperation = DataPackageOperation.Copy;
        package.SetStorageItems(items, true);
    }

    public static async Task CopyFilesAsync(IEnumerable<string> archivePaths)
    {
        var package = new DataPackage();
        await PopulatePackageAsync(package, archivePaths);
        Clipboard.SetContent(package);
        Clipboard.Flush();
    }

    public static void CopyPaths(IEnumerable<string> archivePaths)
    {
        var paths = archivePaths.ToArray();
        if (paths.Length == 0) throw new InvalidOperationException("请先选择已归档的文件。");
        foreach (var path in paths) EnsureFile(path);
        var package = new DataPackage();
        package.SetText(string.Join(Environment.NewLine, paths.Select(Path.GetFullPath)));
        Clipboard.SetContent(package);
        Clipboard.Flush();
    }

    private static void EnsureFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            throw new FileNotFoundException("归档副本不存在，可能已被移动或删除。请重新扫描或重新导入。", path);
    }
}
