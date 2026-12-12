using System.ComponentModel;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace SnapLink;

internal static class ScreenCapture
{
    private const uint SourceCopy = 0x00CC0020;
    private const uint IncludeLayeredWindows = 0x40000000;

    public static Rectangle DesktopBounds => Screen.AllScreens.Select(screen => screen.Bounds)
        .Aggregate(Rectangle.Union);

    public static Bitmap Read(Rectangle bounds)
    {
        var bitmap = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppRgb);
        try
        {
            using var graphics = Graphics.FromImage(bitmap);
            graphics.Clear(Color.Black);
            nint source = GetDC(0);
            if (source == 0) throw new Win32Exception();
            try
            {
                nint target = graphics.GetHdc();
                try
                {
                    foreach (var screen in Screen.AllScreens)
                    {
                        var area = Rectangle.Intersect(bounds, screen.Bounds);
                        if (area.Width <= 0 || area.Height <= 0) continue;
                        if (!BitBlt(target, area.X - bounds.X, area.Y - bounds.Y, area.Width, area.Height,
                                source, area.X, area.Y, SourceCopy | IncludeLayeredWindows))
                            throw new Win32Exception();
                    }
                }
                finally { graphics.ReleaseHdc(target); }
            }
            finally { ReleaseDC(0, source); }
            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    [DllImport("dwmapi.dll")]
    internal static extern int DwmFlush();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint GetDC(nint window);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint window, nint dc);

    [DllImport("gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BitBlt(nint target, int targetX, int targetY, int width, int height,
        nint source, int sourceX, int sourceY, uint operation);
}

internal sealed class RegionPicker : Form
{
    private readonly Bitmap desktop;
    private readonly Bitmap darkened;
    private readonly Rectangle screenBounds;
    private Point? start;
    private Rectangle selection;
    private readonly Point hint;

    public Rectangle Selection => selection;

    public RegionPicker(Bitmap desktop, Rectangle screenBounds, bool recognizeText = false)
    {
        this.desktop = desktop;
        this.screenBounds = screenBounds;
        Text = recognizeText ? "选择识字区域" : "选择截图区域";
        FormBorderStyle = FormBorderStyle.None;
        AutoScaleMode = AutoScaleMode.None;
        StartPosition = FormStartPosition.Manual;
        Bounds = screenBounds;
        TopMost = true;
        DoubleBuffered = true;
        KeyPreview = true;
        Cursor = Cursors.Cross;
        var activeScreen = Screen.FromPoint(Cursor.Position).Bounds;
        hint = new Point(activeScreen.Left - screenBounds.Left + 20, activeScreen.Top - screenBounds.Top + 20);
        darkened = (Bitmap)desktop.Clone();
        using var graphics = Graphics.FromImage(darkened);
        using var shade = new SolidBrush(Color.FromArgb(150, 4, 11, 18));
        graphics.FillRectangle(shade, 0, 0, darkened.Width, darkened.Height);
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        e.Cancel = true;
        base.OnDpiChanged(e);
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        Bounds = screenBounds;
        Activate();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.Escape)
        {
            DialogResult = DialogResult.Cancel;
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Right) { DialogResult = DialogResult.Cancel; return; }
        if (e.Button != MouseButtons.Left) return;
        start = e.Location;
        Capture = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (start is { } point) UpdateSelection(point, e.Location);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left || start is not { } point) return;
        UpdateSelection(point, e.Location);
        start = null;
        Capture = false;
        if (selection.Width >= 2 && selection.Height >= 2) DialogResult = DialogResult.OK;
        else Invalidate();
    }

    private void UpdateSelection(Point from, Point to)
    {
        var box = Rectangle.FromLTRB(Math.Min(from.X, to.X), Math.Min(from.Y, to.Y),
            Math.Max(from.X, to.X), Math.Max(from.Y, to.Y));
        var previous = selection;
        selection = Rectangle.Intersect(box, new Rectangle(Point.Empty, screenBounds.Size));
        if (selection.Width < 0 || selection.Height < 0) selection = Rectangle.Empty;
        Invalidate(Rectangle.Inflate(Rectangle.Union(previous, selection), 3, 3));
        Invalidate(new Rectangle(hint, new Size(420, 43)));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Rectangle clip = e.ClipRectangle;
        e.Graphics.DrawImage(darkened, clip, clip, GraphicsUnit.Pixel);
        if (selection.Width > 0 && selection.Height > 0)
        {
            e.Graphics.DrawImage(desktop, selection, selection, GraphicsUnit.Pixel);
            using var border = new Pen(Color.FromArgb(54, 228, 192), 2);
            e.Graphics.DrawRectangle(border, selection.X, selection.Y, selection.Width - 1, selection.Height - 1);
        }
        var banner = new Rectangle(hint, new Size(420, 43));
        using var fill = new SolidBrush(Color.FromArgb(18, 30, 43));
        e.Graphics.FillRectangle(fill, banner);
        string text = selection.Width > 0 && selection.Height > 0
            ? $"  {selection.Width} × {selection.Height}  像素      Esc 取消"
            : $"  拖动鼠标{Text}      Esc 取消";
        TextRenderer.DrawText(e.Graphics, text, Theme.Body, banner, Color.White,
            TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPadding);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) darkened.Dispose();
        base.Dispose(disposing);
    }
}
