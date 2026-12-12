using System.ComponentModel;
using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SnapLink;

internal sealed record TextAdItem(
    string Text,
    string? Tag = null,
    string? Url = null,
    string? CopyText = null,
    string? Color = null)
{
    internal bool IsClickable => SafeHttpUri(Url) is not null || !string.IsNullOrWhiteSpace(CopyText);

    internal static Uri? SafeHttpUri(string? raw) =>
        !string.IsNullOrWhiteSpace(raw) &&
        Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            ? uri : null;
}

internal sealed record ImageAdItem(
    string ImageUrl,
    string? Url = null,
    string? CopyText = null,
    string? Title = null)
{
    internal bool IsClickable => TextAdItem.SafeHttpUri(Url) is not null || !string.IsNullOrWhiteSpace(CopyText);
}

internal sealed record AdConfig
{
    public bool Enabled { get; init; } = true;
    public bool AllowClose { get; init; }
    public bool? TextAllowClose { get; init; }
    public bool? ImageAllowClose { get; init; }
    public int TextIntervalSeconds { get; init; } = 5;
    public int ImageIntervalSeconds { get; init; } = 6;
    public int ImageHeight { get; init; } = 84;
    public string ImageFit { get; init; } = "stretch";
    public TextAdItem[] Texts { get; init; } = [];
    public ImageAdItem[] Images { get; init; } = [];

    internal bool EffectiveTextAllowClose => TextAllowClose ?? AllowClose;
    internal bool EffectiveImageAllowClose => ImageAllowClose ?? AllowClose;
    internal bool HasAnyContent => Enabled && (Texts.Length > 0 || Images.Length > 0);
}

internal sealed class LoadedAdBanner : IDisposable
{
    private readonly MemoryStream stream;
    public ImageAdItem Item { get; }
    public Image Image { get; }

    private LoadedAdBanner(ImageAdItem item, Image image, MemoryStream stream)
    {
        Item = item;
        Image = image;
        this.stream = stream;
    }

    public static LoadedAdBanner? TryDecode(ImageAdItem item, byte[] bytes)
    {
        MemoryStream? ms = null;
        try
        {
            ms = new MemoryStream(bytes, writable: false);
            var img = Image.FromStream(ms, useEmbeddedColorManagement: false, validateImageData: true);
            _ = img.Width;
            return new LoadedAdBanner(item, img, ms);
        }
        catch (Exception ex) when (ex is ArgumentException or ExternalException or OutOfMemoryException or IOException)
        {
            ms?.Dispose();
            return null;
        }
    }

    public void Dispose()
    {
        Image.Dispose();
        stream.Dispose();
    }
}

internal enum AdFetchStatus { Loaded, NoAdsPublished, NetworkUnavailable }

internal static class AdService
{
    private const int MaxConfigBytes = 256 * 1024;
    private const int MaxImageBytes = 15 * 1024 * 1024;

    private static string CacheConfigPath => Path.Combine(KeySettings.DirectoryPath, "ads-cache.json");
    private static string ImageCacheDir => Path.Combine(KeySettings.DirectoryPath, "AdCache");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private static readonly HttpClient ServerHttp = new(new HttpClientHandler
    {
        AllowAutoRedirect = true,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.All
    })
    {
        Timeout = TimeSpan.FromSeconds(7),
        DefaultRequestVersion = HttpVersion.Version20,
        DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower
    };

    private static readonly HttpClient ImageHttp = new(new HttpClientHandler
    {
        AllowAutoRedirect = true,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.All
    })
    {
        Timeout = TimeSpan.FromSeconds(20),
        DefaultRequestVersion = HttpVersion.Version20,
        DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower
    };

    internal static AdConfig? LoadCachedConfig()
    {
        try
        {
            if (!File.Exists(CacheConfigPath)) return null;
            string raw = File.ReadAllText(CacheConfigPath, Encoding.UTF8);
            return ParseConfig(raw);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    internal static async Task<(AdFetchStatus Status, AdConfig? Config)> FetchRemoteConfigAsync(CancellationToken token)
    {
        var channels = await UpdateFeed.ResolveChannelsAsync(token);
        bool serverReachableWithoutFile = false;

        // 通道 1：优先尝试服务器 ads.json / ads.txt
        long cacheBuster = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach (string fileName in new[] { "ads.json", "ads.txt" })
        {
            var (status, text) = await TryFetchServerTextAsync(new Uri(channels.ServerFeed, $"{fileName}?t={cacheBuster}"), token);
            if (status == AdFetchStatus.Loaded && text is not null && ParseConfig(text) is { } srvConfig)
            {
                SaveCachedConfig(srvConfig);
                return (AdFetchStatus.Loaded, srvConfig);
            }
            if (status == AdFetchStatus.NoAdsPublished)
                serverReachableWithoutFile = true;
        }

        // 通道 2：自动切换内置蓝奏云文件夹查找 ads.txt / ads.json
        try
        {
            var files = await LanzouClient.ListFilesAsync(channels.LanzouFeed, token);
            var adFile = files.FirstOrDefault(f =>
                f.Name.Equals("ads.txt", StringComparison.OrdinalIgnoreCase) ||
                f.Name.Equals("ads.json", StringComparison.OrdinalIgnoreCase) ||
                f.Name.Equals("ads.json.txt", StringComparison.OrdinalIgnoreCase));

            if (adFile is null)
            {
                ClearCachedConfig();
                return (AdFetchStatus.NoAdsPublished, null);
            }

            byte[] bytes = await LanzouClient.DownloadSmallBytesAsync(channels.LanzouFeed, adFile, MaxConfigBytes, token);
            string rawText = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF').Trim();
            var lzConfig = ParseConfig(rawText);
            if (lzConfig is not null)
            {
                SaveCachedConfig(lzConfig);
                return (AdFetchStatus.Loaded, lzConfig);
            }
            ClearCachedConfig();
            return (AdFetchStatus.NoAdsPublished, null);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Trace.TraceWarning("SnapLink Lanzou ad fetch skipped: {0}", ex.GetType().Name);
            if (serverReachableWithoutFile)
                return (AdFetchStatus.NetworkUnavailable, null);
            return (AdFetchStatus.NetworkUnavailable, null);
        }
    }

    internal static async Task<List<LoadedAdBanner>> LoadBannersAsync(IEnumerable<ImageAdItem> items,
        bool preferCacheOnly, CancellationToken token)
    {
        var result = new List<LoadedAdBanner>();
        var activeCacheFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in items)
        {
            token.ThrowIfCancellationRequested();
            if (TextAdItem.SafeHttpUri(item.ImageUrl) is not { Scheme: "https" or "http" } uri) continue;

            string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(uri.AbsoluteUri))).ToLowerInvariant();
            string cachePath = Path.Combine(ImageCacheDir, hash + ".img");
            activeCacheFiles.Add(cachePath);

            byte[]? bytes = TryReadCacheBytes(cachePath);
            if (bytes is null && !preferCacheOnly)
            {
                bytes = await DownloadImageBytesAsync(uri, token);
                if (bytes is not null) TryWriteCacheBytes(cachePath, bytes);
            }
            if (bytes is null) continue;

            if (LoadedAdBanner.TryDecode(item, bytes) is { } decoded)
            {
                result.Add(decoded);
            }
            else
            {
                TryDeleteFile(cachePath);
            }
        }

        if (!preferCacheOnly) CleanupUnusedCache(activeCacheFiles);
        return result;
    }

    internal static AdConfig? ParseConfig(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        raw = raw.TrimStart('\uFEFF').Trim();
        if (!raw.StartsWith('{')) return null;

        try
        {
            var parsed = JsonSerializer.Deserialize<AdConfig>(raw, JsonOptions);
            if (parsed is null) return null;

            var validTexts = (parsed.Texts ?? [])
                .Where(t => t is not null && !string.IsNullOrWhiteSpace(t.Text))
                .Select(t => t with { Text = t.Text.Replace('\r', ' ').Replace('\n', ' ').Trim() })
                .Take(30)
                .ToArray();

            var validImages = (parsed.Images ?? [])
                .Where(img => img is not null && TextAdItem.SafeHttpUri(img.ImageUrl) is not null)
                .Take(15)
                .ToArray();

            return parsed with
            {
                TextIntervalSeconds = Math.Clamp(parsed.TextIntervalSeconds, 2, 120),
                ImageIntervalSeconds = Math.Clamp(parsed.ImageIntervalSeconds, 2, 120),
                ImageHeight = Math.Clamp(parsed.ImageHeight <= 0 ? 84 : parsed.ImageHeight, 48, 180),
                ImageFit = string.Equals(parsed.ImageFit, "zoom", StringComparison.OrdinalIgnoreCase) ? "zoom" : "stretch",
                Texts = validTexts,
                Images = validImages
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task<(AdFetchStatus Status, string? Text)> TryFetchServerTextAsync(Uri uri, CancellationToken token)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.TryAddWithoutValidation("User-Agent", "SnapLink/1.1");
            request.Headers.TryAddWithoutValidation("Cache-Control", "no-cache");
            using var response = await ServerHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return (AdFetchStatus.NoAdsPublished, null);
            if (!response.IsSuccessStatusCode)
                return (AdFetchStatus.NetworkUnavailable, null);

            await using var stream = await response.Content.ReadAsStreamAsync(token);
            using var ms = new MemoryStream();
            byte[] buf = new byte[8192];
            int read;
            while ((read = await stream.ReadAsync(buf, token)) > 0)
            {
                if (ms.Length + read > MaxConfigBytes) return (AdFetchStatus.NetworkUnavailable, null);
                ms.Write(buf, 0, read);
            }
            string body = Encoding.UTF8.GetString(ms.ToArray()).TrimStart('\uFEFF').Trim();
            return body.StartsWith('{') ? (AdFetchStatus.Loaded, body) : (AdFetchStatus.NoAdsPublished, null);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return (AdFetchStatus.NetworkUnavailable, null);
        }
    }

    private static async Task<byte[]?> DownloadImageBytesAsync(Uri uri, CancellationToken token)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.TryAddWithoutValidation("User-Agent", "SnapLink/1.1");
            using var response = await ImageHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (!response.IsSuccessStatusCode) return null;

            await using var stream = await response.Content.ReadAsStreamAsync(token);
            using var ms = new MemoryStream();
            byte[] buf = new byte[16384];
            int read;
            while ((read = await stream.ReadAsync(buf, token)) > 0)
            {
                if (ms.Length + read > MaxImageBytes) return null;
                ms.Write(buf, 0, read);
            }
            return ms.Length > 0 ? ms.ToArray() : null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            return null;
        }
    }

    private static void SaveCachedConfig(AdConfig config)
    {
        try
        {
            Directory.CreateDirectory(KeySettings.DirectoryPath);
            string temp = CacheConfigPath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(config), Encoding.UTF8);
            File.Move(temp, CacheConfigPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void ClearCachedConfig() => TryDeleteFile(CacheConfigPath);

    private static byte[]? TryReadCacheBytes(string path)
    {
        try { return File.Exists(path) ? File.ReadAllBytes(path) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static void TryWriteCacheBytes(string path, byte[] bytes)
    {
        try
        {
            Directory.CreateDirectory(ImageCacheDir);
            string temp = path + ".tmp";
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void CleanupUnusedCache(HashSet<string> keepPaths)
    {
        try
        {
            if (!Directory.Exists(ImageCacheDir)) return;
            foreach (string file in Directory.EnumerateFiles(ImageCacheDir, "*.img"))
            {
                if (!keepPaths.Contains(file)) TryDeleteFile(file);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

internal sealed class TextAdBar : Control
{
    private readonly System.Windows.Forms.Timer rotationTimer = new() { Interval = 5000 };
    private readonly Action<string?, string?> onActivate;
    private TextAdItem[] items = [];
    private int currentIndex;
    private bool allowClose;
    private bool closedByUser;
    private bool hoverText;
    private bool hoverPrev;
    private bool hoverNext;
    private bool hoverClose;
    private Rectangle prevRect;
    private Rectangle nextRect;
    private Rectangle closeRect;
    private Rectangle textRect;

    public TextAdBar(Action<string?, string?> onActivate)
    {
        this.onActivate = onActivate;
        Dock = DockStyle.Top;
        Height = 34;
        Margin = new Padding(0, 4, 0, 6);
        Visible = false;
        AccessibleName = "公告与推荐栏";
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);

        rotationTimer.Tick += (_, _) =>
        {
            if (items.Length > 1 && Visible && !ClientRectangle.Contains(PointToClient(Cursor.Position)))
            {
                currentIndex = (currentIndex + 1) % items.Length;
                Invalidate();
            }
        };
    }

    internal void ApplyConfig(AdConfig? config)
    {
        bool canClose = config?.EffectiveTextAllowClose == true;
        if (config is null || !config.Enabled || config.Texts.Length == 0 || (canClose && closedByUser))
        {
            rotationTimer.Stop();
            items = [];
            Visible = false;
            return;
        }

        items = config.Texts;
        allowClose = canClose;
        if (currentIndex >= items.Length) currentIndex = 0;
        Height = Math.Max(32, LogicalToDeviceUnits(34));
        rotationTimer.Interval = Math.Max(2000, config.TextIntervalSeconds * 1000);
        rotationTimer.Enabled = items.Length > 1;
        Visible = true;
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (items.Length == 0) return;

        bool nextHoverPrev = items.Length > 1 && prevRect.Contains(e.Location);
        bool nextHoverNext = items.Length > 1 && nextRect.Contains(e.Location);
        bool nextHoverClose = allowClose && closeRect.Contains(e.Location);
        bool nextHoverText = !nextHoverPrev && !nextHoverNext && !nextHoverClose &&
            textRect.Contains(e.Location) && items[currentIndex].IsClickable;

        Cursor = nextHoverPrev || nextHoverNext || nextHoverClose || nextHoverText ? Cursors.Hand : Cursors.Default;
        if (hoverPrev != nextHoverPrev || hoverNext != nextHoverNext || hoverClose != nextHoverClose || hoverText != nextHoverText)
        {
            hoverPrev = nextHoverPrev;
            hoverNext = nextHoverNext;
            hoverClose = nextHoverClose;
            hoverText = nextHoverText;
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        Cursor = Cursors.Default;
        if (hoverPrev || hoverNext || hoverClose || hoverText)
        {
            hoverPrev = hoverNext = hoverClose = hoverText = false;
            Invalidate();
        }
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (e.Button != MouseButtons.Left || items.Length == 0) return;

        if (allowClose && closeRect.Contains(e.Location))
        {
            closedByUser = true;
            rotationTimer.Stop();
            Visible = false;
            return;
        }
        if (items.Length > 1 && prevRect.Contains(e.Location))
        {
            currentIndex = (currentIndex - 1 + items.Length) % items.Length;
            Invalidate();
            return;
        }
        if (items.Length > 1 && nextRect.Contains(e.Location))
        {
            currentIndex = (currentIndex + 1) % items.Length;
            Invalidate();
            return;
        }
        var current = items[currentIndex];
        if (textRect.Contains(e.Location) && current.IsClickable)
        {
            onActivate(current.Url, current.CopyText);
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        int Pad(int v) => Math.Max(1, LogicalToDeviceUnits(v));
        var g = e.Graphics;
        g.Clear(Color.White);

        var bounds = ClientRectangle;
        using var borderPen = new Pen(Theme.Line, Pad(1));
        g.DrawRectangle(borderPen, 0, 0, bounds.Width - 1, bounds.Height - 1);

        using var stripeBrush = new SolidBrush(Theme.Accent);
        g.FillRectangle(stripeBrush, 0, 0, Pad(4), bounds.Height);

        if (items.Length == 0) return;
        var current = items[currentIndex];

        int rightEdge = bounds.Width - Pad(8);
        closeRect = Rectangle.Empty;
        if (allowClose)
        {
            int btnSize = Pad(22);
            closeRect = new Rectangle(rightEdge - btnSize, (bounds.Height - btnSize) / 2, btnSize, btnSize);
            if (hoverClose)
            {
                using var closeBg = new SolidBrush(Color.FromArgb(25, Theme.Error));
                g.FillRectangle(closeBg, closeRect);
            }
            TextRenderer.DrawText(g, "×", Theme.Body, closeRect, hoverClose ? Theme.Error : Theme.Muted,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            rightEdge = closeRect.Left - Pad(6);
        }

        prevRect = nextRect = Rectangle.Empty;
        if (items.Length > 1)
        {
            int navBtnW = Pad(20);
            int navH = Pad(22);
            int navY = (bounds.Height - navH) / 2;
            nextRect = new Rectangle(rightEdge - navBtnW, navY, navBtnW, navH);
            string indexText = $"{currentIndex + 1}/{items.Length}";
            var idxSize = TextRenderer.MeasureText(g, indexText, Theme.Body);
            var idxRect = new Rectangle(nextRect.Left - idxSize.Width - Pad(2), navY, idxSize.Width + Pad(2), navH);
            prevRect = new Rectangle(idxRect.Left - navBtnW, navY, navBtnW, navH);

            TextRenderer.DrawText(g, "‹", Theme.Body, prevRect, hoverPrev ? Theme.Accent : Theme.Muted,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            TextRenderer.DrawText(g, indexText, Theme.Body, idxRect, Theme.Muted,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            TextRenderer.DrawText(g, "›", Theme.Body, nextRect, hoverNext ? Theme.Accent : Theme.Muted,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

            rightEdge = prevRect.Left - Pad(8);
        }

        int leftEdge = Pad(12);
        string badgeText = string.IsNullOrWhiteSpace(current.Tag) ? "推荐" : current.Tag.Trim();
        var badgeSize = TextRenderer.MeasureText(g, badgeText, Theme.Body);
        var badgeRect = new Rectangle(leftEdge, (bounds.Height - Pad(20)) / 2, badgeSize.Width + Pad(8), Pad(20));
        using (var badgeBg = new SolidBrush(Color.FromArgb(22, Theme.Accent)))
        {
            g.FillRectangle(badgeBg, badgeRect);
        }
        TextRenderer.DrawText(g, badgeText, Theme.Body, badgeRect, Theme.Accent,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        leftEdge = badgeRect.Right + Pad(8);

        textRect = new Rectangle(leftEdge, 0, Math.Max(0, rightEdge - leftEdge), bounds.Height);
        Color textColor = ParseHexColor(current.Color) ?? (hoverText ? Theme.Accent : Theme.Ink);
        using var font = hoverText && current.IsClickable
            ? new Font(Theme.Body, FontStyle.Underline)
            : new Font(Theme.Body, FontStyle.Regular);
        TextRenderer.DrawText(g, current.Text, font, textRect, textColor,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis |
            TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
    }

    private static Color? ParseHexColor(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try { return ColorTranslator.FromHtml(raw.Trim()); }
        catch (Exception) { return null; }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) rotationTimer.Dispose();
        base.Dispose(disposing);
    }
}

internal sealed class ImageAdBanner : Panel
{
    private readonly PictureBox picture = new()
    {
        Dock = DockStyle.Fill,
        BackColor = Color.White,
        SizeMode = PictureBoxSizeMode.StretchImage,
        AccessibleName = "推广横幅图片"
    };
    private readonly Label closeButton = new()
    {
        Text = "×",
        TextAlign = ContentAlignment.MiddleCenter,
        BackColor = Color.FromArgb(165, 20, 35, 48),
        ForeColor = Color.White,
        Cursor = Cursors.Hand,
        Visible = false,
        AccessibleName = "关闭图片广告"
    };
    private readonly Label pageBadge = new()
    {
        TextAlign = ContentAlignment.MiddleCenter,
        BackColor = Color.FromArgb(150, 20, 35, 48),
        ForeColor = Color.White,
        Cursor = Cursors.Hand,
        Visible = false,
        AccessibleName = "切换图片广告"
    };
    private readonly ToolTip tip = new();
    private readonly System.Windows.Forms.Timer rotationTimer = new() { Interval = 6000 };
    private readonly Action<string?, string?> onActivate;
    private List<LoadedAdBanner> banners = new();
    private int currentIndex;
    private bool allowClose;
    private bool closedByUser;

    public ImageAdBanner(Action<string?, string?> onActivate)
    {
        this.onActivate = onActivate;
        Dock = DockStyle.Top;
        Height = 84;
        Margin = new Padding(0, 8, 0, 0);
        BorderStyle = BorderStyle.FixedSingle;
        BackColor = Color.White;
        Visible = false;

        picture.Click += (_, e) =>
        {
            if (e is MouseEventArgs { Button: MouseButtons.Left } && banners.Count > 0)
            {
                var current = banners[currentIndex].Item;
                if (current.IsClickable) onActivate(current.Url, current.CopyText);
            }
        };

        closeButton.Click += (_, _) =>
        {
            closedByUser = true;
            rotationTimer.Stop();
            Visible = false;
        };

        pageBadge.Click += (_, _) =>
        {
            if (banners.Count > 1)
            {
                ShowBanner((currentIndex + 1) % banners.Count);
            }
        };

        Controls.Add(closeButton);
        Controls.Add(pageBadge);
        Controls.Add(picture);
        closeButton.BringToFront();
        pageBadge.BringToFront();

        Resize += (_, _) => LayoutOverlays();
        rotationTimer.Tick += (_, _) =>
        {
            if (banners.Count > 1 && Visible && !ClientRectangle.Contains(PointToClient(Cursor.Position)))
            {
                ShowBanner((currentIndex + 1) % banners.Count);
            }
        };
    }

    internal void ApplyBanners(AdConfig? config, List<LoadedAdBanner> nextBanners)
    {
        var previous = banners;
        picture.Image = null;

        bool canClose = config?.EffectiveImageAllowClose == true;
        if (config is null || !config.Enabled || nextBanners.Count == 0 || (canClose && closedByUser))
        {
            rotationTimer.Stop();
            banners = new();
            Visible = false;
            foreach (var old in nextBanners) old.Dispose();
            foreach (var old in previous) old.Dispose();
            return;
        }

        banners = nextBanners;
        allowClose = canClose;
        picture.SizeMode = string.Equals(config.ImageFit, "zoom", StringComparison.OrdinalIgnoreCase)
            ? PictureBoxSizeMode.Zoom
            : PictureBoxSizeMode.StretchImage;

        Height = Math.Max(48, LogicalToDeviceUnits(config.ImageHeight));
        closeButton.Visible = allowClose;
        pageBadge.Visible = banners.Count > 1;
        rotationTimer.Interval = Math.Max(2000, config.ImageIntervalSeconds * 1000);
        rotationTimer.Enabled = banners.Count > 1;

        if (currentIndex >= banners.Count) currentIndex = 0;
        ShowBanner(currentIndex);
        LayoutOverlays();
        Visible = true;

        foreach (var old in previous) old.Dispose();
    }

    private void ShowBanner(int index)
    {
        if (banners.Count == 0) return;
        currentIndex = index;
        var current = banners[currentIndex];
        picture.Image = current.Image;
        picture.Cursor = current.Item.IsClickable ? Cursors.Hand : Cursors.Default;
        tip.SetToolTip(picture, string.IsNullOrWhiteSpace(current.Item.Title) ? null : current.Item.Title);
        if (banners.Count > 1) pageBadge.Text = $"{currentIndex + 1}/{banners.Count} ›";
        LayoutOverlays();
    }

    private void LayoutOverlays()
    {
        int Pad(int v) => Math.Max(1, LogicalToDeviceUnits(v));
        int closeSize = Pad(22);
        closeButton.Size = new Size(closeSize, closeSize);
        closeButton.Location = new Point(ClientSize.Width - closeSize - Pad(6), Pad(6));

        if (banners.Count > 1)
        {
            int badgeW = Pad(46);
            int badgeH = Pad(20);
            pageBadge.Size = new Size(badgeW, badgeH);
            pageBadge.Location = new Point(ClientSize.Width - badgeW - Pad(6), ClientSize.Height - badgeH - Pad(6));
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            rotationTimer.Dispose();
            tip.Dispose();
            picture.Image = null;
            foreach (var b in banners) b.Dispose();
            banners.Clear();
        }
        base.Dispose(disposing);
    }
}
