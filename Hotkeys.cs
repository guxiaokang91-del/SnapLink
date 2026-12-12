using System.Runtime.InteropServices;
using System.Text.Json;

namespace SnapLink;

internal enum CaptureMode { Full, Region, TextRecognition, LongCapture, WebCapture }

internal readonly record struct Shortcut(uint Modifiers, Keys Key)
{
    public static Shortcut FromKey(Keys data) => new(
        ((data & Keys.Alt) != 0 ? 1u : 0u) |
        ((data & Keys.Control) != 0 ? 2u : 0u) |
        ((data & Keys.Shift) != 0 ? 4u : 0u), data & Keys.KeyCode);

    public bool IsValid => Key is >= Keys.A and <= Keys.Z or >= Keys.D0 and <= Keys.D9
        or >= Keys.F1 and <= Keys.F12 && (Modifiers & 3) != 0 && Modifiers <= 7;

    public override string ToString() =>
        ((Modifiers & 2) != 0 ? "Ctrl + " : "") +
        ((Modifiers & 1) != 0 ? "Alt + " : "") +
        ((Modifiers & 4) != 0 ? "Shift + " : "") +
        (Key is >= Keys.D0 and <= Keys.D9 ? ((char)Key).ToString() : Key.ToString());
}

internal sealed record KeySettings(Shortcut Full, Shortcut Region, Shortcut TextRecognition)
{
    internal static string DirectoryPath { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SnapLink");
    private static string SettingsPath => Path.Combine(DirectoryPath, "hotkeys.json");

    public Shortcut LongCapture { get; init; } = new(6, Keys.F11);
    public Shortcut WebCapture { get; init; } = new(6, Keys.F12);
    public bool UploadToutiao { get; init; } = true;
    public bool UploadBaijiahao { get; init; } = true;
    internal bool HasUploadTarget => UploadToutiao || UploadBaijiahao;

    public static KeySettings Default { get; } = new(new(6, Keys.F9), new(6, Keys.F10), new(6, Keys.F8));

    internal bool IsValid
    {
        get
        {
            var keys = new[] { Full, Region, TextRecognition, LongCapture, WebCapture };
            return keys.All(k => k.IsValid) && keys.Distinct().Count() == keys.Length && HasUploadTarget;
        }
    }

    internal (Shortcut Key, CaptureMode Mode)[] Bindings() =>
    [
        (Full, CaptureMode.Full),
        (Region, CaptureMode.Region),
        (LongCapture, CaptureMode.LongCapture),
        (WebCapture, CaptureMode.WebCapture),
        (TextRecognition, CaptureMode.TextRecognition)
    ];

    internal Shortcut For(CaptureMode mode) => mode switch
    {
        CaptureMode.Full => Full,
        CaptureMode.Region => Region,
        CaptureMode.LongCapture => LongCapture,
        CaptureMode.WebCapture => WebCapture,
        CaptureMode.TextRecognition => TextRecognition,
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };

    public static KeySettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath) &&
                JsonSerializer.Deserialize<KeySettings>(File.ReadAllText(SettingsPath)) is { } settings)
            {
                if (!settings.HasUploadTarget)
                    settings = settings with { UploadToutiao = true, UploadBaijiahao = true };
                if (settings.IsValid) return settings;
                if (settings.Full.IsValid && settings.Region.IsValid && settings.Full != settings.Region)
                {
                    var used = new HashSet<Shortcut> { settings.Full, settings.Region };
                    Shortcut Pick(Shortcut candidate, Shortcut[] fallbacks)
                    {
                        if (candidate.IsValid && used.Add(candidate)) return candidate;
                        foreach (var f in fallbacks)
                            if (used.Add(f)) return f;
                        return candidate;
                    }
                    Shortcut textKey = Pick(settings.TextRecognition, [Default.TextRecognition, new(6, Keys.F7), new(6, Keys.F6), new(6, Keys.F5)]);
                    Shortcut longKey = Pick(settings.LongCapture, [Default.LongCapture, new(6, Keys.F7), new(6, Keys.F6), new(6, Keys.F5), new(6, Keys.F4)]);
                    Shortcut webKey = Pick(settings.WebCapture, [Default.WebCapture, new(6, Keys.F6), new(6, Keys.F5), new(6, Keys.F4), new(6, Keys.F3)]);
                    return settings with { TextRecognition = textKey, LongCapture = longKey, WebCapture = webKey };
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            // A missing or damaged settings file can be replaced from the settings window.
        }
        return Default;
    }

    public void Save()
    {
        Directory.CreateDirectory(DirectoryPath);
        string temporary = SettingsPath + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(this));
        File.Move(temporary, SettingsPath, overwrite: true);
    }
}

internal sealed class HotkeyRegistration(nint handle) : IDisposable
{
    public const int Message = 0x0312;
    private int nextId;
    private Dictionary<Shortcut, (int Id, CaptureMode Mode)> active = new();

    public string? RegisterAvailable(KeySettings keys)
    {
        var unavailable = new List<Shortcut>();
        foreach (var (key, mode) in keys.Bindings())
        {
            int id = Register(key);
            if (id == 0) unavailable.Add(key);
            else active.Add(key, (id, mode));
        }
        return unavailable.Count == 0 ? null : $"快捷键 {string.Join("、", unavailable)} 被占用，可在「设置」中更改。";
    }

    public bool TryApply(KeySettings keys, Func<string?> save, out string error)
    {
        if (!keys.IsValid)
        {
            error = "请为全屏截图、区域截图、长截图、网页长图和图片识字设置不同的快捷键。";
            return false;
        }

        Dictionary<Shortcut, (int Id, CaptureMode Mode)> next = new();
        List<int> added = new();
        foreach (var (key, mode) in keys.Bindings())
        {
            int id;
            if (active.TryGetValue(key, out var previous))
            {
                id = previous.Id;
            }
            else
            {
                id = Register(key);
                if (id == 0)
                {
                    Unregister(added);
                    error = $"无法注册 {key}，它可能已被 Windows 或其他程序占用。";
                    return false;
                }
                added.Add(id);
            }
            next.Add(key, (id, mode));
        }

        if (save() is { } saveError)
        {
            Unregister(added);
            error = saveError;
            return false;
        }

        Unregister(active.Where(entry => !next.ContainsKey(entry.Key)).Select(entry => entry.Value.Id));
        active = next;
        error = "";
        return true;
    }

    public CaptureMode? GetMode(int id)
    {
        foreach (var registration in active.Values)
            if (registration.Id == id) return registration.Mode;
        return null;
    }

    public void Dispose() => Unregister(active.Values.Select(entry => entry.Id));

    private int Register(Shortcut key)
    {
        int id = ++nextId;
        return RegisterHotKey(handle, id, key.Modifiers | 0x4000, (uint)key.Key) ? id : 0;
    }

    private void Unregister(IEnumerable<int> ids)
    {
        foreach (int id in ids) UnregisterHotKey(handle, id);
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(nint handle, int id, uint modifiers, uint key);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(nint handle, int id);
}

internal sealed class ShortcutBox : TextBox
{
    public Shortcut Shortcut { get; private set; }

    public ShortcutBox(Shortcut shortcut)
    {
        ReadOnly = true;
        ShortcutsEnabled = false;
        Dock = DockStyle.Fill;
        SetShortcut(shortcut);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        var candidate = Shortcut.FromKey(keyData);
        if (candidate.IsValid)
        {
            SetShortcut(candidate);
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    public void SetShortcut(Shortcut value)
    {
        Shortcut = value;
        Text = value.ToString();
    }
}

internal sealed class SettingsDialog : Form
{
    private readonly ShortcutBox[] fields;
    public KeySettings? Result { get; private set; }

    public SettingsDialog(KeySettings current, bool? startWithWindows, Func<KeySettings, bool?, string?> apply)
    {
        Text = "设置";
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        Font = Theme.Body;
        BackColor = Theme.Background;
        ShowInTaskbar = false;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(540, 475);
        var layout = Theme.Grid(2);
        layout.Padding = new Padding(18);
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 118));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foreach (int height in new[] { 29, 31, 35, 35, 35, 35, 35, 34, 34, 28, 34, 29, 40 })
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
        var full = new ShortcutBox(current.Full) { AccessibleName = "全屏截图快捷键" };
        var region = new ShortcutBox(current.Region) { AccessibleName = "区域截图快捷键" };
        var longCapture = new ShortcutBox(current.LongCapture) { AccessibleName = "长截图快捷键" };
        var webCapture = new ShortcutBox(current.WebCapture) { AccessibleName = "网页长图快捷键" };
        var textRecognition = new ShortcutBox(current.TextRecognition) { AccessibleName = "图片识字快捷键" };
        fields = [full, region, longCapture, webCapture, textRecognition];

        var platformTitle = Theme.Label("上传平台", font: Theme.Heading);
        var platformFlow = Theme.Flow();
        var selectAllPlatforms = new CheckBox
        {
            Text = "全选", Checked = current.UploadToutiao && current.UploadBaijiahao,
            AutoSize = true, Margin = new Padding(0, 6, 18, 0), AccessibleName = "全选上传平台"
        };
        var uploadToutiao = new CheckBox
        {
            Text = "头条号", Checked = current.UploadToutiao,
            AutoSize = true, Margin = new Padding(0, 6, 18, 0), AccessibleName = "上传到头条号"
        };
        var uploadBaijiahao = new CheckBox
        {
            Text = "百度百家号", Checked = current.UploadBaijiahao,
            AutoSize = true, Margin = new Padding(0, 6, 0, 0), AccessibleName = "上传到百度百家号"
        };
        bool syncingPlatforms = false;
        selectAllPlatforms.CheckedChanged += (_, _) =>
        {
            if (syncingPlatforms) return;
            syncingPlatforms = true;
            try
            {
                uploadToutiao.Checked = selectAllPlatforms.Checked;
                uploadBaijiahao.Checked = selectAllPlatforms.Checked;
            }
            finally { syncingPlatforms = false; }
        };
        void SyncSelectAll(object? sender, EventArgs e)
        {
            if (syncingPlatforms) return;
            syncingPlatforms = true;
            try { selectAllPlatforms.Checked = uploadToutiao.Checked && uploadBaijiahao.Checked; }
            finally { syncingPlatforms = false; }
        }
        uploadToutiao.CheckedChanged += SyncSelectAll;
        uploadBaijiahao.CheckedChanged += SyncSelectAll;
        platformFlow.Controls.AddRange([selectAllPlatforms, uploadToutiao, uploadBaijiahao]);
        var platformHint = Theme.Label("默认全选（上传全部已登录平台）；可单选指定只传其中一个平台。", Theme.Muted);

        var startup = new CheckBox
        {
            Text = "开机自启动", Checked = startWithWindows == true, Enabled = startWithWindows.HasValue,
            AutoSize = true, Anchor = AnchorStyles.Left, AccessibleDescription = "登录 Windows 后自动打开软件"
        };
        var title = Theme.Label("快捷键", font: Theme.Heading);
        var help = Theme.Label("点击输入框，再按 Ctrl 或 Alt 加字母、数字或 F1–F12。", Theme.Muted);
        string startupError = startWithWindows.HasValue ? "" : "无法读取开机自启动设置。";
        var status = Theme.Label(startupError, Theme.Error);
        layout.Controls.Add(title, 0, 0);
        layout.SetColumnSpan(title, 2);
        layout.Controls.Add(help, 0, 1);
        layout.SetColumnSpan(help, 2);
        layout.Controls.Add(Theme.Label("全屏截图"), 0, 2);
        layout.Controls.Add(full, 1, 2);
        layout.Controls.Add(Theme.Label("区域截图"), 0, 3);
        layout.Controls.Add(region, 1, 3);
        layout.Controls.Add(Theme.Label("长截图"), 0, 4);
        layout.Controls.Add(longCapture, 1, 4);
        layout.Controls.Add(Theme.Label("网页长图"), 0, 5);
        layout.Controls.Add(webCapture, 1, 5);
        layout.Controls.Add(Theme.Label("图片识字"), 0, 6);
        layout.Controls.Add(textRecognition, 1, 6);
        layout.Controls.Add(platformTitle, 0, 7);
        layout.SetColumnSpan(platformTitle, 2);
        layout.Controls.Add(Theme.Label("目标平台"), 0, 8);
        layout.Controls.Add(platformFlow, 1, 8);
        layout.Controls.Add(platformHint, 0, 9);
        layout.SetColumnSpan(platformHint, 2);
        layout.Controls.Add(startup, 0, 10);
        layout.SetColumnSpan(startup, 2);
        layout.Controls.Add(status, 0, 11);
        layout.SetColumnSpan(status, 2);
        var buttons = Theme.Flow();
        buttons.Controls.Add(Theme.Button("恢复默认快捷键", () =>
        {
            full.SetShortcut(KeySettings.Default.Full);
            region.SetShortcut(KeySettings.Default.Region);
            longCapture.SetShortcut(KeySettings.Default.LongCapture);
            webCapture.SetShortcut(KeySettings.Default.WebCapture);
            textRecognition.SetShortcut(KeySettings.Default.TextRecognition);
            status.Text = startupError;
        }));
        buttons.Controls.Add(Theme.Button("保存", () =>
        {
            if (!uploadToutiao.Checked && !uploadBaijiahao.Checked)
            {
                status.Text = "请至少勾选一个上传平台（头条号或百度百家号）。";
                return;
            }
            var next = new KeySettings(full.Shortcut, region.Shortcut, textRecognition.Shortcut)
            {
                LongCapture = longCapture.Shortcut,
                WebCapture = webCapture.Shortcut,
                UploadToutiao = uploadToutiao.Checked,
                UploadBaijiahao = uploadBaijiahao.Checked
            };
            string? error = apply(next, startWithWindows.HasValue ? startup.Checked : null);
            if (error is not null) { status.Text = error; return; }
            Result = next;
            DialogResult = DialogResult.OK;
        }, primary: true));
        var cancel = Theme.Button("取消", Close);
        CancelButton = cancel;
        buttons.Controls.Add(cancel);
        layout.Controls.Add(buttons, 0, 12);
        layout.SetColumnSpan(buttons, 2);
        Controls.Add(layout);
        ActiveControl = full;
    }

    public void UseRegistered(Shortcut shortcut)
    {
        fields.FirstOrDefault(field => field.Focused)?.SetShortcut(shortcut);
    }
}
