using System.Drawing.Drawing2D;
using System.Drawing.Text;

namespace SnapLink;

internal sealed class TextDraft
{
    public string Text { get; set; } = "";
    public int FontSize { get; set; } = 24;
    public Color Color { get; set; } = Color.FromArgb(227, 48, 53);
    public Point Location { get; set; }
}

internal sealed class ShapeDraft
{
    public EditorShape Shape { get; set; } = EditorShape.Rectangle;
    public Point Start { get; set; }
    public Point End { get; set; }
    public Color Color { get; set; } = Color.FromArgb(227, 48, 53);
    public int LineWidth { get; set; } = 5;
    public bool Filled { get; set; }
}

internal sealed class EditorCanvas : Control
{
    private readonly List<Point> points = new();
    private readonly Cursor pencilCursor;
    private readonly nint pencilCursorHandle;
    private Bitmap image;
    private EditorTool tool;
    private EditorShape shape = EditorShape.Rectangle;
    private bool fillShape;
    private Color color = Color.FromArgb(227, 48, 53);
    private int lineWidth = 5;
    private Rectangle crop;
    private bool dragging;
    private bool movingDraft;
    private Point moveLastImagePoint;
    private TextDraft? textDraft;
    private ShapeDraft? shapeDraft;

    internal event Action<EditorTool, Point[]>? GestureCompleted;
    internal event Action? CropChanged;
    internal event Action? DraftChanged;
    internal event Action? DraftCommitRequested;
    internal event Action<TextDraft>? TextDraftEditRequested;

    internal Rectangle CropSelection => crop;
    internal TextDraft? ActiveTextDraft => textDraft;
    internal ShapeDraft? ActiveShapeDraft => shapeDraft;
    internal bool HasDraft => textDraft is not null || shapeDraft is not null;

    internal EditorCanvas(Bitmap image)
    {
        this.image = image;
        (pencilCursor, pencilCursorHandle) = EditorCursors.CreatePencilCursor();
        Dock = DockStyle.Fill;
        BackColor = Theme.Canvas;
        Margin = Padding.Empty;
        AccessibleName = "图片编辑区";
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }

    internal void SetImage(Bitmap bitmap)
    {
        image = bitmap;
        ClearSelection();
        ClearDraft();
        Invalidate();
    }

    internal void SetTool(EditorTool value)
    {
        tool = value;
        UpdateCursor(PointToClient(Cursor.Position));
        ClearSelection();
    }

    internal void SetShape(EditorShape value)
    {
        shape = value;
        if (shapeDraft is not null)
        {
            shapeDraft.Shape = value;
            Invalidate();
        }
        if (tool == EditorTool.Crop && crop.Width > 0 && crop.Height > 0)
        {
            if (shape == EditorShape.Circle)
            {
                int side = Math.Min(crop.Width, crop.Height);
                crop = new Rectangle(crop.X, crop.Y, side, side);
                CropChanged?.Invoke();
            }
            Invalidate();
        }
    }

    internal void SetShapeFilled(bool filled)
    {
        fillShape = filled;
        if (shapeDraft is not null)
        {
            shapeDraft.Filled = filled;
            Invalidate();
        }
    }

    internal void SetInk(Color ink, int width)
    {
        color = ink;
        lineWidth = width;
        if (textDraft is not null) textDraft.Color = ink;
        if (shapeDraft is not null)
        {
            shapeDraft.Color = ink;
            shapeDraft.LineWidth = width;
        }
        Invalidate();
    }

    internal void SetTextDraftFontSize(int size)
    {
        if (textDraft is null) return;
        textDraft.FontSize = size;
        Invalidate();
    }

    internal void SetTextDraft(TextDraft draft)
    {
        shapeDraft = null;
        textDraft = draft;
        movingDraft = false;
        DraftChanged?.Invoke();
        UpdateCursor(PointToClient(Cursor.Position));
        Invalidate();
    }

    internal void SetShapeDraft(ShapeDraft draft)
    {
        textDraft = null;
        shapeDraft = draft;
        movingDraft = false;
        DraftChanged?.Invoke();
        UpdateCursor(PointToClient(Cursor.Position));
        Invalidate();
    }

    internal void ClearDraft()
    {
        bool had = HasDraft;
        textDraft = null;
        shapeDraft = null;
        movingDraft = false;
        if (had)
        {
            DraftChanged?.Invoke();
            UpdateCursor(PointToClient(Cursor.Position));
            Invalidate();
        }
    }

    internal void ClearSelection()
    {
        dragging = false;
        movingDraft = false;
        Capture = false;
        points.Clear();
        crop = Rectangle.Empty;
        CropChanged?.Invoke();
        Invalidate();
    }

    private Rectangle ImageBounds()
    {
        int width = ClientSize.Width - 28;
        int height = ClientSize.Height - 28;
        if (width <= 0 || height <= 0) return Rectangle.Empty;
        double zoom = Math.Min((double)width / image.Width, (double)height / image.Height);
        width = Math.Max(1, (int)(image.Width * zoom));
        height = Math.Max(1, (int)(image.Height * zoom));
        return new Rectangle((ClientSize.Width - width) / 2, (ClientSize.Height - height) / 2, width, height);
    }

    private Point ToImagePoint(Point point, Rectangle bounds) => new(
        Math.Clamp((int)Math.Round((point.X - bounds.Left) * (double)image.Width / bounds.Width), 0, image.Width),
        Math.Clamp((int)Math.Round((point.Y - bounds.Top) * (double)image.Height / bounds.Height), 0, image.Height));

    private PointF ToCanvasPoint(Point point, Rectangle bounds) => new(
        bounds.Left + point.X * (float)bounds.Width / image.Width,
        bounds.Top + point.Y * (float)bounds.Height / image.Height);

    internal static Rectangle Between(Point from, Point to) => Rectangle.FromLTRB(
        Math.Min(from.X, to.X), Math.Min(from.Y, to.Y), Math.Max(from.X, to.X), Math.Max(from.Y, to.Y));

    private RectangleF GetTextDraftCanvasRect(TextDraft draft, Rectangle bounds)
    {
        float scale = (float)bounds.Width / image.Width;
        float fontPx = Math.Max(6f, draft.FontSize * scale);
        using var font = new Font("Microsoft YaHei UI", fontPx, FontStyle.Regular, GraphicsUnit.Pixel);
        using var bmp = new Bitmap(1, 1);
        using var g = Graphics.FromImage(bmp);
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        var size = g.MeasureString(draft.Text, font);
        var pos = ToCanvasPoint(draft.Location, bounds);
        return new RectangleF(pos.X, pos.Y, Math.Max(24f, size.Width), Math.Max(20f, size.Height));
    }

    private RectangleF GetShapeDraftCanvasRect(ShapeDraft draft, Rectangle bounds)
    {
        var start = ToCanvasPoint(draft.Start, bounds);
        var end = ToCanvasPoint(draft.End, bounds);
        return EditorTheme.ShapeBounds(draft.Shape, start, end);
    }

    private bool HitTestDraft(Point canvasLocation, Rectangle bounds)
    {
        if (textDraft is not null)
        {
            var r = RectangleF.Inflate(GetTextDraftCanvasRect(textDraft, bounds), 8f, 8f);
            return r.Contains(canvasLocation);
        }
        if (shapeDraft is not null)
        {
            var r = RectangleF.Inflate(GetShapeDraftCanvasRect(shapeDraft, bounds), 10f, 10f);
            return r.Contains(canvasLocation);
        }
        return false;
    }

    private void UpdateCursor(Point canvasLocation)
    {
        Rectangle bounds = ImageBounds();
        if (HasDraft && !bounds.IsEmpty && HitTestDraft(canvasLocation, bounds))
        {
            Cursor = Cursors.SizeAll;
            return;
        }
        Cursor = tool switch
        {
            EditorTool.View => Cursors.Default,
            EditorTool.Pen => pencilCursor,
            EditorTool.Text => Cursors.IBeam,
            _ => Cursors.Cross
        };
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        if (e.Button != MouseButtons.Left || textDraft is null) return;
        Rectangle bounds = ImageBounds();
        if (!bounds.IsEmpty && HitTestDraft(e.Location, bounds))
            TextDraftEditRequested?.Invoke(textDraft);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Right)
        {
            if (dragging) ClearSelection();
            else if (HasDraft) ClearDraft();
            return;
        }

        Rectangle bounds = ImageBounds();
        if (e.Button != MouseButtons.Left || bounds.IsEmpty) return;

        // 优先支持鼠标拖动调整当前待确认的文字或图形位置
        if (HasDraft && HitTestDraft(e.Location, bounds))
        {
            movingDraft = true;
            moveLastImagePoint = ToImagePoint(e.Location, bounds);
            Capture = true;
            Cursor = Cursors.SizeAll;
            return;
        }

        // 点击草稿外部：自动提交草稿
        if (HasDraft)
        {
            DraftCommitRequested?.Invoke();
            if (tool == EditorTool.View) return;
        }

        if (tool == EditorTool.View || !bounds.Contains(e.Location)) return;
        Point point = ToImagePoint(e.Location, bounds);
        if (tool == EditorTool.Text)
        {
            GestureCompleted?.Invoke(tool, [point]);
            return;
        }
        ClearSelection();
        dragging = true;
        points.Add(point);
        Capture = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (movingDraft)
        {
            Rectangle bounds = ImageBounds();
            if (bounds.IsEmpty) return;
            Point cur = ToImagePoint(e.Location, bounds);
            int dx = cur.X - moveLastImagePoint.X;
            int dy = cur.Y - moveLastImagePoint.Y;
            if (dx != 0 || dy != 0)
            {
                moveLastImagePoint = cur;
                if (textDraft is not null)
                {
                    textDraft.Location = new Point(
                        Math.Clamp(textDraft.Location.X + dx, -image.Width / 2, image.Width - 10),
                        Math.Clamp(textDraft.Location.Y + dy, -image.Height / 2, image.Height - 10));
                }
                else if (shapeDraft is not null)
                {
                    shapeDraft.Start = new Point(shapeDraft.Start.X + dx, shapeDraft.Start.Y + dy);
                    shapeDraft.End = new Point(shapeDraft.End.X + dx, shapeDraft.End.Y + dy);
                }
                Invalidate();
            }
            return;
        }
        if (dragging) UpdateDrag(e.Location);
        else UpdateCursor(e.Location);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (movingDraft && e.Button == MouseButtons.Left)
        {
            movingDraft = false;
            Capture = false;
            UpdateCursor(e.Location);
            return;
        }
        if (!dragging || e.Button != MouseButtons.Left) return;
        UpdateDrag(e.Location);
        var completed = points.ToArray();
        dragging = false;
        points.Clear();
        Capture = false;
        if (tool == EditorTool.Shape)
        {
            if (completed.Length >= 2)
            {
                var box = Between(completed[0], completed[^1]);
                if (box.Width >= 2 || box.Height >= 2)
                {
                    SetShapeDraft(new ShapeDraft
                    {
                        Shape = shape,
                        Start = completed[0],
                        End = completed[^1],
                        Color = color,
                        LineWidth = lineWidth,
                        Filled = fillShape
                    });
                }
            }
        }
        else if (tool != EditorTool.Crop)
        {
            GestureCompleted?.Invoke(tool, completed);
        }
        Invalidate();
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (movingDraft && !Capture) movingDraft = false;
        if (dragging && !Capture) ClearSelection();
    }

    private void UpdateDrag(Point location)
    {
        Rectangle bounds = ImageBounds();
        if (bounds.IsEmpty) return;
        var point = ToImagePoint(location, bounds);
        if (tool == EditorTool.Pen)
        {
            if (points[^1] != point) points.Add(point);
        }
        else
        {
            if (points.Count == 1) points.Add(point);
            else points[1] = point;
            if (tool == EditorTool.Crop)
            {
                if (shape == EditorShape.Circle)
                {
                    int dx = point.X - points[0].X;
                    int dy = point.Y - points[0].Y;
                    int side = Math.Max(Math.Abs(dx), Math.Abs(dy));
                    int left = dx >= 0 ? points[0].X : points[0].X - side;
                    int top = dy >= 0 ? points[0].Y : points[0].Y - side;
                    int clampedLeft = Math.Clamp(left, 0, Math.Max(0, image.Width - 1));
                    int clampedTop = Math.Clamp(top, 0, Math.Max(0, image.Height - 1));
                    int maxSide = Math.Min(image.Width - clampedLeft, image.Height - clampedTop);
                    int finalSide = Math.Min(side, maxSide);
                    crop = new Rectangle(clampedLeft, clampedTop, finalSide, finalSide);
                }
                else
                {
                    crop = Between(points[0], point);
                }
                CropChanged?.Invoke();
            }
        }
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        Rectangle bounds = ImageBounds();
        if (bounds.IsEmpty) return;
        var graphics = e.Graphics;
        graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
        graphics.DrawImage(image, bounds);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.SetClip(bounds);

        if (tool == EditorTool.Crop && crop.Width > 0 && crop.Height > 0)
        {
            var from = ToCanvasPoint(crop.Location, bounds);
            var to = ToCanvasPoint(new Point(crop.Right, crop.Bottom), bounds);
            var box = RectangleF.FromLTRB(from.X, from.Y, to.X, to.Y);
            using var cropPath = EditorTheme.CreateShapePath(shape, box);
            using var shade = new SolidBrush(Color.FromArgb(145, Theme.Canvas));
            using var outside = new Region(bounds);
            outside.Exclude(cropPath);
            graphics.FillRegion(shade, outside);
            using var highlight = new Pen(Color.White, 1.4f) { DashStyle = DashStyle.Dash };
            graphics.DrawPath(highlight, cropPath);
        }
        else if (dragging && points.Count >= 2)
        {
            float scaledWidth = Math.Max(1f, lineWidth * (float)bounds.Width / image.Width);
            using var pen = new Pen(color, scaledWidth)
            { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
            if (tool == EditorTool.Pen)
                graphics.DrawLines(pen, points.Select(p => ToCanvasPoint(p, bounds)).ToArray());
            else if (tool == EditorTool.Shape)
                EditorTheme.DrawShape(graphics, pen, shape, ToCanvasPoint(points[0], bounds), ToCanvasPoint(points[^1], bounds), fillShape);
        }

        // 绘制可拖动的文字草稿
        if (textDraft is { } td)
        {
            float scale = (float)bounds.Width / image.Width;
            float fontPx = Math.Max(6f, td.FontSize * scale);
            var pos = ToCanvasPoint(td.Location, bounds);
            graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            using var font = new Font("Microsoft YaHei UI", fontPx, FontStyle.Regular, GraphicsUnit.Pixel);
            using var brush = new SolidBrush(td.Color);
            graphics.DrawString(td.Text, font, brush, pos);

            var box = RectangleF.Inflate(GetTextDraftCanvasRect(td, bounds), 5f, 4f);
            DrawDraftFrame(graphics, box);
        }

        // 绘制可拖动的图形草稿
        if (shapeDraft is { } sd)
        {
            float scaledWidth = Math.Max(1f, sd.LineWidth * (float)bounds.Width / image.Width);
            using var pen = new Pen(sd.Color, scaledWidth)
            { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
            EditorTheme.DrawShape(graphics, pen, sd.Shape, ToCanvasPoint(sd.Start, bounds), ToCanvasPoint(sd.End, bounds), sd.Filled);

            var box = RectangleF.Inflate(GetShapeDraftCanvasRect(sd, bounds), 6f, 6f);
            DrawDraftFrame(graphics, box);
        }

        graphics.ResetClip();
    }

    private static void DrawDraftFrame(Graphics g, RectangleF box)
    {
        using var outer = new Pen(Color.FromArgb(200, 15, 23, 42), 2f);
        using var inner = new Pen(Color.FromArgb(240, 56, 189, 248), 1.4f) { DashStyle = DashStyle.Dash };
        g.DrawRectangle(outer, box.X, box.Y, box.Width, box.Height);
        g.DrawRectangle(inner, box.X, box.Y, box.Width, box.Height);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (pencilCursorHandle != 0)
            {
                pencilCursor.Dispose();
                EditorCursors.Release(pencilCursorHandle);
            }
        }
        base.Dispose(disposing);
    }
}
