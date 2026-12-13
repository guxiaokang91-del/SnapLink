using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;

namespace SnapLink;

internal sealed class HelpWindow : Form
{
    private readonly RichTextBox guide = new()
    {
        Dock = DockStyle.Fill, ReadOnly = true, BackColor = Color.White, DetectUrls = false,
        ScrollBars = RichTextBoxScrollBars.Vertical, AccessibleName = "使用说明"
    };

    internal HelpWindow(KeySettings keys)
    {
        Text = "使用帮助";
        ClientSize = new Size(680, 550);
        MinimumSize = new Size(490, 370);
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = Theme.Body;
        BackColor = Theme.Background;
        ShowInTaskbar = false;
        MinimizeBox = false;

        WriteSection("截图与快捷键", $"""
            全屏截图　{keys.Full}
            区域截图　{keys.Region}
            长截图　　{keys.LongCapture}
            网页长图　{keys.WebCapture}
            图片识字　{keys.TextRecognition}
            在主窗口右上角「设置」中可修改快捷键。框选时按 Esc 取消。
            """);
        WriteSection("预览、编辑与本地记录", """
            全屏和区域截图完成后会自动复制图片，可切换到 QQ、微信或支持图片的编辑框按 Ctrl + V 粘贴。
            截图后会弹出独立编辑窗口，可裁剪、添加文字、画笔和矩形，也可以撤销和重做。修改后点击「保存并上传」（或按 Ctrl + S）会保存并按当前上传平台设置自动上传。
            点击缩略图可再次打开编辑，右键可复制图片或保存 PNG。截图、导入图片和上传记录会保存在本机，重开软件后可继续使用。
            """);
        WriteSection("删除列表图片", """
            右键缩略图选择「删除图片」，或让缩略图获得焦点后按 Delete，可删除单张图片。点击「批量删除」后勾选图片，再点「删除已选」确认。
            已上传和未上传的图片均可删除，正在等待或上传的图片暂不可删除。删除后本地记录不会在重启时恢复，软件保存的图片副本也会清理；拖入的原始文件和平台上的图片会保留。
            """);
        WriteSection("图片识字与二维码", """
            使用识字快捷键可框选屏幕区域。在编辑窗口按同一快捷键，可直接识别当前图片。识字在本机完成，支持简体中文和英文。
            识别出文字后，可在结果下方选择目标语言并点「一键翻译」（对接 www.srzxkj.com/bdfy 翻译接口，需联网），译文可一键复制。
            右键缩略图可识别二维码或为图片生成扫码地址。也可点主窗口右上角「生成二维码」，输入文字或网址。
            """);
        WriteSection("头条上传与图片分享", """
            首次使用时点击「头条登录」。登录状态加密保存在本机。登录后，可拖入多张图片自动上传，也可以右键上传或点击「批量上传」。成功上传的缩略图带星标。
            拖入已有 GIF 文件会保留原始动画并按 GIF 上传。编辑窗口显示首帧，保存修改会新建 PNG。
            右键可复制头条公开图片链接，或生成扫码打开这张图片的二维码。原链接到期时可点「续期公开链接（地址不变）」，已分享的地址和二维码保持不变。
            软件启动时会续期已保存的公开链接，运行期间每隔 6 小时自动续期，隐藏到托盘后仍会执行。需要网络和有效的头条登录；完全退出软件或电脑关机期间不会续期，重新打开后会尝试恢复。此功能不等于永久 CDN 地址。
            """);
        WriteSection("百家号上传、勾选批量与平台设置", """
            点击「百家号登录」可直接粘贴已登录 baijiahao.baidu.com 的 Cookie（无需打开网页登录窗口），验证通过后加密保存在本机。百家号同样支持 PNG、JPEG 与 GIF 动图原图上传。
            点击「批量上传」后，图片列表会显示勾选框，仅上传勾选的图片；同一张图片已上传过的平台会自动跳过、只补传未上传的平台。直接拖入新图片时仍按当前平台设置自动上传。
            在「设置」中可选择默认上传平台（默认全选上传全部已登录平台，也可单独勾选只传头条号或只传百度百家号）。
            """);
        WriteSection("托盘与开机自启动", """
            点击主窗口右上角的 × 会隐藏到任务栏托盘。双击托盘图标恢复窗口，右键点「退出」结束程序。
            在「设置」中勾选「开机自启动」并保存，软件会在当前 Windows 用户登录时打开。
            """);
        WriteSection("软件更新与匿名统计", """
            软件内置服务器与网盘双通道自动更新，启动及运行期间会自动检查新版；发现新版时自动下载，并在当前操作结束后替换重启。
            也可在下方点击「检查更新」手动检测。
            为统计软件使用人数与版本分布，软件启动时会向更新服务器发送随机生成的匿名设备编号、当前版本号及 Windows 系统大版本，不收集任何个人身份、账号 Cookie 或截图内容。
            """);
        guide.Select(0, 0);

        var layout = Theme.Grid();
        layout.Padding = new Padding(14);
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 46));
        layout.Controls.Add(guide, 0, 0);
        var actions = Theme.Flow();
        actions.Padding = new Padding(0, 8, 0, 0);
        actions.Controls.Add(Theme.Button("版权信息", () =>
        {
            using var window = new CopyrightWindow();
            window.ShowDialog(this);
        }));
        actions.Controls.Add(Theme.Button("检查更新", () => DialogResult = DialogResult.Retry));
        var close = Theme.Button("关闭", Close);
        CancelButton = close;
        actions.Controls.Add(close);
        layout.Controls.Add(actions, 0, 1);
        Controls.Add(layout);
        ActiveControl = close;
    }

    private void WriteSection(string title, string body)
    {
        guide.Select(guide.TextLength, 0);
        guide.SelectionFont = Theme.Heading;
        guide.SelectionColor = Theme.Ink;
        guide.SelectedText = title + Environment.NewLine;
        guide.Select(guide.TextLength, 0);
        guide.SelectionFont = Theme.Body;
        guide.SelectionColor = Theme.Ink;
        guide.SelectedText = body.ReplaceLineEndings() + Environment.NewLine + Environment.NewLine;
    }
}

internal sealed class CopyrightWindow : Form
{
    private readonly string licenseDirectory = Path.Combine(AppContext.BaseDirectory, "Licenses");
    private readonly Label status = Theme.Label("", Theme.Muted);

    internal CopyrightWindow()
    {
        Text = "版权信息";
        ClientSize = new Size(540, 350);
        MinimumSize = new Size(430, 330);
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = Theme.Body;
        BackColor = Theme.Background;
        ShowInTaskbar = false;
        MinimizeBox = false;

        string? copyright = typeof(CopyrightWindow).Assembly.GetCustomAttribute<AssemblyCopyrightAttribute>()?.Copyright;
        var layout = Theme.Grid();
        layout.Padding = new Padding(18);
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 31));
        layout.Controls.Add(Theme.Label("截图与外链（SnapLink）", font: Theme.Heading), 0, 0);
        layout.Controls.Add(Theme.Label($"版本 {Application.ProductVersion.Split('+')[0]}", Theme.Muted), 0, 1);

        int row = 2;
        if (!string.IsNullOrWhiteSpace(copyright))
        {
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 29));
            layout.Controls.Add(Theme.Label(copyright), 0, row++);
        }
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        layout.Controls.Add(Theme.Label("第三方组件许可", font: Theme.Heading), 0, row++);
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.Controls.Add(new TextBox
        {
            Text = """
                ZXing.Net、RapidOcrNet、PaddleOCR　Apache 2.0
                ONNX Runtime、SkiaSharp、Velopack　MIT
                .NET　MIT
                Microsoft Edge WebView2　Microsoft 软件许可条款
                """.ReplaceLineEndings(),
            Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, BackColor = Color.White,
            ScrollBars = ScrollBars.Vertical, AccessibleName = "第三方组件许可列表"
        }, 0, row++);

        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 29));
        status.Text = "发布包的 Licenses 文件夹包含许可证和第三方声明。";
        layout.Controls.Add(status, 0, row++);
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 43));
        var actions = Theme.Flow();
        var licenses = Theme.Button("查看许可证", OpenLicenses);
        licenses.Enabled = Directory.Exists(licenseDirectory);
        var close = Theme.Button("关闭", Close);
        CancelButton = close;
        actions.Controls.AddRange([licenses, close]);
        layout.Controls.Add(actions, 0, row);
        Controls.Add(layout);
        ActiveControl = close;
    }

    private void OpenLicenses()
    {
        try { Process.Start(new ProcessStartInfo(licenseDirectory) { UseShellExecute = true }); }
        catch (Exception error) when (error is Win32Exception or IOException or InvalidOperationException)
        { status.Text = "无法打开许可证文件夹。请确认已完整解压。"; }
    }
}
