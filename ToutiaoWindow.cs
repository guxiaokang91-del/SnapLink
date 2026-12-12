using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace SnapLink;

internal sealed class ToutiaoWindow : Form
{
    private readonly WebView2 browser = new() { Dock = DockStyle.Fill, Margin = Padding.Empty };
    private readonly Label status = Theme.Label("正在打开头条号…", Theme.Muted);
    private readonly System.Windows.Forms.Timer loginTimer = new() { Interval = 3000 };
    private readonly Action<bool> loginChanged;
    private Task? initialization;
    private string? lastChecked;
    private DateTime retryAfter;
    private bool busy;

    public ToutiaoWindow(Action<bool> loginChanged)
    {
        this.loginChanged = loginChanged;
        Text = "头条号登录 · 截图与外链";
        Font = Theme.Body;
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterParent;
        Size = new Size(1040, 735);
        MinimumSize = new Size(700, 500);
        BackColor = Theme.Background;

        var layout = Theme.Grid();
        layout.Padding = new Padding(14, 10, 14, 8);
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 31));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var actions = Theme.Flow();
        actions.Controls.Add(Theme.Button("读取并保存登录", () => _ = ReadLoginAsync(force: true), primary: true));
        actions.Controls.Add(Theme.Button("导入 Cookie", () => _ = ImportAsync()));
        actions.Controls.Add(Theme.Button("清除登录", () => _ = ClearLoginAsync()));
        actions.Controls.Add(Theme.Button("返回截图", ReturnToCapture));
        layout.Controls.Add(actions, 0, 0);
        layout.Controls.Add(status, 0, 1);
        layout.Controls.Add(browser, 0, 2);
        Controls.Add(layout);

        loginTimer.Tick += (_, _) => _ = ReadLoginAsync(force: false);
        VisibleChanged += (_, _) => loginTimer.Enabled = Visible;
    }

    public async Task OpenAsync(Form owner)
    {
        if (!Visible) Show(owner);
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
        try { await EnsureBrowserAsync(); }
        catch (Exception error) when (IsBrowserError(error)) { status.Text = BrowserError(error); }
    }

    private async Task EnsureBrowserAsync()
    {
        try { await (initialization ??= InitializeBrowserAsync()); }
        catch
        {
            initialization = null;
            throw;
        }
    }

    private async Task InitializeBrowserAsync()
    {
        string profile = Path.Combine(KeySettings.DirectoryPath, "ToutiaoBrowser");
        var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: profile);
        await browser.EnsureCoreWebView2Async(environment);
        var core = browser.CoreWebView2;
        core.Settings.AreHostObjectsAllowed = false;
        core.Settings.IsWebMessageEnabled = false;
        core.Settings.IsPasswordAutosaveEnabled = false;
        core.Settings.IsGeneralAutofillEnabled = false;
        core.Settings.AreDevToolsEnabled = false;
        core.NavigationStarting += (_, e) => e.Cancel = !IsToutiaoPage(e.Uri);
        core.NavigationCompleted += (_, e) =>
        {
            if (e.IsSuccess) _ = ReadLoginAsync(force: false);
            else if (e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
                status.Text = $"头条页面加载失败（{e.WebErrorStatus}）。请重新打开登录窗口。";
        };
        core.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            if (IsToutiaoPage(e.Uri)) core.Navigate(e.Uri);
        };
        status.Text = "在下方登录头条号。登录后软件会自动读取并加密保存 Cookie。";
        core.Navigate(ToutiaoApi.Home);
    }

    private static bool IsToutiaoPage(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && ImageLinks.IsDomain(uri, "toutiao.com");

    private async Task ReadLoginAsync(bool force)
    {
        if (busy || IsDisposed || (!force && browser.CoreWebView2 is null)) return;
        busy = true;
        try
        {
            await EnsureBrowserAsync();
            var manager = browser.CoreWebView2.CookieManager;
            string uploadCookie = await ReadCookieHeaderAsync(manager, ToutiaoApi.UploadEndpoint);
            if (uploadCookie.Length == 0 ||
                (!force && uploadCookie == lastChecked && DateTime.UtcNow < retryAfter)) return;
            if (force) status.Text = "正在验证头条登录…";
            string accountCookie = await ReadCookieHeaderAsync(manager, ToutiaoApi.AccountEndpoint);
            bool loggedIn = accountCookie.Length > 0 && await ToutiaoApi.IsLoggedInAsync(accountCookie);
            if (IsDisposed) return;
            lastChecked = uploadCookie;
            retryAfter = loggedIn ? DateTime.UtcNow.AddMinutes(2) : DateTime.UtcNow.AddSeconds(12);
            if (loggedIn) SaveLogin(uploadCookie);
            else if (force) status.Text = "还没检测到有效登录。请完成网页上的登录或验证后重试。";
        }
        catch (Exception error) when (IsOperationalError(error))
        {
            if (!IsDisposed && force) status.Text = "暂时无法读取或保存登录。请检查网络后重试。";
        }
        finally { busy = false; }
    }

    private static async Task<string> ReadCookieHeaderAsync(CoreWebView2CookieManager manager, string endpoint)
    {
        var cookies = await manager.GetCookiesAsync(endpoint);
        return string.Join("; ", cookies.OrderByDescending(cookie => cookie.Path.Length)
            .Select(cookie => $"{cookie.Name}={cookie.Value}"));
    }

    private async Task ImportAsync()
    {
        if (busy) { status.Text = "正在验证登录，请稍候。"; return; }
        busy = true;
        try
        {
            using var dialog = new CookieDialog();
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            string cookie = string.Join("; ", dialog.Cookies.Select(pair => $"{pair.Name}={pair.Value}"));
            dialog.Cookies.Clear();
            status.Text = "正在验证导入的 Cookie…";
            if (await ToutiaoApi.IsLoggedInAsync(cookie)) SaveLogin(cookie);
            else status.Text = "导入的 Cookie 未通过登录验证。请在下方重新登录。";
        }
        catch (Exception error) when (IsOperationalError(error))
        { status.Text = "读取账号或保存 Cookie 失败。请检查网络或重新登录。"; }
        finally { busy = false; }
    }

    private void SaveLogin(string cookie)
    {
        if (cookie != ToutiaoSession.Load()) ToutiaoSession.Save(cookie);
        loginChanged(true);
        status.Text = "头条登录已加密保存。返回截图即可直接上传。";
    }

    private async Task ClearLoginAsync()
    {
        if (busy) { status.Text = "正在验证登录，请稍候。"; return; }
        if (MessageBox.Show(this, "清除软件保存的头条 Cookie 和内置浏览器登录数据？", Text,
                MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
        busy = true;
        try
        {
            ToutiaoSession.Clear();
            loginChanged(false);
            lastChecked = null;
            if (browser.CoreWebView2 is { } core)
            {
                await core.Profile.ClearBrowsingDataAsync(
                    CoreWebView2BrowsingDataKinds.Cookies | CoreWebView2BrowsingDataKinds.AllDomStorage);
                core.Navigate(ToutiaoApi.Home);
            }
            status.Text = "本软件保存的头条登录已清除。";
        }
        catch (Exception error) when (IsOperationalError(error)) { status.Text = "未能清除全部本地登录数据，请重试。"; }
        finally { busy = false; }
    }

    private static bool IsBrowserError(Exception error) =>
        error is COMException or InvalidOperationException or WebView2RuntimeNotFoundException;

    private static bool IsOperationalError(Exception error) => IsBrowserError(error) ||
        error is HttpRequestException or OperationCanceledException or JsonException or IOException
            or UnauthorizedAccessException or CryptographicException or FormatException;

    private static string BrowserError(Exception error) => error is WebView2RuntimeNotFoundException
        ? "缺少 Microsoft Edge WebView2 Runtime。安装后重新打开本软件。"
        : "内置浏览器暂时无法完成操作。请重试。";

    private void ReturnToCapture()
    {
        _ = ReadLoginAsync(force: false);
        Hide();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            ReturnToCapture();
            return;
        }
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            loginTimer.Stop();
            loginTimer.Dispose();
        }
        base.Dispose(disposing);
    }
}
