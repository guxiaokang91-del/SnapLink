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
        string? ylogin = null;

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
                    phpdiskInfo = value;
                else if (string.Equals(name, "ylogin", StringComparison.Ordinal))
                    ylogin = value;
            }
        }

        if (string.IsNullOrEmpty(phpdiskInfo)) return false;
        normalized = string.IsNullOrEmpty(ylogin)
            ? $"phpdisk_info={phpdiskInfo}"
            : $"ylogin={ylogin}; phpdisk_info={phpdiskInfo}";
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
        if (zt != 1)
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
        using var request = CreateRequest(HttpMethod.Post, DoUploadEndpoint, cookie);
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["task"] = "22",
            ["file_id"] = fileId
        });
        using var response = await Http.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        var root = doc.RootElement;
        if (ReadInt(root, "zt") != 1 || !root.TryGetProperty("info", out var info) || info.ValueKind != JsonValueKind.Object)
            throw new LanzouUploadException("无法获取蓝奏云文件分享链接。");
        string domain = ReadString(info, "is_newd");
        string code = ReadString(info, "f_id");
        if (string.IsNullOrWhiteSpace(domain) || string.IsNullOrWhiteSpace(code))
            throw new LanzouUploadException("蓝奏云未返回完整分享地址。");
        return (domain, code);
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

        layout.Controls.Add(Theme.Label("粘贴已登录 pc.woozooo.com 的 Cookie，程序会自动只提取 ylogin 和 phpdisk_info。"), 0, 0);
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
    private readonly ComboBox folderBox = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 170 };
    private readonly TextBox passwordBox = new() { Width = 92, MaxLength = 12, PlaceholderText = "可留空" };
    private readonly ModernToolButton pickFileBtn;
    private readonly ProgressBar progressBar = new() { Dock = DockStyle.Fill, Minimum = 0, Maximum = 100, Visible = false };
    private readonly Label statusLabel = Theme.Label("拖入 RAR / ZIP / 7Z / EXE / 文档 / 图片等文件到这里，即可直接上传到蓝奏云并复制分享链接。", Theme.Muted);
    private readonly ListView resultList = new()
    {
        Dock = DockStyle.Fill,
        View = View.Details,
        FullRowSelect = true,
        GridLines = true,
        BackColor = Color.White
    };
    private readonly Queue<string> queue = new();
    private CancellationTokenSource? uploadCts;
    private bool uploading;

    internal LanzouUploadDialog()
    {
        Text = "蓝奏云文件直传 · 截图与外链";
        Font = Theme.Body;
        BackColor = Theme.Background;
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(760, 520);
        MinimumSize = new Size(640, 420);
        ShowInTaskbar = true;

        var root = Theme.Grid();
        root.Padding = new Padding(14);
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 54));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 88));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 14));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));

        // 顶部配置卡片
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
        cookieBtn = new ModernToolButton("蓝奏云登录", EditorIcon.User, OpenCookieDialog, compact: true) { Margin = new Padding(0, 3, 10, 0) };
        topFlow.Controls.Add(cookieBtn);
        topFlow.Controls.Add(new Label { Text = "上传目录", AutoSize = true, ForeColor = Theme.Muted, Margin = new Padding(0, 8, 6, 0), BackColor = Color.Transparent });
        folderBox.Margin = new Padding(0, 4, 10, 0);
        folderBox.Items.Add(new LanzouFolder("-1", "根目录"));
        folderBox.SelectedIndex = 0;
        topFlow.Controls.Add(folderBox);
        topFlow.Controls.Add(new Label { Text = "提取码", AutoSize = true, ForeColor = Theme.Muted, Margin = new Padding(0, 8, 6, 0), BackColor = Color.Transparent });
        passwordBox.Margin = new Padding(0, 4, 10, 0);
        topFlow.Controls.Add(passwordBox);
        pickFileBtn = new ModernToolButton("选择文件上传", EditorIcon.Upload, PickFiles, primary: true, compact: true) { Margin = new Padding(0, 3, 0, 0) };
        topFlow.Controls.Add(pickFileBtn);
        topCard.Controls.Add(topFlow);
        root.Controls.Add(topCard, 0, 0);

        // 拖拽区卡片
        var dropCard = new RoundedCardPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(12),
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
            Font = new Font("Microsoft YaHei UI", 10.5f, FontStyle.Bold),
            Text = "将 RAR / ZIP / 7Z / EXE / PDF / 图片等文件拖到此处上传（单文件最大 100 MB）\n上传完成后自动复制分享链接到剪贴板",
            BackColor = Color.Transparent,
            Cursor = Cursors.Hand
        };
        dropLabel.Click += (_, _) => PickFiles();
        dropCard.Controls.Add(dropLabel);
        root.Controls.Add(dropCard, 0, 1);

        root.Controls.Add(statusLabel, 0, 2);
        root.Controls.Add(progressBar, 0, 3);

        resultList.Columns.Add("文件名", 210);
        resultList.Columns.Add("蓝奏云分享链接", 310);
        resultList.Columns.Add("提取码", 80);
        resultList.Columns.Add("状态", 100);
        resultList.DoubleClick += (_, _) => CopySelectedLink();
        root.Controls.Add(resultList, 0, 4);

        var bottomBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, WrapContents = false, Padding = new Padding(0, 6, 0, 0), Margin = Padding.Empty
        };
        bottomBar.Controls.Add(new ModernToolButton("复制选中链接", EditorIcon.Check, CopySelectedLink, primary: true, compact: true));
        bottomBar.Controls.Add(new ModernToolButton("打开分享页", EditorIcon.Globe, OpenSelectedLink, compact: true));
        bottomBar.Controls.Add(new ModernToolButton("刷新目录", EditorIcon.Redo, () => _ = RefreshFoldersAsync(), compact: true));
        bottomBar.Controls.Add(new ModernToolButton("关闭", EditorIcon.Close, Close, compact: true));
        root.Controls.Add(bottomBar, 0, 5);
        Controls.Add(root);

        EnableDrop(this);
        RefreshCookieState();
        Shown += (_, _) => _ = RefreshFoldersAsync();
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

    private void OpenCookieDialog()
    {
        using var dialog = new LanzouCookieDialog();
        var result = dialog.ShowDialog(this);
        RefreshCookieState();
        if (result == DialogResult.OK && dialog.LoadedFolders is { Count: > 0 } folders)
        {
            BindFolders(folders);
            statusLabel.ForeColor = Theme.Muted;
            statusLabel.Text = "蓝奏云登录已保存，现在可以拖入文件上传。";
        }
    }

    private async Task RefreshFoldersAsync()
    {
        string? cookie = LanzouSession.Load();
        if (string.IsNullOrEmpty(cookie)) return;
        try
        {
            var folders = await LanzouUploadApi.VerifyAndListFoldersAsync(cookie);
            if (!IsDisposed) BindFolders(folders);
        }
        catch { }
    }

    private void BindFolders(List<LanzouFolder> folders)
    {
        string? prevId = (folderBox.SelectedItem as LanzouFolder)?.Id;
        folderBox.Items.Clear();
        foreach (var f in folders) folderBox.Items.Add(f);
        int idx = folders.FindIndex(f => f.Id == prevId);
        folderBox.SelectedIndex = idx >= 0 ? idx : 0;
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

                string folderId = (folderBox.SelectedItem as LanzouFolder)?.Id ?? "-1";
                string pwd = passwordBox.Text.Trim();
                string name = Path.GetFileName(filePath);
                progressBar.Value = 0;
                statusLabel.ForeColor = Theme.Muted;
                statusLabel.Text = $"正在上传到蓝奏云：{name} …";

                var progress = new Progress<int>(p =>
                {
                    if (!IsDisposed)
                    {
                        progressBar.Value = Math.Clamp(p, 0, 100);
                        statusLabel.Text = $"正在上传到蓝奏云：{name}（{p}%）";
                    }
                });

                try
                {
                    var res = await LanzouUploadApi.UploadFileAsync(filePath, cookie, folderId, pwd, progress, token);
                    if (IsDisposed) return;

                    var row = new ListViewItem(res.FileName);
                    row.SubItems.Add(res.ShareUrl.AbsoluteUri);
                    row.SubItems.Add(res.Password ?? "无");
                    row.SubItems.Add("成功");
                    row.Tag = res;
                    resultList.Items.Insert(0, row);
                    row.Selected = true;

                    string copyText = FormatShareText(res);
                    try
                    {
                        Clipboard.SetText(copyText);
                        statusLabel.ForeColor = EditorTheme.ActiveBg;
                        statusLabel.Text = $"上传成功！分享链接已自动复制：{copyText}";
                    }
                    catch (ExternalException)
                    {
                        statusLabel.ForeColor = EditorTheme.ActiveBg;
                        statusLabel.Text = $"上传成功：{res.ShareUrl.AbsoluteUri}";
                    }
                }
                catch (LanzouUploadException error)
                {
                    if (IsDisposed) return;
                    var row = new ListViewItem(name);
                    row.SubItems.Add("");
                    row.SubItems.Add("");
                    row.SubItems.Add("失败");
                    resultList.Items.Insert(0, row);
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
    }

    private static string FormatShareText(LanzouUploadResult res) =>
        string.IsNullOrEmpty(res.Password)
            ? res.ShareUrl.AbsoluteUri
            : $"{res.ShareUrl.AbsoluteUri} 提取码：{res.Password}";

    private void CopySelectedLink()
    {
        if (resultList.SelectedItems.Count == 0 || resultList.SelectedItems[0].Tag is not LanzouUploadResult res) return;
        string text = FormatShareText(res);
        try
        {
            Clipboard.SetText(text);
            statusLabel.ForeColor = EditorTheme.ActiveBg;
            statusLabel.Text = $"已复制：{text}";
        }
        catch (ExternalException)
        {
            statusLabel.ForeColor = Theme.Error;
            statusLabel.Text = "剪贴板正被占用，请重试。";
        }
    }

    private void OpenSelectedLink()
    {
        if (resultList.SelectedItems.Count == 0 || resultList.SelectedItems[0].Tag is not LanzouUploadResult res) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(res.ShareUrl.AbsoluteUri) { UseShellExecute = true });
        }
        catch { }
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
