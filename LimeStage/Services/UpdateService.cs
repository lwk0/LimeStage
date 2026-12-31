using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LimeStage.Services;

/// <summary>一次"检查更新"的结果。</summary>
public sealed class UpdateCheckResult
{
    public Version CurrentVersion { get; init; } = new(0, 0, 0, 0);
    public Version? LatestVersion { get; init; }

    /// <summary>GitHub 上是否存在至少一个已发布的 Release。</summary>
    public bool HasRelease { get; init; }

    public bool HasUpdate => HasRelease && LatestVersion is not null && LatestVersion > CurrentVersion;

    /// <summary>Release 里是否带了可直接下载的 MSIX 安装包。</summary>
    public bool HasDownload => HasUpdate && !string.IsNullOrWhiteSpace(DownloadUrl);

    public string Tag { get; init; } = "";
    public string Notes { get; init; } = "";
    public string ReleaseUrl { get; init; } = "";
    public string DownloadUrl { get; init; } = "";
    public string AssetName { get; init; } = "";
    public long AssetSize { get; init; }
    public DateTimeOffset? PublishedAt { get; init; }
}

/// <summary>
/// 基于 GitHub Releases 的更新检查 / 下载 / 安装。
/// 约定：仓库发 Release 时 tag 用 v1.0.2 这样的版本号，并把打包好的 .msix / .msixbundle 作为资产上传。
/// </summary>
public static class UpdateService
{
    public const string RepoOwner = "lwk0";
    public const string RepoName = "LimeStage";
    public const string RepoUrl = "https://github.com/lwk0/LimeStage";
    public const string ReleasesPageUrl = RepoUrl + "/releases";
    public const string ReleasesApiUrl = "https://api.github.com/repos/" + RepoOwner + "/" + RepoName + "/releases/latest";
    public const string IssuesUrl = RepoUrl + "/issues";

    private static readonly HttpClient Http = CreateHttpClient();

    /// <summary>下载专用客户端：无总超时（14MB 安装包会被 15 秒总超时掐断），
    /// 连接超时在 TryDownloadAsync 里单独控制，取消靠 CancellationToken。</summary>
    private static readonly HttpClient DownloadHttp = CreateDownloadHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("LimeStage-Updater/1.0");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    private static HttpClient CreateDownloadHttpClient()
    {
        var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("LimeStage-Updater/1.0");
        return client;
    }

    /// <summary>国内访问 GitHub 下载直链经常被重置，按顺序尝试这些镜像前缀。</summary>
    private static readonly (string Name, string Prefix)[] DownloadMirrors =
    {
        ("镜像源 1", "https://gh-proxy.com/"),
        ("镜像源 2", "https://ghfast.top/"),
        ("镜像源 3", "https://github.moeyy.xyz/"),
        ("镜像源 4", "https://gh.llkk.cc/"),
    };

    public static Version GetCurrentVersion()
    {
        try
        {
            var v = Windows.ApplicationModel.Package.Current.Id.Version;
            return new Version(v.Major, v.Minor, v.Build, v.Revision);
        }
        catch
        {
            return new Version(1, 0, 1, 0);
        }
    }

    /// <summary>把版本号格式化成 1.0.2（Revision 为 0 时省略）。</summary>
    public static string FormatVersion(Version v)
        => v.Revision > 0
            ? $"{v.Major}.{v.Minor}.{v.Build}.{v.Revision}"
            : $"{v.Major}.{v.Minor}.{v.Build}";

    public static async Task<UpdateCheckResult> CheckAsync(CancellationToken ct = default)
    {
        var current = GetCurrentVersion();
        using var resp = await Http.GetAsync(ReleasesApiUrl, ct);

        // 仓库还没发过 Release 时 GitHub 返回 404，这不是错误
        if (resp.StatusCode == HttpStatusCode.NotFound)
        {
            return new UpdateCheckResult
            {
                CurrentVersion = current,
                HasRelease = false,
                ReleaseUrl = ReleasesPageUrl,
            };
        }

        resp.EnsureSuccessStatusCode();
        var json = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (root.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True)
        {
            return new UpdateCheckResult
            {
                CurrentVersion = current,
                HasRelease = false,
                ReleaseUrl = ReleasesPageUrl,
            };
        }

        var tag = GetString(root, "tag_name");
        var name = GetString(root, "name");
        var version = ParseVersion(tag) ?? ParseVersion(name);

        var releaseUrl = GetString(root, "html_url");
        if (string.IsNullOrWhiteSpace(releaseUrl)) releaseUrl = ReleasesPageUrl;

        string downloadUrl = "", assetName = "";
        long assetSize = 0;

        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            // 优先 x64 的 msix / msixbundle；只有一个时直接用
            string? fallbackUrl = null, fallbackName = null;
            long fallbackSize = 0;
            foreach (var asset in assets.EnumerateArray())
            {
                var aName = GetString(asset, "name");
                var aUrl = GetString(asset, "browser_download_url");
                if (string.IsNullOrWhiteSpace(aName) || string.IsNullOrWhiteSpace(aUrl)) continue;

                var lower = aName.ToLowerInvariant();
                if (!lower.EndsWith(".msix") && !lower.EndsWith(".msixbundle")) continue;

                long size = 0;
                if (asset.TryGetProperty("size", out var sz) && sz.ValueKind == JsonValueKind.Number)
                    sz.TryGetInt64(out size);

                if (lower.Contains("x64"))
                {
                    downloadUrl = aUrl;
                    assetName = aName;
                    assetSize = size;
                    break;
                }
                if (fallbackUrl is null)
                {
                    fallbackUrl = aUrl;
                    fallbackName = aName;
                    fallbackSize = size;
                }
            }
            if (string.IsNullOrEmpty(downloadUrl) && fallbackUrl is not null)
            {
                downloadUrl = fallbackUrl;
                assetName = fallbackName ?? "";
                assetSize = fallbackSize;
            }
        }

        DateTimeOffset? published = null;
        var publishedText = GetString(root, "published_at");
        if (DateTimeOffset.TryParse(publishedText, out var dt)) published = dt;

        return new UpdateCheckResult
        {
            CurrentVersion = current,
            LatestVersion = version,
            HasRelease = version is not null,
            Tag = tag,
            Notes = GetString(root, "body"),
            ReleaseUrl = releaseUrl,
            DownloadUrl = downloadUrl,
            AssetName = assetName,
            AssetSize = assetSize,
            PublishedAt = published,
        };
    }

    private static string GetString(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() ?? "" : "";

    private static Version? ParseVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var m = Regex.Match(text, @"(\d+)\.(\d+)(?:\.(\d+))?(?:\.(\d+))?");
        if (!m.Success) return null;
        var major = int.Parse(m.Groups[1].Value);
        var minor = int.Parse(m.Groups[2].Value);
        var build = m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : 0;
        var revision = m.Groups[4].Success ? int.Parse(m.Groups[4].Value) : 0;
        return new Version(major, minor, build, revision);
    }

    /// <summary>
    /// 下载更新安装包到本地文件。
    /// 直连失败自动切镜像源，逐源校验大小；progress 回调 0~1 的进度，status 回调当前源。
    /// </summary>
    public static async Task DownloadAsync(
        string url, string destPath, long expectedSize,
        IProgress<double>? progress, IProgress<string>? status, CancellationToken ct)
    {
        var candidates = BuildDownloadCandidates(url);
        Exception? lastError = null;
        foreach (var (name, candidate) in candidates)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                status?.Report($"正在下载…（{name}）");
                if (await TryDownloadAsync(candidate, destPath, expectedSize, progress, ct))
                    return;
                lastError = new InvalidDataException($"{name} 下载内容不完整");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw; // 用户主动取消，不换源
            }
            catch (Exception ex)
            {
                lastError = ex;
            }
            progress?.Report(0); // 换源前清零进度
        }
        throw new AggregateException("所有下载源均失败", lastError ?? new Exception("未知错误"));
    }

    private static List<(string Name, string Url)> BuildDownloadCandidates(string url)
    {
        var list = new List<(string Name, string Url)> { ("GitHub 直连", url) };
        if (url.Contains("github.com/", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var (name, prefix) in DownloadMirrors)
                list.Add((name, prefix + url));
        }
        return list;
    }

    private static async Task<bool> TryDownloadAsync(
        string url, string destPath, long expectedSize, IProgress<double>? progress, CancellationToken ct)
    {
        // 建立连接/拿到响应头 30 秒超时；正文下载不限时（由 ct 控制取消）
        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectCts.CancelAfter(TimeSpan.FromSeconds(30));
        using var resp = await DownloadHttp.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, connectCts.Token);
        resp.EnsureSuccessStatusCode();
        var total = resp.Content.Headers.ContentLength ?? -1;

        await using var fs = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[81920];
        long received = 0;
        while (true)
        {
            var n = await stream.ReadAsync(buffer, ct);
            if (n <= 0) break;
            await fs.WriteAsync(buffer.AsMemory(0, n), ct);
            received += n;
            if (total > 0) progress?.Report((double)received / total);
        }
        await fs.FlushAsync(ct);

        // 与 API 报的资产大小一致才算成功——镜像返回错误页/截断内容时跳过该源
        if (expectedSize > 0) return received == expectedSize;
        return total <= 0 ? received > 0 : received == total;
    }

    /// <summary>
    /// 用系统部署接口安装（更新）下载好的安装包。
    /// 已安装且签名证书受信任时会静默完成；失败时抛异常，由调用方退回系统安装界面。
    /// </summary>
    public static async Task InstallAsync(string packagePath, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var manager = new Windows.Management.Deployment.PackageManager();
        var op = manager.AddPackageAsync(
            new Uri(packagePath),
            null,
            Windows.Management.Deployment.DeploymentOptions.ForceApplicationShutdown);
        var result = await op;
        if (result is not null && !string.IsNullOrWhiteSpace(result.ErrorText))
            throw new InvalidOperationException(result.ErrorText);
    }
}
