namespace SnapLink;

internal sealed class CaptureToast : Form
{
    private readonly Label title = Theme.Label("", Color.White, Theme.Heading);
    private readonly Label detail = Theme.Label("", Color.Gainsboro);
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 2100 };

    public CaptureToast()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.Dpi;
        BackColor = Theme.Canvas;
        ClientSize = new Size(270, 77);
        var layout = Theme.Grid();
        layout.Padding = new Padding(16, 8, 11, 8);
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 53));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 47));
        layout.Controls.Add(title, 0, 0);
        layout.Controls.Add(detail, 0, 1);
        Controls.Add(layout);
        timer.Tick += (_, _) => Dismiss();
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            const int noActivate = 0x08000000;
            var parameters = base.CreateParams;
            parameters.ExStyle |= noActivate;
            return parameters;
        }
    }

    internal void Announce(CaptureMode mode, Size pixels, bool copied)
    {
        title.Text = mode == CaptureMode.Full ? "全屏截图成功" : "区域截图成功";
        detail.Text = copied ? $"{pixels.Width} × {pixels.Height} · Ctrl + V 粘贴" : "已保存到列表 · 剪贴板暂不可用";
        var workArea = Screen.FromPoint(Cursor.Position).WorkingArea;
        Location = new Point(workArea.Right - Width - 18, workArea.Bottom - Height - 16);
        Show();
        timer.Stop();
        timer.Start();
    }

    internal void Dismiss()
    {
        timer.Stop();
        Hide();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) timer.Dispose();
        base.Dispose(disposing);
    }
}
