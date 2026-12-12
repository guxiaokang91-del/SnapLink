using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;

namespace SnapLink;

internal sealed class RecognitionDialog : Form
{
    private Bitmap? input;
    private readonly RecognitionKind kind;

    // 非模态、独立的识别结果窗口：可与主窗口、编辑窗口自由切换，不会触发模态警告音
    internal static void Open(Bitmap image, RecognitionKind kind)
    {
        var dialog = new RecognitionDialog(image, kind);
        dialog.FormClosed += (_, _) => dialog.Dispose();
        dialog.Show();
        dialog.Activate();
    }
    private readonly Label status = Theme.Label("正在识别…", Theme.Muted);
    private readonly TextBox result = new()
    {
        Dock = DockStyle.Fill, Multiline = true, ScrollBars = ScrollBars.Vertical,
        ReadOnly = true, BackColor = Color.White, AccessibleName = "识别结果"
    };
    private readonly Button copy;
    private readonly ComboBox targetLanguage = new()
    {
        DropDownStyle = ComboBoxStyle.DropDownList, Width = 130, Margin = new Padding(0, 4, 10, 0),
        AccessibleName = "翻译目标语言"
    };
    private readonly ModernToolButton translateButton;
    private readonly ModernToolButton copyTranslation;
    private readonly TextBox translation = new()
    {
        Dock = DockStyle.Fill, Multiline = true, ScrollBars = ScrollBars.Vertical,
        ReadOnly = true, BackColor = Color.White, AccessibleName = "翻译结果"
    };
    private CancellationTokenSource? translating;

    internal RecognitionDialog(Bitmap image, RecognitionKind kind)
    {
        input = image;
        this.kind = kind;
        bool canTranslate = kind == RecognitionKind.Text;
        Text = kind == RecognitionKind.QrCode ? "识别二维码" : "图片识字";
        ClientSize = canTranslate ? new Size(680, 600) : new Size(620, 400);
        MinimumSize = canTranslate ? new Size(520, 480) : new Size(430, 290);
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = Theme.Body;
        BackColor = Theme.Background;
        ShowInTaskbar = true;
        MinimizeBox = true;

        var layout = Theme.Grid();
        layout.Padding = new Padding(14);
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, canTranslate ? 42 : 0));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, canTranslate ? 100 : 0));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 43));
        copy = Theme.Button("复制结果", Copy, primary: true);
        copy.Enabled = false;
        result.TextChanged += (_, _) => copy.Enabled = !string.IsNullOrWhiteSpace(result.Text);
        var close = Theme.Button("关闭", Close);
        CancelButton = close;
        var actions = Theme.Flow();
        actions.Padding = new Padding(0, 6, 0, 0);
        actions.Controls.AddRange([copy, close]);
        layout.Controls.Add(status, 0, 0);
        layout.Controls.Add(result, 0, 1);
        translateButton = new ModernToolButton("一键翻译", EditorIcon.Globe, () => _ = TranslateAsync(), primary: true)
        { Enabled = false, Margin = new Padding(0, 2, 8, 0) };
        copyTranslation = new ModernToolButton("复制译文", EditorIcon.Check, CopyTranslation)
        { Enabled = false, Margin = new Padding(0, 2, 0, 0) };
        if (canTranslate)
        {
            foreach (var (name, _) in TranslationClient.TargetLanguages) targetLanguage.Items.Add(name);
            targetLanguage.SelectedIndex = 0;
            result.TextChanged += (_, _) =>
            {
                translateButton.Enabled = !string.IsNullOrWhiteSpace(result.Text) && translating is null;
                if (!string.IsNullOrWhiteSpace(result.Text) && translation.Text.Length == 0)
                    SelectGuessedTarget();
            };
            translation.TextChanged += (_, _) => copyTranslation.Enabled = !string.IsNullOrWhiteSpace(translation.Text);
            var translateBar = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill, WrapContents = false, Margin = Padding.Empty, Padding = new Padding(0, 4, 0, 0)
            };
            translateBar.Controls.Add(new Label
            {
                Text = "翻译成", AutoSize = true, ForeColor = Theme.Muted, Margin = new Padding(0, 8, 6, 0)
            });
            translateBar.Controls.AddRange([targetLanguage, translateButton, copyTranslation]);
            layout.Controls.Add(translateBar, 0, 2);
            layout.Controls.Add(translation, 0, 3);
        }
        layout.Controls.Add(actions, 0, 4);
        Controls.Add(layout);
        Shown += async (_, _) => await RecognizeAsync();
    }

    private async Task RecognizeAsync()
    {
        if (input is not { } image) return;
        input = null;
        try
        {
            string text = await Task.Run(() =>
            {
                using (image) return ImageRecognition.Read(image, kind);
            });
            if (IsDisposed || !Visible) return;
            result.ReadOnly = kind == RecognitionKind.QrCode;
            result.Text = text;
            status.Text = string.IsNullOrWhiteSpace(text)
                ? kind == RecognitionKind.QrCode ? "没有识别到二维码。" : "没有识别到文字。"
                : "识别完成。";
        }
        catch (Exception error) when (error is DllNotFoundException or FileNotFoundException
            or EntryPointNotFoundException or BadImageFormatException or TypeInitializationException or OnnxRuntimeException)
        {
            if (!IsDisposed && Visible) status.Text = "图片识字组件加载失败。请确认已完整解压软件。";
        }
        catch (Exception error) when (error is ArgumentException or ExternalException or
            InvalidOperationException or IOException or OutOfMemoryException)
        {
            if (!IsDisposed && Visible) status.Text = "无法识别这张图片。";
        }
    }

    private void Copy()
    {
        try
        {
            Clipboard.SetText(result.Text);
            status.Text = "结果已复制。";
        }
        catch (ExternalException) { status.Text = "剪贴板正被占用，请重试。"; }
    }

    private void SelectGuessedTarget()
    {
        string code = TranslationClient.GuessTargetLanguage(result.Text);
        int index = Array.FindIndex(TranslationClient.TargetLanguages, item => item.Code == code);
        if (index >= 0) targetLanguage.SelectedIndex = index;
    }

    private async Task TranslateAsync()
    {
        string text = result.Text;
        if (string.IsNullOrWhiteSpace(text) || translating is not null) return;
        using var operation = new CancellationTokenSource();
        translating = operation;
        translateButton.Enabled = false;
        translateButton.Text = "翻译中…";
        status.Text = "正在翻译…";
        try
        {
            string code = TranslationClient.TargetLanguages[Math.Max(0, targetLanguage.SelectedIndex)].Code;
            string translated = await TranslationClient.TranslateAsync(text, code, operation.Token,
                (finished, total) => BeginInvoke(() =>
                {
                    if (total > 1 && translating is not null) status.Text = $"正在翻译…（{finished}/{total}）";
                }));
            if (IsDisposed) return;
            translation.Text = translated;
            status.Text = string.IsNullOrWhiteSpace(translated) ? "翻译接口没有返回内容。" : "翻译完成。";
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        catch (TranslationException error)
        {
            if (!IsDisposed) status.Text = error.Message;
        }
        finally
        {
            translating = null;
            if (!IsDisposed)
            {
                translateButton.Text = "一键翻译";
                translateButton.Enabled = !string.IsNullOrWhiteSpace(result.Text);
            }
        }
    }

    private void CopyTranslation()
    {
        try
        {
            Clipboard.SetText(translation.Text);
            status.Text = "译文已复制。";
        }
        catch (ExternalException) { status.Text = "剪贴板正被占用，请重试。"; }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            translating?.Cancel();
            input?.Dispose();
        }
        base.Dispose(disposing);
    }
}

internal sealed class QrCodeDialog : Form
{
    private readonly TextBox input = new()
    {
        Dock = DockStyle.Fill, Multiline = true, ScrollBars = ScrollBars.Vertical,
        AccessibleName = "文字或网址"
    };
    private readonly PictureBox preview = new()
    {
        Dock = DockStyle.Fill, BackColor = Color.White, SizeMode = PictureBoxSizeMode.Zoom,
        AccessibleName = "二维码预览"
    };
    private readonly Label status = Theme.Label("输入文字或网址。", Theme.Muted);
    private readonly Button generate;
    private readonly Button copy;
    private readonly Button add;
    private readonly Uri? imageLink;

    internal Bitmap CodeImage => (Bitmap)preview.Image!;

    internal QrCodeDialog(Uri? imageLink = null)
    {
        this.imageLink = imageLink;
        Text = imageLink is null ? "生成二维码" : "图片二维码";
        ClientSize = new Size(480, 560);
        MinimumSize = new Size(390, 440);
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = Theme.Body;
        BackColor = Theme.Background;
        ShowInTaskbar = false;
        MinimizeBox = false;

        var layout = Theme.Grid();
        layout.Padding = new Padding(14);
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 76));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 27));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 43));
        generate = Theme.Button("生成", Generate, primary: true);
        copy = Theme.Button("复制二维码", Copy, primary: imageLink is not null);
        add = Theme.Button("加入截图列表", () => DialogResult = DialogResult.OK);
        generate.Enabled = false;
        copy.Enabled = false;
        add.Enabled = false;
        input.TextChanged += (_, _) =>
        {
            generate.Enabled = !string.IsNullOrWhiteSpace(input.Text);
            ClearPreview();
            status.Text = "输入文字或网址。";
        };
        var close = Theme.Button("关闭", Close);
        CancelButton = close;
        var actions = Theme.Flow();
        actions.Padding = new Padding(0, 6, 0, 0);
        actions.Controls.AddRange([generate, copy, add, close]);
        layout.Controls.Add(input, 0, 0);
        layout.Controls.Add(status, 0, 1);
        layout.Controls.Add(preview, 0, 2);
        layout.Controls.Add(actions, 0, 3);
        Controls.Add(layout);
        ActiveControl = input;
        if (imageLink is not null)
        {
            input.AccessibleName = "图片公开链接";
            input.Text = imageLink.AbsoluteUri;
            input.ReadOnly = true;
            generate.Visible = false;
            Generate();
        }
    }

    private void Generate()
    {
        ClearPreview();
        try
        {
            preview.Image = ImageRecognition.CreateQrCode(input.Text);
            copy.Enabled = true;
            add.Enabled = true;
            status.Text = imageLink is null ? "二维码已生成。"
                : ImageLinks.IsOpenImageUri(imageLink) ? "扫码打开图片。头条链接到期后可重新生成。" : "扫码打开图片。";
        }
        catch (Exception error) when (error is ZXing.WriterException or ArgumentException or ExternalException
            or OutOfMemoryException)
        {
            status.Text = imageLink is null ? "无法生成二维码，请缩短内容后再试。"
                : "无法为这个图片链接生成二维码。";
        }
    }

    private void Copy()
    {
        if (preview.Image is not { } image) return;
        try
        {
            Clipboard.SetImage(image);
            status.Text = "二维码已复制。";
        }
        catch (ExternalException) { status.Text = "剪贴板正被占用，请重试。"; }
    }

    private void ClearPreview()
    {
        var image = preview.Image;
        preview.Image = null;
        image?.Dispose();
        copy.Enabled = false;
        add.Enabled = false;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) preview.Image?.Dispose();
        base.Dispose(disposing);
    }
}
