using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace SnapLink;

internal enum StitchOutcome { Stitched, Unchanged, MaxHeightReached }

internal sealed class LongScreenshotStitcher : IDisposable
{
    private const int MaxTotalHeight = 25000;
    private readonly List<Bitmap> strips = new();
    private Bitmap lastFrame;

    internal int Width => lastFrame.Width;
    internal int TotalHeight { get; private set; }
    internal int FrameCount { get; private set; } = 1;

    internal LongScreenshotStitcher(Bitmap firstFrame)
    {
        lastFrame = (Bitmap)firstFrame.Clone();
        strips.Add((Bitmap)firstFrame.Clone());
        TotalHeight = firstFrame.Height;
    }

    internal StitchOutcome AddFrame(Bitmap next)
    {
        if (next.Width != lastFrame.Width || next.Height != lastFrame.Height)
            return StitchOutcome.Unchanged;
        if (TotalHeight >= MaxTotalHeight)
            return StitchOutcome.MaxHeightReached;

        int h = next.Height;
        int w = next.Width;
        int xStart = Math.Max(0, (int)(w * 0.10));
        int xEnd = Math.Min(w, (int)(w * 0.88));
        if (xEnd - xStart < 16) { xStart = 0; xEnd = w; }

        var rect = new Rectangle(0, 0, w, h);
        var d1 = lastFrame.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        var d2 = next.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try
        {
            int stride1 = d1.Stride;
            int stride2 = d2.Stride;
            byte[] buf1 = new byte[Math.Abs(stride1) * h];
            byte[] buf2 = new byte[Math.Abs(stride2) * h];
            Marshal.Copy(d1.Scan0, buf1, 0, buf1.Length);
            Marshal.Copy(d2.Scan0, buf2, 0, buf2.Length);

            int topSkip = Math.Min(40, h / 12);
            int bottomSkip = Math.Min(24, h / 16);

            // 检查是否未滚动（画面基本一致）
            double zeroDiff = MeanDiff(buf1, stride1, buf2, stride2, 0, topSkip, h - bottomSkip, xStart, xEnd);
            if (zeroDiff < 2.2)
                return StitchOutcome.Unchanged;

            int minShift = Math.Max(8, h / 40);
            int maxShift = Math.Max(minShift + 1, h - topSkip - bottomSkip - 28);
            int bestShift = -1;
            double bestScore = double.MaxValue;

            // 粗搜（步长 4）
            for (int dy = minShift; dy <= maxShift; dy += 4)
            {
                double diff = MeanDiff(buf1, stride1, buf2, stride2, dy, topSkip, h - bottomSkip - dy, xStart, xEnd);
                if (diff < bestScore)
                {
                    bestScore = diff;
                    bestShift = dy;
                }
            }

            // 精搜（±4 像素）
            if (bestShift > 0)
            {
                int lo = Math.Max(minShift, bestShift - 4);
                int hi = Math.Min(maxShift, bestShift + 4);
                for (int dy = lo; dy <= hi; dy++)
                {
                    double diff = MeanDiff(buf1, stride1, buf2, stride2, dy, topSkip, h - bottomSkip - dy, xStart, xEnd);
                    if (diff < bestScore)
                    {
                        bestScore = diff;
                        bestShift = dy;
                    }
                }
            }

            int appendHeight = bestShift > 0 && bestScore < 14.5 ? bestShift : h;
            if (TotalHeight + appendHeight > MaxTotalHeight)
                appendHeight = MaxTotalHeight - TotalHeight;
            if (appendHeight <= 0)
                return StitchOutcome.MaxHeightReached;

            var stripRect = new Rectangle(0, h - appendHeight, w, appendHeight);
            strips.Add(next.Clone(stripRect, PixelFormat.Format32bppRgb));
            TotalHeight += appendHeight;
            FrameCount++;
        }
        finally
        {
            lastFrame.UnlockBits(d1);
            next.UnlockBits(d2);
        }

        lastFrame.Dispose();
        lastFrame = (Bitmap)next.Clone();
        return StitchOutcome.Stitched;
    }

    private static double MeanDiff(byte[] b1, int s1, byte[] b2, int s2, int dy, int r2Start, int r2End, int xStart, int xEnd)
    {
        int rows = r2End - r2Start;
        if (rows < 16) return double.MaxValue;
        int rowStep = Math.Max(1, rows / 48);
        int colStep = Math.Max(2, (xEnd - xStart) / 96);
        long sum = 0;
        long samples = 0;

        for (int r2 = r2Start; r2 < r2End; r2 += rowStep)
        {
            int r1 = r2 + dy;
            int off1 = r1 * s1;
            int off2 = r2 * s2;
            for (int x = xStart; x < xEnd; x += colStep)
            {
                int i1 = off1 + x * 4;
                int i2 = off2 + x * 4;
                sum += Math.Abs(b1[i1] - b2[i2])
                     + Math.Abs(b1[i1 + 1] - b2[i2 + 1])
                     + Math.Abs(b1[i1 + 2] - b2[i2 + 2]);
                samples += 3;
            }
        }
        return samples == 0 ? double.MaxValue : (double)sum / samples;
    }

    internal Bitmap BuildResult()
    {
        var result = new Bitmap(Width, TotalHeight, PixelFormat.Format32bppRgb);
        try
        {
            using var g = Graphics.FromImage(result);
            int y = 0;
            foreach (var strip in strips)
            {
                g.DrawImageUnscaled(strip, 0, y);
                y += strip.Height;
            }
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        lastFrame.Dispose();
        foreach (var strip in strips) strip.Dispose();
        strips.Clear();
    }
}

internal sealed class LongCaptureDialog : Form
{
    private const uint MouseEventWheel = 0x0800;
    private readonly Rectangle region;
    private readonly LongScreenshotStitcher stitcher;
    private readonly Label statusLabel;
    private readonly ModernToolButton autoButton;
    private readonly ModernToolButton captureOneButton;
    private readonly ModernToolButton finishButton;
    private readonly System.Windows.Forms.Timer autoTimer = new() { Interval = 460 };
    private readonly Form borderForm;
    private bool autoScrolling;
    private bool stepping;
    private int unchangedStreak;

    internal Bitmap? ResultBitmap { get; private set; }

    internal LongCaptureDialog(Rectangle screenRegion, Bitmap firstFrame)
    {
        region = screenRegion;
        stitcher = new LongScreenshotStitcher(firstFrame);

        Text = "长截图控制条";
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        ShowInTaskbar = false;
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = Theme.Body;
        BackColor = Color.FromArgb(24, 36, 48);
        Padding = new Padding(10, 8, 10, 8);
        Size = new Size(560, 52);

        var bar = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            WrapContents = false,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
            BackColor = Color.Transparent
        };

        statusLabel = new Label
        {
            AutoSize = true,
            ForeColor = Color.White,
            Font = new Font("Microsoft YaHei UI", 9f),
            Margin = new Padding(2, 8, 10, 0),
            BackColor = Color.Transparent
        };
        autoButton = new ModernToolButton("自动滚动", EditorIcon.ShapeArrow, ToggleAutoScroll, compact: true);
        captureOneButton = new ModernToolButton("手动拼接一帧", EditorIcon.Crop, () => _ = CaptureFrameAsync(), compact: true);
        finishButton = new ModernToolButton("完成并编辑", EditorIcon.Check, FinishCapture, primary: true, compact: true);
        var cancelBtn = new ModernToolButton("取消", EditorIcon.Cancel, CancelCapture, compact: true);

        bar.Controls.AddRange([statusLabel, autoButton, captureOneButton, finishButton, cancelBtn]);
        Controls.Add(bar);

        // 放置控制条在选区外部（优先选区下方，放不下则放上方或屏幕顶部），绝不遮挡选区
        var workArea = Screen.FromRectangle(region).WorkingArea;
        int x = Math.Clamp(region.Left, workArea.Left + 8, Math.Max(workArea.Left + 8, workArea.Right - Width - 8));
        int y = region.Bottom + 10;
        if (y + Height > workArea.Bottom)
            y = region.Top - Height - 10;
        if (y < workArea.Top)
            y = workArea.Top + 8;
        Location = new Point(x, y);

        borderForm = CreateHighlightBorder(region);
        autoTimer.Tick += (_, _) => _ = AutoStepAsync();
        UpdateStatus();
    }

    private static Form CreateHighlightBorder(Rectangle target)
    {
        var frame = new Form
        {
            FormBorderStyle = FormBorderStyle.None,
            StartPosition = FormStartPosition.Manual,
            Bounds = Rectangle.Inflate(target, 3, 3),
            TopMost = true,
            ShowInTaskbar = false,
            BackColor = Color.Magenta,
            TransparencyKey = Color.Magenta,
            Enabled = false
        };
        frame.Paint += (_, e) =>
        {
            using var pen = new Pen(Color.FromArgb(45, 212, 191), 3);
            e.Graphics.DrawRectangle(pen, 1, 1, frame.Width - 3, frame.Height - 3);
        };
        return frame;
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        borderForm.Show();
        BringToFront();
    }

    private void ToggleAutoScroll()
    {
        autoScrolling = !autoScrolling;
        unchangedStreak = 0;
        autoButton.Text = autoScrolling ? "暂停滚动" : "自动滚动";
        autoButton.Active = autoScrolling;
        autoTimer.Enabled = autoScrolling;
        if (autoScrolling) _ = AutoStepAsync();
        UpdateStatus();
    }

    private async Task AutoStepAsync()
    {
        if (stepping || !autoScrolling || IsDisposed) return;
        stepping = true;
        try
        {
            // 将鼠标移到选区中心并发送向下滚轮事件
            Point center = new(region.Left + region.Width / 2, region.Top + region.Height / 2);
            Cursor.Position = center;
            mouse_event(MouseEventWheel, 0, 0, unchecked((uint)(-360)), 0);
            await Task.Delay(260);
            if (IsDisposed) return;

            var outcome = CaptureAndStitch();
            if (outcome == StitchOutcome.Unchanged)
            {
                unchangedStreak++;
                if (unchangedStreak >= 2)
                {
                    autoScrolling = false;
                    autoTimer.Stop();
                    autoButton.Text = "自动滚动";
                    autoButton.Active = false;
                    UpdateStatus("已到底部，请点「完成并编辑」");
                    return;
                }
            }
            else if (outcome == StitchOutcome.MaxHeightReached)
            {
                autoScrolling = false;
                autoTimer.Stop();
                autoButton.Text = "自动滚动";
                autoButton.Active = false;
                UpdateStatus("已达最大长度，请点「完成并编辑」");
                return;
            }
            else
            {
                unchangedStreak = 0;
            }
            UpdateStatus();
        }
        finally
        {
            stepping = false;
        }
    }

    private async Task CaptureFrameAsync()
    {
        if (stepping || IsDisposed) return;
        stepping = true;
        try
        {
            await Task.Delay(60);
            if (IsDisposed) return;
            var outcome = CaptureAndStitch();
            UpdateStatus(outcome == StitchOutcome.Unchanged ? "画面未变化，请先向下滚动" : null);
        }
        finally
        {
            stepping = false;
        }
    }

    private StitchOutcome CaptureAndStitch()
    {
        ScreenCapture.DwmFlush();
        using var frame = ScreenCapture.Read(region);
        return stitcher.AddFrame(frame);
    }

    private void UpdateStatus(string? extra = null)
    {
        statusLabel.Text = extra is null
            ? $"长截图 · {stitcher.FrameCount} 帧 ({stitcher.Width}×{stitcher.TotalHeight})"
            : extra;
    }

    private void FinishCapture()
    {
        autoScrolling = false;
        autoTimer.Stop();
        ResultBitmap = stitcher.BuildResult();
        DialogResult = DialogResult.OK;
        Close();
    }

    private void CancelCapture()
    {
        autoScrolling = false;
        autoTimer.Stop();
        DialogResult = DialogResult.Cancel;
        Close();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.Escape) { CancelCapture(); return true; }
        if (keyData == Keys.Enter) { FinishCapture(); return true; }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            autoTimer.Dispose();
            borderForm.Dispose();
            stitcher.Dispose();
        }
        base.Dispose(disposing);
    }

    [DllImport("user32.dll")]
    private static extern void mouse_event(uint dwFlags, uint dx, uint dy, uint dwData, nuint dwExtraInfo);
}
