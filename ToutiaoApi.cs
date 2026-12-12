using System.Net;
using System.Net.Http.Headers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SnapLink;

internal static class ToutiaoSession
{
    private static string FilePath => Path.Combine(KeySettings.DirectoryPath, "toutiao-session.bin");

    internal static string? Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return null;
            var bytes = ProtectedData.Unprotect(File.ReadAllBytes(FilePath), null, DataProtectionScope.CurrentUser);
            try { return Encoding.UTF8.GetString(bytes); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException)
        { return null; }
    }

    internal static void Save(string header)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(header);
        try
        {
            byte[] encrypted = ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser);
            Directory.CreateDirectory(KeySettings.DirectoryPath);
            string temporary = FilePath + ".tmp";
            File.WriteAllBytes(temporary, encrypted);
            File.Move(temporary, FilePath, overwrite: true);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal static void Clear() => File.Delete(FilePath);
}

internal sealed class ToutiaoApiException(string message, bool expired = false) : Exception(message)
{
    public bool Expired { get; } = expired;
}

internal static class ToutiaoApi
{
    internal const string Home = "https://mp.toutiao.com/profile_v4/";
    internal const string AccountEndpoint = "https://mp.toutiao.com/mp/agw/media/get_media_info";
    internal const string UploadEndpoint =
        "https://mp.toutiao.com/mp/agw/article_material/photo/upload_picture?type=ueditor&pgc_watermark=0&action=uploadimage&encode=utf-8";
    private const string OpenImageRegistration =
        "https://mp.toutiao.com/mp/agw/article_material/open_image/add";

    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false, UseDefaultCredentials = false,
        AutomaticDecompression = DecompressionMethods.All
    }) { Timeout = TimeSpan.FromSeconds(40), MaxResponseContentBufferSize = 1024 * 1024 };

    internal static async Task<bool> IsLoggedInAsync(string cookie)
    {
        using var request = Request(HttpMethod.Get, AccountEndpoint, cookie);
        using var response = await Http.SendAsync(request);
        if (!response.IsSuccessStatusCode) return false;
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var result = json.RootElement;
        return result.ValueKind == JsonValueKind.Object &&
            result.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object &&
            data.TryGetProperty("user", out var user) && user.ValueKind == JsonValueKind.Object &&
            user.TryGetProperty("id", out var id) && id.ValueKind is JsonValueKind.Number or JsonValueKind.String;
    }

    internal static async Task<Uri[]> UploadAsync(string path, string cookie, IProgress<int> progress, CancellationToken token)
    {
        bool isGif = string.Equals(Path.GetExtension(path), ".gif", StringComparison.OrdinalIgnoreCase);
        using var request = Request(HttpMethod.Post, UploadEndpoint, cookie);
        request.Headers.Add("Origin", "https://mp.toutiao.com");
        using var form = new MultipartFormDataContent();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
            65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var picture = new ImageUploadContent(stream, progress);
        picture.Headers.ContentType = new MediaTypeHeaderValue(isGif ? "image/gif" : "image/png");
        form.Add(picture, "upfile", isGif ? "image.gif" : "screenshot.png");
        request.Content = form;

        using var response = await Http.SendAsync(request, token);
        EnsureSession(response);
        if (!response.IsSuccessStatusCode)
            throw new ToutiaoApiException($"头条上传接口返回 HTTP {(int)response.StatusCode}。");

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        return ReadUploadResult(json.RootElement, preferOriginal: isGif);
    }

    internal static async Task<Uri> CreateOpenImageLinkAsync(Uri uploadedImage, string cookie, CancellationToken token)
    {
        string asset = GetImageAsset(uploadedImage);
        string digest = AssetDigest(asset);
        string timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        string code = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{digest},{timestamp}"));
        await RegisterOpenImagesAsync(new() { [code] = asset }, cookie, token);
        return new Uri($"https://mp.toutiao.com{ImageLinks.OpenImagePath}?code={Uri.EscapeDataString(code)}");
    }

    internal static bool TryGetOpenImageRegistration(Uri uploadedImage, Uri openImage,
        out string code, out string asset)
    {
        code = asset = "";
        if (!ImageLinks.IsOpenImageUri(openImage)) return false;
        try
        {
            string candidate = GetImageAsset(uploadedImage);
            string value = Uri.UnescapeDataString(openImage.Query[6..]);
            if (value.Length > 128) return false;
            string decoded = Encoding.ASCII.GetString(Convert.FromBase64String(value));
            if (!Regex.IsMatch(decoded, @"\A[a-f0-9]{32},[0-9]{13}\z", RegexOptions.CultureInvariant) ||
                decoded[..32] != AssetDigest(candidate)) return false;
            code = value;
            asset = candidate;
            return true;
        }
        catch (Exception error) when (error is FormatException or ToutiaoApiException) { return false; }
    }

    internal static Task RenewOpenImageLinksAsync(IEnumerable<(Uri Image, Uri Link)> links, string cookie,
        CancellationToken token)
    {
        var images = new Dictionary<string, string>();
        foreach (var (image, link) in links)
        {
            if (!TryGetOpenImageRegistration(image, link, out string code, out string asset))
                throw new ToutiaoApiException("原公开链接与这张头条素材不匹配，无法按原地址续期。");
            images[code] = asset;
        }
        return images.Count == 0 ? Task.CompletedTask : RegisterOpenImagesAsync(images, cookie, token);
    }

    private static string AssetDigest(string asset) =>
        Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(asset))).ToLowerInvariant();

    private static string GetImageAsset(Uri uploadedImage)
    {
        if (!uploadedImage.IsAbsoluteUri)
            throw new ToutiaoApiException("这张图片缺少可登记的头条素材标识。");
        const string privateHost = "image-tt-private.toutiao.com";
        string asset = uploadedImage.AbsolutePath.TrimStart('/').Split('~', 2)[0];
        if (uploadedImage.IdnHost != privateHost || !ImageLinks.IsDomain(uploadedImage, privateHost) ||
            !Regex.IsMatch(asset, @"\Atos-cn-i-[a-z0-9-]+/[a-f0-9]{32}\z", RegexOptions.CultureInvariant))
            throw new ToutiaoApiException("这张图片缺少可登记的头条素材标识。");
        return asset;
    }

    private static async Task RegisterOpenImagesAsync(Dictionary<string, string> images, string cookie,
        CancellationToken token)
    {
        using var request = Request(HttpMethod.Post, OpenImageRegistration, cookie);
        request.Headers.Add("Origin", "https://mp.toutiao.com");
        request.Headers.Referrer = new Uri(Home + "graphic/publish");
        // Re-register the existing code so copied links and QR codes keep the same address.
        request.Content = new StringContent(JsonSerializer.Serialize(new { images }), Encoding.UTF8, "application/json");

        using var response = await Http.SendAsync(request, token);
        if (!response.IsSuccessStatusCode)
        {
            EnsureSession(response);
            throw new ToutiaoApiException($"头条公开链接接口返回 HTTP {(int)response.StatusCode}。");
        }

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        var root = json.RootElement;
        string? result = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("code", out var status)
            ? status.ToString() : null;
        if (result is "1000" or "100004")
            throw new ToutiaoApiException("头条登录已失效。请重新登录。", expired: true);
        if (result != "0")
        {
            EnsureSession(response);
            throw new ToutiaoApiException("头条未登记这张图片的公开链接。");
        }

    }

    private static void EnsureSession(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.Unauthorized ||
            (response.Headers.TryGetValues("X-Tt-Agw-Login", out var login) && login.Contains("0")))
            throw new ToutiaoApiException("头条登录已失效。请重新登录。", expired: true);
    }

    internal sealed class ImageUploadContent(Stream source, IProgress<int> progress) : HttpContent
    {
        protected override bool TryComputeLength(out long length)
        {
            length = source.Length;
            return true;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken token)
        {
            source.Position = 0;
            long length = source.Length;
            long sent = 0;
            int last = -1;
            byte[] buffer = new byte[64 * 1024];
            int count;
            while ((count = await source.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
            {
                await stream.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                sent += count;
                int percent = (int)(sent * 100 / length);
                if (last == percent) continue;
                last = percent;
                progress.Report(percent);
            }
        }
    }

    internal static Uri[] ReadUploadResult(JsonElement result, bool preferOriginal = false)
    {
        if (result.ValueKind != JsonValueKind.Object)
            throw new ToutiaoApiException("头条上传接口返回了无法识别的数据。");
        if (result.TryGetProperty("code", out var code) && code.ToString() is "1000" or "100004")
            throw new ToutiaoApiException("头条登录已失效。请重新登录后上传。", expired: true);
        if (!result.TryGetProperty("state", out var state) || state.ValueKind != JsonValueKind.String ||
            state.GetString() != "SUCCESS")
        {
            string reason = result.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String
                ? message.GetString()!.Replace('\r', ' ').Replace('\n', ' ').Trim() : "";
            throw new ToutiaoApiException(reason.Length > 0
                ? $"头条上传失败（{reason[..Math.Min(76, reason.Length)]}）。" : "头条上传失败，请检查登录状态后重试。");
        }
        string[] fields = preferOriginal ? ["origin_web_url", "url", "web_url", "short_url"]
            : ["url", "origin_web_url", "web_url", "short_url"];
        return fields
            .Select(name => result.TryGetProperty(name, out var entry) && entry.ValueKind == JsonValueKind.String
                ? ImageLinks.ImageUri(entry.GetString()) : null)
            .OfType<Uri>().Distinct().ToArray();
    }

    private static HttpRequestMessage Request(HttpMethod method, string endpoint, string cookie)
    {
        var request = new HttpRequestMessage(method, endpoint);
        request.Headers.Referrer = new Uri(Home);
        request.Headers.Accept.ParseAdd("application/json, text/plain, */*");
        request.Headers.Add("Cookie", cookie);
        return request;
    }
}
