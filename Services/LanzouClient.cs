using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using BoxLauncher.Helpers;
using BoxLauncher.Models;

namespace BoxLauncher.Services;

/// <summary>下载进度：Received 为已下载字节，Total 为总字节（服务器未给 Content-Length 时为 null）。</summary>
public sealed class DownloadProgress
{
    public long Received { get; }
    public long? Total { get; }

    public DownloadProgress(long received, long? total)
    {
        Received = received;
        Total = total;
    }
}

/// <summary>
/// 蓝奏云文件夹解析与下载客户端。流程（以实际抓包为准，兼容几种页面变体）：
/// 1) GET 文件夹页 → 从内嵌脚本解析 filemoreajax 接口及参数 → POST 得到文件 JSON 列表；
/// 2) 取匹配文件 → GET 文件详情页 → 找 iframe → GET iframe 页 → 解析 ajaxfiles/ajaxm 接口参数 → POST 得到 dom + url；
/// 3) 直链 = dom + "/file/" + url；GET 直链（手机 UA）→ 得到真正的文件地址 → 流式下载。
/// 全程自动处理 acw_sc__v2 前端校验；所有请求走 HTTPS 默认证书校验和系统代理。
/// </summary>
public sealed class LanzouClient : IDisposable
{
    public const string DesktopUa =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";

    public const string MobileUa =
        "Mozilla/5.0 (Linux; Android 10; K) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/136.0.0.0 Mobile Safari/537.36";

    private const int MaxFolderPages = 6;
    private const int MaxDownloadHops = 5;

    private static readonly Regex IframeRegex = new(
        @"<iframe[^>]*\bsrc\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AnchorRegex = new(
        @"<a[^>]*\bhref\s*=\s*[""']([^""']+)[""'][^>]*>([\s\S]{0,500}?)</a>", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TagRegex = new(@"<[^>]+>", RegexOptions.Compiled);

    private static readonly Regex DingHrefRegex = new(
        @"<a[^>]*\bhref\s*=\s*[""']([^""']+)[""'][^>]*\bid\s*=\s*[""']ding[""']", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DingIdFirstRegex = new(
        @"<a[^>]*\bid\s*=\s*[""']ding[""'][^>]*\bhref\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex WindowLocationRegex = new(
        @"window\.location\.href\s*=\s*[""'](https?://[^""']+)[""']", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly HttpClient _http;
    private readonly CookieContainer _cookies = new CookieContainer();

    public LanzouClient()
    {
        var handler = new HttpClientHandler
        {
            CookieContainer = _cookies,
            UseCookies = true,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            AllowAutoRedirect = true,
            UseProxy = true,
            Proxy = WebRequest.GetSystemWebProxy(), // 跟随系统（IE/Windows）代理设置
            // 不设置 ServerCertificateCustomValidationCallback：保持系统默认的 HTTPS 证书校验
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(30) };
    }

    // ───────────────────────────── 文件夹列表 ─────────────────────────────

    /// <summary>读取文件夹页并返回其中所有文件；解析失败抛出 LanzouParseException。</summary>
    public async Task<List<RemoteFile>> GetFolderFilesAsync(string folderUrl, string password, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(folderUrl))
            throw new LanzouParseException("配置中的网盘文件夹地址为空，请检查 config.json 的 folderUrl。");

        var firstUrl = folderUrl.Trim();
        if (!string.IsNullOrEmpty(password))
            firstUrl += (firstUrl.Contains('?') ? "&" : "?") + "pwd=" + Uri.EscapeDataString(password);

        var first = await GetHtmlAsync(firstUrl, null, DesktopUa, ct).ConfigureAwait(false);
        var firstHtml = first.Body;
        var folderUri = first.FinalUri;

        // 首选：文件夹页内嵌的 filemoreajax 接口（真实现代蓝奏云页面）
        var ajax = JsPageParser.FindAjaxCall(firstHtml, "filemoreajax.php");
        if (ajax != null)
        {
            var postUrl = new Uri(folderUri, ajax.Value.Url).AbsoluteUri;
            var files = new List<RemoteFile>();

            for (var page = 1; page <= MaxFolderPages; page++)
            {
                ct.ThrowIfCancellationRequested();

                var form = new Dictionary<string, string>(ajax.Value.Data, StringComparer.Ordinal);
                form["pg"] = page.ToString(CultureInfo.InvariantCulture);
                if (!string.IsNullOrEmpty(password)) form["pwd"] = password;

                var posted = await PostFormAsync(postUrl, folderUri.AbsoluteUri, DesktopUa, form, ct).ConfigureAwait(false);
                string error;
                var pageFiles = ParseFolderAjaxJson(posted.Body, folderUri, out error);
                if (error != null) throw new LanzouApiException(error);

                files.AddRange(pageFiles);
                if (pageFiles.Count < 50) break; // 每页 50 条，不足说明没有下一页
            }
            return files;
        }

        // 兼容：页面直接内嵌文件链接的静态结构
        var fallback = ParseFolderHtmlFallback(firstHtml, folderUri);
        if (fallback.Count > 0) return fallback;

        throw new LanzouParseException("未能从网盘页面解析出文件列表，网盘页面结构可能已变化。请点击“打开下载页”手动下载。");
    }

    private static List<RemoteFile> ParseFolderAjaxJson(string json, Uri folderUri, out string error)
    {
        error = null;
        var list = new List<RemoteFile>();
        try
        {
            var root = MiniJson.Parse(json) as Dictionary<string, object>;
            if (root == null)
            {
                error = "网盘返回的数据格式无法识别，网盘页面结构可能已变化。";
                return list;
            }

            var zt = GetJsonString(root, "zt");
            if (zt != "1")
            {
                var info = GetJsonString(root, "info") ?? GetJsonString(root, "msg") ?? "";
                error = TranslateFolderError(zt, info);
                return list;
            }

            var arr = GetArray(root, "text");
            if (arr == null)
            {
                error = "网盘返回的文件列表格式无法识别，网盘页面结构可能已变化。";
                return list;
            }

            foreach (var item in arr)
            {
                var obj = item as Dictionary<string, object>;
                if (obj == null) continue;

                var rawName = GetJsonString(obj, "name_all") ?? GetJsonString(obj, "name") ?? "";
                var id = GetJsonString(obj, "id") ?? "";
                if (rawName.Length == 0 || id.Length == 0 || id == "-1") continue;
                if (GetJsonString(obj, "t") == "1") continue; // 推广项，忽略

                var name = CleanName(rawName);
                if (name.Length == 0) continue;

                list.Add(BuildRemoteFile(
                    name,
                    id,
                    GetJsonString(obj, "size") ?? "",
                    GetJsonString(obj, "time") ?? "",
                    folderUri));
            }
        }
        catch (FormatException)
        {
            error = "网盘返回的数据不是有效的 JSON，网盘页面结构可能已变化。";
        }
        return list;
    }

    private static string TranslateFolderError(string zt, string info)
    {
        switch (zt)
        {
            case "2":
                return "网盘文件夹为空，或该文件夹设置了提取密码（如已设置，请在 config.json 的 folderPassword 中填写）。";
            case "3":
                return "网盘文件夹提取密码错误，请检查 config.json 的 folderPassword。";
            case "4":
                return "网盘返回：页面参数已失效，请重试。";
            case "6":
                return "网盘返回：文件已被封禁，无法获取。";
            default:
                return string.IsNullOrWhiteSpace(info)
                    ? $"网盘返回未知状态（zt={zt ?? "空"}），请稍后重试。"
                    : $"网盘返回：{info}";
        }
    }

    /// <summary>兼容静态页面：直接从 HTML 的 &lt;a&gt; 标签或内嵌 JSON 里找 BOX一MMDD.exe。</summary>
    private static List<RemoteFile> ParseFolderHtmlFallback(string html, Uri folderUri)
    {
        var files = new List<RemoteFile>();
        if (string.IsNullOrEmpty(html)) return files;

        foreach (Match m in AnchorRegex.Matches(html))
        {
            var href = WebUtility.HtmlDecode(m.Groups[1].Value);
            var text = WebUtility.HtmlDecode(TagRegex.Replace(m.Groups[2].Value, " ")).Trim();
            var nameMatch = Regex.Match(text, @"BOX一\d{4}\.exe");
            if (!nameMatch.Success) continue;

            var id = ExtractIdFromHref(href);
            if (id.Length == 0) continue;
            files.Add(BuildRemoteFile(nameMatch.Value, id, "", "", folderUri));
        }
        if (files.Count > 0) return files;

        // 再尝试内嵌 JSON 对象（键顺序不限）
        var jsonPattern = new Regex(
            @"""(?:name_all|name)""\s*:\s""([^""]*BOX一\d{4}\.exe[^""]*)""[\s\S]{0,300}?""id""\s*:\s""([^""]+)""",
            RegexOptions.Compiled);
        foreach (Match m in jsonPattern.Matches(html))
        {
            var name = CleanName(m.Groups[1].Value);
            if (!VersionService.IsExeName(name)) continue;
            files.Add(BuildRemoteFile(name, m.Groups[2].Value, "", "", folderUri));
        }
        return files;
    }

    private static string ExtractIdFromHref(string href)
    {
        if (string.IsNullOrWhiteSpace(href)) return "";
        if (href.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            Uri u;
            if (!Uri.TryCreate(href, UriKind.Absolute, out u)) return "";
            href = u.AbsolutePath;
        }
        var seg = href.Trim('/').Split('/').LastOrDefault() ?? "";
        return seg.Length >= 3 ? seg : "";
    }

    private static string CleanName(string raw)
    {
        var decoded = WebUtility.HtmlDecode(raw ?? "");
        var noTags = TagRegex.Replace(decoded, "");
        return noTags.Trim();
    }

    private static RemoteFile BuildRemoteFile(string name, string id, string size, string timeText, Uri folderUri)
    {
        DateTime parsed;
        var ok = VersionService.TryParseDate(name, out parsed);
        var detailUrl = id.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? id
            : new Uri(folderUri, "/" + id.TrimStart('/')).AbsoluteUri;

        return new RemoteFile
        {
            Name = name,
            Id = id,
            DetailUrl = detailUrl,
            Size = size.Trim(),
            TimeText = timeText.Trim(),
            Date = parsed,
            HasValidDate = ok,
        };
    }

    // ───────────────────────────── 直链解析 ─────────────────────────────

    /// <summary>把文件详情页一路解析成可下载的临时直链（dom + /file/ + url）。直链有时效，每次下载都现取。</summary>
    public async Task<string> ResolveDirectUrlAsync(RemoteFile file, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(file.DetailUrl))
            throw new LanzouApiException("文件详情页地址为空，无法解析下载地址。");

        // 1) 文件详情页
        var detail = await GetHtmlAsync(file.DetailUrl, null, DesktopUa, ct).ConfigureAwait(false);
        var detailHtml = detail.Body;
        var detailUri = detail.FinalUri;
        string pageError;
        if (LooksLikeErrorPage(detailHtml, out pageError)) throw new LanzouApiException(pageError);

        // 2) 详情页里的 iframe
        var iframeMatch = IframeRegex.Match(detailHtml);
        string postUrl;
        Dictionary<string, string> data;
        string postReferer;

        if (iframeMatch.Success)
        {
            var iframeUrl = new Uri(detailUri, WebUtility.HtmlDecode(iframeMatch.Groups[1].Value.Trim())).AbsoluteUri;

            // 部分版本 iframe 直接指向 ajaxm.php / ajaxfiles.php；多数版本指向 /fn?xxx，里面才有参数脚本
            var iframe = await GetHtmlAsync(iframeUrl, detailUri.AbsoluteUri, DesktopUa, ct).ConfigureAwait(false);
            var iframeHtml = iframe.Body;
            var iframeUri = iframe.FinalUri;
            string iframeError;
            if (LooksLikeErrorPage(iframeHtml, out iframeError)) throw new LanzouApiException(iframeError);

            var call = JsPageParser.FindAjaxCall(iframeHtml, "ajaxfiles.php", "ajaxm.php")
                       ?? JsPageParser.FindAjaxCall(detailHtml, "ajaxfiles.php", "ajaxm.php");

            if (call != null)
            {
                postUrl = new Uri(iframeUri, call.Value.Url).AbsoluteUri;
                data = call.Value.Data;
                postReferer = detailUri.AbsoluteUri;
            }
            else
            {
                // 兼容：iframe 或详情页里直接给了下载按钮
                var directHref = TryExtractDirectHref(iframeHtml, iframeUri) ?? TryExtractDirectHref(detailHtml, detailUri);
                if (directHref != null) return directHref;

                throw new LanzouParseException("文件下载页结构无法识别，网盘页面结构可能已变化。请点击“打开下载页”手动下载。");
            }
        }
        else
        {
            // 兼容旧版：详情页里直接有 ajax 调用或下载按钮
            var call = JsPageParser.FindAjaxCall(detailHtml, "ajaxfiles.php", "ajaxm.php");
            if (call != null)
            {
                postUrl = new Uri(detailUri, call.Value.Url).AbsoluteUri;
                data = call.Value.Data;
                postReferer = detailUri.AbsoluteUri;
            }
            else
            {
                var directHref = TryExtractDirectHref(detailHtml, detailUri);
                if (directHref != null) return directHref;

                throw new LanzouParseException("文件详情页中未找到下载接口，网盘页面结构可能已变化。请点击“打开下载页”手动下载。");
            }
        }

        // 3) POST 下载接口，拿到 dom + url
        data["action"] = "downprocess";
        if (!data.ContainsKey("kd")) data["kd"] = "1";
        if (!data.ContainsKey("ves")) data["ves"] = "1";

        var posted = await PostFormAsync(postUrl, postReferer, DesktopUa, data, ct).ConfigureAwait(false);
        var directUrl = ParseDownProcessJson(posted.Body);
        LogService.Info($"已解析下载直链：{file.Name}");
        return directUrl;
    }

    private static string ParseDownProcessJson(string json)
    {
        Dictionary<string, object> root;
        try
        {
            root = MiniJson.Parse(json) as Dictionary<string, object>;
        }
        catch (FormatException)
        {
            root = null;
        }
        if (root == null)
            throw new LanzouParseException("网盘下载接口返回的数据无法识别，网盘页面结构可能已变化。");

        var zt = GetJsonString(root, "zt");
        var url = GetJsonString(root, "url") ?? "";
        var dom = GetJsonString(root, "dom") ?? "";

        if (zt == "1" && url.Length > 0)
        {
            if (url.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return url;
            if (dom.Length == 0)
                throw new LanzouApiException("网盘返回的下载地址不完整，请稍后重试。");

            var d = dom.TrimEnd('/');
            if (url.StartsWith("/")) return d + url;
            return d + "/file/" + url;
        }

        var inf = GetJsonString(root, "inf") ?? GetJsonString(root, "msg") ?? "";
        throw new LanzouApiException(string.IsNullOrWhiteSpace(inf)
            ? $"网盘未能生成下载地址（zt={zt ?? "空"}），可能触发风控或链接已失效，请稍后重试。"
            : $"网盘返回：{inf}");
    }

    private static string TryExtractDirectHref(string html, Uri baseUri)
    {
        if (string.IsNullOrEmpty(html)) return null;
        foreach (Match m in AnchorRegex.Matches(html))
        {
            var href = WebUtility.HtmlDecode(m.Groups[1].Value);
            var text = WebUtility.HtmlDecode(TagRegex.Replace(m.Groups[2].Value, " "));
            if (text.IndexOf("下载", StringComparison.Ordinal) < 0) continue;
            Uri abs;
            if (!Uri.TryCreate(baseUri, href, out abs)) continue;
            if (abs.Scheme != Uri.UriSchemeHttp && abs.Scheme != Uri.UriSchemeHttps) continue;
            if (abs.Host.Equals(baseUri.Host, StringComparison.OrdinalIgnoreCase)) continue; // 只接受外部下载域名
            return abs.AbsoluteUri;
        }
        return null;
    }

    // ───────────────────────────── 下载 ─────────────────────────────

    /// <summary>
    /// 下载直链到 targetPath。直链页返回的可能是校验页、手机下载页（含最终地址）或文件本体，
    /// 这里逐跳处理：校验页自动带 cookie 重试，手机下载页提取最终地址，直到拿到文件流并写入磁盘。
    /// 取消或异常时由调用方负责清理 targetPath。
    /// </summary>
    public async Task DownloadToFileAsync(string directUrl, string detailReferer, string targetPath, IProgress<DownloadProgress> progress, CancellationToken ct)
    {
        var currentUrl = directUrl;
        var currentReferer = string.IsNullOrEmpty(detailReferer) ? null : detailReferer;

        for (var hop = 0; hop < MaxDownloadHops; hop++)
        {
            ct.ThrowIfCancellationRequested();

            var opened = await OpenAsync(currentUrl, currentReferer, MobileUa, ct).ConfigureAwait(false);

            if (opened.Binary != null)
            {
                using (var resp = opened.Binary)
                {
                    var total = resp.Content.Headers.ContentLength;
                    using (var fs = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                    using (var stream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                    {
                        var buffer = new byte[81920];
                        long received = 0;
                        long lastReportBytes = 0;
                        var sw = Stopwatch.StartNew();
                        int n;
                        while ((n = await stream.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false)) > 0)
                        {
                            await fs.WriteAsync(buffer, 0, n, ct).ConfigureAwait(false);
                            received += n;
                            if (progress != null && (received - lastReportBytes >= 512 * 1024 || sw.ElapsedMilliseconds >= 300))
                            {
                                lastReportBytes = received;
                                sw.Restart();
                                progress.Report(new DownloadProgress(received, total));
                            }
                        }
                        await fs.FlushAsync().ConfigureAwait(false);
                        progress?.Report(new DownloadProgress(received, total ?? received));
                        return;
                    }
                }
            }

            // 返回的是 HTML 页面
            var html = opened.Html ?? "";
            var pageUri = opened.FinalUri;
            string pageError;
            if (LooksLikeErrorPage(html, out pageError)) throw new LanzouApiException(pageError);

            // 手机下载页直接给出最终文件地址（id="ding" 的链接或 window.location 跳转）
            var next = TryExtractFinalDownloadUrl(html, pageUri);

            // 桌面端“验证并下载”页面兜底
            if (next == null)
            {
                var verified = await TryPassVerifyPageAsync(html, pageUri, ct).ConfigureAwait(false);
                if (verified != null) next = verified;
            }

            if (next == null)
                throw new LanzouParseException("未能从网盘下载页解析出最终下载地址，网盘页面结构可能已变化。请点击“打开下载页”手动下载。");

            // 下一跳的 Referer 用当前页去掉查询串的地址（CDN 防盗链校验用）
            currentReferer = pageUri.GetLeftPart(UriPartial.Path);
            currentUrl = next;
        }

        throw new LanzouApiException("下载跳转次数过多，已终止。");
    }

    private static string TryExtractFinalDownloadUrl(string html, Uri baseUri)
    {
        if (string.IsNullOrEmpty(html)) return null;

        var m = DingHrefRegex.Match(html);
        if (!m.Success) m = DingIdFirstRegex.Match(html);
        if (!m.Success) m = WindowLocationRegex.Match(html);
        if (!m.Success) return null;

        var raw = WebUtility.HtmlDecode(m.Groups[1].Value.Trim());
        Uri abs;
        if (Uri.TryCreate(baseUri, raw, out abs)) return abs.AbsoluteUri;
        return null;
    }

    /// <summary>桌面端“系统发现您的网络异常，需要验证后下载文件”页面的兜底处理（失败返回 null，由上层提示手动下载）。</summary>
    private async Task<string> TryPassVerifyPageAsync(string html, Uri pageUri, CancellationToken ct)
    {
        try
        {
            var call = JsPageParser.FindAjaxCall(html, "ajax.php");
            if (call == null) return null;

            var data = call.Value.Data;
            if (!data.ContainsKey("el"))
            {
                var m = Regex.Match(html, @"down_r\((\d+)\)");
                data["el"] = m.Success ? m.Groups[1].Value : "2";
            }

            var posted = await PostFormAsync(new Uri(pageUri, call.Value.Url).AbsoluteUri, pageUri.AbsoluteUri, MobileUa, data, ct).ConfigureAwait(false);
            var root = MiniJson.Parse(posted.Body) as Dictionary<string, object>;
            if (root != null && GetJsonString(root, "zt") == "1")
            {
                var u = GetJsonString(root, "url");
                if (!string.IsNullOrEmpty(u) && u.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return u;
            }
        }
        catch (Exception ex) when (!(ex is OperationCanceledException))
        {
            LogService.Warn("验证下载页处理失败：" + ex.Message);
        }
        return null;
    }

    private sealed class OpenResult
    {
        public string Html { get; set; }
        public HttpResponseMessage Binary { get; set; }
        public Uri FinalUri { get; set; }
    }

    /// <summary>请求一个地址：若返回 acw_sc__v2 校验页则算 cookie 自动重试；HTML 内容整页返回，其他类型返回可流式读取的响应。</summary>
    private async Task<OpenResult> OpenAsync(string url, string referer, string ua, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            using (var req = CreateRequest(HttpMethod.Get, url, referer, ua))
            {
                var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                var finalUri = (resp.RequestMessage != null && resp.RequestMessage.RequestUri != null) ? resp.RequestMessage.RequestUri : new Uri(url);
                var mediaType = resp.Content.Headers.ContentType != null && resp.Content.Headers.ContentType.MediaType != null ? resp.Content.Headers.ContentType.MediaType : "";

                if (mediaType.IndexOf("html", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    if (!resp.IsSuccessStatusCode)
                    {
                        var code = (int)resp.StatusCode;
                        resp.Dispose();
                        throw new LanzouApiException($"下载地址返回异常状态（HTTP {code}），请稍后重试。");
                    }
                    return new OpenResult { Binary = resp, FinalUri = finalUri };
                }

                string body;
                using (resp)
                {
                    body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                }

                string arg1;
                if (AcwScV2.TryExtractArg1(body, out arg1))
                {
                    var cookieValue = AcwScV2.Compute(arg1);
                    if (cookieValue.Length > 0)
                    {
                        try { _cookies.Add(new Cookie("acw_sc__v2", cookieValue, "/", finalUri.Host)); } catch { /* 忽略 cookie 写入失败 */ }
                        continue;
                    }
                }

                if (!resp.IsSuccessStatusCode)
                    throw new LanzouApiException($"网盘页面返回异常状态（HTTP {(int)resp.StatusCode}），请稍后重试。");

                return new OpenResult { Html = body, FinalUri = finalUri };
            }
        }

        throw new LanzouParseException("网盘页面的人机校验未通过（acw_sc__v2），请稍后重试。");
    }

    // ───────────────────────────── 通用 HTTP ─────────────────────────────

    private async Task<HttpText> GetHtmlAsync(string url, string referer, string ua, CancellationToken ct)
        => await GetStringCoreAsync(() => CreateRequest(HttpMethod.Get, url, referer, ua), ct).ConfigureAwait(false);

    private async Task<HttpText> PostFormAsync(string url, string referer, string ua, IDictionary<string, string> form, CancellationToken ct)
        => await GetStringCoreAsync(() =>
        {
            var req = CreateRequest(HttpMethod.Post, url, referer, ua);
            req.Content = new FormUrlEncodedContent(form);
            return req;
        }, ct).ConfigureAwait(false);

    private sealed class HttpText
    {
        public string Body { get; set; }
        public Uri FinalUri { get; set; }
    }

    private static HttpRequestMessage CreateRequest(HttpMethod method, string url, string referer, string ua)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.TryAddWithoutValidation("User-Agent", ua);
        req.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9");
        req.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/json,application/octet-stream,*/*;q=0.8");
        if (method == HttpMethod.Post) req.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        Uri refUri;
        if (!string.IsNullOrEmpty(referer) && Uri.TryCreate(referer, UriKind.Absolute, out refUri))
            req.Headers.Referrer = refUri;
        return req;
    }

    /// <summary>发送请求并读取完整字符串；遇到 acw_sc__v2 校验页自动计算 cookie 后重试（最多 4 次）。</summary>
    private async Task<HttpText> GetStringCoreAsync(Func<HttpRequestMessage> requestFactory, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            using (var req = requestFactory())
            using (var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false))
            {
                var finalUri = (resp.RequestMessage != null && resp.RequestMessage.RequestUri != null)
                    ? resp.RequestMessage.RequestUri
                    : (req.RequestUri ?? new Uri("https://localhost/"));
                var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);

                string arg1;
                if (AcwScV2.TryExtractArg1(body, out arg1))
                {
                    var cookieValue = AcwScV2.Compute(arg1);
                    if (cookieValue.Length > 0)
                    {
                        try { _cookies.Add(new Cookie("acw_sc__v2", cookieValue, "/", finalUri.Host)); } catch { /* 忽略 cookie 写入失败 */ }
                        continue;
                    }
                }

                if (!resp.IsSuccessStatusCode)
                    throw new LanzouApiException($"网盘返回异常状态（HTTP {(int)resp.StatusCode}），请稍后重试。");

                return new HttpText { Body = body, FinalUri = finalUri };
            }
        }

        throw new LanzouParseException("网盘页面的人机校验未通过（acw_sc__v2），请稍后重试。");
    }

    private static List<object> GetArray(Dictionary<string, object> obj, string name)
    {
        object v;
        if (!obj.TryGetValue(name, out v) || v == null) return null;
        return v as List<object>;
    }

    private static string GetJsonString(Dictionary<string, object> obj, string name)
    {
        if (obj == null) return null;
        object v;
        if (!obj.TryGetValue(name, out v) || v == null) return null;
        if (v is string) return (string)v;
        if (v is bool) return (bool)v ? "1" : "0";
        return Convert.ToString(v, CultureInfo.InvariantCulture);
    }

    /// <summary>识别常见的中文错误页（文件失效、被封禁等），命中时返回可展示的中文提示。</summary>
    private static bool LooksLikeErrorPage(string html, out string message)
    {
        message = "";
        if (string.IsNullOrEmpty(html)) return false;

        var compact = Regex.Replace(html, @"\s+", "");
        if (compact.IndexOf("取消分享", StringComparison.Ordinal) >= 0)
        {
            message = "该文件已被取消分享，无法下载。";
            return true;
        }
        if (compact.IndexOf("文件不存在", StringComparison.Ordinal) >= 0 || compact.IndexOf("文件已被删除", StringComparison.Ordinal) >= 0 || compact.IndexOf("来晚啦", StringComparison.Ordinal) >= 0)
        {
            message = "文件不存在或已被删除。";
            return true;
        }
        if (compact.IndexOf("禁止分享", StringComparison.Ordinal) >= 0 || compact.IndexOf("文件被封禁", StringComparison.Ordinal) >= 0)
        {
            message = "该文件已被禁止分享或封禁。";
            return true;
        }
        if (compact.IndexOf("访问过于频繁", StringComparison.Ordinal) >= 0 || compact.IndexOf("访问频繁", StringComparison.Ordinal) >= 0)
        {
            message = "访问网盘过于频繁，请稍后再试。";
            return true;
        }
        return false;
    }

    public void Dispose() => _http.Dispose();
}
