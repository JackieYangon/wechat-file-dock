using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace WeChatFileDock.Core;

public sealed record UpdateRelease(Version Version, string Tag, Uri PageUri, Uri DownloadUri,
    long Size, string Sha256, int NewerReleaseCount);

/// <summary>Reads official release metadata; downloading is a separate, explicitly invoked operation.</summary>
public sealed class GitHubUpdateClient
{
    private const string Repository = "JackieYangon/wechat-file-dock";
    private const string ApiRoot = "https://api.github.com/repos/" + Repository + "/releases";
    private const string ManifestUrl = "https://github.com/" + Repository + "/releases/latest/download/update.json";
    private const int MaximumManifestBytes = 256 * 1024;
    private const long MaximumPackageBytes = 512L * 1024 * 1024;
    private const int MaximumMetadataBytes = 8 * 1024 * 1024;
    private const int MaximumReleasePages = 20;
    private static readonly HttpClient SharedClient = new(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false
    }) { Timeout = Timeout.InfiniteTimeSpan };
    private readonly HttpClient _client;

    public GitHubUpdateClient(HttpClient? client = null) => _client = client ?? SharedClient;

    public async Task<UpdateRelease?> CheckAsync(Version currentVersion, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(currentVersion);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            // The release asset is served outside the anonymous REST API quota.
            // Only genuinely missing manifests use the older release API protocol.
            var manifestResult = await ReadReleaseManifestAsync(timeout.Token);
            using (var manifest = manifestResult.Document)
                if (manifest is not null) return ParseReleaseManifest(manifest.RootElement, manifestResult.RedirectTag, currentVersion);

            using var latest = await ReadMetadataAsync(new Uri(ApiRoot + "/latest"), allowMissing: true, timeout.Token);
            if (latest is null) return null;
            var root = latest.RootElement;
            if (!TryStableRelease(root, out var tag, out var version))
                throw new InvalidDataException("GitHub Latest 未提供可识别的正式版本。");
            if (Comparable(version) <= Comparable(currentVersion)) return null;

            var pageUri = PageUri(tag);
            RequireExactUrl(GetString(root, "html_url"), pageUri);
            var name = PackageName(tag);
            if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("正式版本缺少 Windows 免安装 ZIP。");
            var matching = assets.EnumerateArray().Where(asset => GetString(asset, "name") == name).ToArray();
            if (matching.Length != 1) throw new InvalidDataException("正式版本的 Windows 免安装 ZIP 缺失或不唯一。");
            var asset = matching[0];
            if (GetString(asset, "state") != "uploaded") throw new InvalidDataException("更新包尚未上传完成。");
            var downloadUri = DownloadUri(tag);
            RequireExactUrl(GetString(asset, "browser_download_url"), downloadUri);
            if (!asset.TryGetProperty("size", out var sizeElement) || sizeElement.ValueKind != JsonValueKind.Number || !sizeElement.TryGetInt64(out var size) ||
                size <= 0 || size > MaximumPackageBytes)
                throw new InvalidDataException("更新包大小无效或超过 512 MiB。");
            var digest = GetString(asset, "digest");
            if (digest is null || !digest.StartsWith("sha256:", StringComparison.Ordinal) || !ValidHash(digest[7..]))
                throw new InvalidDataException("更新包缺少可信的 GitHub SHA256 校验值，请稍后重试或查看发布页面。");

            // Latest is authoritative even if the release list has not caught up yet.
            var newer = new HashSet<Version> { Comparable(version) };
            for (var page = 1; page <= MaximumReleasePages; page++)
            {
                using var releases = await ReadMetadataAsync(new Uri(ApiRoot + "?per_page=100&page=" + page), false, timeout.Token);
                if (releases!.RootElement.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException("GitHub 版本列表格式无效。");
                foreach (var release in releases.RootElement.EnumerateArray())
                {
                    if (!TryStableRelease(release, out _, out var listed)) continue;
                    var comparable = Comparable(listed);
                    if (comparable > Comparable(currentVersion) && comparable <= Comparable(version)) newer.Add(comparable);
                }
                if (releases.RootElement.GetArrayLength() < 100)
                    return new UpdateRelease(version, tag, pageUri, downloadUri, size, digest[7..].ToLowerInvariant(), newer.Count);
            }
            throw new InvalidDataException("GitHub 版本列表过长，暂时无法完整统计可更新版本。");
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        { throw new TimeoutException("检查更新超时，请稍后重试。", error); }
        catch (HttpRequestException error)
        { throw new IOException("无法连接 GitHub 检查更新，请检查网络后重试。", error); }
        catch (JsonException error)
        { throw new InvalidDataException("GitHub 更新信息格式无效。", error); }
    }

    private async Task<(JsonDocument? Document, string? RedirectTag)> ReadReleaseManifestAsync(CancellationToken token)
    {
        var initial = new Uri(ManifestUrl);
        var uri = initial;
        string? releaseTag = null;
        for (var redirect = 0; redirect <= 5; redirect++)
        {
            using var request = Request(uri, metadata: true);
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            // Every redirect must be inspected. An injected client must not silently
            // bypass the repository/path checks by following its own redirects.
            if (response.RequestMessage?.RequestUri is { } finalUri && finalUri != uri)
                throw new InvalidDataException("更新清单被自动重定向，无法确认官方发布来源。");
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone) return (null, null);
            if (IsRedirect(response.StatusCode))
            {
                var location = response.Headers.Location;
                if (location is null) throw new InvalidDataException("更新清单重定向缺少地址。");
                var next = location.IsAbsoluteUri ? location : new Uri(uri, location);
                if (TryManifestReleaseUri(next, out var tag))
                {
                    if (releaseTag is not null && releaseTag != tag) throw new InvalidDataException("更新清单重定向到了不同版本。");
                    releaseTag = tag;
                }
                else if (!IsAssetCdn(next))
                    throw new InvalidDataException("更新清单重定向到了非预期的 GitHub 发布地址。");
                uri = next;
                continue;
            }
            EnsureOk(response);
            return (await ReadJsonAsync(response, MaximumManifestBytes, token), releaseTag);
        }
        throw new InvalidDataException("更新清单重定向次数过多。");
    }

    private static UpdateRelease? ParseReleaseManifest(JsonElement root, string? redirectedTag, Version currentVersion)
    {
        RequireProperties(root, "schemaVersion", "repository", "channel", "version", "tag", "asset", "stableVersions");
        if (root.GetProperty("schemaVersion").ValueKind != JsonValueKind.Number ||
            !root.GetProperty("schemaVersion").TryGetInt32(out var schema) || schema != 1 ||
            GetString(root, "repository") != Repository || GetString(root, "channel") != "stable")
            throw new InvalidDataException("更新清单的格式、仓库或发布渠道无效。");
        var tag = GetString(root, "tag");
        var versionText = GetString(root, "version");
        if (!TryVersion(tag, out var version) || tag != "v" + versionText || (redirectedTag is not null && tag != redirectedTag))
            throw new InvalidDataException("更新清单的版本与正式发布不一致。");

        var asset = root.GetProperty("asset");
        RequireProperties(asset, "name", "size", "sha256");
        if (GetString(asset, "name") != PackageName(tag!) || asset.GetProperty("size").ValueKind != JsonValueKind.Number ||
            !asset.GetProperty("size").TryGetInt64(out var size) || size <= 0 || size > MaximumPackageBytes ||
            !ValidHash(GetString(asset, "sha256")))
            throw new InvalidDataException("更新清单的 ZIP 名称、大小或 SHA256 无效。");

        var history = root.GetProperty("stableVersions");
        if (history.ValueKind != JsonValueKind.Array || history.GetArrayLength() is 0 or > 10_000)
            throw new InvalidDataException("更新清单的正式版本历史无效。");
        var versions = new HashSet<Version>();
        foreach (var entry in history.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.String || !TryVersion(entry.GetString(), out var listed))
                throw new InvalidDataException("更新清单包含非正式版本。");
            versions.Add(Comparable(listed));
        }
        if (!versions.Contains(Comparable(version))) throw new InvalidDataException("更新清单缺少当前正式版的历史记录。");
        if (Comparable(version) <= Comparable(currentVersion)) return null;
        return new UpdateRelease(version, tag!, PageUri(tag!), DownloadUri(tag!), size,
            GetString(asset, "sha256")!.ToLowerInvariant(), versions.Count(listed => listed > Comparable(currentVersion) && listed <= Comparable(version)));
    }

    private static void RequireProperties(JsonElement value, params string[] properties)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new InvalidDataException("更新清单中的对象格式无效。");
        var expected = new HashSet<string>(properties, StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
            if (!expected.Remove(property.Name)) throw new InvalidDataException("更新清单包含未知或重复字段。");
        if (expected.Count != 0) throw new InvalidDataException("更新清单缺少必需字段。");
    }

    private static bool TryManifestReleaseUri(Uri uri, out string tag)
    {
        const string prefix = "https://github.com/" + Repository + "/releases/download/";
        tag = "";
        if (!uri.IsAbsoluteUri || !uri.AbsoluteUri.StartsWith(prefix, StringComparison.Ordinal) ||
            !uri.AbsoluteUri.EndsWith("/update.json", StringComparison.Ordinal)) return false;
        var candidate = uri.AbsoluteUri[prefix.Length..^"/update.json".Length];
        if (!TryVersion(candidate, out _) || uri.AbsoluteUri != prefix + candidate + "/update.json") return false;
        tag = candidate;
        return true;
    }

    public async Task<string> DownloadAsync(UpdateRelease release, string workDirectory,
        IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(release);
        ValidateRelease(release);
        var directory = PathPolicy.Normalize(workDirectory);
        PathPolicy.RejectLinks(directory);
        if (!Directory.Exists(directory) || Directory.EnumerateFileSystemEntries(directory).Any())
            throw new IOException("更新下载目录必须是已创建的独立空目录。");
        var partial = Path.Combine(directory, "package.zip.partial");
        var package = Path.Combine(directory, "package.zip");
        var ownsPartial = false;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(20));
        try
        {
            using var response = await OpenPackageAsync(release.DownloadUri, timeout.Token);
            var announced = response.Content.Headers.ContentLength;
            if (announced.HasValue && announced.Value != release.Size)
                throw new InvalidDataException("下载响应大小与发布信息不一致。");
            await using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long received = 0;
            // CreateNew and a private partial prevent an interrupted download from replacing any existing file.
            await using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                ownsPartial = true;
                var buffer = new byte[128 * 1024];
                progress?.Report(0);
                int length;
                while ((length = await input.ReadAsync(buffer, timeout.Token)) != 0)
                {
                    received += length;
                    if (received > release.Size || received > MaximumPackageBytes)
                        throw new InvalidDataException("下载内容超出发布信息中的大小限制。");
                    await output.WriteAsync(buffer.AsMemory(0, length), timeout.Token);
                    hash.AppendData(buffer, 0, length);
                    progress?.Report((double)received / release.Size);
                }
                if (received != release.Size) throw new InvalidDataException("更新包下载不完整，请重试。");
                if (!CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), Convert.FromHexString(release.Sha256)))
                    throw new InvalidDataException("更新包 SHA256 校验失败，已丢弃下载内容。");
                await output.FlushAsync(timeout.Token);
                output.Flush(flushToDisk: true);
            }
            timeout.Token.ThrowIfCancellationRequested();
            PathPolicy.RejectLinks(directory);
            File.Move(partial, package, overwrite: false);
            ownsPartial = false;
            return package;
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        { throw new TimeoutException("下载更新超时，请稍后重试。", error); }
        catch (HttpRequestException error)
        { throw new IOException("无法下载 GitHub 更新包，请检查网络后重试。", error); }
        finally
        {
            if (ownsPartial)
            {
                try { File.Delete(partial); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private async Task<JsonDocument?> ReadMetadataAsync(Uri uri, bool allowMissing, CancellationToken token)
    {
        using var request = Request(uri, metadata: true, api: true);
        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        // Also catches unexpected automatic redirects on a caller-supplied HttpClient.
        if (response.RequestMessage?.RequestUri is { } finalUri && finalUri != uri)
            throw new InvalidDataException("更新信息被重定向到非预期地址。");
        if (allowMissing && response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone) return null;
        EnsureOk(response);
        return await ReadJsonAsync(response, MaximumMetadataBytes, token);
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, int maximumBytes, CancellationToken token)
    {
        if (response.Content.Headers.ContentLength > maximumBytes)
            throw new InvalidDataException("GitHub 更新信息超过大小限制。");
        await using var input = await response.Content.ReadAsStreamAsync(token);
        using var content = new MemoryStream();
        var buffer = new byte[32 * 1024];
        int length;
        while ((length = await input.ReadAsync(buffer, token)) != 0)
        {
            if (content.Length + length > maximumBytes)
                throw new InvalidDataException("GitHub 更新信息超过大小限制。");
            content.Write(buffer, 0, length);
        }
        return JsonDocument.Parse(content.ToArray(), new JsonDocumentOptions { MaxDepth = 32 });
    }

    private async Task<HttpResponseMessage> OpenPackageAsync(Uri initial, CancellationToken token)
    {
        var uri = initial;
        for (var redirect = 0; redirect <= 5; redirect++)
        {
            using var request = Request(uri, metadata: false);
            var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            try
            {
                if (response.RequestMessage?.RequestUri is { } finalUri && finalUri != initial && !IsAssetCdn(finalUri))
                    throw new InvalidDataException("更新下载被重定向到非 GitHub 地址。");
                if (IsRedirect(response.StatusCode))
                {
                    var location = response.Headers.Location;
                    if (location is null) throw new InvalidDataException("更新下载重定向缺少地址。");
                    var next = location.IsAbsoluteUri ? location : new Uri(uri, location);
                    if (next != initial && !IsAssetCdn(next))
                        throw new InvalidDataException("更新下载被重定向到非 GitHub 地址。");
                    uri = next;
                    response.Dispose();
                    continue;
                }
                EnsureOk(response);
                return response;
            }
            catch { response.Dispose(); throw; }
        }
        throw new InvalidDataException("更新下载重定向次数过多。");
    }

    private static HttpRequestMessage Request(Uri uri, bool metadata, bool api = false)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.UserAgent.ParseAdd("WeChatFileDock-Update/1.0");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(api ? "application/vnd.github+json" : metadata ? "application/json" : "application/octet-stream"));
        if (api) request.Headers.Add("X-GitHub-Api-Version", "2026-03-10");
        return request;
    }

    private static void EnsureOk(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.OK) return;
        var message = response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests
            ? "GitHub 暂时限制或拒绝了更新请求。请稍后重试，也可从官方发布页面下载免安装 ZIP。"
            : $"GitHub 更新请求失败（HTTP {(int)response.StatusCode}）。";
        throw new IOException(message);
    }

    private static bool IsRedirect(HttpStatusCode status) => status is HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect or
        HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

    private static void ValidateRelease(UpdateRelease release)
    {
        if (release.Version is null || !TryVersion(release.Tag, out var version) || Comparable(version) != Comparable(release.Version) ||
            release.Size <= 0 || release.Size > MaximumPackageBytes || !ValidHash(release.Sha256))
            throw new InvalidDataException("更新包的版本、大小或校验信息无效。");
        if (release.PageUri?.IsAbsoluteUri != true || release.DownloadUri?.IsAbsoluteUri != true)
            throw new InvalidDataException("更新地址必须是官方 GitHub 的完整 HTTPS 地址。");
        RequireExactUrl(release.PageUri?.AbsoluteUri, PageUri(release.Tag));
        RequireExactUrl(release.DownloadUri?.AbsoluteUri, DownloadUri(release.Tag));
    }

    private static bool TryStableRelease(JsonElement release, out string tag, out Version version)
    {
        tag = GetString(release, "tag_name") ?? "";
        version = new Version(0, 0, 0);
        return release.ValueKind == JsonValueKind.Object &&
            release.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.False &&
            release.TryGetProperty("prerelease", out var preview) && preview.ValueKind == JsonValueKind.False &&
            TryVersion(tag, out version);
    }

    private static bool TryVersion(string? tag, out Version version)
    {
        version = new Version(0, 0, 0);
        if (tag is null || !tag.StartsWith('v')) return false;
        var parts = tag[1..].Split('.');
        if (parts.Length is not (3 or 4)) return false;
        foreach (var part in parts)
            if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ||
                value.ToString(CultureInfo.InvariantCulture) != part) return false;
        return Version.TryParse(tag[1..], out version!);
    }

    private static Version Comparable(Version version) => new(version.Major, version.Minor, Math.Max(0, version.Build), Math.Max(0, version.Revision));
    private static string? GetString(JsonElement element, string property) => element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static bool ValidHash(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
    private static string PackageName(string tag) => "WeChatFileDock-" + tag + "-win-x64.zip";
    private static Uri PageUri(string tag) => new("https://github.com/" + Repository + "/releases/tag/" + tag);
    private static Uri DownloadUri(string tag) => new("https://github.com/" + Repository + "/releases/download/" + tag + "/" + PackageName(tag));
    private static void RequireExactUrl(string? actual, Uri expected)
    {
        if (!string.Equals(actual, expected.AbsoluteUri, StringComparison.Ordinal))
            throw new InvalidDataException("更新地址不属于此版本的官方 GitHub 发布。");
    }
    private static bool IsAssetCdn(Uri uri) => uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps &&
        uri.Port == 443 && string.IsNullOrEmpty(uri.UserInfo) && string.IsNullOrEmpty(uri.Fragment) &&
        (uri.Host.Equals("release-assets.githubusercontent.com", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.Equals("objects.githubusercontent.com", StringComparison.OrdinalIgnoreCase));
}
