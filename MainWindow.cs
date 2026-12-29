using System.ComponentModel;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Security;
using System.Text.Json;

namespace SnapLink;

internal sealed partial class MainWindow : Form
{
    private readonly Label status = Theme.Label("拖入本地或网页图片（支持 PNG/JPG/GIF/WebP/AVIF），登录后自动上传", Theme.Muted);
    private readonly FlowLayoutPanel captureList = new()
    {
        Dock = DockStyle.Fill, AutoScroll = true, WrapContents = true,
        BorderStyle = BorderStyle.FixedSingle, Padding = new Padding(9), BackColor = Color.White,
        AccessibleName = "截图列表"
    };
    private readonly List<CaptureEntry> captures = new();
    private readonly Queue<CaptureEntry> uploadQueue = new();
    private readonly ContextMenuStrip thumbnailMenu;
    private readonly ContextMenuStrip trayMenu;
    private readonly NotifyIcon trayIcon;
    private readonly ToolTip hints = new();
    private readonly CaptureToast toast = new();
    private readonly CaptureHistory history;
    private readonly ModernToolButton fullButton;
    private readonly ModernToolButton regionButton;
    private readonly ModernToolButton longButton;
    private readonly ModernToolButton webButton;
    private readonly ModernToolButton batchButton;
    private readonly ModernToolButton deleteButton;
    private readonly ModernToolButton confirmBatchButton;
    private readonly ModernToolButton selectAllBatchButton;
    private readonly ModernToolButton cancelBatchButton;
    private readonly FlowLayoutPanel batchSelectionBar;
    private readonly TextAdBar textAdBar;
    private readonly ImageAdBanner imageAdBanner;
    private readonly System.Windows.Forms.Timer adRefreshTimer = new()
    {
        Interval = (int)TimeSpan.FromMinutes(30).TotalMilliseconds
    };
    private readonly ModernToolButton loginButton;
    private readonly ModernToolButton baijiahaoLoginButton;
    private readonly Dictionary<CaptureEntry, ImageEditorWindow> openEditors = new();
    private HotkeyRegistration? hotkeys;
    private SettingsDialog? settingsDialog;
    private KeySettings keys = KeySettings.Load();
    private ToutiaoWindow? toutiao;
    private LanzouUploadDialog? lanzouUploadDialog;
    private CancellationTokenSource? uploading;
    private CancellationTokenSource? sharingImage;
    private CancellationTokenSource? adLoading;
    private CaptureEntry? selected;
    private bool batchSelecting;
    private bool batchDeleting;
    private bool capturing;
    private bool hiddenInTray;
    private bool exiting;

    [Flags]
    private enum UploadTargets { None = 0, Toutiao = 1, Baijiahao = 2 }

    private sealed class CaptureEntry(Guid id, CaptureRecord record, ThumbnailTile tile)
    {
        private TaskCompletionSource? uploadFinished;
        public Guid Id { get; } = id;
        public CaptureRecord Record { get; set; } = record;
        public string Filename => Record.Filename;
        public ThumbnailTile Tile { get; } = tile;
        public bool Verified { get; set; }
        public bool BaijiahaoVerified { get; set; }
        public bool BatchChecked { get; set; }
        public UploadTargets RequestedTargets { get; private set; }
        public UploadStage Stage { get; private set; }
        public bool IsBusy => Stage is UploadStage.Queued or UploadStage.Sending;
        public bool HasToutiao => Record.CdnCandidates.Length > 0 || Record.Direct is not null;
        public bool HasBaijiahao => Record.BaijiahaoDirect is not null;
        public bool HasAnyUpload => HasToutiao || HasBaijiahao;
        public bool CanReplaceInPlace => !IsBusy && !HasAnyUpload;
        public bool CanUploadToutiao => !IsBusy && !HasToutiao;
        public bool CanUploadBaijiahao => !IsBusy && !HasBaijiahao;
        public bool CanUploadAny(UploadTargets targets) =>
            !IsBusy && (((targets & UploadTargets.Toutiao) != 0 && !HasToutiao) ||
                        ((targets & UploadTargets.Baijiahao) != 0 && !HasBaijiahao));
        public Task UploadFinished => uploadFinished?.Task ?? Task.CompletedTask;

        public void EnqueueUpload(UploadTargets targets)
        {
            RequestedTargets = targets;
            uploadFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Mark(UploadStage.Queued);
        }

        public void AddUploadTargets(UploadTargets targets) => RequestedTargets |= targets;

        public void FinishUpload()
        {
            RequestedTargets = UploadTargets.None;
            uploadFinished?.TrySetResult();
            uploadFinished = null;
        }

        public void Mark(UploadStage stage, int progress = 0)
        {
            Stage = stage;
            Tile.SetUploadStage(stage, progress);
        }
    }

    public MainWindow(CaptureHistory history, bool startInTray = false)
    {
        this.history = history;
        this.startInTray = startInTray;
        Text = "截图与外链";
        Font = Theme.Body;
        BackColor = Theme.Background;
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(1260, 650);
        MinimumSize = new Size(1100, 460);

        var layout = Theme.Grid();
        layout.Padding = new Padding(16, 12, 16, 14);
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 58));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 59));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var toolbarCard = new RoundedCardPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(10, 8, 10, 8),
            Margin = new Padding(0, 0, 0, 6),
            CardColor = EditorTheme.Surface,
            BorderColor = EditorTheme.Border
        };
        var actions = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            WrapContents = false,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
            BackColor = Color.Transparent
        };
        fullButton = MainToolbarButton("全屏截图", EditorIcon.Monitor, () => _ = CaptureAsync(CaptureMode.Full), primary: true);
        regionButton = MainToolbarButton("区域截图", EditorIcon.Region, () => _ = CaptureAsync(CaptureMode.Region), primary: true);
        longButton = MainToolbarButton("长截图", EditorIcon.Scroll, () => _ = CaptureLongAsync(), primary: true);
        webButton = MainToolbarButton("网页长图", EditorIcon.Globe, CaptureWebPage, primary: true);
        batchButton = MainToolbarButton("批量上传", EditorIcon.Upload, HandleBatchToolbarClick);
        var lanzouButton = MainToolbarButton("蓝奏传文件", EditorIcon.Upload, () => OpenLanzouUpload());
        var qrButton = MainToolbarButton("生成二维码", EditorIcon.QrCode, GenerateQrCode);
        var settingsButton = MainToolbarButton("设置", EditorIcon.Settings, OpenSettings);
        var helpButton = MainToolbarButton("帮助", EditorIcon.Help, OpenHelp);
        loginButton = MainToolbarButton("头条登录", EditorIcon.User, () => _ = OpenToutiaoAsync(), compact: true);
        baijiahaoLoginButton = MainToolbarButton("百家号登录", EditorIcon.User, OpenBaijiahaoCookieDialog, compact: true);
        loginButton.Margin = new Padding(0, 3, 6, 0);
        baijiahaoLoginButton.Margin = new Padding(0, 3, 0, 0);

        actions.Controls.AddRange([
            fullButton, regionButton, longButton, webButton,
            CreateToolbarDivider(),
            batchButton, lanzouButton, qrButton, settingsButton, helpButton,
            CreateToolbarDivider(),
            loginButton, baijiahaoLoginButton
        ]);
        toolbarCard.Controls.Add(actions);
        layout.Controls.Add(toolbarCard, 0, 0);

        textAdBar = new TextAdBar(HandleAdClick);
        layout.Controls.Add(textAdBar, 0, 1);

        var listHeader = Theme.Grid(2);
        listHeader.Margin = new Padding(0, 0, 0, 4);
        listHeader.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        listHeader.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        listHeader.RowStyles.Add(new RowStyle(SizeType.Absolute, 33));
        listHeader.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        listHeader.Controls.Add(Theme.Label("截图列表", font: Theme.Heading), 0, 0);

        deleteButton = MainToolbarButton("批量删除", EditorIcon.Trash, HandleDeleteToolbarClick, compact: true);
        batchSelectionBar = new FlowLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false, Margin = Padding.Empty, Visible = false
        };
        confirmBatchButton = MainToolbarButton("上传已选 (0)", EditorIcon.Check, () =>
        {
            if (batchDeleting) ConfirmBatchDelete();
            else ConfirmBatchUpload();
        }, primary: true, compact: true);
        selectAllBatchButton = MainToolbarButton("全选可传", EditorIcon.SelectAll, ToggleSelectAllBatch, compact: true);
        cancelBatchButton = MainToolbarButton("取消选择", EditorIcon.Cancel, () => ExitBatchSelectionMode(resetStatus: true), compact: true);
        batchSelectionBar.Controls.AddRange([confirmBatchButton, selectAllBatchButton, cancelBatchButton]);
        var listActions = new FlowLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false, Margin = Padding.Empty, Anchor = AnchorStyles.Top | AnchorStyles.Right
        };
        listActions.Controls.Add(deleteButton);
        listActions.Controls.Add(batchSelectionBar);
        listHeader.Controls.Add(listActions, 1, 0);

        listHeader.Controls.Add(status, 0, 1);
        listHeader.SetColumnSpan(status, 2);
        layout.Controls.Add(listHeader, 0, 2);
        captureList.Margin = Padding.Empty;
        thumbnailMenu = CreateThumbnailMenu();
        layout.Controls.Add(captureList, 0, 3);

        imageAdBanner = new ImageAdBanner(HandleAdClick);
        layout.Controls.Add(imageAdBanner, 0, 4);

        Controls.Add(layout);
        EnableFileDrop(this);
        SetLoginLabel(ToutiaoSession.Load() is not null);
        SetBaijiahaoLoginLabel(BaijiahaoSession.Load() is not null);
        UpdateShortcutLabels();
        RestoreCaptures();
        UpdateActions();

        trayMenu = new ContextMenuStrip();
        trayMenu.Items.Add("打开主窗口", null, (_, _) => RestoreFromTray());
        trayMenu.Items.Add(new ToolStripSeparator());
        trayMenu.Items.Add("退出", null, (_, _) => ExitApplication());
        trayIcon = new NotifyIcon
        {
            Icon = Icon ?? SystemIcons.Application,
            Text = Text,
            ContextMenuStrip = trayMenu,
            Visible = true
        };
        trayIcon.MouseDoubleClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) RestoreFromTray();
        };
    }

    private static ModernToolButton MainToolbarButton(string text, EditorIcon icon, Action action, bool primary = false, bool compact = false) =>
        new(text, icon, action, primary, compact);

    private static Panel CreateToolbarDivider() => new()
    {
        Width = 1,
        Height = 22,
        BackColor = Color.FromArgb(218, 228, 236),
        Margin = new Padding(4, 6, 10, 0)
    };

    private void OpenHelp()
    {
        using var dialog = new HelpWindow(keys);
        if (dialog.ShowDialog(this) == DialogResult.Retry) _ = CheckForUpdatesAsync(manual: true);
    }

    private ContextMenuStrip CreateThumbnailMenu()
    {
        var menu = new ContextMenuStrip();
        CaptureEntry? target = null;
        menu.Items.Add("打开预览 / 编辑…", null, (_, _) =>
        {
            if (target is { } entry) OpenEditor(entry);
        });
        menu.Items.Add("复制图片", null, (_, _) =>
        {
            if (target is { } entry) CopyImage(entry);
        });
        menu.Items.Add("保存 PNG…", null, (_, _) =>
        {
            if (target is { } entry) SaveImage(entry);
        });
        menu.Items.Add("识别二维码", null, (_, _) =>
        {
            if (target is { } entry) RecognizeImage(entry, RecognitionKind.QrCode);
        });
        menu.Items.Add("图片识字", null, (_, _) =>
        {
            if (target is { } entry) RecognizeImage(entry, RecognitionKind.Text);
        });
        var uploadBoth = menu.Items.Add("同时上传（头条 + 百家号）", null, (_, _) =>
        {
            if (target is { } entry) QueueUploads([entry], UploadTargets.Toutiao | UploadTargets.Baijiahao, offerLogin: true);
        });
        var uploadToutiao = menu.Items.Add("上传到头条", null, (_, _) =>
        {
            if (target is { } entry) QueueUploads([entry], UploadTargets.Toutiao, offerLogin: true);
        });
        var uploadBaijiahao = menu.Items.Add("上传到百家号", null, (_, _) =>
        {
            if (target is { } entry) QueueUploads([entry], UploadTargets.Baijiahao, offerLogin: true);
        });
        var uploadError = menu.Items.Add("查看上传错误", null, (_, _) =>
        {
            if (target is not { } entry) return;
            var errors = new List<string>();
            if (entry.Record.UploadError is { } ttErr) errors.Add($"头条：{ttErr}");
            if (entry.Record.BaijiahaoUploadError is { } bjhErr) errors.Add($"百家号：{bjhErr}");
            if (errors.Count > 0)
                MessageBox.Show(this, string.Join(Environment.NewLine + Environment.NewLine, errors),
                    entry.Filename, MessageBoxButtons.OK, MessageBoxIcon.Information);
        });
        menu.Items.Add(new ToolStripSeparator());
        var copyAddress = menu.Items.Add("复制图片链接", null, (_, _) =>
        {
            if (target is not { } entry) return;
            var link = entry.Record.Direct ?? entry.Record.BaijiahaoDirect;
            if (link is null) return;
            bool verified = link == entry.Record.Direct ? entry.Verified : entry.BaijiahaoVerified;
            TryClipboard(() => Clipboard.SetText(link.AbsoluteUri), verified
                ? "图片地址已复制。" : "地址已复制，尚未通过匿名访问检查。");
        });
        var copyPublic = menu.Items.Add("复制头条公开图片链接", null, (_, _) =>
        {
            if (target is { } entry) _ = UsePublicImageLinkAsync(entry, showQrCode: false);
        });
        var copyBaijiahao = menu.Items.Add("复制百家号图片链接", null, (_, _) =>
        {
            if (target is { } entry) _ = UseBaijiahaoImageLinkAsync(entry, showQrCode: false);
        });
        var imageQrCode = menu.Items.Add("生成图片二维码", null, (_, _) =>
        {
            if (target is not { } entry) return;
            var loggedIn = LoggedInTargets();
            bool preferBaijiahao = !entry.HasToutiao && (loggedIn & UploadTargets.Toutiao) == 0 &&
                (entry.HasBaijiahao || (loggedIn & UploadTargets.Baijiahao) != 0);
            _ = preferBaijiahao
                ? UseBaijiahaoImageLinkAsync(entry, showQrCode: true)
                : UsePublicImageLinkAsync(entry, showQrCode: true);
        });
        var baijiahaoQrCode = menu.Items.Add("生成百家号图片二维码", null, (_, _) =>
        {
            if (target is { } entry) _ = UseBaijiahaoImageLinkAsync(entry, showQrCode: true);
        });
        var renewPublic = menu.Items.Add("续期公开链接（地址不变）", null, (_, _) =>
        {
            if (target is { } entry) _ = RenewSavedPublicLinksAsync([entry], manual: true, force: true);
        });
        menu.Items.Add(new ToolStripSeparator());
        var delete = (ToolStripMenuItem)menu.Items.Add("删除图片", null, (_, _) =>
        {
            if (target is { } entry) DeleteCaptures([entry]);
        });
        delete.ShortcutKeyDisplayString = "Del";
        menu.Opening += (_, e) =>
        {
            target = menu.SourceControl?.Tag as CaptureEntry;
            e.Cancel = target is null || !captures.Contains(target);
            if (e.Cancel || target is not { } entry) return;
            SelectTile(entry);
            var loggedIn = LoggedInTargets();
            bool bothLoggedIn = loggedIn == (UploadTargets.Toutiao | UploadTargets.Baijiahao);
            uploadBoth.Visible = bothLoggedIn;
            uploadBoth.Enabled = entry.CanUploadAny(UploadTargets.Toutiao | UploadTargets.Baijiahao);
            uploadToutiao.Enabled = entry.CanUploadToutiao;
            uploadBaijiahao.Enabled = entry.CanUploadBaijiahao;
            uploadError.Visible = entry.Record.UploadError is not null || entry.Record.BaijiahaoUploadError is not null;
            copyAddress.Enabled = entry.Record.Direct is not null || entry.Record.BaijiahaoDirect is not null;
            copyPublic.Enabled = sharingImage is null;
            copyBaijiahao.Enabled = sharingImage is null;
            imageQrCode.Enabled = sharingImage is null;
            bool preferBaijiahaoQr = !entry.HasToutiao && (loggedIn & UploadTargets.Toutiao) == 0 &&
                (entry.HasBaijiahao || (loggedIn & UploadTargets.Baijiahao) != 0);
            imageQrCode.Text = (preferBaijiahaoQr ? entry.CanUploadBaijiahao : entry.CanUploadToutiao)
                ? "上传并生成图片二维码" : "生成图片二维码";
            baijiahaoQrCode.Visible = bothLoggedIn || (entry.HasToutiao && entry.HasBaijiahao);
            baijiahaoQrCode.Enabled = sharingImage is null;
            baijiahaoQrCode.Text = entry.CanUploadBaijiahao ? "上传并生成百家号二维码" : "生成百家号图片二维码";
            renewPublic.Enabled = entry.Record.OpenImageLink is not null && openImageRenewal is null;
            delete.Enabled = !entry.IsBusy && sharingImage is null && openImageRenewal is null;
        };
        return menu;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        RegisterShortcuts();
    }

    private void RegisterShortcuts()
    {
        hotkeys = new HotkeyRegistration(Handle);
        if (hotkeys.RegisterAvailable(keys) is { } error) SetStatus(error, true);
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        hotkeys?.Dispose();
        hotkeys = null;
        base.OnHandleDestroyed(e);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (e.Cancel || exiting || e.CloseReason != CloseReason.UserClosing) return;

        e.Cancel = true;
        HideToTray();
    }

    private void HideToTray()
    {
        hiddenInTray = true;
        toutiao?.Hide();
        foreach (var editor in openEditors.Values.ToArray())
            if (!editor.IsDisposed) editor.Hide();
        Hide();
    }

    private void RestoreFromTray()
    {
        if (capturing || Disposing || IsDisposed) return;
        hiddenInTray = false;
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
    }

    private void ExitApplication()
    {
        exiting = true;
        try { Close(); }
        finally { exiting = false; }
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (batchSelecting && keyData == Keys.Escape)
        {
            ExitBatchSelectionMode(resetStatus: true);
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == HotkeyRegistration.Message && hotkeys?.GetMode((int)m.WParam) is { } mode)
        {
            if (settingsDialog is { } dialog) dialog.UseRegistered(keys.For(mode));
            else if (Enabled && !capturing)
            {
                if (mode == CaptureMode.TextRecognition && Form.ActiveForm is ImageEditorWindow focusedEditor && !focusedEditor.IsDisposed)
                    BeginInvoke(focusedEditor.TriggerTextRecognition);
                else if (mode == CaptureMode.LongCapture)
                    BeginInvoke(() => _ = CaptureLongAsync());
                else if (mode == CaptureMode.WebCapture)
                    BeginInvoke(CaptureWebPage);
                else
                    BeginInvoke(() => _ = CaptureAsync(mode));
            }
            return;
        }
        base.WndProc(ref m);
    }

    private void OpenSettings()
    {
        using var dialog = new SettingsDialog(keys, WindowsStartup.IsEnabled(), (next, startWithWindows) =>
        {
            if (next.Bindings().SequenceEqual(keys.Bindings())) return SaveSettings(next, startWithWindows);
            if (hotkeys is null) return "无法访问 Windows 快捷键注册。";
            return hotkeys.TryApply(next, () => SaveSettings(next, startWithWindows), out var error) ? null : error;
        });
        settingsDialog = dialog;
        try
        {
            if (dialog.ShowDialog(this) == DialogResult.OK && dialog.Result is { } saved)
            {
                keys = saved;
                UpdateShortcutLabels();
                RefreshBatchSelectionUi();
                UpdateActions();
                SetStatus("设置已保存。");
            }
        }
        finally { settingsDialog = null; }
    }

    private string? SaveSettings(KeySettings next, bool? startWithWindows)
    {
        string? previousCommand = null;
        bool startupChanged = false;
        if (startWithWindows is { } enabled)
        {
            try
            {
                previousCommand = WindowsStartup.ReadCommand();
                string? command = enabled ? WindowsStartup.CurrentCommand() : null;
                if (!string.Equals(command, previousCommand, StringComparison.OrdinalIgnoreCase))
                {
                    WindowsStartup.WriteCommand(command);
                    startupChanged = true;
                }
            }
            catch (PathTooLongException)
            { return "软件路径过长。请移到较短的目录，再启用开机自启动。"; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException)
            { return "无法保存开机自启动设置。"; }
        }

        try
        {
            if (next != keys) next.Save();
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (startupChanged)
            {
                try { WindowsStartup.WriteCommand(previousCommand); }
                catch (Exception rollback) when (rollback is IOException or UnauthorizedAccessException or SecurityException)
                { return "快捷键保存失败，开机自启动设置也无法恢复。请重新打开设置检查。"; }
            }
            return "无法写入快捷键设置。请检查本地应用数据目录的权限。";
        }
    }

    private void UpdateShortcutLabels()
    {
        hints.SetToolTip(fullButton, $"全屏截图 ({keys.Full})");
        hints.SetToolTip(regionButton, $"区域截图 ({keys.Region})");
        hints.SetToolTip(longButton, $"长截图 / 滚动截图 ({keys.LongCapture})");
        hints.SetToolTip(webButton, $"网页全页面截图 ({keys.WebCapture})");
        fullButton.AccessibleDescription = keys.Full.ToString();
        regionButton.AccessibleDescription = keys.Region.ToString();
        longButton.AccessibleDescription = keys.LongCapture.ToString();
        webButton.AccessibleDescription = keys.WebCapture.ToString();
    }

    private async Task CaptureAsync(CaptureMode mode)
    {
        if (capturing || IsDisposed) return;
        capturing = true;
        bool browserWasVisible = toutiao?.Visible == true;
        bool wasMinimized = WindowState == FormWindowState.Minimized;
        var visibleEditors = openEditors.Values.Where(w => !w.IsDisposed && w.Visible).ToArray();
        CaptureEntry? captured = null;
        Bitmap? recognitionImage = null;
        Size capturedSize = Size.Empty;
        bool copied = false;
        toast.Dismiss();
        toutiao?.Hide();
        foreach (var editor in visibleEditors) editor.Hide();
        Hide();
        try
        {
            await Task.Delay(110);
            if (IsDisposed) return;
            ScreenCapture.DwmFlush();
            var bounds = ScreenCapture.DesktopBounds;
            using var pixels = ScreenCapture.Read(bounds);
            Bitmap? next = null;
            if (mode == CaptureMode.Full) next = (Bitmap)pixels.Clone();
            else
            {
                using var picker = new RegionPicker(pixels, bounds, recognizeText: mode == CaptureMode.TextRecognition);
                if (picker.ShowDialog() == DialogResult.OK)
                    next = pixels.Clone(picker.Selection, PixelFormat.Format32bppRgb);
            }
            if (next is null) return;
            if (mode == CaptureMode.TextRecognition)
            {
                recognitionImage = next;
                SetStatus("已框选识字区域。");
            }
            else
            {
                using (next)
                {
                    capturedSize = next.Size;
                    captured = AddCapture(next, mode);
                    string captureName = mode == CaptureMode.Full ? "全屏截图" : "区域截图";
                    copied = TryClipboard(() => Clipboard.SetImage(next),
                        $"{captureName}已复制，可按 Ctrl + V 粘贴。",
                        "截图已保存，暂时无法复制到剪贴板。可右键缩略图复制图片。");
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            SetStatus("截图无法保存到本地。请检查存储空间和写入权限。", true);
        }
        catch (Exception error) when (error is Win32Exception or ExternalException or ArgumentException or OutOfMemoryException)
        {
            SetStatus("截图失败。请检查显示器状态后重试。", true);
        }
        finally
        {
            capturing = false;
            if (!IsDisposed)
            {
                if (!hiddenInTray)
                {
                    bool hasSelection = captured is not null || recognitionImage is not null;
                    if (hasSelection && wasMinimized) WindowState = FormWindowState.Normal;
                    Show();
                    if (!hasSelection && browserWasVisible && toutiao is { IsDisposed: false }) toutiao.Show(this);
                    else if (hasSelection || !wasMinimized) Activate();
                }
                if (captured is not null) toast.Announce(mode, capturedSize, copied);
                foreach (var editor in visibleEditors)
                    if (!editor.IsDisposed) editor.Show();
            }
        }
        if (recognitionImage is not null)
        {
            if (!IsDisposed) RecognitionDialog.Open(recognitionImage, RecognitionKind.Text);
            else recognitionImage.Dispose();
        }
        else if (captured is not null && !IsDisposed) OpenEditor(captured);
    }

    private async Task CaptureLongAsync()
    {
        if (capturing || IsDisposed) return;
        capturing = true;
        bool browserWasVisible = toutiao?.Visible == true;
        bool wasMinimized = WindowState == FormWindowState.Minimized;
        var visibleEditors = openEditors.Values.Where(w => !w.IsDisposed && w.Visible).ToArray();
        CaptureEntry? captured = null;
        toast.Dismiss();
        toutiao?.Hide();
        foreach (var editor in visibleEditors) editor.Hide();
        Hide();
        try
        {
            await Task.Delay(110);
            if (IsDisposed) return;
            ScreenCapture.DwmFlush();
            var bounds = ScreenCapture.DesktopBounds;
            using var pixels = ScreenCapture.Read(bounds);
            Rectangle selection;
            using (var picker = new RegionPicker(pixels, bounds))
            {
                if (picker.ShowDialog() != DialogResult.OK) return;
                selection = picker.Selection;
            }
            var screenRegion = new Rectangle(bounds.X + selection.X, bounds.Y + selection.Y, selection.Width, selection.Height);
            using var firstFrame = pixels.Clone(selection, PixelFormat.Format32bppRgb);
            using var session = new LongCaptureDialog(screenRegion, firstFrame);
            if (session.ShowDialog() != DialogResult.OK || session.ResultBitmap is not { } stitched) return;
            using (stitched)
            {
                captured = AddLocalImage(stitched, $"长截图-{DateTime.Now:HHmmss-fff}.png");
                SelectTile(captured);
                captureList.ScrollControlIntoView(captured.Tile);
                UpdateActions();
                TryClipboard(() => Clipboard.SetImage(stitched),
                    $"长截图已生成（{stitched.Width}×{stitched.Height}）并复制到剪贴板。",
                    "长截图已保存，暂时无法复制到剪贴板。");
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            SetStatus("长截图无法保存到本地。请检查存储空间和写入权限。", true);
        }
        catch (Exception error) when (error is Win32Exception or ExternalException or ArgumentException or OutOfMemoryException)
        {
            SetStatus("长截图失败。请检查显示器状态或减少滚动长度后重试。", true);
        }
        finally
        {
            capturing = false;
            if (!IsDisposed && !hiddenInTray)
            {
                if (captured is not null && wasMinimized) WindowState = FormWindowState.Normal;
                Show();
                if (captured is null && browserWasVisible && toutiao is { IsDisposed: false }) toutiao.Show(this);
                else if (captured is not null || !wasMinimized) Activate();
            }
            if (!IsDisposed)
                foreach (var editor in visibleEditors)
                    if (!editor.IsDisposed) editor.Show();
        }
        if (captured is not null && !IsDisposed) OpenEditor(captured);
    }

    private void CaptureWebPage()
    {
        if (capturing || IsDisposed) return;
        var dialog = new WebPageCaptureDialog();
        dialog.FormClosed += (_, _) =>
        {
            if (IsDisposed || Disposing || dialog.ResultBitmap is not { } pageBitmap) return;
            CaptureEntry? captured = null;
            try
            {
                using (pageBitmap)
                {
                    captured = AddLocalImage(pageBitmap, $"{dialog.PageTitle}-{DateTime.Now:HHmmss-fff}.png");
                    SelectTile(captured);
                    captureList.ScrollControlIntoView(captured.Tile);
                    UpdateActions();
                    TryClipboard(() => Clipboard.SetImage(pageBitmap),
                        $"网页全图已截取（{pageBitmap.Width}×{pageBitmap.Height}）并复制到剪贴板。",
                        "网页全图已保存，暂时无法复制到剪贴板。");
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ExternalException or OutOfMemoryException)
            {
                SetStatus("网页全图保存失败。", true);
            }
            if (captured is not null) OpenEditor(captured);
        };
        dialog.Show();
        dialog.Activate();
    }

    private CaptureEntry AddCapture(Bitmap bitmap, CaptureMode mode)
    {
        string prefix = mode == CaptureMode.Full ? "全屏" : "区域";
        var entry = AddLocalImage(bitmap, $"{prefix}-{DateTime.Now:HHmmss-fff}.png");
        SelectTile(entry);
        captureList.ScrollControlIntoView(entry.Tile);
        UpdateActions();
        return entry;
    }

    private CaptureEntry AddLocalImage(Image bitmap, string filename, string? originalGif = null)
    {
        Guid id = Guid.NewGuid();
        return AddEntry(bitmap, id, history.Add(id, bitmap, filename, originalGif));
    }

    private void RestoreCaptures()
    {
        captureList.SuspendLayout();
        try
        {
            var saved = history.Load(out int unreadable);
            foreach (var (id, record) in saved.OrderBy(item => item.Record.CreatedAt).ThenBy(item => item.Id))
            {
                try
                {
                    using var bitmap = ReadBitmap(history.ImagePath(record));
                    AddEntry(bitmap, id, record);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                    or ExternalException or OutOfMemoryException)
                { unreadable++; }
            }
            if (unreadable > 0) SetStatus($"已恢复 {captures.Count} 张图片，{unreadable} 条本地记录无法读取。", true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { SetStatus("无法读取本地截图列表。", true); }
        finally { captureList.ResumeLayout(); }
    }

    private CaptureEntry AddEntry(Image bitmap, Guid id, CaptureRecord record)
    {
        var tile = new ThumbnailTile(bitmap, record.Filename) { ContextMenuStrip = thumbnailMenu };
        var entry = new CaptureEntry(id, record, tile);
        entry.Mark(record.Stage);
        tile.Tag = entry;
        tile.OpenRequested += (_, _) => OpenEditor(entry);
        tile.CheckToggled += (_, _) => ToggleBatchTile(entry);
        tile.DeleteRequested += (_, _) => DeleteCaptures([entry]);
        if (batchSelecting) tile.SetSelectionState(true, false, CanBatchCheck(entry, BatchCandidateTargets()));
        EnableFileDrop(tile);
        hints.SetToolTip(tile, record.GifFrameCount > 1 ? $"{record.Filename}\nGIF 动图，缩略图显示首帧。" : record.Filename);
        captures.Add(entry);
        captureList.Controls.Add(tile);
        captureList.Controls.SetChildIndex(tile, 0);
        return entry;
    }

    private void EnableFileDrop(Control control)
    {
        control.AllowDrop = true;
        control.DragEnter += (_, e) =>
        {
            e.Effect = WebImageDrop.CanAcceptDrop(e.Data) &&
                (e.AllowedEffect & (DragDropEffects.Copy | DragDropEffects.Link)) != 0
                ? DragDropEffects.Copy : DragDropEffects.None;
        };
        control.DragDrop += (_, e) =>
        {
            if (e.Data is null) return;
            if (e.Data.GetDataPresent(DataFormats.FileDrop, autoConvert: false) &&
                e.Data.GetData(DataFormats.FileDrop, autoConvert: false) is string[] paths)
            {
                _ = ImportFilesAsync(paths);
            }
            else if (WebImageDrop.ExtractDroppedWebImage(e.Data) is { } webImage)
            {
                _ = ImportWebImageAsync(webImage);
            }
        };
        foreach (Control child in control.Controls) EnableFileDrop(child);
    }

    private async Task ImportFilesAsync(string[] paths)
    {
        var added = new List<CaptureEntry>();
        var nonImages = new List<string>();
        int skipped = 0;
        foreach (string source in paths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (IsDisposed) return;
            try
            {
                if (!File.Exists(source)) { skipped++; continue; }
                string ext = Path.GetExtension(source).ToLowerInvariant();
                if (ext is ".zip" or ".rar" or ".7z" or ".tar" or ".gz" or ".exe" or ".apk" or ".pdf"
                    or ".doc" or ".docx" or ".xls" or ".xlsx" or ".ppt" or ".pptx" or ".txt" or ".mp4" or ".mp3")
                {
                    nonImages.Add(source);
                    continue;
                }
                byte[] bytes = await File.ReadAllBytesAsync(source);
                if (IsDisposed) return;
                if (WebImageDrop.IsGifBytes(bytes))
                {
                    using var gif = Image.FromFile(source);
                    added.Add(AddLocalImage(gif, Path.GetFileName(source), originalGif: source));
                }
                else
                {
                    using var bitmap = await WebImageDrop.DecodeAsync(bytes, source, this, CancellationToken.None);
                    if (IsDisposed) return;
                    if (bitmap is null) { skipped++; continue; }
                    string name = NormalizeImportedFilename(Path.GetFileName(source));
                    added.Add(AddLocalImage(bitmap, name));
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                or OutOfMemoryException or ExternalException or NotSupportedException)
            { skipped++; }
            await Task.Yield();
        }
        if (IsDisposed) return;
        if (nonImages.Count > 0)
            OpenLanzouUpload(nonImages);
        added.RemoveAll(entry => !captures.Contains(entry));
        if (added.Count == 0)
        {
            if (nonImages.Count == 0)
                SetStatus("没有可添加的图片。支持 PNG、JPEG、GIF、BMP、TIFF、WebP 和 AVIF；压缩包可直接拖入走蓝奏云上传。", true);
            return;
        }
        FinishImportedEntries(added, $"已添加 {added.Count} 张图片" + (skipped == 0 ? "" : $"，跳过 {skipped} 个文件"));
    }

    private void OpenLanzouUpload(IEnumerable<string>? filesToUpload = null)
    {
        if (lanzouUploadDialog is null || lanzouUploadDialog.IsDisposed)
        {
            lanzouUploadDialog = new LanzouUploadDialog();
            lanzouUploadDialog.FormClosed += (_, _) => lanzouUploadDialog = null;
            lanzouUploadDialog.Show();
        }
        else
        {
            if (lanzouUploadDialog.WindowState == FormWindowState.Minimized)
                lanzouUploadDialog.WindowState = FormWindowState.Normal;
            if (!lanzouUploadDialog.Visible) lanzouUploadDialog.Show();
            lanzouUploadDialog.Activate();
        }
        if (filesToUpload is not null)
            lanzouUploadDialog.EnqueueFiles(filesToUpload);
    }

    private async Task ImportWebImageAsync(DroppedWebImage dropped)
    {
        if (IsDisposed) return;
        SetStatus("正在下载并解析拖入的网页图片…");
        string? tempGif = null;
        try
        {
            var (bytes, rawName) = await WebImageDrop.DownloadAsync(dropped, CancellationToken.None);
            if (IsDisposed) return;

            CaptureEntry entry;
            if (WebImageDrop.IsGifBytes(bytes))
            {
                tempGif = Path.Combine(Path.GetTempPath(), $"snaplink-web-{Guid.NewGuid():N}.gif");
                await File.WriteAllBytesAsync(tempGif, bytes);
                using var gif = Image.FromFile(tempGif);
                string gifName = Path.ChangeExtension(rawName, ".gif");
                entry = AddLocalImage(gif, gifName, originalGif: tempGif);
            }
            else
            {
                using var bitmap = await WebImageDrop.DecodeAsync(bytes, rawName, this, CancellationToken.None);
                if (IsDisposed) return;
                if (bitmap is null)
                {
                    SetStatus("无法解码拖入的网页图片，请确认拖入的是有效图片。", true);
                    return;
                }
                entry = AddLocalImage(bitmap, NormalizeImportedFilename(rawName));
            }

            if (IsDisposed || !captures.Contains(entry)) return;
            FinishImportedEntries([entry], $"已添加网页图片「{entry.Filename}」");
        }
        catch (InvalidOperationException error)
        {
            if (!IsDisposed) SetStatus(error.Message, true);
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or IOException
            or UnauthorizedAccessException or ArgumentException or ExternalException or OutOfMemoryException)
        {
            if (!IsDisposed) SetStatus("网页图片下载或解析失败，请检查网络或直接复制图片粘贴。", true);
        }
        finally
        {
            if (tempGif is not null)
            {
                try { File.Delete(tempGif); } catch { }
            }
        }
    }

    private static string NormalizeImportedFilename(string filename)
    {
        string ext = Path.GetExtension(filename).ToLowerInvariant();
        if (ext is ".avif" or ".webp" or ".svg" or ".heic" or ".heif" or ".ico" or "")
            return Path.ChangeExtension(filename, ".png");
        return filename;
    }

    private void FinishImportedEntries(List<CaptureEntry> added, string summary)
    {
        var last = added[^1];
        SelectTile(last);
        captureList.ScrollControlIntoView(last.Tile);
        var configured = ConfiguredTargets();
        var activeTargets = configured & LoggedInTargets();
        if (activeTargets == UploadTargets.None)
        {
            string hint = configured == UploadTargets.Toutiao ? "登录头条号后可自动上传。"
                : configured == UploadTargets.Baijiahao ? "设置百家号 Cookie 后可自动上传。"
                : "登录后可批量上传。";
            SetStatus($"{summary}。{hint}");
        }
        else
        {
            QueueUploads(added, activeTargets, offerLogin: false);
        }
        UpdateActions();
    }

    private static bool IsSupportedImage(ImageFormat format) => format.Equals(ImageFormat.Png) ||
        format.Equals(ImageFormat.Jpeg) || format.Equals(ImageFormat.Gif) ||
        format.Equals(ImageFormat.Bmp) || format.Equals(ImageFormat.Tiff);

    private static Bitmap ReadBitmap(string path)
    {
        using var source = Image.FromFile(path);
        return new Bitmap(source);
    }

    private void GenerateQrCode() => ShowQrCode($"二维码-{DateTime.Now:HHmmss-fff}.png");

    private void ShowQrCode(string filename, Uri? imageLink = null)
    {
        using var dialog = new QrCodeDialog(imageLink);
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            var entry = AddLocalImage(dialog.CodeImage, filename);
            SelectTile(entry);
            captureList.ScrollControlIntoView(entry.Tile);
            SetStatus("二维码已保存到截图列表。");
            UpdateActions();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ExternalException
            or OutOfMemoryException)
        { SetStatus("二维码无法保存到本地。", true); }
    }

    private void RecognizeImage(CaptureEntry entry, RecognitionKind kind)
    {
        try
        {
            RecognitionDialog.Open(ReadBitmap(history.ImagePath(entry.Record)), kind);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ExternalException
            or ArgumentException or OutOfMemoryException)
        { SetStatus("无法读取图片。", true); }
    }

    private void SelectTile(CaptureEntry entry)
    {
        if (entry == selected) return;
        selected?.Tile.SetSelected(false);
        selected = entry;
        entry.Tile.SetSelected(true);
    }

    private void OpenEditor(CaptureEntry entry)
    {
        SelectTile(entry);
        if (openEditors.TryGetValue(entry, out var existing) && !existing.IsDisposed)
        {
            if (existing.WindowState == FormWindowState.Minimized) existing.WindowState = FormWindowState.Normal;
            if (!existing.Visible) existing.Show();
            existing.Activate();
            return;
        }
        try
        {
            var editor = new ImageEditorWindow(ReadBitmap(history.ImagePath(entry.Record)), entry.Filename,
                keys.TextRecognition);
            openEditors[entry] = editor;
            editor.FormClosed += (_, _) =>
            {
                openEditors.Remove(entry);
                if (!IsDisposed && !Disposing && editor.DialogResult == DialogResult.OK && captures.Contains(entry))
                {
                    try { SaveEdits(entry, editor.EditedImage); }
                    catch (Exception err) when (err is ArgumentException or ExternalException or IOException
                        or UnauthorizedAccessException or OutOfMemoryException)
                    { SetStatus("无法保存修改。", true); }
                }
                editor.Dispose();
            };
            if (Visible && !hiddenInTray) editor.Show(this);
            else editor.Show();
            editor.Activate();
        }
        catch (Exception error) when (error is ArgumentException or ExternalException or IOException
            or UnauthorizedAccessException or OutOfMemoryException)
        {
            SetStatus("无法打开图片或保存修改。", true);
        }
    }

    private void SaveEdits(CaptureEntry entry, Bitmap bitmap)
    {
        CaptureEntry saved;
        string savedMessage;
        if (entry.CanReplaceInPlace && !entry.Record.IsGif)
        {
            entry.Record = history.ReplaceImage(entry.Id, entry.Record, bitmap, Path.ChangeExtension(entry.Filename, ".png"));
            entry.Verified = false;
            entry.BaijiahaoVerified = false;
            entry.Tile.SetFilename(entry.Filename);
            entry.Tile.SetImage(bitmap);
            hints.SetToolTip(entry.Tile, entry.Filename);
            entry.Mark(UploadStage.Ready);
            saved = entry;
            savedMessage = "修改已保存到截图列表";
        }
        else
        {
            saved = AddLocalImage(bitmap, Path.GetFileNameWithoutExtension(entry.Filename) + "-编辑.png");
            SelectTile(saved);
            captureList.ScrollControlIntoView(saved.Tile);
            savedMessage = entry.Record.IsGif ? "首帧修改已另存为 PNG，原 GIF 已保留" : "编辑版本已作为新图片加入列表";
        }

        bool copiedToClipboard = false;
        try
        {
            Clipboard.SetImage(bitmap);
            copiedToClipboard = true;
        }
        catch (ExternalException) { }
        if (copiedToClipboard) savedMessage += "，已复制到剪贴板";
        else savedMessage += "（剪贴板暂时被占用，未能复制，可右键缩略图复制图片）";

        var configured = ConfiguredTargets();
        var activeTargets = configured & LoggedInTargets();
        if (activeTargets == UploadTargets.None)
        {
            string hint = configured == UploadTargets.Toutiao ? "登录头条号后可自动上传。"
                : configured == UploadTargets.Baijiahao ? "设置百家号 Cookie 后可自动上传。"
                : "登录后可批量上传。";
            SetStatus($"{savedMessage}。{hint}");
        }
        else
        {
            SetStatus($"{savedMessage}，正在上传…");
            QueueUploads([saved], activeTargets, offerLogin: false);
        }
        UpdateActions();
    }

    private void CopyImage(CaptureEntry entry)
    {
        try
        {
            using var bitmap = ReadBitmap(history.ImagePath(entry.Record));
            TryClipboard(() => Clipboard.SetImage(bitmap), "图片已复制。");
        }
        catch (Exception error) when (error is ExternalException or IOException or UnauthorizedAccessException
            or ArgumentException or OutOfMemoryException)
        { SetStatus("无法读取图片。", true); }
    }

    private void SaveImage(CaptureEntry entry)
    {
        using var dialog = new SaveFileDialog
        {
            Filter = "PNG 图片 (*.png)|*.png", DefaultExt = "png",
            FileName = Path.GetFileNameWithoutExtension(entry.Filename) + ".png"
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            using var bitmap = ReadBitmap(history.ImagePath(entry.Record));
            bitmap.Save(dialog.FileName, ImageFormat.Png);
            SetStatus("PNG 已保存。");
        }
        catch (Exception error) when (error is ExternalException or IOException or UnauthorizedAccessException
            or OutOfMemoryException or ArgumentException)
        {
            SetStatus("无法保存 PNG。请选择可写入的位置。", true);
        }
    }

    private static UploadTargets LoggedInTargets() =>
        (ToutiaoSession.Load() is not null ? UploadTargets.Toutiao : UploadTargets.None) |
        (BaijiahaoSession.Load() is not null ? UploadTargets.Baijiahao : UploadTargets.None);

    private UploadTargets ConfiguredTargets() =>
        (keys.UploadToutiao ? UploadTargets.Toutiao : UploadTargets.None) |
        (keys.UploadBaijiahao ? UploadTargets.Baijiahao : UploadTargets.None);

    private UploadTargets BatchCandidateTargets()
    {
        var configured = ConfiguredTargets();
        var active = configured & LoggedInTargets();
        return active != UploadTargets.None ? active : configured;
    }

    private void HandleBatchToolbarClick()
    {
        if (!batchSelecting || batchDeleting)
        {
            ExitBatchSelectionMode(resetStatus: false);
            EnterBatchSelectionMode();
            return;
        }
        if (captures.Any(entry => entry.BatchChecked))
            ConfirmBatchUpload();
        else
            ExitBatchSelectionMode(resetStatus: true);
    }

    private void HandleDeleteToolbarClick()
    {
        if (!batchSelecting || !batchDeleting)
        {
            ExitBatchSelectionMode(resetStatus: false);
            EnterBatchSelectionMode(deleting: true);
        }
        else if (captures.Any(entry => entry.BatchChecked)) ConfirmBatchDelete();
        else ExitBatchSelectionMode(resetStatus: true);
    }

    private bool CanBatchCheck(CaptureEntry entry, UploadTargets candidateTargets) => batchDeleting
        ? !entry.IsBusy : entry.CanUploadAny(candidateTargets);

    private void EnterBatchSelectionMode(bool deleting = false)
    {
        if (captures.Count == 0)
        {
            SetStatus("当前列表还没有图片。请先截图或拖入图片。");
            return;
        }
        batchSelecting = true;
        batchDeleting = deleting;
        foreach (var entry in captures) entry.BatchChecked = false;
        batchSelectionBar.Visible = true;
        RefreshBatchSelectionUi();
        if (batchDeleting)
        {
            SetStatus("请勾选要删除的图片，再点「删除已选」。正在等待或上传的图片暂不可删除。");
            return;
        }
        int eligible = captures.Count(entry => entry.CanUploadAny(BatchCandidateTargets()));
        SetStatus(eligible > 0
            ? "请勾选要上传的图片（已上传过的平台会自动跳过，不重复上传），再点「上传已选」。"
            : "当前列表中的图片在所选平台均已上传完成。");
    }

    private void ExitBatchSelectionMode(bool resetStatus)
    {
        if (!batchSelecting) return;
        batchSelecting = false;
        batchDeleting = false;
        foreach (var entry in captures)
        {
            entry.BatchChecked = false;
            entry.Tile.SetSelectionState(false, false, false);
        }
        batchSelectionBar.Visible = false;
        UpdateActions();
        if (resetStatus) SetStatus("已退出批量勾选模式。");
    }

    private void ToggleBatchTile(CaptureEntry entry)
    {
        if (!batchSelecting) return;
        var candidateTargets = BatchCandidateTargets();
        if (!CanBatchCheck(entry, candidateTargets))
        {
            SetStatus(entry.IsBusy
                ? $"「{entry.Filename}」正在等待或上传中。"
                : $"「{entry.Filename}」在所选平台已上传过，无需重复上传。");
            return;
        }
        entry.BatchChecked = !entry.BatchChecked;
        SelectTile(entry);
        RefreshBatchSelectionUi();
        int checkedCount = captures.Count(item => item.BatchChecked);
        if (batchDeleting)
        {
            SetStatus(checkedCount > 0 ? $"已勾选 {checkedCount} 张图片，点击「删除已选」确认删除。"
                : "请勾选需要删除的图片，或点「取消选择」退出。");
            return;
        }
        if (entry.BatchChecked && entry.HasToutiao && !entry.HasBaijiahao && (candidateTargets & UploadTargets.Baijiahao) != 0)
            SetStatus($"已勾选 {checkedCount} 张图片（「{entry.Filename}」已传过头条，将仅上传百度百家号）。");
        else if (entry.BatchChecked && entry.HasBaijiahao && !entry.HasToutiao && (candidateTargets & UploadTargets.Toutiao) != 0)
            SetStatus($"已勾选 {checkedCount} 张图片（「{entry.Filename}」已传过百家号，将仅上传头条号）。");
        else
            SetStatus(checkedCount > 0
                ? $"已勾选 {checkedCount} 张图片，点击「上传已选」开始上传。"
                : "请勾选需要上传的图片，或点「取消选择」退出。");
    }

    private void ToggleSelectAllBatch()
    {
        if (!batchSelecting) return;
        var candidateTargets = batchDeleting ? UploadTargets.None : BatchCandidateTargets();
        var eligible = captures.Where(entry => CanBatchCheck(entry, candidateTargets)).ToArray();
        if (eligible.Length == 0) return;
        bool checkAll = eligible.Any(entry => !entry.BatchChecked);
        foreach (var entry in eligible) entry.BatchChecked = checkAll;
        RefreshBatchSelectionUi();
        int checkedCount = captures.Count(entry => entry.BatchChecked);
        SetStatus(checkedCount > 0
            ? batchDeleting ? $"已勾选 {checkedCount} 张可删除图片。"
                : $"已勾选 {checkedCount} 张可上传图片（已上传过的平台会自动跳过）。"
            : "已清空勾选。");
    }

    private void ConfirmBatchUpload()
    {
        var selectedEntries = captures.Where(entry => entry.BatchChecked).ToArray();
        if (selectedEntries.Length == 0)
        {
            SetStatus("请先勾选要上传的图片。");
            return;
        }

        var configured = ConfiguredTargets();
        var active = configured & LoggedInTargets();
        if (active == UploadTargets.None)
        {
            if (configured == UploadTargets.Toutiao)
            {
                SetStatus("当前设置仅上传头条号，请先登录头条号后再点「上传已选」。");
                _ = OpenToutiaoAsync();
                return;
            }
            if (configured == UploadTargets.Baijiahao)
            {
                SetStatus("当前设置仅上传百度百家号，请先粘贴并保存百家号 Cookie。");
                if (ShowBaijiahaoCookieDialog() != DialogResult.OK) return;
                active = configured & LoggedInTargets();
                if (active == UploadTargets.None) return;
            }
            else
            {
                SetStatus("请先登录头条号或点击「百家号登录」粘贴 Cookie，再点「上传已选」。");
                return;
            }
        }

        var pending = selectedEntries.Where(entry => entry.CanUploadAny(active)).ToArray();
        ExitBatchSelectionMode(resetStatus: false);
        if (pending.Length == 0)
        {
            SetStatus("勾选的图片在当前已登录的目标平台均已上传过，无需重复上传。");
            return;
        }
        QueueUploads(pending, active, offerLogin: false);
    }

    private void RefreshBatchSelectionUi()
    {
        if (!batchSelecting) return;
        var candidateTargets = batchDeleting ? UploadTargets.None : BatchCandidateTargets();
        int checkedCount = 0;
        int eligibleCount = 0;
        foreach (var entry in captures)
        {
            bool canCheck = CanBatchCheck(entry, candidateTargets);
            if (!canCheck) entry.BatchChecked = false;
            else eligibleCount++;
            if (entry.BatchChecked) checkedCount++;
            entry.Tile.SetSelectionState(true, entry.BatchChecked, canCheck);
        }
        string verb = batchDeleting ? "删除" : "上传";
        confirmBatchButton.Text = $"{verb}已选 ({checkedCount})";
        confirmBatchButton.Enabled = checkedCount > 0;
        selectAllBatchButton.Text = eligibleCount > 0 && checkedCount == eligibleCount ? "清空勾选"
            : batchDeleting ? "全选可删" : "全选可传";
        selectAllBatchButton.Enabled = eligibleCount > 0;
        batchButton.Text = batchDeleting ? "批量上传" : checkedCount > 0 ? $"上传已选 ({checkedCount})" : "取消批量";
        batchButton.Enabled = !batchDeleting || captures.Any(entry => entry.CanUploadAny(BatchCandidateTargets()));
        deleteButton.Text = "批量删除";
        deleteButton.Visible = !batchDeleting;
        deleteButton.Enabled = batchDeleting || captures.Any(entry => !entry.IsBusy);
    }

    private void ConfirmBatchDelete() => DeleteCaptures(captures.Where(entry => entry.BatchChecked));

    private void DeleteCaptures(IEnumerable<CaptureEntry> requested)
    {
        if (sharingImage is not null || openImageRenewal is not null)
        {
            SetStatus("请等待图片链接检查或续期完成，再删除图片。", true);
            return;
        }
        var entries = requested.Distinct().Where(entry => captures.Contains(entry) && !entry.IsBusy).ToArray();
        if (entries.Length == 0)
        {
            SetStatus("请选择可删除的图片。正在等待或上传的图片暂不可删除。", true);
            return;
        }
        string subject = entries.Length == 1 ? $"「{entries[0].Filename}」" : $"选中的 {entries.Length} 张图片";
        if (MessageBox.Show(this, $"确定删除{subject}及软件保存的本地副本吗？删除后无法恢复。\n\n" +
            "拖入的原始文件和平台上已上传的图片会保留。", "删除图片", MessageBoxButtons.YesNo,
            MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        // Modal confirmation pumps messages: an upload or renewal may have started meanwhile.
        if (sharingImage is not null || openImageRenewal is not null)
        {
            SetStatus("图片链接操作尚未完成，请稍后重试删除。", true);
            return;
        }
        int deleted = 0, failed = 0, retainedCopies = 0, busy = 0;
        captureList.SuspendLayout();
        try
        {
            foreach (var entry in entries)
            {
                if (!captures.Contains(entry)) continue;
                if (entry.IsBusy) { busy++; continue; }
                try
                {
                    if (!history.Remove(entry.Id, entry.Record)) retainedCopies++;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                { failed++; continue; }
                if (openEditors.TryGetValue(entry, out var openEd) && !openEd.IsDisposed)
                    openEd.Close();
                if (selected == entry) selected = null;
                captures.Remove(entry);
                captureList.Controls.Remove(entry.Tile);
                hints.SetToolTip(entry.Tile, null);
                entry.Tile.Tag = null;
                entry.Tile.ContextMenuStrip = null;
                entry.Tile.Dispose();
                deleted++;
            }
        }
        finally { captureList.ResumeLayout(); }
        if (selected is null && captures.LastOrDefault() is { } next) SelectTile(next);
        if (batchSelecting && (captures.Count == 0 || (batchDeleting && !captures.Any(entry => entry.BatchChecked))))
            ExitBatchSelectionMode(resetStatus: false);
        UpdateActions();
        SetStatus($"已删除 {deleted} 张图片。" + (failed > 0 ? $"{failed} 条记录删除失败，请检查文件是否被占用。" : "") +
            (busy > 0 ? $"{busy} 张正在等待或上传，已保留。" : "") +
            (retainedCopies > 0 ? $"{retainedCopies} 张本地副本暂未清理，列表记录已删除。" : ""),
            failed > 0 || busy > 0 || retainedCopies > 0);
    }

    private async Task OpenToutiaoAsync()
    {
        toutiao ??= new ToutiaoWindow(SetLoginLabel);
        await toutiao.OpenAsync(this);
    }

    private void OpenBaijiahaoCookieDialog() => _ = ShowBaijiahaoCookieDialog();

    private DialogResult ShowBaijiahaoCookieDialog()
    {
        using var dialog = new BaijiahaoCookieDialog(SetBaijiahaoLoginLabel);
        var result = dialog.ShowDialog(this);
        if (result == DialogResult.OK) SetStatus("百家号登录已加密保存。可直接上传图片。");
        return result;
    }

    private bool loginSaved;
    private void SetLoginLabel(bool saved)
    {
        bool loggedInNow = saved && !loginSaved;
        loginSaved = saved;
        loginButton.Text = saved ? "头条登录 · 已保存" : "头条登录";
        loginButton.Active = saved;
        if (batchButton is not null)
        {
            RefreshBatchSelectionUi();
            UpdateActions();
        }
        if (loggedInNow && IsHandleCreated) _ = RenewSavedPublicLinksAsync(force: true);
    }

    private void SetBaijiahaoLoginLabel(bool saved)
    {
        baijiahaoLoginButton.Text = saved ? "百家号登录 · 已保存" : "百家号登录";
        baijiahaoLoginButton.Active = saved;
        if (batchButton is not null)
        {
            RefreshBatchSelectionUi();
            UpdateActions();
        }
    }

    private void QueueUploads(IEnumerable<CaptureEntry> entries, UploadTargets requestedTargets, bool offerLogin)
    {
        var items = entries.Where(entry => captures.Contains(entry)).ToArray();
        if (items.Length == 0) return;

        if (requestedTargets == UploadTargets.None)
        {
            SetStatus("请先登录头条号或点击「百家号登录」粘贴 Cookie，完成后再点击上传。");
            return;
        }
        if (requestedTargets == UploadTargets.Toutiao && ToutiaoSession.Load() is null)
        {
            SetStatus("请先登录头条号，登录完成后再点击上传。");
            if (offerLogin) _ = OpenToutiaoAsync();
            return;
        }
        if (requestedTargets == UploadTargets.Baijiahao && BaijiahaoSession.Load() is null)
        {
            SetStatus("请先粘贴并保存百家号 Cookie，完成后再上传。");
            if (!offerLogin || ShowBaijiahaoCookieDialog() != DialogResult.OK) return;
        }

        var activeTargets = requestedTargets & LoggedInTargets();
        if (activeTargets == UploadTargets.None) return;

        bool queuedAny = false;
        foreach (var entry in items)
        {
            if (entry.Stage == UploadStage.Queued)
            {
                entry.AddUploadTargets(activeTargets);
                queuedAny = true;
            }
            else if (entry.CanUploadAny(activeTargets))
            {
                entry.EnqueueUpload(activeTargets);
                uploadQueue.Enqueue(entry);
                queuedAny = true;
            }
        }
        if (!queuedAny) return;
        UpdateActions();
        if (uploading is null) _ = UploadQueueAsync();
    }

    private async Task UploadQueueAsync()
    {
        using var operation = new CancellationTokenSource();
        uploading = operation;
        int toutiaoSuccess = 0, toutiaoFailed = 0;
        int baijiahaoSuccess = 0, baijiahaoFailed = 0;
        bool triedToutiao = false, triedBaijiahao = false;
        bool historyIncomplete = false;
        string? failure = null;
        string? stopReason = null;
        var expiredTargets = UploadTargets.None;
        try
        {
            while (!operation.IsCancellationRequested && uploadQueue.TryDequeue(out var entry))
            {
                var targets = entry.RequestedTargets & ~expiredTargets;
                bool runToutiao = (targets & UploadTargets.Toutiao) != 0 && !entry.HasToutiao;
                bool runBaijiahao = (targets & UploadTargets.Baijiahao) != 0 && !entry.HasBaijiahao;
                if (!runToutiao && !runBaijiahao)
                {
                    entry.Mark(entry.HasAnyUpload ? UploadStage.Uploaded : UploadStage.Ready);
                    entry.FinishUpload();
                    continue;
                }

                try
                {
                    if (runToutiao)
                    {
                        triedToutiao = true;
                        string? cookie = ToutiaoSession.Load();
                        if (cookie is null)
                        {
                            expiredTargets |= UploadTargets.Toutiao;
                            if (!runBaijiahao) stopReason ??= "头条登录已清除，剩余图片等待上传。";
                        }
                        else
                        {
                            try
                            {
                                var range = runBaijiahao ? (Start: 0, End: 50) : (Start: 0, End: 100);
                                if (!await UploadToutiaoEntryAsync(entry, cookie, range, operation.Token))
                                    historyIncomplete = true;
                                toutiaoSuccess++;
                            }
                            catch (ToutiaoApiException error) when (!operation.IsCancellationRequested)
                            {
                                entry.Record = entry.Record with { UploadError = error.Message };
                                toutiaoFailed++;
                                failure ??= error.Message;
                                if (error.Expired)
                                {
                                    ClearExpiredSession(cookie);
                                    expiredTargets |= UploadTargets.Toutiao;
                                    if (!runBaijiahao) stopReason ??= error.Message;
                                }
                            }
                            catch (Exception error) when (!operation.IsCancellationRequested &&
                                error is HttpRequestException or OperationCanceledException or JsonException
                                    or ExternalException or IOException or UnauthorizedAccessException
                                    or FormatException or OutOfMemoryException)
                            {
                                if (entry.HasToutiao) toutiaoSuccess++;
                                else
                                {
                                    const string msg = "请检查文件、网络或头条账号状态。";
                                    entry.Record = entry.Record with { UploadError = msg };
                                    toutiaoFailed++;
                                    failure ??= msg;
                                }
                            }
                        }
                    }

                    if (runBaijiahao && (expiredTargets & UploadTargets.Baijiahao) == 0 && !operation.IsCancellationRequested)
                    {
                        triedBaijiahao = true;
                        string? bjhCookie = BaijiahaoSession.Load();
                        if (bjhCookie is null)
                        {
                            expiredTargets |= UploadTargets.Baijiahao;
                            if (!runToutiao) stopReason ??= "百家号登录已清除，剩余图片等待上传。";
                        }
                        else
                        {
                            try
                            {
                                var range = runToutiao ? (Start: 50, End: 100) : (Start: 0, End: 100);
                                if (!await UploadBaijiahaoEntryAsync(entry, bjhCookie, range, operation.Token))
                                    historyIncomplete = true;
                                baijiahaoSuccess++;
                            }
                            catch (BaijiahaoApiException error) when (!operation.IsCancellationRequested)
                            {
                                entry.Record = entry.Record with { BaijiahaoUploadError = error.Message };
                                baijiahaoFailed++;
                                failure ??= error.Message;
                                if (error.Expired)
                                {
                                    ClearExpiredBaijiahaoSession(bjhCookie);
                                    expiredTargets |= UploadTargets.Baijiahao;
                                    if (!runToutiao) stopReason ??= error.Message;
                                }
                            }
                            catch (Exception error) when (!operation.IsCancellationRequested &&
                                error is HttpRequestException or OperationCanceledException or JsonException
                                    or ExternalException or IOException or UnauthorizedAccessException
                                    or FormatException or OutOfMemoryException)
                            {
                                if (entry.HasBaijiahao) baijiahaoSuccess++;
                                else
                                {
                                    const string msg = "请检查文件、网络或百家号 Cookie 状态。";
                                    entry.Record = entry.Record with { BaijiahaoUploadError = msg };
                                    baijiahaoFailed++;
                                    failure ??= msg;
                                }
                            }
                        }
                    }

                    var finalStage = entry.HasAnyUpload ? UploadStage.Uploaded
                        : (entry.Record.UploadError is not null || entry.Record.BaijiahaoUploadError is not null)
                            ? UploadStage.Failed : UploadStage.Ready;
                    entry.Mark(finalStage);
                    if (entry.Record.Stage != finalStage)
                    {
                        entry.Record = entry.Record with { Stage = finalStage };
                        if (!TrySaveCapture(entry)) historyIncomplete = true;
                    }
                    else if (finalStage == UploadStage.Failed && !TrySaveCapture(entry))
                    {
                        historyIncomplete = true;
                    }
                }
                finally { entry.FinishUpload(); }
            }
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        finally
        {
            if (!IsDisposed && !Disposing && uploading == operation)
            {
                while (uploadQueue.TryDequeue(out var pending))
                {
                    pending.Mark(pending.HasAnyUpload ? UploadStage.Uploaded : UploadStage.Ready);
                    pending.FinishUpload();
                }
                uploading = null;
                UpdateActions();
                int totalFailed = toutiaoFailed + baijiahaoFailed;
                string summary = triedToutiao && triedBaijiahao
                    ? $"已上传：头条 {toutiaoSuccess} 张、百家号 {baijiahaoSuccess} 张" +
                      (totalFailed == 0 ? "" : $"，失败 {totalFailed} 张")
                    : triedBaijiahao
                        ? $"百家号图片接口已接收 {baijiahaoSuccess} 张" +
                          (baijiahaoFailed == 0 ? "" : $"，失败 {baijiahaoFailed} 张")
                        : $"头条图片接口已接收 {toutiaoSuccess} 张" +
                          (toutiaoFailed == 0 ? "" : $"，失败 {toutiaoFailed} 张");
                string message = stopReason ?? summary + "。" + failure;
                if (historyIncomplete) message += "部分上传记录未能保存到本地。";
                SetStatus(message, historyIncomplete || failure is not null || stopReason is not null);
            }
        }
    }

    private bool TrySaveCapture(CaptureEntry entry)
    {
        if (!captures.Contains(entry)) return false;
        try
        {
            history.Save(entry.Id, entry.Record);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { return false; }
    }

    private async Task<bool> UploadToutiaoEntryAsync(CaptureEntry entry, string cookie, (int Start, int End) range,
        CancellationToken token)
    {
        entry.Mark(UploadStage.Sending, range.Start);
        entry.Record = entry.Record with { UploadError = null };
        SetStatus($"正在上传到头条 {entry.Filename}");
        var progress = new Progress<int>(percent =>
        {
            if (!token.IsCancellationRequested && entry.Stage == UploadStage.Sending)
                entry.Mark(UploadStage.Sending, range.Start + (range.End - range.Start) * percent / 100);
        });
        var links = await ToutiaoApi.UploadAsync(history.ImagePath(entry.Record), cookie, progress, token);
        token.ThrowIfCancellationRequested();
        entry.Record = entry.Record with
        {
            Stage = UploadStage.Uploaded,
            CdnCandidates = links,
            Direct = links.FirstOrDefault()
        };
        bool saved = TrySaveCapture(entry);
        // Verifying an animated link requires reading the returned GIF. Do that when the link is requested.
        if (entry.Record.IsGif) return saved;
        var (publicLink, _) = await ImageLinks.FindPublicCdnAsync(links, token);
        token.ThrowIfCancellationRequested();
        if (publicLink is null) return saved;

        entry.Verified = true;
        if (publicLink == entry.Record.Direct && saved) return true;
        entry.Record = entry.Record with { Direct = publicLink };
        return TrySaveCapture(entry);
    }

    private async Task<bool> UploadBaijiahaoEntryAsync(CaptureEntry entry, string cookie, (int Start, int End) range,
        CancellationToken token)
    {
        entry.Mark(UploadStage.Sending, range.Start);
        entry.Record = entry.Record with { BaijiahaoUploadError = null };
        SetStatus($"正在上传到百家号 {entry.Filename}");
        var progress = new Progress<int>(percent =>
        {
            if (!token.IsCancellationRequested && entry.Stage == UploadStage.Sending)
                entry.Mark(UploadStage.Sending, range.Start + (range.End - range.Start) * percent / 100);
        });
        var links = await BaijiahaoApi.UploadAsync(history.ImagePath(entry.Record), cookie, progress, token);
        token.ThrowIfCancellationRequested();
        var primary = links[0];
        entry.Record = entry.Record with
        {
            Stage = UploadStage.Uploaded,
            BaijiahaoDirect = primary
        };
        bool saved = TrySaveCapture(entry);
        // Verifying an animated link requires reading the returned GIF. Do that when the link is requested.
        if (entry.Record.IsGif) return saved;
        var (publicLink, _) = await ImageLinks.FindPublicCdnAsync(links, token);
        token.ThrowIfCancellationRequested();
        if (publicLink is null) return saved;

        entry.BaijiahaoVerified = true;
        if (publicLink == entry.Record.BaijiahaoDirect && saved) return true;
        entry.Record = entry.Record with { BaijiahaoDirect = publicLink };
        return TrySaveCapture(entry);
    }

    private void ClearExpiredSession(string usedCookie)
    {
        try
        {
            if (usedCookie == ToutiaoSession.Load()) ToutiaoSession.Clear();
            SetLoginLabel(ToutiaoSession.Load() is not null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { SetLoginLabel(false); }
    }

    private void ClearExpiredBaijiahaoSession(string usedCookie)
    {
        try
        {
            if (usedCookie == BaijiahaoSession.Load()) BaijiahaoSession.Clear();
            SetBaijiahaoLoginLabel(BaijiahaoSession.Load() is not null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { SetBaijiahaoLoginLabel(false); }
    }

    private async Task UseBaijiahaoImageLinkAsync(CaptureEntry entry, bool showQrCode)
    {
        if (sharingImage is not null) return;
        using var operation = new CancellationTokenSource();
        sharingImage = operation;
        try
        {
            if (showQrCode && !entry.HasBaijiahao)
            {
                if (entry.CanUploadBaijiahao)
                {
                    if (BaijiahaoSession.Load() is null)
                    {
                        SetStatus("请先粘贴并保存百家号 Cookie，再生成图片二维码。");
                        if (ShowBaijiahaoCookieDialog() != DialogResult.OK) return;
                    }
                    QueueUploads([entry], UploadTargets.Baijiahao, offerLogin: false);
                }
                await entry.UploadFinished.WaitAsync(operation.Token);
                operation.Token.ThrowIfCancellationRequested();
                if (!entry.HasBaijiahao) return;
            }
            if (entry.Record.BaijiahaoDirect is not { } link)
            {
                SetStatus("请先将这张图片上传到百家号。", true);
                return;
            }
            SetStatus("正在检查百家号图片的公开访问…");
            var (accessible, error) = await ImageLinks.CheckPublicImageAsync(link, operation.Token, entry.Record.GifFrameCount);
            operation.Token.ThrowIfCancellationRequested();
            if (!accessible)
            {
                SetStatus($"百家号图片链接未通过匿名检查。{error}", true);
                return;
            }
            entry.BaijiahaoVerified = true;
            bool saved = TrySaveCapture(entry);
            if (showQrCode)
            {
                SetStatus(saved ? "百家号公开链接已验证。" : "百家号公开链接已验证，链接未能保存到本地。", !saved);
                ShowQrCode(Path.GetFileNameWithoutExtension(entry.Filename) + "-百家号二维码.png", link);
                return;
            }
            string message = "百家号 CDN 图片地址已复制。";
            if (!saved) message += "链接未能保存到本地。";
            TryClipboard(() => Clipboard.SetText(link.AbsoluteUri), message);
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        catch (Exception error) when (!operation.IsCancellationRequested &&
            error is HttpRequestException or OperationCanceledException or FormatException)
        { SetStatus("百家号图片链接检查失败，可重新尝试。", true); }
        finally
        {
            if (sharingImage == operation) sharingImage = null;
        }
    }

    private async Task UsePublicImageLinkAsync(CaptureEntry entry, bool showQrCode)
    {
        if (sharingImage is not null) return;
        using var operation = new CancellationTokenSource();
        sharingImage = operation;
        string? cookie = null;
        try
        {
            if (showQrCode && !entry.HasToutiao)
            {
                if (entry.CanUploadToutiao)
                {
                    if (ToutiaoSession.Load() is null)
                    {
                        SetStatus("请先登录头条号，登录后再生成图片二维码。");
                        await OpenToutiaoAsync();
                        return;
                    }
                    QueueUploads([entry], UploadTargets.Toutiao, offerLogin: false);
                }
                await entry.UploadFinished.WaitAsync(operation.Token);
                operation.Token.ThrowIfCancellationRequested();
                if (!entry.HasToutiao) return;
            }
            if (entry.Record.CdnCandidates.Length == 0)
            {
                SetStatus(entry.HasToutiao ? "头条接口未返回可验证的图片地址。"
                    : "请先将这张图片上传到头条。", true);
                return;
            }
            SetStatus("正在检查头条图片的公开访问…");
            if (entry.Record.OpenImageLink is { } existing)
            {
                var (accessible, _) = await ImageLinks.CheckPublicImageAsync(existing, operation.Token, entry.Record.GifFrameCount);
                operation.Token.ThrowIfCancellationRequested();
                if (accessible)
                {
                    UseVerifiedImageLink(entry, existing, showQrCode);
                    return;
                }
                cookie = ToutiaoSession.Load();
                if (cookie is null)
                {
                    SetStatus("原公开链接暂不可用，请登录头条后按原地址续期。", true);
                    return;
                }
                if (FindRegisteredImage(entry.Record, existing) is not { } originalImage)
                {
                    SetStatus("原公开链接缺少对应素材标识，无法按原地址续期。", true);
                    return;
                }
                SetStatus("正在续期头条公开链接，保留原地址…");
                await ToutiaoApi.RenewOpenImageLinksAsync([(originalImage, existing)], cookie, operation.Token);
                var (restored, restoreError) = await ImageLinks.CheckPublicImageAsync(existing, operation.Token,
                    entry.Record.GifFrameCount);
                operation.Token.ThrowIfCancellationRequested();
                if (!restored)
                {
                    SetStatus($"原公开链接续期后未通过匿名检查。{restoreError}", true);
                    return;
                }
                entry.Record = entry.Record with { OpenImageRenewedAt = DateTimeOffset.UtcNow };
                UseVerifiedImageLink(entry, existing, showQrCode);
                return;
            }
            var (publicLink, error) = await ImageLinks.FindPublicCdnAsync(entry.Record.CdnCandidates, operation.Token, entry.Record.GifFrameCount);
            operation.Token.ThrowIfCancellationRequested();
            entry.Verified = publicLink is not null;
            if (publicLink is not null)
            {
                entry.Record = entry.Record with { Direct = publicLink };
                UseVerifiedImageLink(entry, publicLink, showQrCode);
                return;
            }
            if (entry.Record.CdnCandidates.FirstOrDefault(url => url.IdnHost == "image-tt-private.toutiao.com") is not { } privateImage)
            {
                SetStatus($"未取得可外链的头条图片地址。{error}", true);
                return;
            }
            cookie = ToutiaoSession.Load();
            if (cookie is null)
            {
                SetStatus(showQrCode ? "请先登录头条号，再生成图片二维码。"
                    : "请先登录头条号，再复制公开图片链接。", true);
                if (showQrCode) await OpenToutiaoAsync();
                return;
            }
            SetStatus("正在向头条登记公开图片链接…");
            Uri registered = await ToutiaoApi.CreateOpenImageLinkAsync(privateImage, cookie, operation.Token);
            var (verified, openError) = await ImageLinks.CheckPublicImageAsync(registered, operation.Token, entry.Record.GifFrameCount);
            operation.Token.ThrowIfCancellationRequested();
            if (!verified)
            {
                SetStatus($"头条公开图片链接未通过匿名检查。{openError}", true);
                return;
            }
            entry.Record = entry.Record with { OpenImageLink = registered, OpenImageRenewedAt = DateTimeOffset.UtcNow };
            UseVerifiedImageLink(entry, registered, showQrCode);
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        catch (ToutiaoApiException error) when (!operation.IsCancellationRequested)
        {
            if (error.Expired && cookie is not null) ClearExpiredSession(cookie);
            SetStatus(error.Message, true);
        }
        catch (Exception error) when (!operation.IsCancellationRequested &&
            error is HttpRequestException or OperationCanceledException or JsonException or FormatException)
        { SetStatus("头条公开图片链接生成失败，可重新尝试。", true); }
        finally
        {
            if (sharingImage == operation) sharingImage = null;
        }
    }

    private void UseVerifiedImageLink(CaptureEntry entry, Uri link, bool showQrCode)
    {
        bool saved = TrySaveCapture(entry);
        if (showQrCode)
        {
            SetStatus(saved ? "图片公开链接已验证。" : "图片公开链接已验证，链接未能保存到本地。", !saved);
            ShowQrCode(Path.GetFileNameWithoutExtension(entry.Filename) + "-二维码.png", link);
            return;
        }
        string message = ImageLinks.IsOpenImageUri(link) ? "头条公开图片链接已复制。" : "头条 CDN 图片地址已复制。";
        if (!saved) message += "链接未能保存到本地。";
        TryClipboard(() => Clipboard.SetText(link.AbsoluteUri), message);
    }

    private void UpdateActions()
    {
        if (batchSelecting)
        {
            RefreshBatchSelectionUi();
            return;
        }
        batchButton.Text = "批量上传";
        batchButton.Enabled = captures.Any(entry => entry.CanUploadAny(BatchCandidateTargets()));
        deleteButton.Text = "批量删除";
        deleteButton.Visible = true;
        deleteButton.Enabled = captures.Any(entry => !entry.IsBusy);
    }

    private bool TryClipboard(Action copy, string success, string failure = "暂时无法写入剪贴板，请重试。")
    {
        try
        {
            copy();
            SetStatus(success);
            return true;
        }
        catch (Exception error) when (error is ExternalException or OutOfMemoryException)
        {
            SetStatus(failure, true);
            return false;
        }
    }

    private void StartAds()
    {
        adRefreshTimer.Tick += (_, _) => _ = RefreshAdsAsync(initialLoad: false);
        adRefreshTimer.Start();
        _ = RefreshAdsAsync(initialLoad: true);
    }

    private async Task RefreshAdsAsync(bool initialLoad)
    {
        if (IsDisposed || Disposing || adLoading is not null) return;
        using var cts = new CancellationTokenSource();
        adLoading = cts;
        var token = cts.Token;
        try
        {
            if (initialLoad && AdService.LoadCachedConfig() is { HasAnyContent: true } cached)
            {
                textAdBar.ApplyConfig(cached);
                var cachedBanners = await Task.Run(() => AdService.LoadBannersAsync(cached.Images, preferCacheOnly: true, token), token);
                if (!IsDisposed && !Disposing) imageAdBanner.ApplyBanners(cached, cachedBanners);
                else foreach (var b in cachedBanners) b.Dispose();
            }

            var (fetchStatus, remoteConfig) = await AdService.FetchRemoteConfigAsync(token);
            token.ThrowIfCancellationRequested();
            if (IsDisposed || Disposing) return;

            if (fetchStatus == AdFetchStatus.Loaded)
            {
                textAdBar.ApplyConfig(remoteConfig);
                var banners = remoteConfig is { Enabled: true, Images.Length: > 0 }
                    ? await AdService.LoadBannersAsync(remoteConfig.Images, preferCacheOnly: false, token)
                    : new List<LoadedAdBanner>();
                if (!IsDisposed && !Disposing) imageAdBanner.ApplyBanners(remoteConfig, banners);
                else foreach (var b in banners) b.Dispose();
            }
            else if (fetchStatus == AdFetchStatus.NoAdsPublished)
            {
                textAdBar.ApplyConfig(null);
                imageAdBanner.ApplyBanners(null, new List<LoadedAdBanner>());
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { }
        finally
        {
            if (adLoading == cts) adLoading = null;
        }
    }

    private void HandleAdClick(string? url, string? copyText)
    {
        if (!string.IsNullOrWhiteSpace(copyText))
        {
            string val = copyText.Trim();
            TryClipboard(() => Clipboard.SetText(val), $"已复制：{val}");
        }
        if (TextAdItem.SafeHttpUri(url) is { } uri)
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
            catch (Exception error) when (error is Win32Exception or InvalidOperationException)
            {
                SetStatus("无法打开链接，请检查系统默认浏览器设置。", true);
            }
        }
    }

    private void StopAds()
    {
        adRefreshTimer.Dispose();
        adLoading?.Cancel();
        adLoading = null;
    }

    private void SetStatus(string message, bool error = false)
    {
        status.Text = message;
        status.ForeColor = error ? Theme.Error : Theme.Muted;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            StopAds();
            StopUpdates();
            StopOpenImageRenewal();
            trayIcon.Visible = false;
            trayIcon.Dispose();
            trayMenu.Dispose();
            foreach (var editor in openEditors.Values.ToArray())
                if (!editor.IsDisposed) editor.Dispose();
            openEditors.Clear();
            lanzouUploadDialog?.Dispose();
            WebViewImageDecoder.Shutdown();
            toutiao?.Dispose();
            toast.Dispose();
            uploading?.Cancel();
            uploading = null;
            sharingImage?.Cancel();
            sharingImage = null;
            thumbnailMenu.Dispose();
            hints.Dispose();
        }
        base.Dispose(disposing);
    }
}
