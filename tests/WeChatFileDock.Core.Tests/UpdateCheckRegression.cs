using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WeChatFileDock.Core;

internal static class UpdateCheckRegression
{
    private const string Repository = "https://github.com/JackieYangon/wechat-file-dock";
    private const string Api = "https://api.github.com/repos/JackieYangon/wechat-file-dock/releases";
    private static readonly byte[] Package = Encoding.UTF8.GetBytes("PK\u0003\u0004 synthetic update fixture; no application is launched.");

    public static async Task LatestCheckNeverDownloads()
    {
        foreach (var current in new[] { new Version(0, 1, 6), new Version(0, 1, 6, 0), new Version(0, 2, 0) })
        {
            using var handler = new FakeHandler((request, _) =>
            {
                Require(request.RequestUri!.AbsoluteUri == Api + "/latest", "An up-to-date check requested more than Latest metadata.");
                return Task.FromResult(Json(Release("v0.1.6")));
            });
            using var http = new HttpClient(handler);
            Require(await new GitHubUpdateClient(http).CheckAsync(current) is null, "Equal or older Latest was offered as an update.");
            Require(handler.Requests.Count == 1, "An up-to-date check issued additional requests.");
        }
        using var missingHandler = new FakeHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)));
        using var missingHttp = new HttpClient(missingHandler);
        Require(await new GitHubUpdateClient(missingHttp).CheckAsync(new Version(0, 1, 0)) is null, "A repository without Latest did not return no update.");
    }

    public static async Task CountsStableVersionsAcrossPages()
    {
        var first = Enumerable.Range(0, 99).Select(_ => Release("v0.1.1")).Append(Release("v0.1.10")).ToArray();
        var second = new[]
        {
            Release("v0.1.7"), Release("v0.1.8"), Release("v0.1.10"), Release("v0.1.10.0"),
            Release("v0.1.9", draft: true), Release("v0.1.9", preview: true),
            Release("v0.1.11"), Release("v0.2.0-beta.1"), Release("v0.01.9")
        };
        using var handler = new FakeHandler((request, _) => Task.FromResult(request.RequestUri!.AbsoluteUri switch
        {
            Api + "/latest" => Json(Release("v0.1.10")),
            Api + "?per_page=100&page=1" => Json(first),
            Api + "?per_page=100&page=2" => Json(second),
            _ => throw new Exception("Update check attempted a download or followed an unapproved metadata URL.")
        }));
        using var http = new HttpClient(handler);
        var update = await new GitHubUpdateClient(http).CheckAsync(new Version(0, 1, 6));
        Require(update is { Tag: "v0.1.10", NewerReleaseCount: 3 } && update.Version == new Version(0, 1, 10),
            "Stable version comparison, Latest cap, pagination, preview exclusion, or deduplication is incorrect.");
        Require(update!.DownloadUri.AbsoluteUri == Download("v0.1.10") && update.Size == Package.Length && update.Sha256 == Hash(Package),
            "The selected update did not preserve validated package metadata.");
        Require(handler.Requests.Count == 3 && handler.Requests.All(uri => uri.Host == "api.github.com"),
            "Checking metadata downloaded package content.");
    }

    public static async Task RejectsUntrustedReleaseMetadata()
    {
        var invalid = new List<Dictionary<string, object?>>();
        var wrongDownload = Release("v0.1.7");
        Asset(wrongDownload)["browser_download_url"] = "https://github.com.evil.invalid/JackieYangon/wechat-file-dock/releases/download/v0.1.7/WeChatFileDock-v0.1.7-win-x64.zip";
        invalid.Add(wrongDownload);
        var otherRepository = Release("v0.1.7");
        Asset(otherRepository)["browser_download_url"] = Download("v0.1.7").Replace("JackieYangon", "someone-else");
        invalid.Add(otherRepository);
        var wrongVersion = Release("v0.1.7");
        Asset(wrongVersion)["browser_download_url"] = Download("v0.1.8");
        invalid.Add(wrongVersion);
        var insecure = Release("v0.1.7");
        Asset(insecure)["browser_download_url"] = Download("v0.1.7").Replace("https:", "http:");
        invalid.Add(insecure);
        var wrongPage = Release("v0.1.7"); wrongPage["html_url"] = "https://evil.invalid/release"; invalid.Add(wrongPage);
        var missingDigest = Release("v0.1.7"); Asset(missingDigest)["digest"] = null; invalid.Add(missingDigest);
        var wrongDigest = Release("v0.1.7"); Asset(wrongDigest)["digest"] = "sha256:" + new string('Z', 64); invalid.Add(wrongDigest);
        var wrongName = Release("v0.1.7"); Asset(wrongName)["name"] = "setup.exe"; invalid.Add(wrongName);
        var wrongSize = Release("v0.1.7"); Asset(wrongSize)["size"] = "untrusted"; invalid.Add(wrongSize);
        var huge = Release("v0.1.7"); Asset(huge)["size"] = 512L * 1024 * 1024 + 1; invalid.Add(huge);
        invalid.Add(Release("v0.1.7", draft: true)); invalid.Add(Release("v0.1.7", preview: true));
        invalid.Add(Release("v0.1.7-rc.1"));
        foreach (var release in invalid)
        {
            using var handler = new FakeHandler((request, _) =>
            {
                Require(request.RequestUri!.AbsoluteUri == Api + "/latest", "Invalid metadata triggered extra network activity.");
                return Task.FromResult(Json(release));
            });
            using var http = new HttpClient(handler);
            await Throws<InvalidDataException>(() => new GitHubUpdateClient(http).CheckAsync(new Version(0, 1, 6)));
        }
    }

    public static async Task MetadataFailuresAreBounded()
    {
        foreach (var makeResponse in new Func<HttpResponseMessage>[]
        {
            () => new(HttpStatusCode.OK) { Content = new StringContent(new string('x', 8 * 1024 * 1024 + 1)) },
            () => new(HttpStatusCode.OK) { Content = new StringContent("{invalid JSON") },
            () => new(HttpStatusCode.Forbidden),
            () => new(HttpStatusCode.OK) { Content = new StringContent("[]") },
            () => new(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://evil.invalid/metadata") } }
        })
        {
            using var handler = new FakeHandler((_, _) => Task.FromResult(makeResponse()));
            using var http = new HttpClient(handler);
            var failure = await Throws<Exception>(() => new GitHubUpdateClient(http).CheckAsync(new Version(0, 1, 6)));
            Require(failure is IOException or InvalidDataException, "Metadata failure did not produce an understandable data or network error.");
            Require(handler.Requests.Count == 1, "Invalid metadata caused a follow-up request.");
        }
    }

    public static async Task DownloadsOnlyVerifiedPackage()
    {
        using var fixture = new OwnedFixture();
        var release = ExpectedRelease();
        var cdn = new Uri("https://release-assets.githubusercontent.com/github-production-release-asset/fixture/package.zip?signature=test");
        using var handler = new FakeHandler((request, _) => Task.FromResult(request.RequestUri == release.DownloadUri
            ? new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = cdn } }
            : request.RequestUri == cdn ? Bytes(Package) : throw new Exception("Unexpected package request.")));
        using var http = new HttpClient(handler);
        var progress = new List<double>();
        var path = await new GitHubUpdateClient(http).DownloadAsync(release, fixture.Work, new InlineProgress(value => progress.Add(value)));
        Require(path == Path.Combine(fixture.Work, "package.zip") && (await File.ReadAllBytesAsync(path)).SequenceEqual(Package),
            "A verified download was not committed as package.zip.");
        Require(Directory.GetFileSystemEntries(fixture.Work).Length == 1 && progress[0] == 0 && progress[^1] == 1,
            "A successful download left partial files or omitted progress.");
        Require(handler.Requests.Count == 2 && File.ReadAllText(fixture.Sentinel) == "preserve me", "Download changed unrelated data.");
    }

    public static async Task CorruptDownloadsNeverCommit()
    {
        foreach (var bytes in new[]
        {
            Enumerable.Repeat((byte)'X', Package.Length).ToArray(), Package[..^1], Package.Concat(new byte[] { 0 }).ToArray()
        })
        {
            using var fixture = new OwnedFixture();
            using var handler = new FakeHandler((_, _) =>
            {
                var response = Bytes(bytes);
                // Exercise streamed limits even when the advertised Content-Length is forged.
                response.Content.Headers.ContentLength = Package.Length;
                return Task.FromResult(response);
            });
            using var http = new HttpClient(handler);
            await Throws<InvalidDataException>(() => new GitHubUpdateClient(http).DownloadAsync(ExpectedRelease(), fixture.Work));
            Require(!Directory.EnumerateFileSystemEntries(fixture.Work).Any() && File.ReadAllText(fixture.Sentinel) == "preserve me",
                "A corrupt, truncated, or oversized download was committed or left a partial behind.");
        }
        using var occupied = new OwnedFixture();
        var original = Path.Combine(occupied.Work, "package.zip"); await File.WriteAllTextAsync(original, "existing package");
        using var noNetwork = new FakeHandler((_, _) => throw new Exception("An occupied work directory must fail before HTTP."));
        using var noNetworkHttp = new HttpClient(noNetwork);
        await Throws<IOException>(() => new GitHubUpdateClient(noNetworkHttp).DownloadAsync(ExpectedRelease(), occupied.Work));
        Require(await File.ReadAllTextAsync(original) == "existing package", "Download overwrote an existing package.");
    }

    public static async Task CancellationOnlyRemovesOwnedPartial()
    {
        using var fixture = new OwnedFixture();
        var content = Enumerable.Range(0, 300_000).Select(index => (byte)(index % 251)).ToArray();
        var release = ExpectedRelease() with { Size = content.Length, Sha256 = Hash(content) };
        using var cancelled = new CancellationTokenSource();
        using var handler = new FakeHandler((_, _) => Task.FromResult(Bytes(content)));
        using var http = new HttpClient(handler);
        var appearedDuringDownload = Path.Combine(fixture.Work, "unrelated.txt");
        var progress = new InlineProgress(value =>
        {
            if (value <= 0) return;
            File.WriteAllText(appearedDuringDownload, "created by another operation");
            cancelled.Cancel();
        });
        await Throws<OperationCanceledException>(() => new GitHubUpdateClient(http).DownloadAsync(release, fixture.Work, progress, cancelled.Token));
        Require(!File.Exists(Path.Combine(fixture.Work, "package.zip")) && !File.Exists(Path.Combine(fixture.Work, "package.zip.partial")),
            "Cancellation left a committed package or partial download.");
        Require(File.ReadAllText(appearedDuringDownload) == "created by another operation" && File.ReadAllText(fixture.Sentinel) == "preserve me",
            "Cancellation removed unrelated files.");
    }

    public static async Task RejectsUnsafeDownloadTargets()
    {
        using var fixture = new OwnedFixture();
        using var noNetwork = new FakeHandler((_, _) => throw new Exception("Invalid update must fail before HTTP."));
        using var noNetworkHttp = new HttpClient(noNetwork);
        var update = ExpectedRelease();
        foreach (var invalid in new[]
        {
            update with { DownloadUri = new Uri("https://evil.invalid/package.zip") },
            update with { PageUri = new Uri("https://github.com/another/repository/releases/tag/v0.1.7") },
            update with { Version = new Version(0, 1, 8) },
            update with { Size = 512L * 1024 * 1024 + 1 }, update with { Sha256 = "untrusted" }
        }) await Throws<InvalidDataException>(() => new GitHubUpdateClient(noNetworkHttp).DownloadAsync(invalid, fixture.Work));
        foreach (var redirect in new[]
        {
            "https://evil.invalid/package.zip", "http://release-assets.githubusercontent.com/package.zip",
            "https://release-assets.githubusercontent.com.evil.invalid/package.zip",
            "https://user@release-assets.githubusercontent.com/package.zip",
            "https://github.com/another/repository/releases/download/v0.1.7/package.zip"
        })
        {
            using var handler = new FakeHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Redirect)
                { Headers = { Location = new Uri(redirect) } }));
            using var http = new HttpClient(handler);
            await Throws<InvalidDataException>(() => new GitHubUpdateClient(http).DownloadAsync(update, fixture.Work));
            Require(handler.Requests.Count == 1 && !Directory.EnumerateFileSystemEntries(fixture.Work).Any(),
                "An unsafe redirect was followed or created download files.");
        }
    }

    private static Dictionary<string, object?> Release(string tag, bool draft = false, bool preview = false) => new()
    {
        ["tag_name"] = tag, ["draft"] = draft, ["prerelease"] = preview,
        ["html_url"] = Repository + "/releases/tag/" + tag,
        ["assets"] = new[] { new Dictionary<string, object?>
        {
            ["name"] = "WeChatFileDock-" + tag + "-win-x64.zip", ["state"] = "uploaded",
            ["browser_download_url"] = Download(tag), ["size"] = Package.Length, ["digest"] = "sha256:" + Hash(Package)
        } }
    };
    private static Dictionary<string, object?> Asset(Dictionary<string, object?> release) => ((Dictionary<string, object?>[])release["assets"]!)[0];
    private static string Download(string tag) => Repository + "/releases/download/" + tag + "/WeChatFileDock-" + tag + "-win-x64.zip";
    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static UpdateRelease ExpectedRelease() => new(new Version(0, 1, 7), "v0.1.7",
        new Uri(Repository + "/releases/tag/v0.1.7"), new Uri(Download("v0.1.7")), Package.Length, Hash(Package), 1);
    private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
        { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
    private static HttpResponseMessage Bytes(byte[] bytes) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
    private static void Require(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static async Task<T> Throws<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T error) { return error; }
        throw new Exception("Expected " + typeof(T).Name + " was not thrown.");
    }
    private sealed class InlineProgress(Action<double> report) : IProgress<double> { public void Report(double value) => report(value); }
    private sealed class FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request.RequestUri!);
            var response = await send(request, cancellationToken);
            response.RequestMessage ??= request;
            return response;
        }
    }
    private sealed class OwnedFixture : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "wechat-update-tests-" + Guid.NewGuid().ToString("N"));
        public string Work => Path.Combine(_root, "Work");
        public string Sentinel => Path.Combine(_root, "sentinel.txt");
        public OwnedFixture() { Directory.CreateDirectory(Work); File.WriteAllText(Sentinel, "preserve me"); }
        public void Dispose()
        {
            var full = Path.GetFullPath(_root);
            if (Path.GetDirectoryName(full) != Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) ||
                !Path.GetFileName(full).StartsWith("wechat-update-tests-", StringComparison.Ordinal))
                throw new InvalidOperationException("Unexpected update fixture cleanup path.");
            Directory.Delete(full, recursive: true);
        }
    }
}
