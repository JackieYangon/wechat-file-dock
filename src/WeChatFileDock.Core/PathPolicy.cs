namespace WeChatFileDock.Core;

public static class PathPolicy
{
    public static string Normalize(string path) => System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(path));
    public static bool IsWithin(string child, string parent)
    {
        child = Normalize(child); parent = Normalize(parent);
        return child.Equals(parent, StringComparison.OrdinalIgnoreCase) ||
            child.StartsWith(System.IO.Path.EndsInDirectorySeparator(parent) ? parent : parent + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }
    public static void RejectLinks(string path)
    {
        string? current = Normalize(path);
        while (current != null)
        {
            if ((Directory.Exists(current) || File.Exists(current)) &&
                (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("目录包含符号链接或目录联接；请选择实际目录以避免循环归档。");
            current = System.IO.Path.GetDirectoryName(current);
        }
    }
    public static void Validate(string archiveRoot, IEnumerable<SourceFolder> sources)
    {
        RejectLinks(archiveRoot);
        var enabled=sources.Where(s=>s.Enabled).ToArray();
        for(int i=0;i<enabled.Length;i++) for(int j=i+1;j<enabled.Length;j++)
            if(IsWithin(enabled[i].Path,enabled[j].Path) || IsWithin(enabled[j].Path,enabled[i].Path))
                throw new ArgumentException("多个来源目录不能相同或互相包含；请只选择需要监控的最小范围。");
        foreach (var source in sources.Where(s => s.Enabled))
        {
            RejectLinks(source.Path);
            if (IsWithin(source.Path, archiveRoot) || IsWithin(archiveRoot, source.Path))
                throw new ArgumentException("归档目录与来源目录不能相同或互相包含。");
        }
    }
    public static string SafeName(string value)
    {
        var invalid = System.IO.Path.GetInvalidFileNameChars();
        string result = new(value.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        return string.IsNullOrWhiteSpace(result.Trim('.',' ')) ? "file" : result.TrimEnd('.', ' ');
    }
    public static bool IsTemporaryOrThumbnail(string path)
    {
        string ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
        if (new[] { ".tmp", ".temp", ".part", ".partial", ".crdownload", ".download", ".db", ".db-wal", ".db-shm", ".ini", ".log" }.Contains(ext)) return true;
        string name = System.IO.Path.GetFileNameWithoutExtension(path);
        if (name.EndsWith("_thumb", StringComparison.OrdinalIgnoreCase) || name.EndsWith("_t", StringComparison.OrdinalIgnoreCase)) return true;
        return path.Split(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar)
            .Any(s => s.Equals("Thumb", StringComparison.OrdinalIgnoreCase) || s.Equals("Thumbnails", StringComparison.OrdinalIgnoreCase) || s.Equals("Cache", StringComparison.OrdinalIgnoreCase));
    }
    public static IEnumerable<string> EnumerateFiles(string root, Action<Exception>? onError = null, CancellationToken token = default)
    {
        var pending = new Stack<string>(); pending.Push(root);
        while (pending.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var directory = pending.Pop();
            string[] entries;
            try
            {
                RejectLinks(directory);
                entries = Directory.GetFileSystemEntries(directory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { onError?.Invoke(ex); continue; }
            foreach (var entry in entries)
            {
                token.ThrowIfCancellationRequested();
                FileAttributes attributes;
                try { attributes = File.GetAttributes(entry); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { onError?.Invoke(ex); continue; }
                if ((attributes & FileAttributes.ReparsePoint) != 0 || IsTemporaryOrThumbnail(entry)) continue;
                if ((attributes & FileAttributes.Directory) != 0) pending.Push(entry); else yield return entry;
            }
        }
    }
}

