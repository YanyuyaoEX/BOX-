using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using BoxLauncher.Helpers;

namespace BoxLauncher.Services;

/// <summary>GitHub Release 信息（只保留启动器自身更新需要的字段）。</summary>
public sealed class ReleaseInfo
{
    public string Tag { get; set; } = "";
    public Version Version { get; set; } = new Version(0, 0);
    public string HtmlUrl { get; set; } = "";
    public string AssetUrl { get; set; }
    public string AssetName { get; set; }
    public string Notes { get; set; } = "";
}

/// <summary>
/// 启动器自身更新：查询 GitHub 仓库的最新 Release，比较版本，下载并就地替换当前 exe 后重启。
/// 与 BOX 的网盘更新完全独立：这里只管「启动器自己」。
/// </summary>
public sealed class GitHubUpdateService : IDisposable
{
    private readonly HttpClient _http;

    public GitHubUpdateService()
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            UseProxy = true,
            Proxy = WebRequest.GetSystemWebProxy(),
            // 保持系统默认 HTTPS 证书校验
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(15) };
    }

    /// <summary>当前启动器版本（取自程序集版本）。</summary>
    public static Version CurrentVersion
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            return v ?? new Version(1, 0, 0, 0);
        }
    }

    public static string CurrentVersionText
    {
        get
        {
            var v = CurrentVersion;
            return v.Build > 0 ? $"{v.Major}.{v.Minor}.{v.Build}" : $"{v.Major}.{v.Minor}";
        }
    }

    public static string RepoUrl(string owner, string repo) => $"https://github.com/{owner}/{repo}";

    public static string ReleasesUrl(string owner, string repo) => $"https://github.com/{owner}/{repo}/releases";

    /// <summary>查询最新 Release；仓库还没有 Release 时返回 null。网络/解析异常向上抛出，由调用方决定是否静默。</summary>
    public async Task<ReleaseInfo> GetLatestAsync(string owner, string repo, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(owner) || string.IsNullOrWhiteSpace(repo)) return null;

        var url = $"https://api.github.com/repos/{owner}/{repo}/releases/latest";
        using (var req = new HttpRequestMessage(HttpMethod.Get, url))
        {
            req.Headers.TryAddWithoutValidation("User-Agent", $"BOXLauncher/{CurrentVersionText}");
            req.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");

            using (var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false))
            {
                if (resp.StatusCode == HttpStatusCode.NotFound) return null; // 还没有 Release
                if (resp.StatusCode == HttpStatusCode.Forbidden || (int)resp.StatusCode == 429)
                    throw new LauncherException("GitHub 接口暂时限制了查询频率（HTTP 403/429），请稍后再试。");
                if (!resp.IsSuccessStatusCode)
                    throw new LauncherException($"查询 GitHub 版本失败（HTTP {(int)resp.StatusCode}），请稍后重试。");

                var json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                var root = MiniJson.Parse(json) as Dictionary<string, object>;
                if (root == null) return null;

                var tag = GetString(root, "tag_name") ?? "";
                var htmlUrl = GetString(root, "html_url") ?? "";
                var notes = GetString(root, "body") ?? "";

                Version version;
                if (!TryParseTag(tag, out version))
                    throw new LauncherException($"GitHub 上的版本号（{tag}）无法识别，已跳过程序更新。");

                // 优先选择发布附件里的 exe；没有附件时用 Releases 页面让人工下载
                string assetUrl = null;
                string assetName = null;
                var assets = root.ContainsKey("assets") ? root["assets"] as List<object> : null;
                if (assets != null)
                {
                    foreach (var a in assets)
                    {
                        var ao = a as Dictionary<string, object>;
                        if (ao == null) continue;
                        var name = GetString(ao, "name") ?? "";
                        if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
                        assetUrl = GetString(ao, "browser_download_url");
                        assetName = name;
                        if (name.IndexOf("启动器", StringComparison.Ordinal) >= 0) break;
                    }
                }

                return new ReleaseInfo
                {
                    Tag = tag,
                    Version = version,
                    HtmlUrl = string.IsNullOrEmpty(htmlUrl) ? ReleasesUrl(owner, repo) : htmlUrl,
                    AssetUrl = assetUrl,
                    AssetName = assetName,
                    Notes = notes,
                };
            }
        }
    }

    /// <summary>把 "v1.2.0" / "1.2" / "v1.2.0-beta" 解析成 Version；解析不出返回 false。</summary>
    public static bool TryParseTag(string tag, out Version version)
    {
        version = new Version(0, 0);
        if (string.IsNullOrWhiteSpace(tag)) return false;

        var text = tag.Trim().TrimStart('v', 'V');
        var cut = text.IndexOfAny(new[] { '-', '+', ' ' });
        if (cut > 0) text = text.Substring(0, cut);

        var parts = text.Split('.');
        if (parts.Length == 0) return false;
        var nums = new List<int>();
        foreach (var p in parts)
        {
            int n;
            if (!int.TryParse(p, out n) || n < 0) break;
            nums.Add(n);
        }
        if (nums.Count == 0) return false;
        while (nums.Count < 3) nums.Add(0);

        version = new Version(nums[0], nums[1], nums[2]);
        return true;
    }

    /// <summary>下载 Release 附件到临时文件；调用方负责校验与清理。</summary>
    public async Task DownloadAssetAsync(string assetUrl, string targetPath, IProgress<DownloadProgress> progress, CancellationToken ct)
    {
        using (var req = new HttpRequestMessage(HttpMethod.Get, assetUrl))
        {
            req.Headers.TryAddWithoutValidation("User-Agent", $"BOXLauncher/{CurrentVersionText}");
            req.Headers.TryAddWithoutValidation("Accept", "application/octet-stream");

            using (var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                if (!resp.IsSuccessStatusCode)
                    throw new LauncherException($"下载启动器更新失败（HTTP {(int)resp.StatusCode}），请稍后重试。");

                var total = resp.Content.Headers.ContentLength;
                using (var fs = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                using (var stream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                {
                    var buffer = new byte[81920];
                    long received = 0;
                    int n;
                    while ((n = await stream.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false)) > 0)
                    {
                        await fs.WriteAsync(buffer, 0, n, ct).ConfigureAwait(false);
                        received += n;
                        progress?.Report(new DownloadProgress(received, total));
                    }
                    await fs.FlushAsync().ConfigureAwait(false);
                    progress?.Report(new DownloadProgress(received, total ?? received));
                }
            }
        }
    }

    /// <summary>
    /// 用下载好的新 exe 替换当前正在运行的 exe 并重启：
    /// Windows 允许重命名正在运行的 exe，所以顺序是「改名旧 exe → 新 exe 就位 → 启动新 exe → 退出当前进程」。
    /// 旧 exe 改名为 *.old，下次启动时自动清理。失败时抛出 LauncherException（中文提示）。
    /// </summary>
    public static void ReplaceAndRestart(string newExePath)
    {
        var currentExe = GetCurrentExePath();
        if (string.IsNullOrEmpty(currentExe) || !File.Exists(currentExe))
            throw new LauncherException("无法定位当前启动器文件，请点“GitHub 版本页”手动下载替换。");

        var backup = currentExe + ".old";
        try
        {
            if (File.Exists(backup))
            {
                try { File.Delete(backup); } catch { /* 上一次的备份删不掉就继续用别的名字 */ }
            }

            File.Move(currentExe, backup);
            try
            {
                File.Move(newExePath, currentExe);
            }
            catch
            {
                // 新文件放不到位就把旧文件改回来，保证用户还能用
                try { File.Move(backup, currentExe); } catch { /* 忽略 */ }
                throw;
            }

            Process.Start(new ProcessStartInfo(currentExe) { UseShellExecute = true, WorkingDirectory = AppPaths.BaseDir });
            LogService.Info($"启动器已更新并重启：{currentExe}");
        }
        catch (Exception ex) when (!(ex is LauncherException))
        {
            LogService.Error("替换启动器文件失败", ex);
            throw new LauncherException("自动替换启动器失败（文件可能正被占用或被安全软件锁定），请点“GitHub 版本页”手动下载后覆盖本文件。");
        }
    }

    private static string GetCurrentExePath()
    {
        try
        {
            using (var p = Process.GetCurrentProcess())
            {
                return p.MainModule != null ? p.MainModule.FileName : null;
            }
        }
        catch
        {
            return null;
        }
    }

    /// <summary>清理上次更新留下的 *.old 备份（尽力而为，失败不影响使用）。</summary>
    public static void CleanupOldBackups()
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(AppPaths.BaseDir, "*.old", SearchOption.TopDirectoryOnly))
            {
                try { File.Delete(f); } catch { /* 正在被占用，下次再说 */ }
            }
        }
        catch (Exception ex)
        {
            LogService.Warn("清理更新备份失败：" + ex.Message);
        }
    }

    private static string GetString(Dictionary<string, object> d, string key)
    {
        object v;
        if (!d.TryGetValue(key, out v) || v == null) return null;
        return v as string ?? Convert.ToString(v);
    }

    public void Dispose() => _http.Dispose();
}
