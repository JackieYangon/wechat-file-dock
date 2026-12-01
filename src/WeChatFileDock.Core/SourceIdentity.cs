using System.Security.Cryptography;
using System.Text;

namespace WeChatFileDock.Core;

/// <summary>Identifies a source folder independently of how the user selected it.</summary>
public static class SourceIdentity
{
    public static string FromPath(string path) => PathHash(path)[..12];

    internal static IEnumerable<string> LegacyIds(string path)
    {
        path = PathPolicy.Normalize(path);
        var hash = PathHash(path);
        yield return hash[..12]; // Previous manual folder picker identity.
        var account = Path.GetDirectoryName(Path.GetDirectoryName(path));
        if (account is not null)
            yield return PathPolicy.SafeName(Path.GetFileName(account)) + "-" + hash[..8];
    }

    private static string PathHash(string path)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(PathPolicy.Normalize(path).ToUpperInvariant()))).ToLowerInvariant();
}
