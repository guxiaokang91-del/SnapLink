using System.Drawing.Imaging;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using SkiaSharp;

namespace SnapLink;

internal sealed record DroppedWebImage(
    Uri? ImageUrl,
    Uri? RefererUrl,
    byte[]? InlineBytes,
    string? FilenameHint,
    byte[]? FallbackBytes = null);

internal static class WebImageDrop
{
    private const int MaxDownloadBytes = 30 * 1024 * 1024;

    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AllowAutoRedirect = true,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.All
    })
    {
        Timeout = TimeSpan.FromSeconds(25),
        DefaultRequestVersion = HttpVersion.Version20,
        DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower
    };

    private static readonly Regex ImgSrcRegex = new(
        @"<img\b[^>]*?\bsrc\s*=\s*(?:""([^""]+)""|'([^']+)'|([^\s>]+))",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant);

    private static readonly Regex SourceUrlRegex = new(
        @"^SourceURL:\s*(\S+)",
        RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant);

    private static readonly Regex DataUriRegex = new(
        @"^data:(image/[a-z0-9.+-]+);base64,(.+)$",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant);

    internal static bool CanAcceptDrop(IDataObject? data)
    {
        if (data is null) return false;
        return data.GetDataPresent(DataFormats.FileDrop, autoConvert: false)
            || data.GetDataPresent("HTML Format", autoConvert: false)
            || data.GetDataPresent("UniformResourceLocatorW", autoConvert: false)
            || data.GetDataPresent("UniformResourceLocator", autoConvert: false)
            || data.GetDataPresent(DataFormats.UnicodeText, autoConvert: false)
            || data.GetDataPresent(DataFormats.Text, autoConvert: false)
            || data.GetDataPresent(DataFormats.Bitmap, autoConvert: true);
    }

    internal static DroppedWebImage? ExtractDroppedWebImage(IDataObject data)
    {
        // 同步抓取浏览器拖拽对象里自带的本地图片字节/位图作为兜底（遇到 403 防盗链或需登录图片时直接使用）
        byte[]? fallbackBytes = TryExtractEmbeddedImageBytes(data);

        // 1. 优先解析浏览器拖拽的 HTML Format（能拿到真实的 <img src="..."> 和 SourceURL Referer）
        if (TryReadStringData(data, "HTML Format") is { } html)
        {
            Uri? referer = null;
            var srcMatch = SourceUrlRegex.Match(html);
            if (srcMatch.Success && Uri.TryCreate(srcMatch.Groups[1].Value.Trim(), UriKind.Absolute, out var refUri) &&
                (refUri.Scheme == Uri.UriSchemeHttp || refUri.Scheme == Uri.UriSchemeHttps))
                referer = refUri;

            var imgMatch = ImgSrcRegex.Match(html);
            if (imgMatch.Success)
            {
                string rawSrc = WebUtility.HtmlDecode(
                    imgMatch.Groups[1].Success ? imgMatch.Groups[1].Value :
                    imgMatch.Groups[2].Success ? imgMatch.Groups[2].Value :
                    imgMatch.Groups[3].Value).Trim();

                if (TryParseDataUri(rawSrc, out byte[]? inlineBytes, out string? ext))
                    return new DroppedWebImage(null, referer, inlineBytes, $"网页图片-{DateTime.Now:HHmmss-fff}{ext}", fallbackBytes);

                if (TryResolveHttpUri(rawSrc, referer, out var imgUri))
                    return new DroppedWebImage(imgUri, referer, null, FilenameFromUri(imgUri), fallbackBytes);
            }
        }

        // 2. 尝试读取浏览器拖拽的 URL / 文本链接
        foreach (string fmt in new[] { "UniformResourceLocatorW", "UniformResourceLocator", DataFormats.UnicodeText, DataFormats.Text })
        {
            string? text = TryReadStringData(data, fmt)?.Trim();
            if (string.IsNullOrWhiteSpace(text)) continue;

            if (TryParseDataUri(text, out byte[]? inlineBytes, out string? ext))
                return new DroppedWebImage(null, null, inlineBytes, $"网页图片-{DateTime.Now:HHmmss-fff}{ext}", fallbackBytes);

            // 只取第一行有效 URL
            string firstLine = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";
            if (Uri.TryCreate(firstLine, UriKind.Absolute, out var uri) &&
                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                return new DroppedWebImage(uri, null, null, FilenameFromUri(uri), fallbackBytes);
        }

        // 3. 直接使用拖拽对象内嵌的图片数据
        if (fallbackBytes is { Length: > 0 })
            return new DroppedWebImage(null, null, fallbackBytes, $"网页图片-{DateTime.Now:HHmmss-fff}.png");

        return null;
    }

    private static byte[]? TryExtractEmbeddedImageBytes(IDataObject data)
    {
        foreach (string fmt in new[] { "FileContents", "PNG", "image/png" })
        {
            try
            {
                if (!data.GetDataPresent(fmt, autoConvert: false)) continue;
                object? raw = data.GetData(fmt, autoConvert: false);
                if (raw is MemoryStream ms && ms.Length > 0 && ms.Length <= MaxDownloadBytes)
                    return ms.ToArray();
                if (raw is Stream stream)
                {
                    using var copy = new MemoryStream();
                    stream.CopyTo(copy);
                    if (copy.Length > 0 && copy.Length <= MaxDownloadBytes)
                        return copy.ToArray();
                }
                if (raw is byte[] arr && arr.Length > 0 && arr.Length <= MaxDownloadBytes)
                    return arr;
            }
            catch { }
        }

        try
        {
            if (data.GetDataPresent(DataFormats.Bitmap, autoConvert: true) &&
                data.GetData(DataFormats.Bitmap, autoConvert: true) is Image bmp)
            {
                using var ms = new MemoryStream();
                bmp.Save(ms, ImageFormat.Png);
                if (ms.Length > 0) return ms.ToArray();
            }
        }
        catch { }
        return null;
    }

    internal static async Task<(byte[] Bytes, string Filename)> DownloadAsync(DroppedWebImage dropped, CancellationToken token)
    {
        if (dropped.InlineBytes is { Length: > 0 } inline)
            return (inline, dropped.FilenameHint ?? $"网页图片-{DateTime.Now:HHmmss-fff}.png");

        if (dropped.ImageUrl is null)
            throw new InvalidOperationException("未检测到有效的网页图片地址。");

        string name = dropped.FilenameHint ?? FilenameFromUri(dropped.ImageUrl);

        // 依次尝试多种 Referer 策略应对防盗链：1) 无 Referer（微信/微博/多数 CDN）2) 原网页 Referer 3) 图片同源 Referer
        var imageOrigin = new Uri($"{dropped.ImageUrl.Scheme}://{dropped.ImageUrl.Authority}/");
        var refererCandidates = new List<Uri?>();
        if (dropped.RefererUrl is not null) refererCandidates.Add(dropped.RefererUrl);
        refererCandidates.Add(imageOrigin);
        string[] hostParts = dropped.ImageUrl.IdnHost.Split('.');
        if (hostParts.Length >= 3)
        {
            string rootDomain = string.Join('.', hostParts[^2..]);
            if (Uri.TryCreate($"{dropped.ImageUrl.Scheme}://www.{rootDomain}/", UriKind.Absolute, out var wwwRef) &&
                !refererCandidates.Contains(wwwRef))
                refererCandidates.Add(wwwRef);
        }
        refererCandidates.Add(null);

        HttpStatusCode lastStatus = 0;
        Exception? lastException = null;
        foreach (var referer in refererCandidates)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, dropped.ImageUrl);
                request.Headers.TryAddWithoutValidation("User-Agent", LanzouClient.BrowserUserAgent);
                request.Headers.TryAddWithoutValidation("Accept", "image/avif,image/webp,image/apng,image/svg+xml,image/*,*/*;q=0.8");
                if (referer is not null)
                    request.Headers.Referrer = referer;

                using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
                if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
                {
                    lastStatus = response.StatusCode;
                    continue;
                }
                if (!response.IsSuccessStatusCode)
                {
                    lastStatus = response.StatusCode;
                    break;
                }

                string? mediaType = response.Content.Headers.ContentType?.MediaType;
                if (!string.IsNullOrEmpty(mediaType) &&
                    (mediaType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) ||
                     mediaType.StartsWith("application/json", StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("拖入的链接指向网页而不是图片，请直接拖动图片本身。");

                await using var stream = await response.Content.ReadAsStreamAsync(token);
                using var ms = new MemoryStream();
                byte[] buffer = new byte[16384];
                int read;
                while ((read = await stream.ReadAsync(buffer, token)) > 0)
                {
                    if (ms.Length + read > MaxDownloadBytes)
                        throw new InvalidOperationException("网页图片超过 30 MB 限制。");
                    ms.Write(buffer, 0, read);
                }

                byte[] bytes = ms.ToArray();
                if (bytes.Length > 0)
                    return (bytes, name);
            }
            catch (InvalidOperationException) { throw; }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                lastException = ex;
            }
        }

        // 所有直链下载策略均被拒绝（如强防盗链/需登录站点）时，回退使用浏览器拖拽携带的图片数据
        if (dropped.FallbackBytes is { Length: > 0 } fb)
            return (fb, name);

        if (lastStatus != 0)
            throw new InvalidOperationException($"无法下载网页图片（HTTP {(int)lastStatus}），该网站开启了防盗链保护。");
        if (lastException is not null)
            throw lastException;
        throw new InvalidOperationException("下载到的网页图片内容为空。");
    }

    internal static bool IsGifBytes(byte[] bytes) =>
        bytes.Length >= 6 &&
        bytes[0] == 'G' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == '8' &&
        (bytes[4] == '7' || bytes[4] == '9') && bytes[5] == 'a';

    internal static string GuessMimeType(byte[] bytes, string? filename = null)
    {
        if (IsGifBytes(bytes)) return "image/gif";
        if (bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
            return "image/png";
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return "image/jpeg";
        if (bytes.Length >= 12 &&
            bytes[0] == 'R' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == 'F' &&
            bytes[8] == 'W' && bytes[9] == 'E' && bytes[10] == 'B' && bytes[11] == 'P')
            return "image/webp";
        if (bytes.Length >= 12 && bytes[4] == 'f' && bytes[5] == 't' && bytes[6] == 'y' && bytes[7] == 'p')
        {
            string brand = Encoding.ASCII.GetString(bytes, 8, Math.Min(16, bytes.Length - 8));
            if (brand.Contains("avif", StringComparison.OrdinalIgnoreCase) ||
                brand.Contains("avis", StringComparison.OrdinalIgnoreCase))
                return "image/avif";
            if (brand.Contains("heic", StringComparison.OrdinalIgnoreCase) ||
                brand.Contains("heix", StringComparison.OrdinalIgnoreCase))
                return "image/heic";
            return "image/avif";
        }
        string ext = Path.GetExtension(filename ?? "").ToLowerInvariant();
        return ext switch
        {
            ".avif" => "image/avif",
            ".webp" => "image/webp",
            ".svg" => "image/svg+xml",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            _ => "image/avif"
        };
    }

    internal static Bitmap? TryDecodeFast(byte[] bytes)
    {
        // 1. 优先尝试 GDI+ 原生解码（PNG / JPEG / GIF / BMP / TIFF）
        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            using var img = Image.FromStream(ms, useEmbeddedColorManagement: false, validateImageData: true);
            if (img.RawFormat.Equals(ImageFormat.Png) || img.RawFormat.Equals(ImageFormat.Jpeg) ||
                img.RawFormat.Equals(ImageFormat.Gif) || img.RawFormat.Equals(ImageFormat.Bmp) ||
                img.RawFormat.Equals(ImageFormat.Tiff))
                return new Bitmap(img);
        }
        catch { }

        // 2. 使用已内置的 SkiaSharp 解码（支持 WebP、ICO 等现代格式）
        try
        {
            using var sk = SKBitmap.Decode(bytes);
            if (sk is not null && sk.Width > 0 && sk.Height > 0)
            {
                using var skImg = SKImage.FromBitmap(sk);
                using var encoded = skImg.Encode(SKEncodedImageFormat.Png, 100);
                if (encoded is not null)
                {
                    using var pngStream = new MemoryStream(encoded.ToArray(), writable: false);
                    using var img = Image.FromStream(pngStream);
                    return new Bitmap(img);
                }
            }
        }
        catch { }

        return null;
    }

    internal static async Task<Bitmap?> DecodeAsync(byte[] bytes, string? filename, Control host, CancellationToken token)
    {
        if (TryDecodeFast(bytes) is { } fast)
            return fast;

        // 3. 兜底使用内置 WebView2（Chromium 原生内置 libavif / dav1d）解码 AVIF / SVG / HEIF 等现代网页图片
        string mime = GuessMimeType(bytes, filename);
        return await WebViewImageDecoder.DecodeToBitmapAsync(bytes, mime, host, token);
    }

    private static string? TryReadStringData(IDataObject data, string format)
    {
        try
        {
            if (!data.GetDataPresent(format, autoConvert: false)) return null;
            object? raw = data.GetData(format, autoConvert: false);
            if (raw is string s) return s;
            if (raw is MemoryStream ms)
            {
                byte[] bytes = ms.ToArray();
                if (format.EndsWith("W", StringComparison.Ordinal))
                    return Encoding.Unicode.GetString(bytes).TrimEnd('\0');
                return Encoding.UTF8.GetString(bytes).TrimEnd('\0');
            }
        }
        catch { }
        return null;
    }

    private static bool TryParseDataUri(string raw, out byte[]? bytes, out string? ext)
    {
        bytes = null;
        ext = ".png";
        var m = DataUriRegex.Match(raw);
        if (!m.Success) return false;
        try
        {
            string mime = m.Groups[1].Value.ToLowerInvariant();
            bytes = Convert.FromBase64String(m.Groups[2].Value.Trim());
            ext = mime switch
            {
                "image/gif" => ".gif",
                "image/jpeg" => ".jpg",
                "image/webp" => ".webp",
                "image/avif" => ".avif",
                _ => ".png"
            };
            return bytes.Length > 0;
        }
        catch (FormatException) { return false; }
    }

    private static bool TryResolveHttpUri(string raw, Uri? baseUri, out Uri result)
    {
        result = null!;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        if (raw.StartsWith("//", StringComparison.Ordinal))
            raw = (baseUri?.Scheme ?? "https") + ":" + raw;
        if (Uri.TryCreate(raw, UriKind.Absolute, out var abs) &&
            (abs.Scheme == Uri.UriSchemeHttp || abs.Scheme == Uri.UriSchemeHttps))
        {
            result = abs;
            return true;
        }
        if (baseUri is not null && Uri.TryCreate(baseUri, raw, out var rel) &&
            (rel.Scheme == Uri.UriSchemeHttp || rel.Scheme == Uri.UriSchemeHttps))
        {
            result = rel;
            return true;
        }
        return false;
    }

    private static string FilenameFromUri(Uri uri)
    {
        string seg = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";
        try { seg = Uri.UnescapeDataString(seg); } catch { }
        foreach (char bad in Path.GetInvalidFileNameChars()) seg = seg.Replace(bad, '_');
        seg = seg.Trim();
        if (string.IsNullOrWhiteSpace(seg) || seg.Length > 80)
            return $"网页图片-{DateTime.Now:HHmmss-fff}.png";
        string ext = Path.GetExtension(seg);
        if (string.IsNullOrEmpty(ext)) return seg + ".png";
        return seg;
    }
}

internal static class WebViewImageDecoder
{
    private static WebView2? hiddenView;
    private static Task? initTask;
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly Dictionary<string, TaskCompletionSource<byte[]?>> Pending = new();

    internal static async Task<Bitmap?> DecodeToBitmapAsync(byte[] bytes, string mimeType, Control host, CancellationToken token)
    {
        if (host.IsDisposed || !host.IsHandleCreated) return null;
        await Gate.WaitAsync(token);
        try
        {
            await EnsureInitializedAsync(host);
            if (hiddenView is null || hiddenView.IsDisposed || hiddenView.CoreWebView2 is null) return null;

            string reqId = Guid.NewGuid().ToString("N");
            var tcs = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
            Pending[reqId] = tcs;
            using var reg = token.Register(() => tcs.TrySetCanceled(token));

            string dataUrl = $"data:{mimeType};base64,{Convert.ToBase64String(bytes)}";
            string script = $$"""
                (async () => {
                    try {
                        const img = new Image();
                        img.src = {{JsonSerializer.Serialize(dataUrl)}};
                        await img.decode();
                        const w = img.naturalWidth || img.width;
                        const h = img.naturalHeight || img.height;
                        if (!w || !h) {
                            window.chrome.webview.postMessage({ id: {{JsonSerializer.Serialize(reqId)}}, error: 'empty' });
                            return;
                        }
                        const canvas = document.createElement('canvas');
                        canvas.width = w;
                        canvas.height = h;
                        canvas.getContext('2d').drawImage(img, 0, 0, w, h);
                        const png = canvas.toDataURL('image/png');
                        window.chrome.webview.postMessage({ id: {{JsonSerializer.Serialize(reqId)}}, png });
                    } catch (e) {
                        window.chrome.webview.postMessage({ id: {{JsonSerializer.Serialize(reqId)}}, error: String(e) });
                    }
                })();
                """;
            await hiddenView.CoreWebView2.ExecuteScriptAsync(script);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
            byte[]? pngBytes;
            try { pngBytes = await tcs.Task.WaitAsync(timeoutCts.Token); }
            finally { Pending.Remove(reqId); }

            if (pngBytes is null || pngBytes.Length == 0) return null;
            using var ms = new MemoryStream(pngBytes, writable: false);
            using var img = Image.FromStream(ms);
            return new Bitmap(img);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch
        {
            return null;
        }
        finally
        {
            Gate.Release();
        }
    }

    private static Task EnsureInitializedAsync(Control host)
    {
        if (initTask is not null && hiddenView is { IsDisposed: false }) return initTask;
        initTask = InitCoreAsync(host);
        return initTask;
    }

    private static async Task InitCoreAsync(Control host)
    {
        try
        {
            var view = new WebView2
            {
                Location = new Point(-10000, -10000),
                Size = new Size(1, 1),
                TabStop = false
            };
            host.Controls.Add(view);
            string profile = Path.Combine(KeySettings.DirectoryPath, "WebCaptureBrowser");
            var env = await CoreWebView2Environment.CreateAsync(userDataFolder: profile);
            await view.EnsureCoreWebView2Async(env);
            var core = view.CoreWebView2;
            core.Settings.AreHostObjectsAllowed = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsWebMessageEnabled = true;
            core.WebMessageReceived += (_, e) =>
            {
                try
                {
                    using var doc = JsonDocument.Parse(e.WebMessageAsJson);
                    var root = doc.RootElement;
                    string? id = root.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
                    if (id is null || !Pending.TryGetValue(id, out var tcs)) return;
                    if (root.TryGetProperty("png", out var pngProp) && pngProp.ValueKind == JsonValueKind.String)
                    {
                        string dataUrl = pngProp.GetString() ?? "";
                        int comma = dataUrl.IndexOf(',');
                        if (comma > 0)
                        {
                            tcs.TrySetResult(Convert.FromBase64String(dataUrl[(comma + 1)..]));
                            return;
                        }
                    }
                    tcs.TrySetResult(null);
                }
                catch { }
            };
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnNav(object? s, CoreWebView2NavigationCompletedEventArgs e)
            {
                core.NavigationCompleted -= OnNav;
                ready.TrySetResult();
            }
            core.NavigationCompleted += OnNav;
            core.NavigateToString("<!doctype html><html><body></body></html>");
            await ready.Task;
            hiddenView = view;
        }
        catch
        {
            initTask = null;
            throw;
        }
    }

    internal static void Shutdown()
    {
        try
        {
            hiddenView?.Dispose();
            hiddenView = null;
            initTask = null;
        }
        catch { }
    }
}
