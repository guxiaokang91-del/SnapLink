using System.Drawing.Drawing2D;

namespace SnapLink;

internal enum UploadStage { Ready, Queued, Sending, Uploaded, Failed }

internal sealed class ThumbnailTile : Control
{
    private readonly Bitmap thumbnail;
    private string filename;
    private UploadStage stage;
    private int percent;
    private bool selected;
    private bool selectionMode;
    private bool isChecked;
    private bool checkEnabled;

    public ThumbnailTile(Image source, string filename)
    {
        this.filename = filename;
        Size = new Size(158, 131);
        Margin = new Padding(0, 0, 9, 9);
        Cursor = Cursors.Hand;
        TabStop = true;
        AccessibleName = filename;
        AccessibleRole = AccessibleRole.ListItem;
        SetStyle(ControlStyles.Selectable | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw, true);

        thumbnail = new Bitmap(304, 194);
        SetImage(source);
        SetUploadStage(UploadStage.Ready);
    }

    internal event EventHandler? OpenRequested;
    internal event EventHandler? CheckToggled;
    internal event EventHandler? DeleteRequested;

    internal void SetSelectionState(bool enabledMode, bool checkedValue, bool canCheck)
    {
        if (selectionMode == enabledMode && isChecked == checkedValue && checkEnabled == canCheck) return;
        selectionMode = enabledMode;
        isChecked = checkedValue;
        checkEnabled = canCheck;
        Invalidate();
    }

    internal void SetFilename(string value)
    {
        filename = value;
        AccessibleName = value;
        Invalidate();
    }

    internal void SetImage(Image source)
    {
        using var graphics = Graphics.FromImage(thumbnail);
        graphics.Clear(Theme.Canvas);
        graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
        double scale = Math.Min((double)thumbnail.Width / source.Width, (double)thumbnail.Height / source.Height);
        var size = new Size(Math.Max(1, (int)(source.Width * scale)), Math.Max(1, (int)(source.Height * scale)));
        graphics.DrawImage(source, new Rectangle(new Point((thumbnail.Width - size.Width) / 2,
            (thumbnail.Height - size.Height) / 2), size));
        Invalidate();
    }

    public void SetSelected(bool value)
    {
        selected = value;
        Invalidate();
    }

    public void SetUploadStage(UploadStage value, int progress = 0)
    {
        if (stage == value && percent == progress && AccessibleDescription is not null) return;
        stage = value;
        percent = Math.Clamp(progress, 0, 100);
        AccessibleDescription = stage switch
        {
            UploadStage.Queued => "等待上传",
            UploadStage.Sending => $"上传 {percent}%",
            UploadStage.Uploaded => "已上传",
            UploadStage.Failed => "上传失败",
            _ => "未上传"
        };
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left) Focus();
        base.OnMouseDown(e);
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (e.Button == MouseButtons.Left)
        {
            if (selectionMode) CheckToggled?.Invoke(this, EventArgs.Empty);
            else OpenRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Delete && e.Modifiers == Keys.None)
        {
            e.SuppressKeyPress = true;
            DeleteRequested?.Invoke(this, EventArgs.Empty);
        }
        if (e.KeyCode is Keys.Enter or Keys.Space)
        {
            e.SuppressKeyPress = true;
            if (selectionMode) CheckToggled?.Invoke(this, EventArgs.Empty);
            else OpenRequested?.Invoke(this, EventArgs.Empty);
        }
        base.OnKeyDown(e);
    }

    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        int Pad(int value) => Math.Max(1, LogicalToDeviceUnits(value));
        var bounds = ClientRectangle;
        var frame = new Rectangle(Pad(4), Pad(4), bounds.Width - Pad(8), bounds.Height - Pad(32));
        e.Graphics.Clear(Color.White);
        e.Graphics.DrawImage(thumbnail, frame);
        bool highlightBorder = (selectionMode && isChecked) || selected || Focused;
        int borderWidth = (selectionMode && isChecked) || selected ? Pad(2) : Pad(1);
        using var border = new Pen(highlightBorder ? Theme.Accent : Theme.Line, borderWidth);
        e.Graphics.DrawRectangle(border, Pad(1), Pad(1), bounds.Width - Pad(2) - 1, bounds.Height - Pad(2) - 1);

        var caption = new Rectangle(Pad(7), frame.Bottom, bounds.Width - Pad(14), bounds.Bottom - frame.Bottom);
        TextRenderer.DrawText(e.Graphics, filename, Theme.Body, caption, Theme.Ink,
            TextFormatFlags.EndEllipsis | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);

        if (stage == UploadStage.Uploaded)
        {
            var badge = new Rectangle(frame.Right - Pad(27), frame.Top + Pad(5), Pad(22), Pad(22));
            using var accent = new SolidBrush(Theme.Accent);
            e.Graphics.FillEllipse(accent, badge);
            TextRenderer.DrawText(e.Graphics, "★", Theme.Body, badge, Color.White,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }
        else if (stage is UploadStage.Queued or UploadStage.Sending or UploadStage.Failed)
        {
            var overlay = new Rectangle(frame.Left, frame.Bottom - Pad(28), frame.Width, Pad(28));
            using var background = new SolidBrush(Color.FromArgb(216, Theme.Canvas));
            e.Graphics.FillRectangle(background, overlay);
            if (stage == UploadStage.Sending)
            {
                var track = new Rectangle(overlay.Left + Pad(7), overlay.Bottom - Pad(6), overlay.Width - Pad(14), Pad(3));
                using var fill = new SolidBrush(Color.FromArgb(71, 222, 187));
                e.Graphics.FillRectangle(Brushes.DimGray, track);
                e.Graphics.FillRectangle(fill, new Rectangle(track.Location, new Size(track.Width * percent / 100, track.Height)));
            }
            overlay.Height -= Pad(4);
            TextRenderer.DrawText(e.Graphics, AccessibleDescription, Theme.Body, overlay, Color.White,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }

        if (selectionMode)
        {
            var box = new Rectangle(frame.Left + Pad(6), frame.Top + Pad(5), Pad(22), Pad(22));
            var previousSmoothing = e.Graphics.SmoothingMode;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            try
            {
                if (checkEnabled && isChecked)
                {
                    using var fill = new SolidBrush(Theme.Accent);
                    using var halo = new Pen(Color.White, Pad(1));
                    using var checkPen = new Pen(Color.White, Math.Max(2f, LogicalToDeviceUnits(2)))
                    {
                        StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round
                    };
                    e.Graphics.FillRectangle(fill, box);
                    e.Graphics.DrawRectangle(halo, box);
                    e.Graphics.DrawLines(checkPen,
                    [
                        new Point(box.Left + Pad(5), box.Top + Pad(11)),
                        new Point(box.Left + Pad(9), box.Top + Pad(16)),
                        new Point(box.Left + Pad(17), box.Top + Pad(7))
                    ]);
                }
                else if (checkEnabled)
                {
                    using var fill = new SolidBrush(Color.FromArgb(242, Color.White));
                    using var outline = new Pen(Theme.Ink, Pad(2));
                    e.Graphics.FillRectangle(fill, box);
                    e.Graphics.DrawRectangle(outline, box);
                }
                else
                {
                    using var fill = new SolidBrush(Color.FromArgb(210, 226, 233, 238));
                    using var outline = new Pen(Theme.Line, Pad(1));
                    e.Graphics.FillRectangle(fill, box);
                    e.Graphics.DrawRectangle(outline, box);
                    if (stage == UploadStage.Uploaded)
                    {
                        using var donePen = new Pen(Color.FromArgb(145, 71, 93, 108), Math.Max(1.6f, LogicalToDeviceUnits(2)))
                        {
                            StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round
                        };
                        e.Graphics.DrawLines(donePen,
                        [
                            new Point(box.Left + Pad(5), box.Top + Pad(11)),
                            new Point(box.Left + Pad(9), box.Top + Pad(16)),
                            new Point(box.Left + Pad(17), box.Top + Pad(7))
                        ]);
                    }
                }
            }
            finally { e.Graphics.SmoothingMode = previousSmoothing; }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) thumbnail.Dispose();
        base.Dispose(disposing);
    }
}
