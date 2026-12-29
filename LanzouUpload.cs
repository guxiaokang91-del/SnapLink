using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SnapLink;

internal static class LanzouSession
{
    private static string FilePath => Path.Combine(KeySettings.DirectoryPath, "lanzou-session.bin");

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

    internal static void Clear()
    {
        if (File.Exists(FilePath)) File.Delete(FilePath);
    }

    internal static bool TryNormalizeCookie(string rawInput, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(rawInput)) return false;

        string? phpdiskInfo = null;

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

                if (string.Equals(name, "phpdisk_info", StringComparison.Ordinal))
                {
                    phpdiskInfo = value;
                    break;
                }
            }
            if (!string.IsNullOrEmpty(phpdiskInfo)) break;
        }

        if (string.IsNullOrEmpty(phpdiskInfo)) return false;
        normalized = $"phpdisk_info={phpdiskInfo}";
        return true;
    }
}

internal sealed class LanzouUploadException(string message, bool expired = false) : Exception(message)
{
    public bool Expired { get; } = expired;
}

internal sealed record LanzouFolder(string Id, string Name)
{
    public override string ToString() => Name;
}

internal sealed record LanzouCloudItem(
    string Id,
    string Name,
    bool IsFolder,
    string Size,
    string Time,
    string Downloads,
    Uri? ShareUrl = null,
    string? Password = null);

internal sealed record LanzouUploadResult(string FileId, string FileName, Uri ShareUrl, string? Password);

internal static class LanzouUploadApi
{
    private const string Origin = "https://pc.woozooo.com";
    private const string Referer = "https://pc.woozooo.com/mydisk.php";
    private const string DoUploadEndpoint = "https://pc.woozooo.com/doupload.php";
    private const string Html5UpEndpoint = "https://pc.woozooo.com/html5up.php";
    internal const long MaxFileSizeBytes = 100L * 1024 * 1024;

    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseDefaultCredentials = false,
        AutomaticDecompression = DecompressionMethods.All
    }) { Timeout = TimeSpan.FromMinutes(10) };

    internal static async Task<List<LanzouFolder>> VerifyAndListFoldersAsync(string cookie, CancellationToken token = default)
    {
        using var request = CreateRequest(HttpMethod.Post, DoUploadEndpoint, cookie);
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["task"] = "47",
            ["folder_id"] = "-1"
        });

        using var response = await Http.SendAsync(request, token);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ||
            (int)response.StatusCode is >= 300 and < 400)
            throw new LanzouUploadException("蓝奏云登录已失效或 Cookie 无效，请重新粘贴 Cookie。", expired: true);
        if (!response.IsSuccessStatusCode)
            throw new LanzouUploadException($"蓝奏云接口返回 HTTP {(int)response.StatusCode}。");

        string raw = await response.Content.ReadAsStringAsync(token);
        if (string.IsNullOrWhiteSpace(raw) || !raw.TrimStart().StartsWith('{'))
            throw new LanzouUploadException("蓝奏云 Cookie 未通过验证，请确认已登录 pc.woozooo.com 并复制正确 Cookie。", expired: true);

        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;
        int zt = ReadInt(root, "zt");
        if (zt != 1 && zt != 2)
        {
            string info = ReadString(root, "info");
            throw new LanzouUploadException(string.IsNullOrWhiteSpace(info)
                ? "蓝奏云 Cookie 已失效，请重新登录并粘贴 Cookie。"
                : $"蓝奏云验证失败：{info}", expired: true);
        }

        var folders = new List<LanzouFolder> { new("-1", "根目录") };
        if (root.TryGetProperty("text", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                string id = ReadString(item, "fol_id");
                string name = ReadString(item, "name");
                if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(name))
                    folders.Add(new LanzouFolder(id, name));
            }
        }
        return folders;
    }

    internal static async Task<(List<LanzouCloudItem> Folders, List<LanzouCloudItem> Files)> ListDirectoryAsync(
        string cookie, string folderId, CancellationToken token = default)
    {
        string targetId = string.IsNullOrWhiteSpace(folderId) ? "-1" : folderId;
        var folders = new List<LanzouCloudItem>();
        var files = new List<LanzouCloudItem>();

        // 1. 获取子目录列表 (task=47)
        using (var req = CreateRequest(HttpMethod.Post, DoUploadEndpoint, cookie))
        {
            req.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["task"] = "47",
                ["folder_id"] = targetId
            });
            using var res = await Http.SendAsync(req, token);
            EnsureAuthResponse(res);
            string raw = await res.Content.ReadAsStringAsync(token);
            using var doc = ParseJsonResponse(raw);
            var root = doc.RootElement;
            int folderZt = ReadInt(root, "zt");
            if (folderZt != 1 && folderZt != 2)
                throw new LanzouUploadException("蓝奏云登录已失效或无法读取目录列表。", expired: true);

            if (root.TryGetProperty("text", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in list.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    string id = ReadString(item, "fol_id");
                    string name = ReadString(item, "name");
                    if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(name))
                        folders.Add(new LanzouCloudItem(id, name, IsFolder: true, "文件夹", "", ""));
                }
            }
        }

        // 2. 分页获取当前目录下的文件列表 (task=5，最多拉 10 页避免无限循环)
        for (int pg = 1; pg <= 10; pg++)
        {
            using var req = CreateRequest(HttpMethod.Post, DoUploadEndpoint, cookie);
            req.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["task"] = "5",
                ["folder_id"] = targetId,
                ["pg"] = pg.ToString()
            });
            using var res = await Http.SendAsync(req, token);
            EnsureAuthResponse(res);
            string raw = await res.Content.ReadAsStringAsync(token);
            using var doc = ParseJsonResponse(raw);
            var root = doc.RootElement;
            if (ReadInt(root, "zt") != 1) break;
            if (!root.TryGetProperty("text", out var list) || list.ValueKind != JsonValueKind.Array) break;

            int pageCount = 0;
            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                string id = ReadString(item, "id");
                string name = ReadString(item, "name_all");
                if (string.IsNullOrWhiteSpace(name)) name = ReadString(item, "name");
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name)) continue;
                files.Add(new LanzouCloudItem(
                    id,
                    name,
                    IsFolder: false,
                    ReadString(item, "size"),
                    ReadString(item, "time"),
                    ReadString(item, "downs")));
                pageCount++;
            }
            if (pageCount < 18) break;
        }

        return (folders, files);
    }

    internal static async Task<(Uri ShareUrl, string? Password)> GetItemShareAsync(
        LanzouCloudItem item, string cookie, CancellationToken token = default)
    {
        if (item.IsFolder)
        {
            using var req = CreateRequest(HttpMethod.Post, DoUploadEndpoint, cookie);
            req.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["task"] = "18",
                ["folder_id"] = item.Id
            });
            using var res = await Http.SendAsync(req, token);
            EnsureAuthResponse(res);
            using var doc = ParseJsonResponse(await res.Content.ReadAsStringAsync(token));
            var root = doc.RootElement;
            if (ReadInt(root, "zt") != 1 || !root.TryGetProperty("info", out var info) || info.ValueKind != JsonValueKind.Object)
                throw new LanzouUploadException("无法获取该文件夹的分享链接。");
            string url = ReadString(info, "new_url");
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
                throw new LanzouUploadException("蓝奏云未返回有效的文件夹分享地址。");
            string pwd = ReadInt(info, "onof") == 1 ? ReadString(info, "pwd") : "";
            return (uri, string.IsNullOrWhiteSpace(pwd) ? null : pwd);
        }
        else
        {
            var (domain, code, pwd) = await FetchFileShareFullAsync(item.Id, cookie, token);
            string url = $"{domain.TrimEnd('/')}/{code.TrimStart('/')}";
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
                throw new LanzouUploadException($"蓝奏云返回了无效的分享链接：{url}");
            return (uri, pwd);
        }
    }

    internal static async Task DeleteItemAsync(LanzouCloudItem item, string cookie, CancellationToken token = default)
    {
        using var req = CreateRequest(HttpMethod.Post, DoUploadEndpoint, cookie);
        req.Content = new FormUrlEncodedContent(item.IsFolder
            ? new Dictionary<string, string> { ["task"] = "3", ["folder_id"] = item.Id }
            : new Dictionary<string, string> { ["task"] = "6", ["file_id"] = item.Id });
        using var res = await Http.SendAsync(req, token);
        EnsureAuthResponse(res);
        using var doc = ParseJsonResponse(await res.Content.ReadAsStringAsync(token));
        var root = doc.RootElement;
        if (ReadInt(root, "zt") != 1)
        {
            string info = ReadString(root, "info");
            throw new LanzouUploadException(string.IsNullOrWhiteSpace(info)
                ? $"删除「{item.Name}」失败（非空文件夹请先清空内部文件）。"
                : $"删除「{item.Name}」失败：{info}");
        }
    }

    private static void EnsureAuthResponse(HttpResponseMessage response)
    {
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ||
            (int)response.StatusCode is >= 300 and < 400)
            throw new LanzouUploadException("蓝奏云登录已失效或 Cookie 无效，请重新粘贴 Cookie。", expired: true);
        if (!response.IsSuccessStatusCode)
            throw new LanzouUploadException($"蓝奏云接口返回 HTTP {(int)response.StatusCode}。");
    }

    private static JsonDocument ParseJsonResponse(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || !raw.TrimStart().StartsWith('{'))
            throw new LanzouUploadException("蓝奏云接口响应异常，可能是 Cookie 已失效。", expired: true);
        return JsonDocument.Parse(raw);
    }

    internal static async Task<LanzouUploadResult> UploadFileAsync(
        string filePath,
        string cookie,
        string folderId,
        string? password,
        IProgress<int> progress,
        CancellationToken token)
    {
        var fi = new FileInfo(filePath);
        if (!fi.Exists)
            throw new LanzouUploadException("找不到要上传的文件。");
        if (fi.Length == 0)
            throw new LanzouUploadException("无法上传空文件（0 字节）。");
        if (fi.Length > MaxFileSizeBytes)
            throw new LanzouUploadException($"文件超过蓝奏云普通账号单文件 100 MB 限制（当前 {fi.Length / (1024.0 * 1024.0):F1} MB）。");

        string fileName = fi.Name;
        using var request = CreateRequest(HttpMethod.Post, Html5UpEndpoint, cookie);
        request.Headers.Add("Origin", Origin);

        string boundary = "----WebKitFormBoundary" + Guid.NewGuid().ToString("N")[..16];
        using var form = new MultipartFormDataContent(boundary);
        form.Headers.ContentType = MediaTypeHeaderValue.Parse($"multipart/form-data; boundary={boundary}");

        form.Add(CreateField("task", "1"));
        form.Add(CreateField("vie", "2"));
        form.Add(CreateField("ve", "2"));
        form.Add(CreateField("id", "WU_FILE_0"));
        form.Add(CreateField("name", fileName));
        form.Add(CreateField("type", "application/octet-stream"));
        form.Add(CreateField("lastModifiedDate", fi.LastWriteTimeUtc.ToString("ddd MMM dd yyyy HH:mm:ss 'GMT+0000'")));
        form.Add(CreateField("size", fi.Length.ToString()));
        form.Add(CreateField("folder_id_bb_n", string.IsNullOrWhiteSpace(folderId) ? "-1" : folderId));

        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
            65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var fileContent = new ToutiaoApi.ImageUploadContent(stream, progress);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        fileContent.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
        {
            Name = "\"upload_file\"",
            FileName = $"\"{fileName.Replace("\"", "_")}\""
        };
        form.Add(fileContent);
        request.Content = form;

        using var response = await Http.SendAsync(request, token);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ||
            (int)response.StatusCode is >= 300 and < 400)
            throw new LanzouUploadException("蓝奏云登录已失效，请重新粘贴 Cookie。", expired: true);
        if (!response.IsSuccessStatusCode)
            throw new LanzouUploadException($"蓝奏云上传接口返回 HTTP {(int)response.StatusCode}。");

        string raw = await response.Content.ReadAsStringAsync(token);
        if (string.IsNullOrWhiteSpace(raw) || !raw.TrimStart().StartsWith('{'))
            throw new LanzouUploadException("蓝奏云上传响应异常，可能是 Cookie 已失效或文件后缀不被蓝奏云支持。");

        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;
        int zt = ReadInt(root, "zt");
        if (zt != 1)
        {
            string info = ReadString(root, "info");
            bool expired = info.Contains("登录", StringComparison.Ordinal) || info.Contains("登陆", StringComparison.Ordinal);
            throw new LanzouUploadException(string.IsNullOrWhiteSpace(info)
                ? "蓝奏云上传失败（可能是文件格式不被蓝奏云允许，常见允许格式如 zip/rar/7z/exe/apk/txt/pdf 等）。"
                : $"蓝奏云上传失败：{info}", expired: expired);
        }

        string fileId = "";
        string shareCode = "";
        string shareDomain = "";
        if (root.TryGetProperty("text", out var textArr) && textArr.ValueKind == JsonValueKind.Array && textArr.GetArrayLength() > 0)
        {
            var first = textArr[0];
            fileId = ReadString(first, "id");
            shareCode = ReadString(first, "f_id");
            shareDomain = ReadString(first, "is_newd");
        }

        if (string.IsNullOrWhiteSpace(shareCode) || string.IsNullOrWhiteSpace(shareDomain))
        {
            if (string.IsNullOrWhiteSpace(fileId))
                throw new LanzouUploadException("蓝奏云已接收文件，但未返回分享链接信息。");
            (shareDomain, shareCode) = await FetchShareInfoAsync(fileId, cookie, token);
        }

        string? appliedPassword = null;
        string cleanPwd = (password ?? "").Trim();
        if (!string.IsNullOrEmpty(cleanPwd) && !string.IsNullOrWhiteSpace(fileId))
        {
            if (await TrySetPasswordAsync(fileId, cleanPwd, cookie, token))
                appliedPassword = cleanPwd;
        }

        string urlStr = $"{shareDomain.TrimEnd('/')}/{shareCode.TrimStart('/')}";
        if (!Uri.TryCreate(urlStr, UriKind.Absolute, out var shareUrl))
            throw new LanzouUploadException($"蓝奏云返回了无效的分享链接：{urlStr}");

        return new LanzouUploadResult(fileId, fileName, shareUrl, appliedPassword);
    }

    private static async Task<(string Domain, string Code)> FetchShareInfoAsync(string fileId, string cookie, CancellationToken token)
    {
        var (domain, code, _) = await FetchFileShareFullAsync(fileId, cookie, token);
        return (domain, code);
    }

    private static async Task<(string Domain, string Code, string? Password)> FetchFileShareFullAsync(string fileId, string cookie, CancellationToken token)
    {
        using var request = CreateRequest(HttpMethod.Post, DoUploadEndpoint, cookie);
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["task"] = "22",
            ["file_id"] = fileId
        });
        using var response = await Http.SendAsync(request, token);
        EnsureAuthResponse(response);
        using var doc = ParseJsonResponse(await response.Content.ReadAsStringAsync(token));
        var root = doc.RootElement;
        if (ReadInt(root, "zt") != 1 || !root.TryGetProperty("info", out var info) || info.ValueKind != JsonValueKind.Object)
            throw new LanzouUploadException("无法获取蓝奏云文件分享链接。");
        string domain = ReadString(info, "is_newd");
        string code = ReadString(info, "f_id");
        if (string.IsNullOrWhiteSpace(domain) || string.IsNullOrWhiteSpace(code))
            throw new LanzouUploadException("蓝奏云未返回完整分享地址。");
        string pwd = ReadInt(info, "onof") == 1 ? ReadString(info, "pwd") : "";
        return (domain, code, string.IsNullOrWhiteSpace(pwd) ? null : pwd);
    }

    private static async Task<bool> TrySetPasswordAsync(string fileId, string password, string cookie, CancellationToken token)
    {
        try
        {
            using var request = CreateRequest(HttpMethod.Post, DoUploadEndpoint, cookie);
            request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["task"] = "23",
                ["file_id"] = fileId,
                ["shows"] = "1",
                ["shownames"] = password
            });
            using var response = await Http.SendAsync(request, token);
            if (!response.IsSuccessStatusCode) return false;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
            return ReadInt(doc.RootElement, "zt") == 1;
        }
        catch { return false; }
    }

    private static HttpRequestMessage CreateRequest(HttpMethod method, string endpoint, string cookie)
    {
        var request = new HttpRequestMessage(method, endpoint);
        request.Headers.Referrer = new Uri(Referer);
        request.Headers.Accept.ParseAdd("application/json, text/javascript, */*; q=0.01");
        request.Headers.UserAgent.ParseAdd(LanzouClient.BrowserUserAgent);
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        request.Headers.TryAddWithoutValidation("Cookie", cookie);
        return request;
    }

    private static StringContent CreateField(string name, string value)
    {
        var content = new StringContent(value, Encoding.UTF8);
        content.Headers.ContentType = null;
        content.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
        {
            Name = $"\"{name}\""
        };
        return content;
    }

    private static int ReadInt(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n)) return n;
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out int p)) return p;
        return 0;
    }

    private static string ReadString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) ? (v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ToString()) : "";
}

internal sealed class LanzouCookieDialog : Form
{
    private readonly TextBox input = new()
    {
        Dock = DockStyle.Fill, Multiline = true, ScrollBars = ScrollBars.Vertical, MaxLength = 32768,
        AccessibleName = "蓝奏云 Cookie"
    };
    private readonly Label stateLabel;
    private readonly Label statusLabel;
    private readonly Button saveButton;
    private readonly Button clearButton;
    private bool busy;

    internal List<LanzouFolder>? LoadedFolders { get; private set; }

    internal LanzouCookieDialog()
    {
        string? saved = LanzouSession.Load();
        bool hasSaved = !string.IsNullOrWhiteSpace(saved);

        Text = "设置蓝奏云登录 Cookie";
        Font = Theme.Body;
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        ShowInTaskbar = false;
        BackColor = Theme.Background;
        ClientSize = new Size(600, 315);

        var layout = Theme.Grid();
        layout.Padding = new Padding(22);
        foreach (int height in new[] { 30, 86, 32, 30, 32, 42 })
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, height));

        layout.Controls.Add(Theme.Label("粘贴已登录 pc.woozooo.com 的 Cookie，程序会自动只提取并保存 phpdisk_info。"), 0, 0);
        if (hasSaved) input.Text = saved;
        layout.Controls.Add(input, 0, 1);
        stateLabel = Theme.Label(hasSaved
            ? "当前状态：本机已加密保存蓝奏云 Cookie（上方显示当前已保存值，可直接修改覆盖）。"
            : "当前状态：未保存蓝奏云 Cookie。可在浏览器登录 pc.woozooo.com 后 F12 → Network 复制 Cookie。", Theme.Muted);
        layout.Controls.Add(stateLabel, 0, 2);
        layout.Controls.Add(Theme.Label("保存前会自动校验蓝奏云账号有效性，仅加密保存在当前 Windows 用户目录。", Theme.Muted), 0, 3);
        statusLabel = Theme.Label("", Theme.Error);
        layout.Controls.Add(statusLabel, 0, 4);

        var buttons = Theme.Flow();
        saveButton = Theme.Button("验证并保存", () => _ = SaveAsync(), primary: true);
        clearButton = Theme.Button("清除登录", ClearSaved);
        clearButton.Enabled = hasSaved;
        var closeButton = Theme.Button("关闭", Close);
        CancelButton = closeButton;
        buttons.Controls.AddRange([saveButton, clearButton, closeButton]);
        layout.Controls.Add(buttons, 0, 5);
        Controls.Add(layout);
        ActiveControl = input;
    }

    private async Task SaveAsync()
    {
        if (busy) return;
        if (!LanzouSession.TryNormalizeCookie(input.Text, out string cookie))
        {
            statusLabel.ForeColor = Theme.Error;
            statusLabel.Text = "未提取到有效的 phpdisk_info。请粘贴 pc.woozooo.com 的完整 Cookie。";
            return;
        }

        input.Text = cookie;
        busy = true;
        saveButton.Enabled = false;
        clearButton.Enabled = false;
        statusLabel.ForeColor = Theme.Muted;
        statusLabel.Text = "正在验证蓝奏云 Cookie…";
        try
        {
            LoadedFolders = await LanzouUploadApi.VerifyAndListFoldersAsync(cookie);
            if (IsDisposed) return;
            LanzouSession.Save(cookie);
            DialogResult = DialogResult.OK;
        }
        catch (LanzouUploadException error)
        {
            if (!IsDisposed) { statusLabel.ForeColor = Theme.Error; statusLabel.Text = error.Message; }
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or JsonException
            or IOException or UnauthorizedAccessException or CryptographicException)
        {
            if (!IsDisposed) { statusLabel.ForeColor = Theme.Error; statusLabel.Text = "验证或保存蓝奏云 Cookie 失败，请检查网络后重试。"; }
        }
        finally
        {
            busy = false;
            if (!IsDisposed)
            {
                saveButton.Enabled = true;
                clearButton.Enabled = LanzouSession.Load() is not null;
            }
        }
    }

    private void ClearSaved()
    {
        if (busy) return;
        if (MessageBox.Show(this, "清除本软件保存的蓝奏云登录 Cookie？", Text,
                MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
        try
        {
            LanzouSession.Clear();
            input.Clear();
            clearButton.Enabled = false;
            stateLabel.Text = "当前状态：未保存蓝奏云 Cookie。";
            statusLabel.ForeColor = Theme.Muted;
            statusLabel.Text = "蓝奏云登录 Cookie 已清除。";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            statusLabel.ForeColor = Theme.Error;
            statusLabel.Text = "无法清除本地保存的蓝奏云登录数据。";
        }
    }
}

internal sealed class LanzouUploadDialog : Form
{
    private readonly ModernToolButton cookieBtn;
    private readonly Label pathLabel = new()
    {
        AutoSize = true, ForeColor = Theme.Ink, Font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Bold),
        Margin = new Padding(0, 7, 10, 0), BackColor = Color.Transparent, Text = "当前位置：根目录"
    };
    private readonly ModernToolButton upBtn;
    private readonly TextBox passwordBox = new() { Width = 86, MaxLength = 12, PlaceholderText = "可留空" };
    private readonly ModernToolButton pickFileBtn;
    private readonly ProgressBar progressBar = new() { Dock = DockStyle.Fill, Minimum = 0, Maximum = 100, Visible = false };
    private readonly Label statusLabel = Theme.Label("拖入 RAR / ZIP / 7Z / EXE / 文档 / 图片等文件到这里，即可直接上传到当前蓝奏云目录。", Theme.Muted);
    private readonly ListView fileList = new()
    {
        Dock = DockStyle.Fill,
        View = View.Details,
        FullRowSelect = true,
        MultiSelect = true,
        GridLines = true,
        BackColor = Color.White
    };
    private readonly Stack<LanzouFolder> navStack = new();
    private readonly Queue<string> queue = new();
    private CancellationTokenSource? uploadCts;
    private bool uploading;
    private bool loadingList;

    private LanzouFolder CurrentFolder => navStack.Count > 0 ? navStack.Peek() : new LanzouFolder("-1", "根目录");

    internal LanzouUploadDialog()
    {
        Text = "蓝奏云网盘管理与直传 · 截图与外链";
        Font = Theme.Body;
        BackColor = Theme.Background;
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(860, 580);
        MinimumSize = new Size(720, 460);
        ShowInTaskbar = true;

        var root = Theme.Grid();
        root.Padding = new Padding(14);
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 54));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 64));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 12));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));

        // 顶部配置与导航卡片
        var topCard = new RoundedCardPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(10, 8, 10, 8),
            Margin = new Padding(0, 0, 0, 6),
            CardColor = EditorTheme.Surface,
            BorderColor = EditorTheme.Border
        };
        var topFlow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, WrapContents = false, Margin = Padding.Empty, Padding = Padding.Empty, BackColor = Color.Transparent
        };
        cookieBtn = new ModernToolButton("蓝奏云登录", EditorIcon.User, OpenCookieDialog, compact: true) { Margin = new Padding(0, 3, 8, 0) };
        upBtn = new ModernToolButton("返回上级", EditorIcon.Undo, NavigateUp, compact: true) { Margin = new Padding(0, 3, 8, 0), Enabled = false };
        topFlow.Controls.Add(cookieBtn);
        topFlow.Controls.Add(upBtn);
        topFlow.Controls.Add(pathLabel);
        topFlow.Controls.Add(new Label { Text = "上传提取码", AutoSize = true, ForeColor = Theme.Muted, Margin = new Padding(6, 8, 6, 0), BackColor = Color.Transparent });
        passwordBox.Margin = new Padding(0, 4, 10, 0);
        topFlow.Controls.Add(passwordBox);
        pickFileBtn = new ModernToolButton("上传文件", EditorIcon.Upload, PickFiles, primary: true, compact: true) { Margin = new Padding(0, 3, 0, 0) };
        topFlow.Controls.Add(pickFileBtn);
        topCard.Controls.Add(topFlow);
        root.Controls.Add(topCard, 0, 0);

        // 拖拽区卡片
        var dropCard = new RoundedCardPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(8),
            Margin = new Padding(0, 0, 0, 6),
            CardColor = Color.FromArgb(245, 250, 249),
            BorderColor = EditorTheme.ActiveBg,
            Cursor = Cursors.Hand
        };
        var dropLabel = new Label
        {
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleCenter,
            ForeColor = EditorTheme.ActiveBg,
            Font = new Font("Microsoft YaHei UI", 9.8f, FontStyle.Bold),
            Text = "将文件拖到此处直接上传到当前目录（单文件最大 100 MB），上传后自动复制分享链接",
            BackColor = Color.Transparent,
            Cursor = Cursors.Hand
        };
        dropLabel.Click += (_, _) => PickFiles();
        dropCard.Controls.Add(dropLabel);
        root.Controls.Add(dropCard, 0, 1);

        root.Controls.Add(statusLabel, 0, 2);
        root.Controls.Add(progressBar, 0, 3);

        // 蓝奏云目录与文件列表
        fileList.Columns.Add("名称（双击文件夹进入 / 双击文件复制链接）", 330);
        fileList.Columns.Add("大小", 82);
        fileList.Columns.Add("上传时间", 110);
        fileList.Columns.Add("下载", 58);
        fileList.Columns.Add("分享链接", 220);
        fileList.DoubleClick += (_, _) => HandleDoubleClick();
        fileList.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Delete) { e.Handled = true; _ = DeleteSelectedAsync(); }
            else if (e.KeyCode == Keys.Back) { e.Handled = true; NavigateUp(); }
            else if (e.KeyCode == Keys.F5) { e.Handled = true; _ = LoadCurrentFolderAsync(); }
        };

        var ctxMenu = new ContextMenuStrip();
        ctxMenu.Items.Add("打开文件夹 / 复制分享链接", null, (_, _) => HandleDoubleClick());
        ctxMenu.Items.Add("复制分享链接", null, (_, _) => _ = CopySelectedShareAsync(openInBrowser: false));
        ctxMenu.Items.Add("在浏览器打开分享页", null, (_, _) => _ = CopySelectedShareAsync(openInBrowser: true));
        ctxMenu.Items.Add(new ToolStripSeparator());
        ctxMenu.Items.Add("删除选中项 (Del)", null, (_, _) => _ = DeleteSelectedAsync());
        fileList.ContextMenuStrip = ctxMenu;
        root.Controls.Add(fileList, 0, 4);

        var bottomBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, WrapContents = false, Padding = new Padding(0, 6, 0, 0), Margin = Padding.Empty
        };
        bottomBar.Controls.Add(new ModernToolButton("复制分享链接", EditorIcon.Check, () => _ = CopySelectedShareAsync(openInBrowser: false), primary: true, compact: true));
        bottomBar.Controls.Add(new ModernToolButton("打开分享页", EditorIcon.Globe, () => _ = CopySelectedShareAsync(openInBrowser: true), compact: true));
        bottomBar.Controls.Add(new ModernToolButton("删除选中", EditorIcon.Trash, () => _ = DeleteSelectedAsync(), compact: true));
        bottomBar.Controls.Add(new ModernToolButton("刷新列表", EditorIcon.Redo, () => _ = LoadCurrentFolderAsync(), compact: true));
        bottomBar.Controls.Add(new ModernToolButton("关闭", EditorIcon.Close, Close, compact: true));
        root.Controls.Add(bottomBar, 0, 5);
        Controls.Add(root);

        EnableDrop(this);
        RefreshCookieState();
        Shown += (_, _) => _ = LoadCurrentFolderAsync();
    }

    private void EnableDrop(Control ctrl)
    {
        ctrl.AllowDrop = true;
        ctrl.DragEnter += (_, e) =>
        {
            e.Effect = e.Data?.GetDataPresent(DataFormats.FileDrop, autoConvert: false) == true
                ? DragDropEffects.Copy : DragDropEffects.None;
        };
        ctrl.DragDrop += (_, e) =>
        {
            if (e.Data?.GetData(DataFormats.FileDrop, autoConvert: false) is string[] files)
                EnqueueFiles(files);
        };
        foreach (Control child in ctrl.Controls) EnableDrop(child);
    }

    private void RefreshCookieState()
    {
        bool saved = LanzouSession.Load() is not null;
        cookieBtn.Text = saved ? "蓝奏云 · 已登录" : "蓝奏云登录";
        cookieBtn.Active = saved;
    }

    private void UpdatePathHeader()
    {
        upBtn.Enabled = navStack.Count > 0;
        if (navStack.Count == 0)
        {
            pathLabel.Text = "当前位置：根目录";
        }
        else
        {
            var names = navStack.Reverse().Select(f => f.Name);
            pathLabel.Text = "当前位置：根目录 / " + string.Join(" / ", names);
        }
    }

    private void OpenCookieDialog()
    {
        using var dialog = new LanzouCookieDialog();
        var result = dialog.ShowDialog(this);
        RefreshCookieState();
        if (result == DialogResult.OK)
        {
            navStack.Clear();
            UpdatePathHeader();
            _ = LoadCurrentFolderAsync();
        }
    }

    private void NavigateUp()
    {
        if (navStack.Count == 0 || loadingList) return;
        navStack.Pop();
        UpdatePathHeader();
        _ = LoadCurrentFolderAsync();
    }

    private void HandleDoubleClick()
    {
        if (fileList.SelectedItems.Count == 0 || fileList.SelectedItems[0].Tag is not LanzouCloudItem item) return;
        if (item.IsFolder)
        {
            navStack.Push(new LanzouFolder(item.Id, item.Name));
            UpdatePathHeader();
            _ = LoadCurrentFolderAsync();
        }
        else
        {
            _ = CopySelectedShareAsync(openInBrowser: false);
        }
    }

    private async Task LoadCurrentFolderAsync()
    {
        string? cookie = LanzouSession.Load();
        if (string.IsNullOrEmpty(cookie))
        {
            fileList.Items.Clear();
            statusLabel.ForeColor = Theme.Muted;
            statusLabel.Text = "尚未登录蓝奏云，请点击左上角「蓝奏云登录」粘贴 Cookie。";
            return;
        }
        if (loadingList) return;
        loadingList = true;
        statusLabel.ForeColor = Theme.Muted;
        statusLabel.Text = $"正在读取「{CurrentFolder.Name}」的目录与文件…";
        try
        {
            var (folders, files) = await LanzouUploadApi.ListDirectoryAsync(cookie, CurrentFolder.Id);
            if (IsDisposed) return;

            fileList.BeginUpdate();
            try
            {
                fileList.Items.Clear();
                foreach (var folder in folders)
                {
                    var row = new ListViewItem($"📁 {folder.Name}");
                    row.SubItems.Add("文件夹");
                    row.SubItems.Add("");
                    row.SubItems.Add("");
                    row.SubItems.Add("");
                    row.Tag = folder;
                    fileList.Items.Add(row);
                }
                foreach (var file in files)
                {
                    var row = new ListViewItem($"📄 {file.Name}");
                    row.SubItems.Add(file.Size);
                    row.SubItems.Add(file.Time);
                    row.SubItems.Add(file.Downloads);
                    row.SubItems.Add(file.ShareUrl?.AbsoluteUri ?? "双击或点下方获取");
                    row.Tag = file;
                    fileList.Items.Add(row);
                }
            }
            finally { fileList.EndUpdate(); }

            statusLabel.ForeColor = Theme.Muted;
            statusLabel.Text = $"「{CurrentFolder.Name}」共有 {folders.Count} 个文件夹、{files.Count} 个文件。双击文件夹进入，双击文件复制分享链接。";
        }
        catch (LanzouUploadException error)
        {
            if (IsDisposed) return;
            statusLabel.ForeColor = Theme.Error;
            statusLabel.Text = error.Message;
            if (error.Expired)
            {
                LanzouSession.Clear();
                RefreshCookieState();
            }
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or JsonException)
        {
            if (!IsDisposed) { statusLabel.ForeColor = Theme.Error; statusLabel.Text = "读取蓝奏云目录失败，请检查网络后重试。"; }
        }
        finally
        {
            loadingList = false;
        }
    }

    private async Task CopySelectedShareAsync(bool openInBrowser)
    {
        if (fileList.SelectedItems.Count == 0 || fileList.SelectedItems[0].Tag is not LanzouCloudItem item)
        {
            statusLabel.ForeColor = Theme.Muted;
            statusLabel.Text = "请先在列表中选中一个文件或文件夹。";
            return;
        }
        string? cookie = LanzouSession.Load();
        if (string.IsNullOrEmpty(cookie)) return;

        var row = fileList.SelectedItems[0];
        try
        {
            Uri shareUrl;
            string? pwd;
            if (item.ShareUrl is not null)
            {
                shareUrl = item.ShareUrl;
                pwd = item.Password;
            }
            else
            {
                statusLabel.ForeColor = Theme.Muted;
                statusLabel.Text = $"正在获取「{item.Name}」的分享链接…";
                (shareUrl, pwd) = await LanzouUploadApi.GetItemShareAsync(item, cookie);
                if (IsDisposed) return;
                var updated = item with { ShareUrl = shareUrl, Password = pwd };
                row.Tag = updated;
                row.SubItems[4].Text = string.IsNullOrEmpty(pwd) ? shareUrl.AbsoluteUri : $"{shareUrl.AbsoluteUri} (码:{pwd})";
            }

            if (openInBrowser)
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(shareUrl.AbsoluteUri) { UseShellExecute = true });
                statusLabel.ForeColor = EditorTheme.ActiveBg;
                statusLabel.Text = $"已在浏览器打开：{shareUrl.AbsoluteUri}";
                return;
            }

            string copyText = string.IsNullOrEmpty(pwd) ? shareUrl.AbsoluteUri : $"{shareUrl.AbsoluteUri} 提取码：{pwd}";
            Clipboard.SetText(copyText);
            statusLabel.ForeColor = EditorTheme.ActiveBg;
            statusLabel.Text = $"已复制分享链接：{copyText}";
        }
        catch (LanzouUploadException error)
        {
            if (!IsDisposed) { statusLabel.ForeColor = Theme.Error; statusLabel.Text = error.Message; }
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or JsonException or ExternalException)
        {
            if (!IsDisposed) { statusLabel.ForeColor = Theme.Error; statusLabel.Text = "获取或复制分享链接失败，请重试。"; }
        }
    }

    private async Task DeleteSelectedAsync()
    {
        if (uploading || loadingList) return;
        var selectedItems = fileList.SelectedItems.Cast<ListViewItem>()
            .Select(r => r.Tag as LanzouCloudItem)
            .OfType<LanzouCloudItem>()
            .ToArray();
        if (selectedItems.Length == 0)
        {
            statusLabel.ForeColor = Theme.Muted;
            statusLabel.Text = "请先选中要删除的文件或文件夹。";
            return;
        }

        string desc = selectedItems.Length == 1
            ? $"「{selectedItems[0].Name}」"
            : $"选中的 {selectedItems.Length} 个项目";
        if (MessageBox.Show(this, $"确定从蓝奏云永久删除{desc}吗？删除后无法恢复。", "删除蓝奏云文件",
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;

        string? cookie = LanzouSession.Load();
        if (string.IsNullOrEmpty(cookie)) return;

        int ok = 0, fail = 0;
        string? lastErr = null;
        foreach (var item in selectedItems)
        {
            statusLabel.ForeColor = Theme.Muted;
            statusLabel.Text = $"正在删除：{item.Name} …";
            try
            {
                await LanzouUploadApi.DeleteItemAsync(item, cookie);
                ok++;
            }
            catch (LanzouUploadException error)
            {
                fail++;
                lastErr = error.Message;
                if (error.Expired) { LanzouSession.Clear(); RefreshCookieState(); break; }
            }
            catch (Exception)
            {
                fail++;
                lastErr = $"删除「{item.Name}」失败，请检查网络。";
            }
        }
        if (IsDisposed) return;
        await LoadCurrentFolderAsync();
        statusLabel.ForeColor = fail > 0 ? Theme.Error : EditorTheme.ActiveBg;
        statusLabel.Text = fail == 0
            ? $"已成功删除 {ok} 项。"
            : $"已删除 {ok} 项，失败 {fail} 项。{lastErr}";
    }

    private void PickFiles()
    {
        using var dialog = new OpenFileDialog
        {
            Title = "选择要上传到蓝奏云的文件",
            Multiselect = true,
            Filter = "所有文件 (*.*)|*.*|压缩包 (*.zip;*.rar;*.7z)|*.zip;*.rar;*.7z"
        };
        if (dialog.ShowDialog(this) == DialogResult.OK)
            EnqueueFiles(dialog.FileNames);
    }

    internal void EnqueueFiles(IEnumerable<string> paths)
    {
        string? cookie = LanzouSession.Load();
        if (string.IsNullOrEmpty(cookie))
        {
            statusLabel.ForeColor = Theme.Error;
            statusLabel.Text = "请先点击「蓝奏云登录」粘贴 pc.woozooo.com Cookie。";
            OpenCookieDialog();
            if (LanzouSession.Load() is null) return;
        }

        int added = 0;
        foreach (string p in paths)
        {
            if (File.Exists(p))
            {
                queue.Enqueue(p);
                added++;
            }
        }
        if (added > 0 && !uploading)
            _ = ProcessQueueAsync();
    }

    private async Task ProcessQueueAsync()
    {
        uploading = true;
        uploadCts?.Dispose();
        uploadCts = new CancellationTokenSource();
        var token = uploadCts.Token;
        progressBar.Visible = true;
        bool uploadedAny = false;
        LanzouUploadResult? lastSuccess = null;
        try
        {
            while (queue.TryDequeue(out string? filePath) && !token.IsCancellationRequested)
            {
                string? cookie = LanzouSession.Load();
                if (string.IsNullOrEmpty(cookie))
                {
                    statusLabel.ForeColor = Theme.Error;
                    statusLabel.Text = "蓝奏云未登录，上传已暂停。";
                    queue.Clear();
                    break;
                }

                string folderId = CurrentFolder.Id;
                string pwd = passwordBox.Text.Trim();
                string name = Path.GetFileName(filePath);
                progressBar.Value = 0;
                statusLabel.ForeColor = Theme.Muted;
                statusLabel.Text = $"正在上传到「{CurrentFolder.Name}」：{name} …";

                var progress = new Progress<int>(p =>
                {
                    if (!IsDisposed)
                    {
                        progressBar.Value = Math.Clamp(p, 0, 100);
                        statusLabel.Text = $"正在上传到「{CurrentFolder.Name}」：{name}（{p}%）";
                    }
                });

                try
                {
                    var res = await LanzouUploadApi.UploadFileAsync(filePath, cookie, folderId, pwd, progress, token);
                    if (IsDisposed) return;
                    uploadedAny = true;
                    lastSuccess = res;

                    string copyText = string.IsNullOrEmpty(res.Password)
                        ? res.ShareUrl.AbsoluteUri
                        : $"{res.ShareUrl.AbsoluteUri} 提取码：{res.Password}";
                    try { Clipboard.SetText(copyText); } catch (ExternalException) { }
                    statusLabel.ForeColor = EditorTheme.ActiveBg;
                    statusLabel.Text = $"上传成功！分享链接已自动复制：{copyText}";
                }
                catch (LanzouUploadException error)
                {
                    if (IsDisposed) return;
                    statusLabel.ForeColor = Theme.Error;
                    statusLabel.Text = error.Message;
                    if (error.Expired)
                    {
                        LanzouSession.Clear();
                        RefreshCookieState();
                        queue.Clear();
                        break;
                    }
                }
                catch (Exception error) when (error is HttpRequestException or TaskCanceledException or IOException or JsonException)
                {
                    if (IsDisposed) return;
                    statusLabel.ForeColor = Theme.Error;
                    statusLabel.Text = $"上传「{name}」失败，请检查网络连接后重试。";
                }
            }
        }
        finally
        {
            uploading = false;
            if (!IsDisposed) progressBar.Visible = false;
        }

        if (!IsDisposed && uploadedAny)
        {
            await LoadCurrentFolderAsync();
            if (lastSuccess is not null)
            {
                string copyText = string.IsNullOrEmpty(lastSuccess.Password)
                    ? lastSuccess.ShareUrl.AbsoluteUri
                    : $"{lastSuccess.ShareUrl.AbsoluteUri} 提取码：{lastSuccess.Password}";
                statusLabel.ForeColor = EditorTheme.ActiveBg;
                statusLabel.Text = $"上传完成并已刷新列表！分享链接已复制：{copyText}";
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            uploadCts?.Cancel();
            uploadCts?.Dispose();
        }
        base.Dispose(disposing);
    }
}
