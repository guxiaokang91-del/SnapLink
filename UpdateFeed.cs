using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;

namespace SnapLink;

internal sealed record UpdateChannels(Uri ServerFeed, LanzouShare LanzouFeed);

internal sealed record RemoteUpdateConfig(
    string? LanzouUrl = null,
    string? LanzouPassword = null,
    string? ServerFeed = null);

internal static class UpdateFeed
{
    private const int MaxConfigBytes = 64 * 1024;
    private static string CachePath => Path.Combine(KeySettings.DirectoryPath, "update-config-cache.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AllowAutoRedirect = true,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.All
    })
    {
        Timeout = TimeSpan.FromSeconds(6),
        DefaultRequestVersion = HttpVersion.Version20,
        DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower
    };

    // 内置默认双通道更新源：优先服务器直链更新，服务器无新版或不可用时自动走蓝奏云（带提取码直连）更新。
    // 可在服务器更新目录放置 update-config.json（或 update-config.txt）动态覆盖蓝奏云链接和提取码。
    internal static UpdateChannels Channels { get; } = new(
        ServerFeed: new Uri("https://hl.srzxkj.com/snaplink/"),
        LanzouFeed: new LanzouShare(
            new Uri("https://wwbbj.lanzout.com/b019wc5bah"),
            "b019wc5bah",
            "8nb2"));

    internal static async Task<UpdateChannels> ResolveChannelsAsync(CancellationToken token)
    {
        bool serverReachableWithoutFile = false;
        long cacheBuster = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        foreach (string fileName in new[] { "update-config.json", "update-config.txt" })
        {
            var uri = new Uri(Channels.ServerFeed, $"{fileName}?t={cacheBuster}");
            var (status, raw) = await TryFetchConfigTextAsync(uri, token);
            if (status == FetchStatus.Loaded && raw is not null && TryApplyConfig(raw, out var resolved))
            {
                TrySaveCache(raw);
                return resolved;
            }
            if (status == FetchStatus.NotFound)
                serverReachableWithoutFile = true;
        }

        if (serverReachableWithoutFile)
        {
            TryClearCache();
            return Channels;
        }

        if (TryLoadCachedChannels(out var cached))
            return cached;

        return Channels;
    }

    private enum FetchStatus { Loaded, NotFound, Unavailable }

    private static async Task<(FetchStatus Status, string? Text)> TryFetchConfigTextAsync(Uri uri, CancellationToken token)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.TryAddWithoutValidation("User-Agent", "SnapLink/1.1");
            request.Headers.TryAddWithoutValidation("Cache-Control", "no-cache");
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return (FetchStatus.NotFound, null);
            if (!response.IsSuccessStatusCode)
                return (FetchStatus.Unavailable, null);

            await using var stream = await response.Content.ReadAsStreamAsync(token);
            using var ms = new MemoryStream();
            byte[] buffer = new byte[8192];
            int total = 0;
            while (true)
            {
                int read = await stream.ReadAsync(buffer, token);
                if (read == 0) break;
                total += read;
                if (total > MaxConfigBytes) return (FetchStatus.Unavailable, null);
                ms.Write(buffer, 0, read);
            }
            string text = Encoding.UTF8.GetString(ms.ToArray()).TrimStart('\uFEFF').Trim();
            return string.IsNullOrEmpty(text) ? (FetchStatus.NotFound, null) : (FetchStatus.Loaded, text);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Trace.TraceWarning("SnapLink remote update-config fetch failed: {0}", ex.GetType().Name);
            return (FetchStatus.Unavailable, null);
        }
    }

    private static bool TryApplyConfig(string rawJson, out UpdateChannels resolved)
    {
        resolved = Channels;
        try
        {
            var cfg = JsonSerializer.Deserialize<RemoteUpdateConfig>(rawJson, JsonOptions);
            if (cfg is null) return false;

            Uri serverFeed = Channels.ServerFeed;
            if (TryNormalizeDirectoryUri(cfg.ServerFeed, out var customServer))
                serverFeed = customServer;

            LanzouShare lanzouFeed = Channels.LanzouFeed;
            if (!string.IsNullOrWhiteSpace(cfg.LanzouUrl))
            {
                if (!TryParseLanzouShare(cfg.LanzouUrl, cfg.LanzouPassword, out var customLanzou))
                    return false;
                lanzouFeed = customLanzou;
            }
            else if (cfg.LanzouPassword is not null)
            {
                string? pwd = string.IsNullOrWhiteSpace(cfg.LanzouPassword) ? null : cfg.LanzouPassword.Trim();
                lanzouFeed = Channels.LanzouFeed with { Password = pwd };
            }

            resolved = new UpdateChannels(serverFeed, lanzouFeed);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryNormalizeDirectoryUri(string? raw, out Uri result)
    {
        result = Channels.ServerFeed;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string trimmed = raw.Trim();
        if (!trimmed.EndsWith('/')) trimmed += "/";
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) return false;
        result = uri;
        return true;
    }

    private static bool TryParseLanzouShare(string rawUrl, string? rawPassword, out LanzouShare share)
    {
        share = Channels.LanzouFeed;
        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) return false;
        string[] segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) return false;
        string shareId = segments[^1].Trim();
        if (string.IsNullOrWhiteSpace(shareId) || shareId.Contains("..", StringComparison.Ordinal)) return false;
        string? password = string.IsNullOrWhiteSpace(rawPassword) ? null : rawPassword.Trim();
        share = new LanzouShare(uri, shareId, password);
        return true;
    }

    private static bool TryLoadCachedChannels(out UpdateChannels cached)
    {
        cached = Channels;
        try
        {
            if (!File.Exists(CachePath)) return false;
            string raw = File.ReadAllText(CachePath, Encoding.UTF8);
            return TryApplyConfig(raw, out cached);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    private static void TrySaveCache(string raw)
    {
        try
        {
            Directory.CreateDirectory(KeySettings.DirectoryPath);
            string temp = CachePath + ".tmp";
            File.WriteAllText(temp, raw, Encoding.UTF8);
            File.Move(temp, CachePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void TryClearCache()
    {
        try { if (File.Exists(CachePath)) File.Delete(CachePath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
