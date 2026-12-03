
using System.Text;

namespace WeChatFileDock.Core;

public sealed class DiscoveryService
{
    private const string StorageHintFile = "98ae43cd6a1870deb10154bfed5f9eb6.ini";
    private const int MaximumHintBytes = 4096;
    private readonly string _documents, _profile, _configuration;
    private static readonly (string Name, string Label)[] ModernFolders =
        [("file", "文件"), ("video", "视频"), ("attach", "图片与附件")];
    private static readonly (string Name, string Label)[] LegacyFolders =
        [("File", "文件"), ("Image", "图片"), ("Video", "视频"), ("Voice", "语音")];

    public DiscoveryService() : this(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Tencent", "xwechat", "config")) { }

    // Isolated tests supply every location; they never discover the host's accounts.
    internal DiscoveryService(string documentsDirectory, string userProfileDirectory, string configurationDirectory)
        => (_documents, _profile, _configuration) = (documentsDirectory, userProfileDirectory, configurationDirectory);

    public Task<IReadOnlyList<SourceFolder>> DiscoverAsync(IEnumerable<string>? extraRoots = null)
    {
        var supplied = extraRoots?.ToArray();
        return Task.Run<IReadOnlyList<SourceFolder>>(() =>
        {
            // An explicit scope must never silently widen to another account or
            // the machine's default directories (also useful for isolated tools).
            if (supplied is not null) return DiscoverScopes(supplied, "已识别微信目录");

            // WeChat 4.x stores a data-directory parent in a small path-only INI.
            // Require an existing attachment layout before preferring the hint.
            // The installation path is unrelated to the stored attachments.
            foreach (var hint in ReadStorageHints())
            {
                var configured = DiscoverScopes([hint], "微信保存位置");
                if (configured.Count > 0) return configured;
            }

            var defaults = new List<string>();
            if (!string.IsNullOrWhiteSpace(_documents))
            {
                defaults.Add(Path.Combine(_documents, "xwechat_files"));
                defaults.Add(Path.Combine(_documents, "WeChat Files"));
            }
            if (!string.IsNullOrWhiteSpace(_profile)) defaults.Add(Path.Combine(_profile, "xwechat_files"));
            return DiscoverScopes(defaults, "微信默认保存位置");
        });
    }

    private IEnumerable<string> ReadStorageHints()
    {
        string[] files;
        try
        {
            if (string.IsNullOrWhiteSpace(_configuration) || !Directory.Exists(_configuration)) yield break;
            PathPolicy.RejectLinks(_configuration);
            files = Directory.GetFiles(_configuration, "*.ini", SearchOption.TopDirectoryOnly)
                .OrderBy(path => Path.GetFileName(path).Equals(StorageHintFile, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(path => path, StringComparer.OrdinalIgnoreCase).Take(64).ToArray();
        }
        catch (Exception error) when (IsDiscoveryFailure(error)) { yield break; }

        foreach (var file in files)
        {
            string? hint = null;
            try
            {
                PathPolicy.RejectLinks(file);
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (stream.Length is <= 0 or > MaximumHintBytes) continue;
                byte[] bytes = new byte[checked((int)stream.Length)];
                stream.ReadExactly(bytes);
                if (stream.ReadByte() != -1) continue;
                hint = DecodePath(bytes);
            }
            catch (Exception error) when (IsDiscoveryFailure(error)) { }
            if (hint is not null) yield return hint;
        }
    }

    private static string? DecodePath(byte[] bytes)
    {
        // Reject UTF-32 rather than accepting its UTF-16 prefix and embedded NULs.
        if (bytes.Length >= 4 && ((bytes[0] == 0xFF && bytes[1] == 0xFE && bytes[2] == 0 && bytes[3] == 0) ||
            (bytes[0] == 0 && bytes[1] == 0 && bytes[2] == 0xFE && bytes[3] == 0xFF))) return null;
        Encoding encoding = new UTF8Encoding(false, true);
        int offset = 0;
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) offset = 3;
        else if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) { encoding = new UnicodeEncoding(false, true, true); offset = 2; }
        else if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF) { encoding = new UnicodeEncoding(true, true, true); offset = 2; }
        string value = encoding.GetString(bytes, offset, bytes.Length - offset).Trim();
        if (value.Length == 0 || value.Any(char.IsControl) || !Path.IsPathFullyQualified(value)) return null;
        return PathPolicy.Normalize(value);
    }

    private static IReadOnlyList<SourceFolder> DiscoverScopes(IEnumerable<string> roots, string evidence)
    {
        var found = new Dictionary<string, SourceFolder>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in roots)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(raw) || !Path.IsPathFullyQualified(raw)) continue;
                string root = PathPolicy.Normalize(raw);
                if (!Directory.Exists(root)) continue;
                PathPolicy.RejectLinks(root);
                var name = Path.GetFileName(root);
                var parentName = Path.GetFileName(Path.GetDirectoryName(root));
                (string Name, string Label)[] knownLeaf = parentName?.Equals("msg", StringComparison.OrdinalIgnoreCase) == true ? ModernFolders :
                    parentName?.Equals("FileStorage", StringComparison.OrdinalIgnoreCase) == true ? LegacyFolders : [];
                var leaf = knownLeaf.FirstOrDefault(folder => folder.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (leaf.Name is not null) { Add(root, leaf.Label); continue; }
                if (name.Equals("msg", StringComparison.OrdinalIgnoreCase)) { InspectContainer(root, ModernFolders); continue; }
                if (name.Equals("FileStorage", StringComparison.OrdinalIgnoreCase)) { InspectContainer(root, LegacyFolders); continue; }

                // Inspect this account/root and one account-directory level only.
                // A configured parent may contain a named data root one level down.
                InspectDataRoot(root);
                foreach (var dataName in new[] { "xwechat_files", "WeChat Files" })
                    InspectDataRoot(Path.Combine(root, dataName));
            }
            catch (Exception error) when (IsDiscoveryFailure(error)) { }
        }
        return found.Values.OrderBy(source => source.Path, StringComparer.OrdinalIgnoreCase).ToArray();

        void InspectDataRoot(string root)
        {
            try
            {
                if (!Directory.Exists(root)) return;
                PathPolicy.RejectLinks(root);
                InspectAccount(root);
                foreach (var account in Directory.GetDirectories(root)) InspectAccount(account);
            }
            catch (Exception error) when (IsDiscoveryFailure(error)) { }
        }
        void InspectAccount(string account)
        {
            try
            {
                PathPolicy.RejectLinks(account);
                InspectContainer(Path.Combine(account, "msg"), ModernFolders);
                InspectContainer(Path.Combine(account, "FileStorage"), LegacyFolders);
            }
            catch (Exception error) when (IsDiscoveryFailure(error)) { }
        }
        void InspectContainer(string container, (string Name, string Label)[] folders)
        {
            foreach (var folder in folders) Add(Path.Combine(container, folder.Name), folder.Label);
        }
        void Add(string candidate, string label)
        {
            try
            {
                if (!Directory.Exists(candidate)) return;
                PathPolicy.RejectLinks(candidate);
                var path = PathPolicy.Normalize(candidate);
                // Recognized leaves normally cannot overlap; retain that contract
                // for unusually nested manually supplied structures too.
                if (found.Keys.Any(existing => PathPolicy.IsWithin(path, existing))) return;
                foreach (var existing in found.Keys.Where(existing => PathPolicy.IsWithin(existing, path)).ToArray()) found.Remove(existing);
                found[path] = new SourceFolder(SourceIdentity.FromPath(path), path, evidence + " · " + label + "（包含日期等所有子目录）", true);
            }
            catch (Exception error) when (IsDiscoveryFailure(error)) { }
        }
    }

    private static bool IsDiscoveryFailure(Exception error) => error is IOException or UnauthorizedAccessException or
        ArgumentException or NotSupportedException or System.Security.SecurityException;
}
