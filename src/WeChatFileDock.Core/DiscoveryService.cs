using System.Security.Cryptography;
using System.Text;

namespace WeChatFileDock.Core;

public sealed class DiscoveryService
{
    // Candidate layouts only: no registry or undocumented configuration format is assumed.
    public Task<IReadOnlyList<SourceFolder>> DiscoverAsync(IEnumerable<string>? extraRoots = null) => Task.Run<IReadOnlyList<SourceFolder>>(() =>
    {
        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var roots = new List<string>();
        if (!string.IsNullOrWhiteSpace(docs)) { roots.Add(Path.Combine(docs, "WeChat Files")); roots.Add(Path.Combine(docs, "xwechat_files")); }
        if (!string.IsNullOrWhiteSpace(profile)) roots.Add(Path.Combine(profile, "xwechat_files"));
        if (extraRoots != null) roots.AddRange(extraRoots);
        var found = new Dictionary<string, SourceFolder>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(root)) continue;
            try
            {
                PathPolicy.RejectLinks(root);
                // Inspect only root + immediate account directories. Never search a drive recursively.
                foreach (var account in new[] { root }.Concat(Directory.GetDirectories(root)))
                {
                    try { PathPolicy.RejectLinks(account); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                    foreach (var relative in new[] { "FileStorage/File", "FileStorage/Image", "FileStorage/Video", "FileStorage/Voice", "msg/file", "msg/attach", "msg/video" })
                    {
                        try
                        {
                            var candidate = PathPolicy.Normalize(Path.Combine(account, relative.Replace('/', Path.DirectorySeparatorChar)));
                            if (!Directory.Exists(candidate)) continue;
                            PathPolicy.RejectLinks(candidate);
                            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(candidate.ToUpperInvariant())))[..8].ToLowerInvariant();
                            found[candidate] = new SourceFolder(PathPolicy.SafeName(Path.GetFileName(account)) + "-" + hash, candidate,
                                "候选结构：" + relative + "；目录存在，不代表当前登录账号；请确认监控范围。", false);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* Skip only this candidate. */ }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* inaccessible candidates do not hide others */ }
        }
        return found.Values.ToList();
    });
}
