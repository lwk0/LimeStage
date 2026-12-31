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

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("LimeStage-Updater/1.0");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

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

    /// <summary>下载更新安装包到本地文件，progress 回调 0~1 的进度。</summary>
    public static async Task DownloadAsync(string url, string destPath, IProgress<double>? progress, CancellationToken ct)
    {
        using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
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
