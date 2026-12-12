using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Velopack;
using Velopack.Logging;
using Velopack.Sources;

namespace SnapLink;

internal sealed record LanzouShare(Uri Url, string ShareId, string? Password);

internal sealed class LanzouWebVerificationException(LanzouShare share, string message) : Exception(message)
{
    public LanzouShare Share { get; } = share;
}

internal sealed record LanzouFileItem(string Id, string Name, Uri PageUrl, bool DirectPasswordPage = false);

internal static class LanzouClient
{
    internal const string BrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private static readonly string[] FallbackMirrorHosts =
        ["www.lanzout.com", "www.lanzoup.com", "www.lanzouv.com", "www.lanzoux.com", "www.lanzouq.com"];

    private static readonly Regex AllowedAjaxHostPattern = new(
        @"^(?:[a-z0-9-]+\.)*(?:lanzou[a-z]?|lan[zs]o[ux]|woozooo)\.(?:com|net|org|cn)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseDefaultCredentials = false,
        AutomaticDecompression = DecompressionMethods.All
    }) { Timeout = TimeSpan.FromMinutes(10) };

    private static readonly HttpClient ShortHttp = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseDefaultCredentials = false,
        AutomaticDecompression = DecompressionMethods.All
    }) { Timeout = TimeSpan.FromSeconds(20) };

    internal static async Task<IReadOnlyList<LanzouFileItem>> ListFilesAsync(LanzouShare share, CancellationToken token)
    {
        var (pageUrl, html) = await FetchSharePageWithMirrorFallbackAsync(share, token);
        string origin = $"https://{pageUrl.IdnHost}";
        bool isFolder = html.Contains("filemoreajax", StringComparison.OrdinalIgnoreCase) ||
                        html.Contains("file_more", StringComparison.OrdinalIgnoreCase) ||
                        html.Contains("class=\"filemore\"", StringComparison.OrdinalIgnoreCase);

        if (!isFolder)
        {
            string title = ExtractTitle(html) ?? share.ShareId;
            return [new LanzouFileItem(share.ShareId, title, pageUrl, !string.IsNullOrEmpty(share.Password))];
        }

        string cleanScript = StripJsComments(ExtractScripts(html));
        var ajaxPathMatch = Regex.Match(cleanScript, @"url\s*:\s*[""']([^""']*filemoreajax\.php[^""']*)[""']", RegexOptions.IgnoreCase);
        string ajaxPath = ajaxPathMatch.Success ? ajaxPathMatch.Groups[1].Value : "/filemoreajax.php";
        if (!Uri.TryCreate(new Uri(origin), ajaxPath, out var folderAjaxUri) ||
            !string.Equals(folderAjaxUri.IdnHost, pageUrl.IdnHost, StringComparison.OrdinalIgnoreCase))
            folderAjaxUri = new Uri(origin + "/filemoreajax.php");

        var fields = new Dictionary<string, string>();
        foreach (string key in new[] { "lx", "fid", "uid", "puid", "rep", "t", "k", "up", "ls" })
        {
            string? val = ResolveAjaxFieldOrVar(cleanScript, key);
            if (val is not null) fields[key] = val;
        }
        if (!fields.ContainsKey("lx") || !fields.ContainsKey("fid") || !fields.ContainsKey("t") || !fields.ContainsKey("k"))
            throw new InvalidOperationException("蓝奏云文件夹分享页缺少必要的校验参数。");

        fields["pg"] = "1";
        fields.TryAdd("rep", "0");
        fields.TryAdd("up", "1");
        fields["ls"] = string.IsNullOrEmpty(share.Password) ? "0" : "1";
        fields["pwd"] = share.Password ?? "";

        using var doc = await PostFormJsonAsync(folderAjaxUri, fields, pageUrl, origin, share, token);
        var root = doc.RootElement;
        int zt = ReadInt(root, "zt");
        if (zt == 3)
            throw new InvalidOperationException("蓝奏云提取码不匹配。");
        if (zt == 2)
            return [];
        if (zt != 1)
            throw new InvalidOperationException("蓝奏云文件夹列表读取失败。");

        var list = new List<LanzouFileItem>();
        if (root.TryGetProperty("text", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (ReadInt(item, "t") == 1) continue; // 跳过推广项
                string? id = item.TryGetProperty("id", out var idProp) ? idProp.ToString() : null;
                if (string.IsNullOrWhiteSpace(id) || id == "-1" ||
                    id.Contains("..", StringComparison.Ordinal) || id.Contains("//", StringComparison.Ordinal) ||
                    !Regex.IsMatch(id, @"^[a-zA-Z0-9_?=&/-]{1,240}$"))
                    continue;
                string rawName = item.TryGetProperty("name_all", out var nameAll) && nameAll.ValueKind == JsonValueKind.String
                    ? nameAll.GetString()!
                    : item.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String
                        ? nameProp.GetString()! : id;
                string cleanName = CleanHtmlText(rawName);
                list.Add(new LanzouFileItem(id, cleanName, new Uri($"{origin}/{id.TrimStart('/')}")));
            }
        }
        return list;
    }

    internal static async Task<(IReadOnlyList<Uri> CandidateUrls, Uri Referer)> ResolveDownloadCandidatesAsync(
        LanzouShare share, LanzouFileItem file, CancellationToken token)
    {
        var (pageUrl, html) = await GetTextWithRedirectsAsync(file.PageUrl, share.Url, share, token);
        string origin = $"https://{pageUrl.IdnHost}";
        Uri ajaxReferer = pageUrl;

        var iframes = Regex.Matches(html, @"<iframe[^>]+src=[""']([^""']+)[""']", RegexOptions.IgnoreCase);
        if (iframes.Count > 0)
        {
            string rawSrc = WebUtility.HtmlDecode(iframes[^1].Groups[1].Value);
            if (!Uri.TryCreate(pageUrl, rawSrc, out var iframeUrl) ||
                !string.Equals(iframeUrl.IdnHost, pageUrl.IdnHost, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("蓝奏云下载内嵌页地址无效。");
            var iframeResp = await GetTextWithRedirectsAsync(iframeUrl, pageUrl, share, token);
            ajaxReferer = iframeResp.FinalUrl;
            html = iframeResp.Body;
        }

        string cleanScript = StripJsComments(ExtractScripts(html));
        var fileIdMatch = Regex.Match(cleanScript, @"(?:ajaxm|ajaxfile)\.php\?file=(\d+)|file=(\d+)", RegexOptions.IgnoreCase);
        string fileId = fileIdMatch.Success
            ? (fileIdMatch.Groups[1].Success ? fileIdMatch.Groups[1].Value : fileIdMatch.Groups[2].Value)
            : "";

        string? sign = ResolveAjaxFieldOrVar(cleanScript, "sign")
            ?? ReadJsVariable(cleanScript, "wp_sign")
            ?? ReadJsVariable(cleanScript, "sign");
        if (string.IsNullOrEmpty(sign))
            throw new InvalidOperationException("蓝奏云页面缺少下载签名参数。");

        bool needPassword = iframes.Count == 0 && !string.IsNullOrEmpty(share.Password) &&
            (file.DirectPasswordPage || cleanScript.Contains("'p'", StringComparison.Ordinal) ||
             cleanScript.Contains("\"p\"", StringComparison.Ordinal) ||
             cleanScript.Contains("pwd", StringComparison.OrdinalIgnoreCase));

        // 提取前端真实使用的 ajax 域名（如 domain2 = 'https://apifile.lanzouw.com/ajaxfile.php?file=...'）
        Uri? ajaxUri = null;
        string? domAjax = ReadJsVariable(cleanScript, "domain2") ?? ReadJsVariable(cleanScript, "domain1");
        if (!string.IsNullOrEmpty(domAjax) && Uri.TryCreate(ajaxReferer, domAjax, out var parsedDomAjax) &&
            parsedDomAjax.Scheme == Uri.UriSchemeHttps && AllowedAjaxHostPattern.IsMatch(parsedDomAjax.IdnHost))
        {
            ajaxUri = parsedDomAjax;
        }
        else
        {
            var explicitUrlMatch = Regex.Match(cleanScript, @"url\s*:\s*[""']([^""']*ajax[^""']*)[""']", RegexOptions.IgnoreCase);
            if (explicitUrlMatch.Success && Uri.TryCreate(ajaxReferer, explicitUrlMatch.Groups[1].Value, out var parsedAjax) &&
                parsedAjax.Scheme == Uri.UriSchemeHttps && AllowedAjaxHostPattern.IsMatch(parsedAjax.IdnHost))
            {
                ajaxUri = parsedAjax;
            }
        }
        if (ajaxUri is null)
        {
            if (string.IsNullOrEmpty(fileId))
                throw new InvalidOperationException("蓝奏云页面缺少文件标识。");
            ajaxUri = new Uri($"{origin}/ajaxm.php?file={fileId}");
        }

        // 检查前端脚本中的 kdns==0 直连下载节点（如 https://developer2oss.lanzouc.com:661）
        var domDownOverrideMatch = Regex.Match(cleanScript, @"dom_down\s*=\s*[""'](https://[^""'\s]+)[""']", RegexOptions.IgnoreCase);
        string? domDownOverride = domDownOverrideMatch.Success ? domDownOverrideMatch.Groups[1].Value : null;
        string kdValue = domDownOverride is not null ? "0" : (ResolveAjaxFieldOrVar(cleanScript, "kd") ?? "1");

        var fields = new Dictionary<string, string>
        {
            ["action"] = "downprocess",
            ["sign"] = sign,
            ["kd"] = kdValue
        };

        if (needPassword)
        {
            fields["p"] = share.Password!;
        }
        else
        {
            string key = ReadJsVariable(cleanScript, "ajaxdata") ?? ReadJsVariable(cleanScript, "websignkey") ?? "";
            fields["websignkey"] = ResolveAjaxFieldOrVar(cleanScript, "websignkey") ?? key;
            fields["signs"] = ResolveAjaxFieldOrVar(cleanScript, "signs") ?? key;
            fields["websign"] = ResolveAjaxFieldOrVar(cleanScript, "websign") ?? "";
            fields["ves"] = ResolveAjaxFieldOrVar(cleanScript, "ves") ?? "1";
        }

        using var json = await PostFormJsonAsync(ajaxUri, fields, ajaxReferer, origin, share, token);
        var root = json.RootElement;
        int zt = ReadInt(root, "zt");
        if (zt == 3)
            throw new InvalidOperationException("蓝奏云提取码错误。");
        if (zt != 1)
            throw new InvalidOperationException("蓝奏云下载地址获取失败。");

        string? dom = root.TryGetProperty("dom", out var domProp) && domProp.ValueKind == JsonValueKind.String ? domProp.GetString() : null;
        string? rel = root.TryGetProperty("url", out var urlProp) && urlProp.ValueKind == JsonValueKind.String ? urlProp.GetString() : null;
        if (string.IsNullOrWhiteSpace(dom) || string.IsNullOrWhiteSpace(rel) || rel.StartsWith('/') || rel.Contains("..", StringComparison.Ordinal))
            throw new InvalidOperationException("蓝奏云未返回有效下载路径。");

        var candidates = new List<Uri>();
        if (!string.IsNullOrWhiteSpace(domDownOverride) &&
            Uri.TryCreate(domDownOverride.TrimEnd('/') + "/file/" + rel.TrimStart('/'), UriKind.Absolute, out var overrideUri) &&
            overrideUri.Scheme == Uri.UriSchemeHttps)
        {
            candidates.Add(overrideUri);
        }
        if (Uri.TryCreate(dom.TrimEnd('/') + "/file/" + rel.TrimStart('/'), UriKind.Absolute, out var standardUri) &&
            standardUri.Scheme == Uri.UriSchemeHttps && !candidates.Contains(standardUri))
        {
            candidates.Add(standardUri);
        }
        if (candidates.Count == 0)
            throw new InvalidOperationException("蓝奏云未返回可用 HTTPS 下载节点。");

        return (candidates, ajaxReferer);
    }

    internal static async Task<byte[]> DownloadSmallBytesAsync(LanzouShare share, LanzouFileItem file, int maxBytes,
        CancellationToken token)
    {
        var (candidates, referer) = await ResolveDownloadCandidatesAsync(share, file, token);
        using var response = await OpenDownloadResponseAsync(candidates, referer, share, token);
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(chunk, token)) > 0)
        {
            if (buffer.Length + read > maxBytes)
                throw new InvalidOperationException("更新清单文件超出大小限制。");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    internal static async Task DownloadToFileAsync(LanzouShare share, LanzouFileItem file, string destinationPath,
        Action<int>? progress, CancellationToken token)
    {
        var (candidates, referer) = await ResolveDownloadCandidatesAsync(share, file, token);
        using var response = await OpenDownloadResponseAsync(candidates, referer, share, token);

        long? totalLength = response.Content.Headers.ContentLength;
        string tempPath = destinationPath + ".downloading";
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        try
        {
            await using (var input = await response.Content.ReadAsStreamAsync(token))
            await using (var output = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                byte[] buffer = new byte[65536];
                long received = 0;
                int lastPercent = -1;
                int read;
                while ((read = await input.ReadAsync(buffer, token)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), token);
                    received += read;
                    if (totalLength is > 0 && progress is not null)
                    {
                        int percent = Math.Clamp((int)(received * 100 / totalLength.Value), 0, 100);
                        if (percent != lastPercent)
                        {
                            lastPercent = percent;
                            progress(percent);
                        }
                    }
                }
            }
            File.Move(tempPath, destinationPath, overwrite: true);
            progress?.Invoke(100);
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); }
            catch (IOException) { }
        }
    }

    private static async Task<HttpResponseMessage> OpenDownloadResponseAsync(IReadOnlyList<Uri> candidates,
        Uri referer, LanzouShare share, CancellationToken token)
    {
        Exception? lastError = null;
        foreach (var startUri in candidates)
        {
            try
            {
                Uri current = startUri;
                for (int redirect = 0; redirect < 5; redirect++)
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, current);
                    request.Headers.UserAgent.ParseAdd(BrowserUserAgent);
                    request.Headers.AcceptLanguage.ParseAdd("zh-CN,zh;q=0.9,en;q=0.8");
                    if (redirect == 0)
                    {
                        request.Headers.Referrer = referer;
                        request.Headers.TryAddWithoutValidation("Cookie", "down_ip=1");
                    }

                    var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
                    if (IsRedirect(response.StatusCode) && response.Headers.Location is { } location)
                    {
                        response.Dispose();
                        if (!Uri.TryCreate(current, location, out var next) || next.Scheme != Uri.UriSchemeHttps)
                            throw new InvalidOperationException("蓝奏云下载重定向地址无效。");
                        current = next;
                        continue;
                    }
                    if (!response.IsSuccessStatusCode)
                    {
                        int code = (int)response.StatusCode;
                        response.Dispose();
                        throw new HttpRequestException($"蓝奏云下载节点返回 HTTP {code}。");
                    }
                    string? mediaType = response.Content.Headers.ContentType?.MediaType;
                    if (string.Equals(mediaType, "text/html", StringComparison.OrdinalIgnoreCase))
                    {
                        response.Dispose();
                        throw new LanzouWebVerificationException(share, "蓝奏云下载节点触发网页访问确认。");
                    }
                    return response;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                lastError = error;
            }
        }
        throw lastError ?? new InvalidOperationException("蓝奏云直连下载失败。");
    }

    private static async Task<(Uri FinalUrl, string Body)> FetchSharePageWithMirrorFallbackAsync(LanzouShare share,
        CancellationToken token)
    {
        var candidateUris = new List<Uri> { share.Url };
        foreach (string mirror in FallbackMirrorHosts)
        {
            if (!string.Equals(mirror, share.Url.IdnHost, StringComparison.OrdinalIgnoreCase))
                candidateUris.Add(new Uri($"https://{mirror}/{share.ShareId}"));
        }

        Exception? lastNetworkError = null;
        foreach (var candidate in candidateUris)
        {
            try
            {
                return await GetTextWithRedirectsAsync(candidate, null, share, token);
            }
            catch (HttpRequestException error)
            {
                lastNetworkError = error;
            }
            catch (TaskCanceledException error) when (!token.IsCancellationRequested)
            {
                lastNetworkError = error;
            }
        }
        throw lastNetworkError ?? new HttpRequestException("无法连接蓝奏云分享页面。");
    }

    private static async Task<(Uri FinalUrl, string Body)> GetTextWithRedirectsAsync(Uri url, Uri? referer,
        LanzouShare share, CancellationToken token)
    {
        Uri current = url;
        for (int redirect = 0; redirect < 4; redirect++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            request.Headers.UserAgent.ParseAdd(BrowserUserAgent);
            request.Headers.AcceptLanguage.ParseAdd("zh-CN,zh;q=0.9");
            if (referer is not null) request.Headers.Referrer = referer;

            using var response = await ShortHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (IsRedirect(response.StatusCode) && response.Headers.Location is { } location)
            {
                if (!Uri.TryCreate(current, location, out var next) || next.Scheme != Uri.UriSchemeHttps)
                    throw new InvalidOperationException("蓝奏云分享跳转地址无效。");
                current = next;
                continue;
            }
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"蓝奏云页面返回 HTTP {(int)response.StatusCode}。");

            string html = await ReadBoundedStringAsync(response.Content, 2 * 1024 * 1024, token);
            if (html.Contains("acw_sc__v2", StringComparison.Ordinal) ||
                html.Contains("arg1=", StringComparison.Ordinal) ||
                html.Contains("访问验证", StringComparison.Ordinal))
                throw new LanzouWebVerificationException(share, "蓝奏云要求浏览器网页安全验证。");
            if (!html.Contains('<') || Regex.IsMatch(html, "文件(?:已被取消|不存在)|分享(?:已取消|已失效)"))
                throw new InvalidOperationException("蓝奏云分享链接不存在或已失效。");

            return (current, html);
        }
        throw new InvalidOperationException("蓝奏云页面跳转次数过多。");
    }

    private static async Task<JsonDocument> PostFormJsonAsync(Uri url, Dictionary<string, string> fields, Uri referer,
        string origin, LanzouShare share, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.UserAgent.ParseAdd(BrowserUserAgent);
        request.Headers.AcceptLanguage.ParseAdd("zh-CN,zh;q=0.9");
        request.Headers.Referrer = referer;
        request.Headers.Add("Origin", origin);
        if (string.Equals(url.IdnHost, referer.IdnHost, StringComparison.OrdinalIgnoreCase))
            request.Headers.Add("X-Requested-With", "XMLHttpRequest");
        request.Content = new FormUrlEncodedContent(fields);

        using var response = await ShortHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"蓝奏云接口返回 HTTP {(int)response.StatusCode}。");

        string body = await ReadBoundedStringAsync(response.Content, 1024 * 1024, token);
        if (body.Contains("acw_sc__v2", StringComparison.Ordinal) || body.Contains("arg1=", StringComparison.Ordinal))
            throw new LanzouWebVerificationException(share, "蓝奏云接口触发网页验证。");

        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            throw new LanzouWebVerificationException(share, "蓝奏云未返回标准 JSON 数据。");
        }
    }

    private static async Task<string> ReadBoundedStringAsync(HttpContent content, int maxBytes, CancellationToken token)
    {
        await using var stream = await content.ReadAsStreamAsync(token);
        using var ms = new MemoryStream();
        byte[] buf = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(buf, token)) > 0)
        {
            if (ms.Length + read > maxBytes)
                throw new InvalidOperationException("响应内容超出大小上限。");
            ms.Write(buf, 0, read);
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    internal static string ExtractScripts(string html)
    {
        var sb = new StringBuilder();
        foreach (Match match in Regex.Matches(html, @"<script\b[^>]*>([\s\S]*?)</script>", RegexOptions.IgnoreCase))
        {
            sb.AppendLine(match.Groups[1].Value);
        }
        return sb.Length > 0 ? sb.ToString() : html;
    }

    internal static string StripJsComments(string script)
    {
        string noBlock = Regex.Replace(script, @"/\*[\s\S]*?\*/", "");
        return Regex.Replace(noBlock, @"(?m)(?:^|(?<=[;\{\}\r\n]))\s*//[^\r\n]*", "");
    }

    internal static string? ResolveAjaxFieldOrVar(string cleanScript, string fieldName)
    {
        string escaped = Regex.Escape(fieldName);
        string pattern = $@"(?<![a-zA-Z0-9_$])(?:""{escaped}""|'{escaped}'|{escaped})(?![a-zA-Z0-9_$])\s*:\s*(?:([""'])([^""'\r\n]*)\1|(\d+)|([a-zA-Z_$][a-zA-Z0-9_$]*))";
        var matches = Regex.Matches(cleanScript, pattern);
        for (int i = matches.Count - 1; i >= 0; i--)
        {
            var m = matches[i];
            if (m.Groups[2].Success) return m.Groups[2].Value;
            if (m.Groups[3].Success) return m.Groups[3].Value;
            if (m.Groups[4].Success)
            {
                string varName = m.Groups[4].Value;
                if (varName is "true" or "false" or "null" or "undefined") continue;
                string? resolved = ReadJsVariable(cleanScript, varName);
                if (resolved is not null) return resolved;
            }
        }
        return ReadJsVariable(cleanScript, fieldName);
    }

    internal static string? ReadJsVariable(string cleanScript, string varName)
    {
        string strPattern = $@"\b(?:var|let|const)?\s*{Regex.Escape(varName)}\s*=\s*([""'])([^""'\r\n]{{0,4096}})\1\s*[;,]?";
        var strMatches = Regex.Matches(cleanScript, strPattern);
        if (strMatches.Count > 0) return strMatches[^1].Groups[2].Value;

        string numPattern = $@"\b(?:var|let|const)?\s*{Regex.Escape(varName)}\s*=\s*(\d{{1,32}})\s*[;,]?";
        var numMatches = Regex.Matches(cleanScript, numPattern);
        if (numMatches.Count > 0) return numMatches[^1].Groups[1].Value;

        return null;
    }

    private static string? ExtractTitle(string html)
    {
        var match = Regex.Match(html, @"<title[^>]*>([\s\S]*?)</title>", RegexOptions.IgnoreCase);
        if (!match.Success) return null;
        string raw = CleanHtmlText(match.Groups[1].Value);
        raw = Regex.Replace(raw, @"\s*[-–_]\s*蓝奏.*$", "", RegexOptions.IgnoreCase).Trim();
        return raw.Length > 0 ? raw : null;
    }

    private static string CleanHtmlText(string value) =>
        WebUtility.HtmlDecode(Regex.Replace(value, "<[^>]+>", "")).Trim();

    private static int ReadInt(JsonElement element, string prop)
    {
        if (!element.TryGetProperty(prop, out var val)) return 0;
        if (val.ValueKind == JsonValueKind.Number && val.TryGetInt32(out int num)) return num;
        if (val.ValueKind == JsonValueKind.String && int.TryParse(val.GetString(), out int parsed)) return parsed;
        return 0;
    }

    private static bool IsRedirect(HttpStatusCode status) =>
        (int)status is 301 or 302 or 303 or 307 or 308;
}

internal sealed class LanzouUpdateSource(LanzouShare share, CancellationToken outerToken = default) : IUpdateSource
{
    private IReadOnlyList<LanzouFileItem>? cachedFiles;

    internal async Task<IReadOnlyList<LanzouFileItem>> GetFilesAsync(CancellationToken token) =>
        cachedFiles ??= await LanzouClient.ListFilesAsync(share, token);

    public async Task<VelopackAssetFeed> GetReleaseFeed(IVelopackLogger logger, string? appId, string channel,
        Guid? stagingId = null, VelopackAsset? latestLocalRelease = null)
    {
        var files = await GetFilesAsync(outerToken);
        string expectedChannel = string.IsNullOrWhiteSpace(channel) ? "win" : channel;
        var feedFile = FindFeedFile(files, expectedChannel)
            ?? throw new FileNotFoundException("蓝奏云分享目录中未找到更新清单文件。");

        byte[] bytes = await LanzouClient.DownloadSmallBytesAsync(share, feedFile, 512 * 1024, outerToken);
        string json = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF').Trim();
        return VelopackAssetFeed.FromJson(json);
    }

    public async Task DownloadReleaseEntry(IVelopackLogger logger, VelopackAsset releaseEntry, string localFile,
        Action<int> progress, CancellationToken cancelToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(outerToken, cancelToken);
        var files = await GetFilesAsync(linked.Token);
        var packageFile = FindPackageFile(files, releaseEntry)
            ?? throw new FileNotFoundException($"蓝奏云分享目录中未找到更新包 {releaseEntry.FileName}。");

        await LanzouClient.DownloadToFileAsync(share, packageFile, localFile, progress, linked.Token);
    }

    internal static LanzouFileItem? FindFeedFile(IEnumerable<LanzouFileItem> files, string channel)
    {
        string targetJson = $"releases.{channel}.json";
        string targetTxt = $"releases.{channel}.txt";
        string targetJsonTxt = $"releases.{channel}.json.txt";
        string targetUnderscoreTxt = $"releases_{channel}.txt";
        string targetUnderscoreJson = $"releases_{channel}.json";

        return files.FirstOrDefault(f =>
            f.Name.Equals(targetJson, StringComparison.OrdinalIgnoreCase) ||
            f.Name.Equals(targetTxt, StringComparison.OrdinalIgnoreCase) ||
            f.Name.Equals(targetJsonTxt, StringComparison.OrdinalIgnoreCase) ||
            f.Name.Equals(targetUnderscoreTxt, StringComparison.OrdinalIgnoreCase) ||
            f.Name.Equals(targetUnderscoreJson, StringComparison.OrdinalIgnoreCase));
    }

    internal static LanzouFileItem? FindPackageFile(IEnumerable<LanzouFileItem> files, VelopackAsset asset)
    {
        string exact = asset.FileName;
        string exactZip = asset.FileName + ".zip";
        string underscoreZip = exact.Replace('.', '_') + ".zip";
        string versionStr = asset.Version.ToString();
        bool wantDelta = asset.Type == VelopackAssetType.Delta;

        foreach (var f in files)
        {
            if (f.Name.Equals(exact, StringComparison.OrdinalIgnoreCase) ||
                f.Name.Equals(exactZip, StringComparison.OrdinalIgnoreCase) ||
                f.Name.Equals(underscoreZip, StringComparison.OrdinalIgnoreCase))
                return f;
        }

        string kindTag = wantDelta ? "delta" : "full";
        return files.FirstOrDefault(f =>
            f.Name.Contains(versionStr, StringComparison.OrdinalIgnoreCase) &&
            f.Name.Contains(kindTag, StringComparison.OrdinalIgnoreCase) &&
            (f.Name.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase) ||
             f.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)));
    }

    internal static (LanzouFileItem File, Version Version)? FindNewestPortableZip(IEnumerable<LanzouFileItem> files)
    {
        (LanzouFileItem File, Version Version)? best = null;
        foreach (var file in files)
        {
            if (!file.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
                file.Name.Contains("nupkg", StringComparison.OrdinalIgnoreCase))
                continue;
            var match = Regex.Match(file.Name, @"(?<!\d)(\d+\.\d+\.\d+(?:\.\d+)?)(?!\d)");
            if (!match.Success || !Version.TryParse(match.Groups[1].Value, out var ver))
                continue;
            if (best is null || ver > best.Value.Version)
                best = (file, ver);
        }
        return best;
    }
}

internal static class PortableZipSelfUpdater
{
    internal static string ExtractAndValidateZip(string zipPath, string stageDir)
    {
        string extractDir = Path.Combine(stageDir, "extracted");
        if (Directory.Exists(extractDir)) Directory.Delete(extractDir, recursive: true);
        Directory.CreateDirectory(extractDir);

        string fullRoot = Path.GetFullPath(extractDir + Path.DirectorySeparatorChar);
        using (var archive = ZipFile.OpenRead(zipPath))
        {
            foreach (var entry in archive.Entries)
            {
                string destPath = Path.GetFullPath(Path.Combine(extractDir, entry.FullName));
                if (!destPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("更新包包含无效路径。");
                if (string.IsNullOrEmpty(entry.Name))
                {
                    Directory.CreateDirectory(destPath);
                    continue;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
                entry.ExtractToFile(destPath, overwrite: true);
            }
        }

        bool hasPortableLayout = File.Exists(Path.Combine(extractDir, "current", "SnapLink.exe"));
        bool hasFlatLayout = File.Exists(Path.Combine(extractDir, "SnapLink.exe"));
        if (!hasPortableLayout && !hasFlatLayout)
            throw new InvalidOperationException("下载的压缩包不是有效的 SnapLink 发布包。");

        return extractDir;
    }

    internal static void LaunchReplaceAndRestart(string stageDir, string extractedDir, bool startInTray)
    {
        string baseDir = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        bool installedInCurrentSubdir = string.Equals(Path.GetFileName(baseDir), "current", StringComparison.OrdinalIgnoreCase) &&
            Directory.GetParent(baseDir) is not null;
        bool archiveHasCurrentSubdir = File.Exists(Path.Combine(extractedDir, "current", "SnapLink.exe"));

        string targetDir;
        string sourceDir;
        string launchExe;

        if (installedInCurrentSubdir && archiveHasCurrentSubdir)
        {
            targetDir = Directory.GetParent(baseDir)!.FullName;
            sourceDir = extractedDir;
            string stubLauncher = Path.Combine(targetDir, "截图与外链.exe");
            launchExe = File.Exists(Path.Combine(sourceDir, "截图与外链.exe"))
                ? stubLauncher
                : Path.Combine(targetDir, "current", "SnapLink.exe");
        }
        else
        {
            targetDir = baseDir;
            sourceDir = archiveHasCurrentSubdir ? Path.Combine(extractedDir, "current") : extractedDir;
            launchExe = Path.Combine(targetDir, "SnapLink.exe");
        }

        string scriptPath = Path.Combine(stageDir, "apply-update.ps1");
        string trayArg = startInTray ? "'--start-in-tray'" : "";
        int currentPid = Environment.ProcessId;

        string script = $$"""
            $ErrorActionPreference = 'SilentlyContinue'
            Wait-Process -Id {{currentPid}} -Timeout 45
            Start-Sleep -Milliseconds 500
            $src = '{{EscapeSingleQuotes(sourceDir)}}'
            $dst = '{{EscapeSingleQuotes(targetDir)}}'
            for ($attempt = 0; $attempt -lt 8; $attempt++) {
                $Error.Clear()
                Copy-Item -Path (Join-Path $src '*') -Destination $dst -Recurse -Force -ErrorAction Continue
                if ($Error.Count -eq 0) { break }
                Start-Sleep -Milliseconds 700
            }
            $exe = '{{EscapeSingleQuotes(launchExe)}}'
            if (Test-Path $exe) {
                if ('{{trayArg}}' -ne '') {
                    Start-Process -FilePath $exe -ArgumentList '--start-in-tray'
                } else {
                    Start-Process -FilePath $exe
                }
            }
            Start-Sleep -Seconds 2
            Remove-Item -Recurse -Force '{{EscapeSingleQuotes(stageDir)}}'
            """;

        File.WriteAllText(scriptPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
            CreateNoWindow = true,
            UseShellExecute = false,
            WindowStyle = ProcessWindowStyle.Hidden
        });
    }

    private static string EscapeSingleQuotes(string path) => path.Replace("'", "''");
}

internal sealed class ServerWebUpdateSource(Uri baseUri, CancellationToken outerToken = default) : IUpdateSource
{
    private static readonly HttpClient CheckHttp = new(new HttpClientHandler
    {
        AllowAutoRedirect = true,
        AutomaticDecompression = DecompressionMethods.All
    }) { Timeout = TimeSpan.FromSeconds(10) };

    private static readonly HttpClient DownloadHttp = new(new HttpClientHandler
    {
        AllowAutoRedirect = true,
        AutomaticDecompression = DecompressionMethods.All
    }) { Timeout = TimeSpan.FromMinutes(10) };

    public async Task<VelopackAssetFeed> GetReleaseFeed(IVelopackLogger logger, string? appId, string channel,
        Guid? stagingId = null, VelopackAsset? latestLocalRelease = null)
    {
        string ch = string.IsNullOrWhiteSpace(channel) ? "win" : channel;
        var feedUri = new Uri(baseUri, $"releases.{ch}.json");
        using var response = await CheckHttp.GetAsync(feedUri, HttpCompletionOption.ResponseHeadersRead, outerToken);
        response.EnsureSuccessStatusCode();
        string json = await response.Content.ReadAsStringAsync(outerToken);
        return VelopackAssetFeed.FromJson(json);
    }

    internal async Task<bool> HasPackageAsync(VelopackAsset asset, CancellationToken token)
    {
        try
        {
            var packageUri = new Uri(baseUri, asset.FileName);
            using var head = new HttpRequestMessage(HttpMethod.Head, packageUri);
            using var response = await CheckHttp.SendAsync(head, HttpCompletionOption.ResponseHeadersRead, token);
            if (response.IsSuccessStatusCode) return true;
            if (response.StatusCode == HttpStatusCode.MethodNotAllowed)
            {
                using var rangeGet = new HttpRequestMessage(HttpMethod.Get, packageUri);
                rangeGet.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);
                using var r2 = await CheckHttp.SendAsync(rangeGet, HttpCompletionOption.ResponseHeadersRead, token);
                return r2.IsSuccessStatusCode;
            }
            return false;
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }

    public async Task DownloadReleaseEntry(IVelopackLogger logger, VelopackAsset releaseEntry, string localFile,
        Action<int> progress, CancellationToken cancelToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(outerToken, cancelToken);
        var packageUri = new Uri(baseUri, releaseEntry.FileName);
        using var response = await DownloadHttp.GetAsync(packageUri, HttpCompletionOption.ResponseHeadersRead, linked.Token);
        response.EnsureSuccessStatusCode();
        long? totalLength = response.Content.Headers.ContentLength ?? (releaseEntry.Size > 0 ? releaseEntry.Size : null);
        string tempPath = localFile + ".downloading";
        Directory.CreateDirectory(Path.GetDirectoryName(localFile)!);
        try
        {
            await using (var input = await response.Content.ReadAsStreamAsync(linked.Token))
            await using (var output = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                byte[] buffer = new byte[65536];
                long received = 0;
                int lastPercent = -1;
                int read;
                while ((read = await input.ReadAsync(buffer, linked.Token)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), linked.Token);
                    received += read;
                    if (totalLength is > 0)
                    {
                        int percent = Math.Clamp((int)(received * 100 / totalLength.Value), 0, 100);
                        if (percent != lastPercent)
                        {
                            lastPercent = percent;
                            progress?.Invoke(percent);
                        }
                    }
                }
            }
            File.Move(tempPath, localFile, overwrite: true);
            progress?.Invoke(100);
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); }
            catch (IOException) { }
        }
    }
}
