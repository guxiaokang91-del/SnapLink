using System.Drawing.Imaging;
using System.Net;
using System.Runtime.InteropServices;

namespace SnapLink;

internal static class ImageLinks
{
    internal const string OpenImagePath = "/mp/agw/article_material/open_image/get";
    private const int MaxGifValidationBytes = 32 * 1024 * 1024;
    private static readonly string[] imageDomains =
        ["toutiaoimg.com", "toutiaoimg.cn", "pstatp.com", "byteimg.com", "toutiaostatic.com", "bdimg.com"];
    private static readonly string[] baijiahaoImageDomains =
        ["bdstatic.com", "bdimg.com", "bcebos.com"];

    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false, UseDefaultCredentials = false
    }) { Timeout = TimeSpan.FromSeconds(12) };

    internal static bool IsDomain(Uri uri, string domain) => uri.Scheme == Uri.UriSchemeHttps &&
        uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
        (uri.IdnHost == domain || uri.IdnHost.EndsWith("." + domain, StringComparison.Ordinal));

    internal static Uri? ImageUri(string? value)
    {
        if (value?.StartsWith("//", StringComparison.Ordinal) == true) value = "https:" + value;
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.AbsolutePath.Length > 1 &&
            (imageDomains.Any(domain => IsDomain(uri, domain)) ||
             (uri.Host == "image-tt-private.toutiao.com" && IsDomain(uri, "toutiao.com"))) ? uri : null;
    }

    internal static Uri? BaijiahaoImageUri(string? value)
    {
        if (value?.StartsWith("//", StringComparison.Ordinal) == true) value = "https:" + value;
        else if (value?.StartsWith("http://", StringComparison.OrdinalIgnoreCase) == true)
            value = "https://" + value[7..];
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.AbsolutePath.Length > 1 &&
            baijiahaoImageDomains.Any(domain => IsDomain(uri, domain)) ? uri : null;
    }

    internal static bool IsBaijiahaoImageUri(Uri? uri) =>
        uri is { IsAbsoluteUri: true } && baijiahaoImageDomains.Any(domain => IsDomain(uri, domain));

    internal static async Task<(bool Accessible, string? Error)> CheckPublicImageAsync(Uri image, CancellationToken token,
        int gifFrameCount = 0)
    {
        string sourceName = IsBaijiahaoImageUri(image) ? "百家号" : "头条";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(gifFrameCount > 0 ? 40 : 12));
        try
        {
            for (int redirects = 0; redirects < 4 && IsImageAccessUri(image); redirects++)
            {
                using var response = await Http.GetAsync(image, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
                if (IsRedirect(response.StatusCode))
                {
                    if (response.Headers.Location is not { } location ||
                        !Uri.TryCreate(image, location, out var next) || !IsImageAccessUri(next))
                        return (false, "原图跳转地址无法验证。");
                    image = next;
                    continue;
                }
                if (!response.IsSuccessStatusCode)
                    return (false, $"{sourceName}原图匿名访问返回 HTTP {(int)response.StatusCode}。");
                if (gifFrameCount > 0)
                    return await CheckGifAsync(response.Content, gifFrameCount > 1, sourceName, deadline.Token);
                string? mediaType = response.Content.Headers.ContentType?.MediaType;
                return mediaType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true ||
                    string.Equals(mediaType, "jpeg", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(mediaType, "png", StringComparison.OrdinalIgnoreCase)
                    ? (true, null) : (false, $"{sourceName}响应缺少图片格式。");
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { return (false, "原图访问超时。"); }
        catch (HttpRequestException)
        { return (false, $"暂时无法连接{sourceName}图片服务器。"); }
        return (false, "原图地址无法公开验证。");
    }

    private static async Task<(bool Accessible, string? Error)> CheckGifAsync(HttpContent content, bool animated,
        string sourceName, CancellationToken token)
    {
        if (!string.Equals(content.Headers.ContentType?.MediaType, "image/gif", StringComparison.OrdinalIgnoreCase))
            return (false, $"{sourceName}返回的公开地址没有提供 GIF 图片。");
        if (content.Headers.ContentLength > MaxGifValidationBytes)
            return (false, $"{sourceName}返回的 GIF 文件过大，无法验证。");

        try
        {
            await content.LoadIntoBufferAsync(MaxGifValidationBytes, token);
            using var stream = await content.ReadAsStreamAsync(token);
            using var gif = Image.FromStream(stream);
            if (!gif.RawFormat.Equals(ImageFormat.Gif)) return (false, $"{sourceName}返回的文件不是 GIF 图片。");
            return animated && !ImageAnimator.CanAnimate(gif) ? (false, $"{sourceName}返回的 GIF 只有一帧。") : (true, null);
        }
        catch (Exception error) when (error is ArgumentException or ExternalException or OutOfMemoryException or IOException)
        { return (false, $"{sourceName}返回的 GIF 无法读取。"); }
    }

    internal static bool IsOpenImageUri(Uri? uri) => uri is { IsAbsoluteUri: true } &&
        uri.IdnHost == "mp.toutiao.com" && IsDomain(uri, "mp.toutiao.com") &&
        uri.AbsolutePath == OpenImagePath && uri.Query.StartsWith("?code=", StringComparison.Ordinal);

    private static bool IsImageAccessUri(Uri uri) =>
        ImageUri(uri.AbsoluteUri) is not null || IsBaijiahaoImageUri(uri) || IsOpenImageUri(uri);

    internal static async Task<(Uri? Url, string? Error)> FindPublicCdnAsync(IEnumerable<Uri> candidates,
        CancellationToken token, int gifFrameCount = 0)
    {
        string? reason = null;
        foreach (Uri candidate in candidates.Distinct().OrderBy(link => link.AbsoluteUri.Length))
        {
            var (accessible, error) = await CheckPublicImageAsync(candidate, token, gifFrameCount);
            if (accessible) return (candidate, null);
            reason ??= error;
        }
        return (null, reason ?? "头条接口未返回可验证的图片地址。");
    }

    private static bool IsRedirect(HttpStatusCode status) =>
        (int)status is 301 or 302 or 303 or 307 or 308;
}
