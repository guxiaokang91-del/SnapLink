using System.Drawing.Imaging;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace SnapLink;

internal sealed class WebPageCaptureDialog : Form
{
    private const int MaxSliceHeight = 12000;
    private const int MaxTotalHeight = 28000;
    private readonly WebView2 browser = new() { Dock = DockStyle.Fill, Margin = Padding.Empty };
    private readonly TextBox urlBox;
    private readonly ComboBox widthCombo;
    private readonly ModernToolButton goButton;
    private readonly ModernToolButton captureButton;
    private readonly Label status = Theme.Label("输入网址并打开网页，加载完成后点击「截取整页」。", Theme.Muted);
    private bool initialized;
    private bool capturing;

    internal Bitmap? ResultBitmap { get; private set; }
    internal string PageTitle { get; private set; } = "网页全图";

    internal WebPageCaptureDialog()
    {
        Text = "网页全页面截图 · 截图与外链";
        Font = Theme.Body;
        BackColor = Theme.Background;
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(1060, 740);
        MinimumSize = new Size(760, 520);
        ShowInTaskbar = true;

        var root = Theme.Grid();
        root.Padding = new Padding(12, 10, 12, 8);
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var bar = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 5,
            Margin = Padding.Empty,
            Padding = Padding.Empty
        };
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        urlBox = new TextBox
        {
            Dock = DockStyle.Fill,
            Font = new Font("Microsoft YaHei UI", 10f),
            Margin = new Padding(0, 6, 8, 0),
            PlaceholderText = "输入要截整页的网址，例如 https://www.baidu.com",
            AccessibleName = "网页地址"
        };
        try
        {
            if (Clipboard.ContainsText())
            {
                string clip = Clipboard.GetText().Trim();
                if (clip.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    clip.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    urlBox.Text = clip;
            }
        }
        catch { }

        urlBox.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                NavigateToInput();
            }
        };

        widthCombo = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Width = 122,
            Margin = new Padding(0, 6, 8, 0),
            AccessibleName = "页面宽度"
        };
        widthCombo.Items.AddRange(["跟随窗口", "桌面 1280px", "宽屏 1440px", "手机 430px"]);
        widthCombo.SelectedIndex = 0;

        goButton = new ModernToolButton("打开网页", EditorIcon.Pointer, NavigateToInput) { Margin = new Padding(0, 3, 6, 0) };
        captureButton = new ModernToolButton("截取整页", EditorIcon.Crop, () => _ = CaptureFullPageAsync(), primary: true)
        {
            Margin = new Padding(0, 3, 6, 0),
            Enabled = false
        };
        var cancelBtn = new ModernToolButton("取消", EditorIcon.Cancel, Close)
        {
            Margin = new Padding(0, 3, 0, 0)
        };

        bar.Controls.Add(urlBox, 0, 0);
        bar.Controls.Add(widthCombo, 1, 0);
        bar.Controls.Add(goButton, 2, 0);
        bar.Controls.Add(captureButton, 3, 0);
        bar.Controls.Add(cancelBtn, 4, 0);

        root.Controls.Add(bar, 0, 0);
        root.Controls.Add(status, 0, 1);
        root.Controls.Add(browser, 0, 2);
        Controls.Add(root);
    }

    protected override async void OnShown(EventArgs e)
    {
        base.OnShown(e);
        await InitBrowserAsync();
        if (initialized && !string.IsNullOrWhiteSpace(urlBox.Text))
            NavigateToInput();
    }

    private async Task InitBrowserAsync()
    {
        try
        {
            status.Text = "正在初始化内置浏览器…";
            string profile = Path.Combine(KeySettings.DirectoryPath, "WebCaptureBrowser");
            var env = await CoreWebView2Environment.CreateAsync(userDataFolder: profile);
            await browser.EnsureCoreWebView2Async(env);
            if (IsDisposed) return;

            var core = browser.CoreWebView2;
            core.Settings.AreHostObjectsAllowed = false;
            core.Settings.IsWebMessageEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.NavigationStarting += (_, args) =>
            {
                status.Text = $"正在加载 {args.Uri} …";
                captureButton.Enabled = false;
            };
            core.NavigationCompleted += (_, args) =>
            {
                if (IsDisposed) return;
                urlBox.Text = core.Source;
                if (args.IsSuccess)
                {
                    status.Text = "页面加载完成。可先登录或关闭弹窗，再点击「截取整页」。";
                    captureButton.Enabled = true;
                }
                else if (args.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
                {
                    status.Text = $"页面加载失败（{args.WebErrorStatus}），请检查网址或网络。";
                    captureButton.Enabled = !string.IsNullOrEmpty(core.Source) && core.Source != "about:blank";
                }
            };
            core.NewWindowRequested += (_, args) =>
            {
                args.Handled = true;
                if (!string.IsNullOrWhiteSpace(args.Uri)) core.Navigate(args.Uri);
            };
            initialized = true;
            status.Text = "输入网址并按 Enter 或点击「打开网页」，加载完成后点「截取整页」。";
            urlBox.Focus();
        }
        catch (Exception ex)
        {
            status.Text = $"无法启动 WebView2 浏览器（{ex.Message}）。请确认已安装 Microsoft Edge WebView2 Runtime。";
        }
    }

    private void NavigateToInput()
    {
        if (!initialized || capturing) return;
        string raw = urlBox.Text.Trim();
        if (string.IsNullOrEmpty(raw)) return;
        if (!raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            raw = "https://" + raw;
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri))
        {
            status.Text = "请输入有效的网址。";
            return;
        }
        browser.CoreWebView2.Navigate(uri.AbsoluteUri);
    }

    private async Task CaptureFullPageAsync()
    {
        if (!initialized || capturing) return;
        capturing = true;
        captureButton.Enabled = false;
        goButton.Enabled = false;
        var core = browser.CoreWebView2;
        bool metricsOverridden = false;
        try
        {
            status.Text = "正在测量完整页面尺寸并渲染整页截图…";
            int? fixedWidth = widthCombo.SelectedIndex switch
            {
                1 => 1280,
                2 => 1440,
                3 => 430,
                _ => null
            };
            if (fixedWidth is { } w)
            {
                string overrideJson = JsonSerializer.Serialize(new
                {
                    width = w,
                    height = 900,
                    deviceScaleFactor = 1,
                    mobile = w <= 500
                });
                await core.CallDevToolsProtocolMethodAsync("Emulation.setDeviceMetricsOverride", overrideJson);
                metricsOverridden = true;
                await Task.Delay(350);
            }

            string metricsRaw = await core.CallDevToolsProtocolMethodAsync("Page.getLayoutMetrics", "{}");
            using var metricsDoc = JsonDocument.Parse(metricsRaw);
            var root = metricsDoc.RootElement;
            var contentSize = root.TryGetProperty("cssContentSize", out var css) ? css : root.GetProperty("contentSize");
            double contentW = Math.Max(320, Math.Ceiling(contentSize.GetProperty("width").GetDouble()));
            double contentH = Math.Min(MaxTotalHeight, Math.Max(200, Math.Ceiling(contentSize.GetProperty("height").GetDouble())));

            if (fixedWidth is { } fw) contentW = fw;

            var slices = new List<Bitmap>();
            try
            {
                int totalHeight = (int)contentH;
                int offsetY = 0;
                int sliceIdx = 0;
                while (offsetY < totalHeight)
                {
                    int sliceH = Math.Min(MaxSliceHeight, totalHeight - offsetY);
                    sliceIdx++;
                    if (totalHeight > MaxSliceHeight)
                        status.Text = $"正在截取超长网页第 {sliceIdx} 段（{offsetY}/{totalHeight}px）…";

                    string paramJson = JsonSerializer.Serialize(new
                    {
                        format = "png",
                        fromSurface = true,
                        captureBeyondViewport = true,
                        clip = new { x = 0, y = offsetY, width = contentW, height = sliceH, scale = 1 }
                    });
                    string shotRaw = await core.CallDevToolsProtocolMethodAsync("Page.captureScreenshot", paramJson);
                    using var shotDoc = JsonDocument.Parse(shotRaw);
                    string b64 = shotDoc.RootElement.GetProperty("data").GetString() ?? "";
                    byte[] bytes = Convert.FromBase64String(b64);
                    using var ms = new MemoryStream(bytes);
                    using var tmp = Image.FromStream(ms);
                    slices.Add(new Bitmap(tmp));
                    offsetY += sliceH;
                }

                Bitmap combined;
                if (slices.Count == 1)
                {
                    combined = slices[0];
                    slices.Clear();
                }
                else
                {
                    int finalW = slices[0].Width;
                    int finalH = slices.Sum(s => s.Height);
                    combined = new Bitmap(finalW, finalH, PixelFormat.Format32bppRgb);
                    using var g = Graphics.FromImage(combined);
                    int y = 0;
                    foreach (var s in slices)
                    {
                        g.DrawImageUnscaled(s, 0, y);
                        y += s.Height;
                    }
                }

                ResultBitmap = combined;
                string rawTitle = string.IsNullOrWhiteSpace(core.DocumentTitle) ? "网页全图" : core.DocumentTitle.Trim();
                foreach (char bad in Path.GetInvalidFileNameChars()) rawTitle = rawTitle.Replace(bad, '_');
                if (rawTitle.Length > 28) rawTitle = rawTitle[..28];
                PageTitle = rawTitle;

                Close();
            }
            finally
            {
                foreach (var s in slices) s.Dispose();
            }
        }
        catch (Exception ex)
        {
            status.Text = $"网页整页截图失败：{ex.Message}";
        }
        finally
        {
            if (metricsOverridden && !IsDisposed)
            {
                try { await core.CallDevToolsProtocolMethodAsync("Emulation.clearDeviceMetricsOverride", "{}"); }
                catch { }
            }
            capturing = false;
            if (!IsDisposed)
            {
                captureButton.Enabled = true;
                goButton.Enabled = true;
            }
        }
    }
}
