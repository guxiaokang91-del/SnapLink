using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SnapLink;

internal static class BaijiahaoSession
{
    private static string FilePath => Path.Combine(KeySettings.DirectoryPath, "baijiahao-session.bin");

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

internal sealed class BaijiahaoApiException(string message, bool expired = false) : Exception(message)
{
    public bool Expired { get; } = expired;
}

internal static class BaijiahaoApi
{
    internal const string AppInfoEndpoint = "https://baijiahao.baidu.com/builder/app/appinfo";
    internal const string UploadEndpoint = "https://baijiahao.baidu.com/user-ui/cms/upload";
    private const string EditorReferer = "https://baijiahao.baidu.com/builder/rc/edit?type=news";
    private const string BrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false, UseDefaultCredentials = false,
        AutomaticDecompression = DecompressionMethods.All
    }) { Timeout = TimeSpan.FromSeconds(40), MaxResponseContentBufferSize = 1024 * 1024 };

    internal static async Task<(string Token, string AppId)> GetAuthAsync(string cookie, CancellationToken token = default)
    {
        using var request = CreateRequest(HttpMethod.Get, AppInfoEndpoint, cookie);
        using var response = await Http.SendAsync(request, token);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ||
            (int)response.StatusCode is >= 300 and < 400)
            throw new BaijiahaoApiException("百家号登录已失效。请重新粘贴 Cookie。", expired: true);
        if (!response.IsSuccessStatusCode)
            throw new BaijiahaoApiException($"百家号鉴权接口返回 HTTP {(int)response.StatusCode}。");

        string? jwt = null;
        if (response.Headers.TryGetValues("Token", out var tokens) ||
            response.Headers.TryGetValues("token", out tokens))
            jwt = tokens.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new BaijiahaoApiException("百家号鉴权接口返回了无法识别的数据。");

        int errno = root.TryGetProperty("errno", out var errnoProp) && errnoProp.TryGetInt32(out int parsed) ? parsed : -1;
        string? appId = root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object &&
            data.TryGetProperty("user", out var user) && user.ValueKind == JsonValueKind.Object &&
            user.TryGetProperty("app_id", out var idProp) && idProp.ValueKind is JsonValueKind.Number or JsonValueKind.String
            ? idProp.ToString() : null;

        if (errno != 0 || string.IsNullOrWhiteSpace(appId) || string.IsNullOrWhiteSpace(jwt))
            throw new BaijiahaoApiException("百家号 Cookie 未通过登录验证或已过期。请重新复制粘贴。", expired: true);

        return (jwt, appId);
    }

    internal static async Task<Uri[]> UploadAsync(string path, string cookie, IProgress<int> progress, CancellationToken token)
    {
        bool isGif = string.Equals(Path.GetExtension(path), ".gif", StringComparison.OrdinalIgnoreCase);
        var (jwt, appId) = await GetAuthAsync(cookie, token);

        using var request = CreateRequest(HttpMethod.Post, UploadEndpoint, cookie);
        request.Headers.Add("Origin", "https://baijiahao.baidu.com");
        request.Headers.TryAddWithoutValidation("token", jwt);

        string boundary = "----WebKitFormBoundary" + Guid.NewGuid().ToString("N")[..16];
        using var form = new MultipartFormDataContent(boundary);
        form.Headers.ContentType = MediaTypeHeaderValue.Parse($"multipart/form-data; boundary={boundary}");

        form.Add(CreateFormField("type", "image"));
        form.Add(CreateFormField("app_id", appId));

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
            65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var picture = new ToutiaoApi.ImageUploadContent(stream, progress);
        picture.Headers.ContentType = new MediaTypeHeaderValue(isGif ? "image/gif" : "image/png");
        picture.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
        {
            Name = "\"media\"",
            FileName = isGif ? "\"image.gif\"" : "\"screenshot.png\""
        };
        form.Add(picture);
        request.Content = form;

        using var response = await Http.SendAsync(request, token);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new BaijiahaoApiException("百家号登录已失效。请重新粘贴 Cookie。", expired: true);
        if (!response.IsSuccessStatusCode)
            throw new BaijiahaoApiException($"百家号上传接口返回 HTTP {(int)response.StatusCode}。");

        string raw = await response.Content.ReadAsStringAsync(token);
        if (raw.Contains("百家号登录校验失败", StringComparison.Ordinal))
            throw new BaijiahaoApiException("百家号登录校验失败。请重新粘贴 Cookie。", expired: true);

        using var json = JsonDocument.Parse(raw);
        return ReadUploadResult(json.RootElement);
    }

    private static StringContent CreateFormField(string name, string value)
    {
        var content = new StringContent(value, Encoding.UTF8);
        content.Headers.ContentType = null;
        content.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
        {
            Name = $"\"{name}\""
        };
        return content;
    }

    internal static Uri[] ReadUploadResult(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object)
            throw new BaijiahaoApiException("百家号上传接口返回了无法识别的数据。");

        int errno = result.TryGetProperty("errno", out var errnoProp) && errnoProp.TryGetInt32(out int parsed) ? parsed : -1;
        if (errno != 0)
        {
            string reason = result.TryGetProperty("errmsg", out var message) && message.ValueKind == JsonValueKind.String
                ? message.GetString()!.Replace('\r', ' ').Replace('\n', ' ').Trim() : "";
            bool expired = reason.Contains("登录", StringComparison.Ordinal) || reason.Contains("未登陆", StringComparison.Ordinal);
            if (expired)
                throw new BaijiahaoApiException("百家号登录已失效。请重新粘贴 Cookie。", expired: true);
            throw new BaijiahaoApiException(reason.Length > 0
                ? $"百家号上传失败（{reason[..Math.Min(76, reason.Length)]}）。"
                : "百家号上传失败，请检查 Cookie 状态后重试。");
        }

        var container = result.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object ? data
            : result.TryGetProperty("ret", out var ret) && ret.ValueKind == JsonValueKind.Object ? ret : default;
        if (container.ValueKind != JsonValueKind.Object)
            throw new BaijiahaoApiException("百家号上传接口未返回图片数据。");

        string[] fields = ["https_url", "org_url", "url"];
        var links = fields
            .Select(name => container.TryGetProperty(name, out var entry) && entry.ValueKind == JsonValueKind.String
                ? ImageLinks.BaijiahaoImageUri(entry.GetString()) : null)
            .OfType<Uri>().Distinct().ToArray();

        if (links.Length == 0)
            throw new BaijiahaoApiException("百家号上传接口未返回可公开访问的 CDN 图片地址。");
        return links;
    }

    private static HttpRequestMessage CreateRequest(HttpMethod method, string endpoint, string cookie)
    {
        var request = new HttpRequestMessage(method, endpoint);
        request.Headers.Referrer = new Uri(EditorReferer);
        request.Headers.Accept.ParseAdd("application/json, text/plain, */*");
        request.Headers.UserAgent.ParseAdd(BrowserUserAgent);
        request.Headers.TryAddWithoutValidation("Cookie", cookie);
        return request;
    }
}

internal sealed class BaijiahaoCookieDialog : Form
{
    private readonly TextBox input = new()
    {
        Dock = DockStyle.Fill, Multiline = true, ScrollBars = ScrollBars.Vertical, MaxLength = 32768,
        AccessibleName = "百家号 Cookie"
    };
    private readonly Label stateLabel;
    private readonly Label statusLabel;
    private readonly Button saveButton;
    private readonly Button clearButton;
    private readonly Action<bool> loginChanged;
    private bool busy;

    public BaijiahaoCookieDialog(Action<bool> loginChanged)
    {
        this.loginChanged = loginChanged;
        string? savedCookie = BaijiahaoSession.Load();
        bool hasSaved = !string.IsNullOrWhiteSpace(savedCookie);

        Text = "设置百家号登录 Cookie";
        Font = Theme.Body;
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        ShowInTaskbar = false;
        BackColor = Theme.Background;
        ClientSize = new Size(600, 310);

        var layout = Theme.Grid();
        layout.Padding = new Padding(22);
        foreach (int height in new[] { 30, 86, 32, 30, 32, 42 })
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, height));

        layout.Controls.Add(Theme.Label("粘贴百度/百家号 Cookie，程序会自动只提取 BDUSS 和 BAIDUID_BFESS 保存。"), 0, 0);
        if (hasSaved) input.Text = savedCookie;
        layout.Controls.Add(input, 0, 1);
        stateLabel = Theme.Label(hasSaved
            ? "当前状态：本机已加密保存百家号 Cookie（上方显示当前已保存值，可直接修改覆盖）。"
            : "当前状态：未保存百家号 Cookie。可在浏览器 F12 → Network 中复制 Cookie。", Theme.Muted);
        layout.Controls.Add(stateLabel, 0, 2);
        layout.Controls.Add(Theme.Label("保存前会自动校验账号有效性，仅加密保存在当前 Windows 用户目录。", Theme.Muted), 0, 3);
        statusLabel = Theme.Label("", Theme.Error);
        layout.Controls.Add(statusLabel, 0, 4);

        var buttons = Theme.Flow();
        saveButton = Theme.Button("验证并保存", () => _ = SaveCookieAsync(), primary: true);
        clearButton = Theme.Button("清除登录", ClearSavedCookie);
        clearButton.Enabled = hasSaved;
        var closeButton = Theme.Button("关闭", Close);
        CancelButton = closeButton;
        buttons.Controls.AddRange([saveButton, clearButton, closeButton]);
        layout.Controls.Add(buttons, 0, 5);
        Controls.Add(layout);
        ActiveControl = input;
    }

    private async Task SaveCookieAsync()
    {
        if (busy) return;
        if (!TryNormalizeCookie(input.Text, out string cookie))
        {
            statusLabel.ForeColor = Theme.Error;
            statusLabel.Text = "未提取到有效的 BDUSS。请粘贴包含 BDUSS=...（及 BAIDUID_BFESS=...）的百度 Cookie。";
            return;
        }

        input.Text = cookie;
        busy = true;
        saveButton.Enabled = false;
        clearButton.Enabled = false;
        statusLabel.ForeColor = Theme.Muted;
        statusLabel.Text = "正在验证百家号 Cookie…";
        try
        {
            await BaijiahaoApi.GetAuthAsync(cookie);
            if (IsDisposed) return;
            if (cookie != BaijiahaoSession.Load()) BaijiahaoSession.Save(cookie);
            loginChanged(true);
            DialogResult = DialogResult.OK;
        }
        catch (BaijiahaoApiException error)
        {
            if (!IsDisposed)
            {
                statusLabel.ForeColor = Theme.Error;
                statusLabel.Text = error.Message;
            }
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or JsonException
            or IOException or UnauthorizedAccessException or CryptographicException)
        {
            if (!IsDisposed)
            {
                statusLabel.ForeColor = Theme.Error;
                statusLabel.Text = "验证或保存百家号 Cookie 失败，请检查网络连接后重试。";
            }
        }
        finally
        {
            busy = false;
            if (!IsDisposed)
            {
                saveButton.Enabled = true;
                clearButton.Enabled = BaijiahaoSession.Load() is not null;
            }
        }
    }

    private void ClearSavedCookie()
    {
        if (busy) return;
        if (MessageBox.Show(this, "清除本软件保存的百家号登录 Cookie？", Text,
                MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
        try
        {
            BaijiahaoSession.Clear();
            input.Clear();
            loginChanged(false);
            clearButton.Enabled = false;
            stateLabel.Text = "当前状态：未保存百家号 Cookie。";
            statusLabel.ForeColor = Theme.Muted;
            statusLabel.Text = "百家号登录 Cookie 已清除。";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            statusLabel.ForeColor = Theme.Error;
            statusLabel.Text = "无法清除本地保存的百家号登录数据，请重试。";
        }
    }

    internal static bool TryNormalizeCookie(string rawInput, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(rawInput)) return false;

        string? bduss = null;
        string? baiduidBfess = null;

        foreach (string line in rawInput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string cleaned = line.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase)
                ? line[7..].Trim()
                : line;

            foreach (string fragment in cleaned.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                int split = fragment.IndexOf('=');
                if (split <= 0) continue;
                string name = fragment[..split].Trim();
                string value = fragment[(split + 1)..].Trim();
                if (value.Length == 0 || value.Any(c => c < 32 || c >= 127)) continue;

                if (string.Equals(name, "BDUSS", StringComparison.Ordinal))
                    bduss = value;
                else if (string.Equals(name, "BAIDUID_BFESS", StringComparison.Ordinal))
                    baiduidBfess = value;
            }
        }

        if (string.IsNullOrEmpty(bduss)) return false;
        normalized = string.IsNullOrEmpty(baiduidBfess)
            ? $"BDUSS={bduss}"
            : $"BDUSS={bduss}; BAIDUID_BFESS={baiduidBfess}";
        return true;
    }
}
