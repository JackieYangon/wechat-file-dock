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
        var enabled=sources.Where(s=>s.Enabled).ToArray();
        // Check supported syntax before querying links or existence. Keys are for
        // this overlap check only; never persist them as source identities/paths.
        var archiveKey=OverlapComparisonKey(archiveRoot);
        var sourceKeys=enabled.Select(s=>OverlapComparisonKey(s.Path)).ToArray();
        RejectLinks(archiveRoot);
        for(int i=0;i<enabled.Length;i++) for(int j=i+1;j<enabled.Length;j++)
            if(IsWithin(sourceKeys[i],sourceKeys[j]) || IsWithin(sourceKeys[j],sourceKeys[i]))
                throw new ArgumentException("多个来源目录不能相同或互相包含；请只选择需要监控的最小范围。");
        for(int i=0;i<enabled.Length;i++)
        {
            RejectLinks(enabled[i].Path);
            if(IsWithin(sourceKeys[i],archiveKey) || IsWithin(archiveKey,sourceKeys[i]))
                throw new ArgumentException("归档目录与来源目录不能相同或互相包含。");
        }
    }

    internal static string OverlapComparisonKey(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if(!OperatingSystem.IsWindows()) return Normalize(path);
        if(!LooksLikeDevicePath(path))
        {
            path=Normalize(path);
            if(!LooksLikeDevicePath(path)) return path;
        }
        if(!path.StartsWith(@"\\?\",StringComparison.Ordinal)) throw UnsupportedDevicePath();
        string rest=path[4..], comparison, components;
        if(rest.Length>=3 && char.IsAsciiLetter(rest[0]) && rest[1]==':' && rest[2]=='\\')
        {
            comparison=rest;
            components=rest[3..];
        }
        else if(rest.StartsWith(@"UNC\",StringComparison.OrdinalIgnoreCase))
        {
            components=rest[4..];
            var shareSeparator=components.IndexOf('\\');
            if(shareSeparator<=0 || shareSeparator==components.Length-1) throw UnsupportedDevicePath();
            comparison=@"\\"+components;
        }
        else throw UnsupportedDevicePath();

        // Extended syntax bypasses ordinary Win32 normalization. Strip only the
        // namespace of a safe component sequence, never normalize . / .., trailing
        // dots/spaces or device names into a potentially different directory.
        if(components.Length>0)
        {
            var parts=components.Split('\\');
            int count=parts.Length-(parts[^1].Length==0 ? 1 : 0);
            if(count==0) throw UnsupportedDevicePath();
            for(int i=0;i<count;i++)
            {
                var component=parts[i];
                if(component.Length==0 || component.EndsWith('.') || component.EndsWith(' ') ||
                    component.IndexOfAny(Path.GetInvalidFileNameChars())>=0 || IsDosDeviceComponent(component))
                    throw UnsupportedDevicePath();
            }
        }
        return Normalize(comparison);
    }

    private static bool LooksLikeDevicePath(string path)
    {
        static bool Separator(char c)=>c is '\\' or '/';
        return path.StartsWith(@"\??",StringComparison.Ordinal) ||
            (path.Length>=3 && Separator(path[0]) && Separator(path[1]) && path[2] is '?' or '.');
    }

    private static bool IsDosDeviceComponent(string component)
    {
        int dot=component.IndexOf('.');
        string name=(dot<0 ? component : component[..dot]).TrimEnd(' ');
        if(name.Equals("CON",StringComparison.OrdinalIgnoreCase) || name.Equals("PRN",StringComparison.OrdinalIgnoreCase) ||
            name.Equals("AUX",StringComparison.OrdinalIgnoreCase) || name.Equals("NUL",StringComparison.OrdinalIgnoreCase) ||
            name.Equals("CONIN$",StringComparison.OrdinalIgnoreCase) || name.Equals("CONOUT$",StringComparison.OrdinalIgnoreCase)) return true;
        return name.Length==4 && (name.StartsWith("COM",StringComparison.OrdinalIgnoreCase) || name.StartsWith("LPT",StringComparison.OrdinalIgnoreCase)) &&
            (name[3] is >= '1' and <= '9' or '¹' or '²' or '³');
    }

    private static ArgumentException UnsupportedDevicePath() =>
        new("此设备路径格式暂不支持。请选择普通盘符或网络共享目录；设备路径不能包含 .、..、尾部点或空格。");
    public static string SafeName(string value)
    {
        var invalid = System.IO.Path.GetInvalidFileNameChars();
        string result = new(value.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        return string.IsNullOrWhiteSpace(result.Trim('.',' ')) ? "file" : result.TrimEnd('.', ' ');
    }
    public static bool IsTemporaryOrThumbnail(string path) => IsTemporaryOrThumbnail(path, Directory.Exists(path));
    public static bool IsTemporaryOrThumbnail(string path, bool isDirectory)
    {
        if (path.Split(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar)
            .Any(s => s.Equals("Thumb", StringComparison.OrdinalIgnoreCase) || s.Equals("Thumbnails", StringComparison.OrdinalIgnoreCase) || s.Equals("Cache", StringComparison.OrdinalIgnoreCase))) return true;
        // Ordinary directories can have file-looking names. Only known cache
        // directories are pruned; file suffix rules must not hide their contents.
        if (isDirectory) return false;
        string ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
        if (new[] { ".tmp", ".temp", ".part", ".partial", ".crdownload", ".download", ".db", ".db-wal", ".db-shm", ".ini", ".log" }.Contains(ext)) return true;
        string name = System.IO.Path.GetFileNameWithoutExtension(path);
        // Keep the thumbnail heuristic for images and WeChat image-cache DAT
        // files, without silently dropping documents with the same name suffix.
        bool imageOrCache = ext is ".jpg" or ".jpeg" or ".png" or ".gif" or ".bmp" or ".webp" or ".tif" or ".tiff" or ".heic" or ".heif" or ".avif" or ".dat";
        return imageOrCache && (name.EndsWith("_thumb", StringComparison.OrdinalIgnoreCase) || name.EndsWith("_t", StringComparison.OrdinalIgnoreCase));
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
                bool isDirectory = (attributes & FileAttributes.Directory) != 0;
                if ((attributes & FileAttributes.ReparsePoint) != 0 || IsTemporaryOrThumbnail(entry, isDirectory)) continue;
                if (isDirectory) pending.Push(entry); else yield return entry;
            }
        }
    }
}

