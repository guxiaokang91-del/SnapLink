using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace SnapLink;

internal enum EditorTool { View, Crop, Text, Pen, Shape }

internal enum EditorShape
{
    Rectangle,
    RoundedRectangle,
    Circle,
    Ellipse,
    Triangle,
    Diamond,
    Pentagon,
    Hexagon,
    Arrow
}

internal enum EditorIcon
{
    None,
    Pointer,
    Crop,
    Text,
    Pen,
    Shape,
    QrCode,
    Ocr,
    Undo,
    Redo,
    Upload,
    Close,
    Check,
    Cancel,
    ShapeRect,
    ShapeRoundRect,
    ShapeCircle,
    ShapeEllipse,
    ShapeTriangle,
    ShapeDiamond,
    ShapePentagon,
    ShapeHexagon,
    ShapeArrow,
    Monitor,
    Region,
    Scroll,
    Globe,
    Trash,
    Settings,
    Help,
    User,
    SelectAll
}

internal static class EditorTheme
{
    internal static readonly Color Surface = Color.White;
    internal static readonly Color SubBar = Color.FromArgb(245, 248, 251);
    internal static readonly Color Border = Color.FromArgb(218, 228, 236);
    internal static readonly Color HoverBg = Color.FromArgb(234, 242, 247);
    internal static readonly Color ActiveBg = Color.FromArgb(15, 118, 110);
    internal static readonly Color ActiveHoverBg = Color.FromArgb(13, 102, 95);
    internal static readonly Color PrimaryBg = Color.FromArgb(15, 118, 110);
    internal static readonly Color PrimaryHoverBg = Color.FromArgb(11, 96, 89);
    internal static readonly Color DisabledBg = Color.FromArgb(236, 241, 245);
    internal static readonly Color DisabledFg = Color.FromArgb(156, 171, 182);
    internal static readonly Color PillActiveBg = Color.FromArgb(224, 242, 241);
    internal static readonly Color PillActiveBorder = Color.FromArgb(15, 118, 110);
    internal static readonly Color PillActiveFg = Color.FromArgb(12, 92, 86);

    internal static readonly Color[] PresetColors =
    [
        Color.FromArgb(227, 48, 53),   // 红
        Color.FromArgb(249, 115, 22),  // 橙
        Color.FromArgb(234, 179, 8),   // 黄
        Color.FromArgb(22, 163, 74),   // 绿
        Color.FromArgb(8, 145, 178),   // 青
        Color.FromArgb(37, 99, 235),   // 蓝
        Color.FromArgb(147, 51, 234),  // 紫
        Color.FromArgb(219, 39, 119),  // 粉
        Color.FromArgb(24, 24, 27),    // 黑
        Color.White                    // 白
    ];

    internal static GraphicsPath RoundedRect(RectangleF bounds, float radius)
    {
        float d = Math.Min(radius * 2f, Math.Min(bounds.Width, bounds.Height));
        var path = new GraphicsPath();
        if (d <= 0.5f)
        {
            path.AddRectangle(bounds);
            return path;
        }
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    internal static string ShapeName(EditorShape shape) => shape switch
    {
        EditorShape.Rectangle => "矩形",
        EditorShape.RoundedRectangle => "圆角矩形",
        EditorShape.Circle => "圆形",
        EditorShape.Ellipse => "椭圆",
        EditorShape.Triangle => "三角形",
        EditorShape.Diamond => "菱形",
        EditorShape.Pentagon => "五边形",
        EditorShape.Hexagon => "六边形",
        EditorShape.Arrow => "箭头",
        _ => "图形"
    };

    internal static EditorIcon ShapeIcon(EditorShape shape) => shape switch
    {
        EditorShape.Rectangle => EditorIcon.ShapeRect,
        EditorShape.RoundedRectangle => EditorIcon.ShapeRoundRect,
        EditorShape.Circle => EditorIcon.ShapeCircle,
        EditorShape.Ellipse => EditorIcon.ShapeEllipse,
        EditorShape.Triangle => EditorIcon.ShapeTriangle,
        EditorShape.Diamond => EditorIcon.ShapeDiamond,
        EditorShape.Pentagon => EditorIcon.ShapePentagon,
        EditorShape.Hexagon => EditorIcon.ShapeHexagon,
        EditorShape.Arrow => EditorIcon.ShapeArrow,
        _ => EditorIcon.ShapeRect
    };

    internal static void DrawShape(Graphics g, Pen pen, EditorShape shape, PointF start, PointF end, bool filled = false)
    {
        float left = Math.Min(start.X, end.X);
        float top = Math.Min(start.Y, end.Y);
        float width = Math.Abs(end.X - start.X);
        float height = Math.Abs(end.Y - start.Y);
        if (width < 1f && height < 1f) return;

        if (filled && shape != EditorShape.Arrow)
        {
            var box = ShapeBounds(shape, start, end);
            using var path = CreateShapePath(shape, box);
            using var brush = new SolidBrush(pen.Color);
            g.FillPath(brush, path);
            return;
        }

        switch (shape)
        {
            case EditorShape.Rectangle:
                g.DrawRectangle(pen, left, top, width, height);
                break;

            case EditorShape.RoundedRectangle:
            {
                float radius = Math.Min(width, height) * 0.18f;
                using var path = RoundedRect(new RectangleF(left, top, width, height), radius);
                g.DrawPath(pen, path);
                break;
            }

            case EditorShape.Circle:
            {
                float side = Math.Max(width, height);
                float cx = end.X >= start.X ? start.X : start.X - side;
                float cy = end.Y >= start.Y ? start.Y : start.Y - side;
                g.DrawEllipse(pen, cx, cy, side, side);
                break;
            }

            case EditorShape.Ellipse:
                g.DrawEllipse(pen, left, top, width, height);
                break;

            case EditorShape.Triangle:
            {
                PointF[] pts =
                [
                    new(left + width / 2f, top),
                    new(left + width, top + height),
                    new(left, top + height)
                ];
                g.DrawPolygon(pen, pts);
                break;
            }

            case EditorShape.Diamond:
            {
                PointF[] pts =
                [
                    new(left + width / 2f, top),
                    new(left + width, top + height / 2f),
                    new(left + width / 2f, top + height),
                    new(left, top + height / 2f)
                ];
                g.DrawPolygon(pen, pts);
                break;
            }

            case EditorShape.Pentagon:
                g.DrawPolygon(pen, RegularPolygonInBox(left, top, width, height, 5, -Math.PI / 2));
                break;

            case EditorShape.Hexagon:
                g.DrawPolygon(pen, RegularPolygonInBox(left, top, width, height, 6, -Math.PI / 2));
                break;

            case EditorShape.Arrow:
            {
                g.DrawLine(pen, start, end);
                float dx = end.X - start.X;
                float dy = end.Y - start.Y;
                float len = MathF.Sqrt(dx * dx + dy * dy);
                if (len < 2f) break;
                float maxHead = Math.Min(48f, len * 0.45f);
                float headLen = Math.Clamp(pen.Width * 4.2f, Math.Min(4f, maxHead), maxHead);
                double angle = Math.Atan2(dy, dx);
                double spread = Math.PI / 6.5;
                PointF p1 = new(end.X - (float)(headLen * Math.Cos(angle - spread)),
                    end.Y - (float)(headLen * Math.Sin(angle - spread)));
                PointF p2 = new(end.X - (float)(headLen * Math.Cos(angle + spread)),
                    end.Y - (float)(headLen * Math.Sin(angle + spread)));
                g.DrawLine(pen, end, p1);
                g.DrawLine(pen, end, p2);
                break;
            }
        }
    }

    internal static GraphicsPath CreateShapePath(EditorShape shape, RectangleF box)
    {
        var path = new GraphicsPath();
        if (box.Width < 1f || box.Height < 1f) return path;

        switch (shape)
        {
            case EditorShape.RoundedRectangle:
                return RoundedRect(box, Math.Min(box.Width, box.Height) * 0.18f);
            case EditorShape.Circle:
            case EditorShape.Ellipse:
                path.AddEllipse(box);
                return path;
            case EditorShape.Triangle:
                path.AddPolygon([
                    new PointF(box.Left + box.Width / 2f, box.Top),
                    new PointF(box.Right, box.Bottom),
                    new PointF(box.Left, box.Bottom)
                ]);
                return path;
            case EditorShape.Diamond:
                path.AddPolygon([
                    new PointF(box.Left + box.Width / 2f, box.Top),
                    new PointF(box.Right, box.Top + box.Height / 2f),
                    new PointF(box.Left + box.Width / 2f, box.Bottom),
                    new PointF(box.Left, box.Top + box.Height / 2f)
                ]);
                return path;
            case EditorShape.Pentagon:
                path.AddPolygon(RegularPolygonInBox(box.Left, box.Top, box.Width, box.Height, 5, -Math.PI / 2));
                return path;
            case EditorShape.Hexagon:
                path.AddPolygon(RegularPolygonInBox(box.Left, box.Top, box.Width, box.Height, 6, -Math.PI / 2));
                return path;
            default:
                path.AddRectangle(box);
                return path;
        }
    }

    internal static RectangleF ShapeBounds(EditorShape shape, PointF start, PointF end)
    {
        if (shape == EditorShape.Circle)
        {
            float side = Math.Max(Math.Abs(end.X - start.X), Math.Abs(end.Y - start.Y));
            float cx = end.X >= start.X ? start.X : start.X - side;
            float cy = end.Y >= start.Y ? start.Y : start.Y - side;
            return new RectangleF(cx, cy, side, side);
        }
        return RectangleF.FromLTRB(
            Math.Min(start.X, end.X), Math.Min(start.Y, end.Y),
            Math.Max(start.X, end.X), Math.Max(start.Y, end.Y));
    }

    private static PointF[] RegularPolygonInBox(float left, float top, float width, float height, int sides, double startAngle)
    {
        float cx = left + width / 2f;
        float cy = top + height / 2f;
        float rx = width / 2f;
        float ry = height / 2f;
        var pts = new PointF[sides];
        for (int i = 0; i < sides; i++)
        {
            double a = startAngle + i * 2.0 * Math.PI / sides;
            pts[i] = new PointF(cx + (float)(rx * Math.Cos(a)), cy + (float)(ry * Math.Sin(a)));
        }
        return pts;
    }

    internal static void DrawIcon(Graphics g, EditorIcon icon, RectangleF r, Color color)
    {
        if (icon == EditorIcon.None) return;
        using var pen = new Pen(color, 1.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        using var brush = new SolidBrush(color);
        float x = r.X, y = r.Y, w = r.Width, h = r.Height;

        switch (icon)
        {
            case EditorIcon.Pointer:
            {
                PointF[] pts =
                [
                    new(x + w * 0.22f, y + h * 0.12f),
                    new(x + w * 0.22f, y + h * 0.84f),
                    new(x + w * 0.44f, y + h * 0.65f),
                    new(x + w * 0.60f, y + h * 0.90f),
                    new(x + w * 0.72f, y + h * 0.83f),
                    new(x + w * 0.56f, y + h * 0.58f),
                    new(x + w * 0.82f, y + h * 0.56f)
                ];
                g.DrawPolygon(pen, pts);
                break;
            }
            case EditorIcon.Crop:
                g.DrawLine(pen, x + w * 0.26f, y + h * 0.10f, x + w * 0.26f, y + h * 0.74f);
                g.DrawLine(pen, x + w * 0.26f, y + h * 0.74f, x + w * 0.90f, y + h * 0.74f);
                g.DrawLine(pen, x + w * 0.10f, y + h * 0.26f, x + w * 0.74f, y + h * 0.26f);
                g.DrawLine(pen, x + w * 0.74f, y + h * 0.26f, x + w * 0.74f, y + h * 0.90f);
                break;
            case EditorIcon.Text:
                g.DrawLine(pen, x + w * 0.18f, y + h * 0.20f, x + w * 0.82f, y + h * 0.20f);
                g.DrawLine(pen, x + w * 0.50f, y + h * 0.20f, x + w * 0.50f, y + h * 0.84f);
                g.DrawLine(pen, x + w * 0.34f, y + h * 0.84f, x + w * 0.66f, y + h * 0.84f);
                break;
            case EditorIcon.Pen:
            {
                PointF[] body =
                [
                    new(x + w * 0.14f, y + h * 0.86f),
                    new(x + w * 0.24f, y + h * 0.58f),
                    new(x + w * 0.70f, y + h * 0.12f),
                    new(x + w * 0.88f, y + h * 0.30f),
                    new(x + w * 0.42f, y + h * 0.76f)
                ];
                g.DrawPolygon(pen, body);
                g.DrawLine(pen, x + w * 0.58f, y + h * 0.24f, x + w * 0.76f, y + h * 0.42f);
                break;
            }
            case EditorIcon.Shape:
                g.DrawRectangle(pen, x + w * 0.12f, y + h * 0.36f, w * 0.48f, h * 0.48f);
                g.DrawEllipse(pen, x + w * 0.40f, y + h * 0.12f, w * 0.48f, h * 0.48f);
                break;
            case EditorIcon.QrCode:
                g.DrawRectangle(pen, x + w * 0.12f, y + h * 0.12f, w * 0.30f, h * 0.30f);
                g.DrawRectangle(pen, x + w * 0.58f, y + h * 0.12f, w * 0.30f, h * 0.30f);
                g.DrawRectangle(pen, x + w * 0.12f, y + h * 0.58f, w * 0.30f, h * 0.30f);
                g.FillRectangle(brush, x + w * 0.58f, y + h * 0.58f, w * 0.13f, h * 0.13f);
                g.FillRectangle(brush, x + w * 0.76f, y + h * 0.76f, w * 0.13f, h * 0.13f);
                g.FillRectangle(brush, x + w * 0.76f, y + h * 0.58f, w * 0.13f, h * 0.10f);
                break;
            case EditorIcon.Ocr:
                g.DrawLines(pen, [new PointF(x + w * 0.12f, y + h * 0.32f), new PointF(x + w * 0.12f, y + h * 0.12f), new PointF(x + w * 0.32f, y + h * 0.12f)]);
                g.DrawLines(pen, [new PointF(x + w * 0.68f, y + h * 0.12f), new PointF(x + w * 0.88f, y + h * 0.12f), new PointF(x + w * 0.88f, y + h * 0.32f)]);
                g.DrawLines(pen, [new PointF(x + w * 0.12f, y + h * 0.68f), new PointF(x + w * 0.12f, y + h * 0.88f), new PointF(x + w * 0.32f, y + h * 0.88f)]);
                g.DrawLines(pen, [new PointF(x + w * 0.68f, y + h * 0.88f), new PointF(x + w * 0.88f, y + h * 0.88f), new PointF(x + w * 0.88f, y + h * 0.68f)]);
                g.DrawLine(pen, x + w * 0.30f, y + h * 0.42f, x + w * 0.70f, y + h * 0.42f);
                g.DrawLine(pen, x + w * 0.30f, y + h * 0.62f, x + w * 0.60f, y + h * 0.62f);
                break;
            case EditorIcon.Undo:
                g.DrawLines(pen, [new PointF(x + w * 0.36f, y + h * 0.22f), new PointF(x + w * 0.14f, y + h * 0.44f), new PointF(x + w * 0.36f, y + h * 0.66f)]);
                g.DrawArc(pen, x + w * 0.20f, y + h * 0.44f, w * 0.64f, h * 0.42f, 270, 140);
                g.DrawLine(pen, x + w * 0.16f, y + h * 0.44f, x + w * 0.56f, y + h * 0.44f);
                break;
            case EditorIcon.Redo:
                g.DrawLines(pen, [new PointF(x + w * 0.64f, y + h * 0.22f), new PointF(x + w * 0.86f, y + h * 0.44f), new PointF(x + w * 0.64f, y + h * 0.66f)]);
                g.DrawArc(pen, x + w * 0.16f, y + h * 0.44f, w * 0.64f, h * 0.42f, 130, 140);
                g.DrawLine(pen, x + w * 0.44f, y + h * 0.44f, x + w * 0.84f, y + h * 0.44f);
                break;
            case EditorIcon.Upload:
                g.DrawLines(pen, [new PointF(x + w * 0.28f, y + h * 0.40f), new PointF(x + w * 0.50f, y + h * 0.16f), new PointF(x + w * 0.72f, y + h * 0.40f)]);
                g.DrawLine(pen, x + w * 0.50f, y + h * 0.18f, x + w * 0.50f, y + h * 0.68f);
                g.DrawLines(pen, [new PointF(x + w * 0.16f, y + h * 0.66f), new PointF(x + w * 0.16f, y + h * 0.84f), new PointF(x + w * 0.84f, y + h * 0.84f), new PointF(x + w * 0.84f, y + h * 0.66f)]);
                break;
            case EditorIcon.Close:
            case EditorIcon.Cancel:
                g.DrawLine(pen, x + w * 0.24f, y + h * 0.24f, x + w * 0.76f, y + h * 0.76f);
                g.DrawLine(pen, x + w * 0.76f, y + h * 0.24f, x + w * 0.24f, y + h * 0.76f);
                break;
            case EditorIcon.Check:
                g.DrawLines(pen, [new PointF(x + w * 0.18f, y + h * 0.54f), new PointF(x + w * 0.42f, y + h * 0.78f), new PointF(x + w * 0.84f, y + h * 0.24f)]);
                break;
            case EditorIcon.ShapeRect:
                DrawShape(g, pen, EditorShape.Rectangle, new PointF(x + w * 0.14f, y + h * 0.20f), new PointF(x + w * 0.86f, y + h * 0.80f));
                break;
            case EditorIcon.ShapeRoundRect:
                DrawShape(g, pen, EditorShape.RoundedRectangle, new PointF(x + w * 0.14f, y + h * 0.20f), new PointF(x + w * 0.86f, y + h * 0.80f));
                break;
            case EditorIcon.ShapeCircle:
                DrawShape(g, pen, EditorShape.Circle, new PointF(x + w * 0.16f, y + h * 0.16f), new PointF(x + w * 0.84f, y + h * 0.84f));
                break;
            case EditorIcon.ShapeEllipse:
                DrawShape(g, pen, EditorShape.Ellipse, new PointF(x + w * 0.10f, y + h * 0.24f), new PointF(x + w * 0.90f, y + h * 0.76f));
                break;
            case EditorIcon.ShapeTriangle:
                DrawShape(g, pen, EditorShape.Triangle, new PointF(x + w * 0.14f, y + h * 0.16f), new PointF(x + w * 0.86f, y + h * 0.84f));
                break;
            case EditorIcon.ShapeDiamond:
                DrawShape(g, pen, EditorShape.Diamond, new PointF(x + w * 0.14f, y + h * 0.14f), new PointF(x + w * 0.86f, y + h * 0.86f));
                break;
            case EditorIcon.ShapePentagon:
                DrawShape(g, pen, EditorShape.Pentagon, new PointF(x + w * 0.14f, y + h * 0.14f), new PointF(x + w * 0.86f, y + h * 0.86f));
                break;
            case EditorIcon.ShapeHexagon:
                DrawShape(g, pen, EditorShape.Hexagon, new PointF(x + w * 0.14f, y + h * 0.14f), new PointF(x + w * 0.86f, y + h * 0.86f));
                break;
            case EditorIcon.ShapeArrow:
                DrawShape(g, pen, EditorShape.Arrow, new PointF(x + w * 0.16f, y + h * 0.82f), new PointF(x + w * 0.84f, y + h * 0.18f));
                break;
            case EditorIcon.Monitor:
                g.DrawRectangle(pen, x + w * 0.10f, y + h * 0.16f, w * 0.80f, h * 0.54f);
                g.DrawLine(pen, x + w * 0.50f, y + h * 0.70f, x + w * 0.50f, y + h * 0.86f);
                g.DrawLine(pen, x + w * 0.30f, y + h * 0.86f, x + w * 0.70f, y + h * 0.86f);
                break;
            case EditorIcon.Region:
                g.DrawLines(pen, [new PointF(x + w * 0.12f, y + h * 0.36f), new PointF(x + w * 0.12f, y + h * 0.12f), new PointF(x + w * 0.36f, y + h * 0.12f)]);
                g.DrawLines(pen, [new PointF(x + w * 0.64f, y + h * 0.12f), new PointF(x + w * 0.88f, y + h * 0.12f), new PointF(x + w * 0.88f, y + h * 0.36f)]);
                g.DrawLines(pen, [new PointF(x + w * 0.12f, y + h * 0.64f), new PointF(x + w * 0.12f, y + h * 0.88f), new PointF(x + w * 0.36f, y + h * 0.88f)]);
                g.DrawLines(pen, [new PointF(x + w * 0.64f, y + h * 0.88f), new PointF(x + w * 0.88f, y + h * 0.88f), new PointF(x + w * 0.88f, y + h * 0.64f)]);
                g.DrawLine(pen, x + w * 0.36f, y + h * 0.50f, x + w * 0.64f, y + h * 0.50f);
                g.DrawLine(pen, x + w * 0.50f, y + h * 0.36f, x + w * 0.50f, y + h * 0.64f);
                break;
            case EditorIcon.Scroll:
                g.DrawRectangle(pen, x + w * 0.18f, y + h * 0.10f, w * 0.64f, h * 0.80f);
                g.DrawLine(pen, x + w * 0.50f, y + h * 0.28f, x + w * 0.50f, y + h * 0.72f);
                g.DrawLines(pen, [new PointF(x + w * 0.34f, y + h * 0.56f), new PointF(x + w * 0.50f, y + h * 0.74f), new PointF(x + w * 0.66f, y + h * 0.56f)]);
                break;
            case EditorIcon.Globe:
                g.DrawEllipse(pen, x + w * 0.12f, y + h * 0.12f, w * 0.76f, h * 0.76f);
                g.DrawEllipse(pen, x + w * 0.32f, y + h * 0.12f, w * 0.36f, h * 0.76f);
                g.DrawLine(pen, x + w * 0.14f, y + h * 0.50f, x + w * 0.86f, y + h * 0.50f);
                break;
            case EditorIcon.Trash:
                g.DrawLine(pen, x + w * 0.16f, y + h * 0.26f, x + w * 0.84f, y + h * 0.26f);
                g.DrawLine(pen, x + w * 0.36f, y + h * 0.14f, x + w * 0.64f, y + h * 0.14f);
                g.DrawRectangle(pen, x + w * 0.24f, y + h * 0.26f, w * 0.52f, h * 0.60f);
                g.DrawLine(pen, x + w * 0.42f, y + h * 0.40f, x + w * 0.42f, y + h * 0.72f);
                g.DrawLine(pen, x + w * 0.58f, y + h * 0.40f, x + w * 0.58f, y + h * 0.72f);
                break;
            case EditorIcon.Settings:
                g.DrawEllipse(pen, x + w * 0.32f, y + h * 0.32f, w * 0.36f, h * 0.36f);
                for (int i = 0; i < 8; i++)
                {
                    double a = i * Math.PI / 4.0;
                    float cx = x + w * 0.50f, cy = y + h * 0.50f;
                    g.DrawLine(pen,
                        cx + (float)(w * 0.28f * Math.Cos(a)), cy + (float)(h * 0.28f * Math.Sin(a)),
                        cx + (float)(w * 0.42f * Math.Cos(a)), cy + (float)(h * 0.42f * Math.Sin(a)));
                }
                break;
            case EditorIcon.Help:
                g.DrawEllipse(pen, x + w * 0.12f, y + h * 0.12f, w * 0.76f, h * 0.76f);
                g.DrawArc(pen, x + w * 0.34f, y + h * 0.28f, w * 0.32f, h * 0.26f, 180, 220);
                g.DrawLine(pen, x + w * 0.50f, y + h * 0.52f, x + w * 0.50f, y + h * 0.62f);
                g.FillEllipse(brush, x + w * 0.46f, y + h * 0.70f, w * 0.09f, h * 0.09f);
                break;
            case EditorIcon.User:
                g.DrawEllipse(pen, x + w * 0.32f, y + h * 0.14f, w * 0.36f, h * 0.34f);
                g.DrawArc(pen, x + w * 0.16f, y + h * 0.54f, w * 0.68f, h * 0.52f, 180, 180);
                break;
            case EditorIcon.SelectAll:
                g.DrawRectangle(pen, x + w * 0.14f, y + h * 0.14f, w * 0.72f, h * 0.72f);
                g.DrawLines(pen, [new PointF(x + w * 0.28f, y + h * 0.50f), new PointF(x + w * 0.44f, y + h * 0.66f), new PointF(x + w * 0.72f, y + h * 0.34f)]);
                break;
        }
    }
}

internal sealed class ModernButton : Button
{
    private readonly bool primary;
    private bool hovered;
    private bool pressed;

    internal ModernButton(string text, bool primary)
    {
        this.primary = primary;
        Text = text;
        Font = Theme.Body;
        Cursor = Cursors.Hand;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Height = 36;
        Margin = new Padding(0, 0, 8, 0);
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        UseVisualStyleBackColor = false;
        FlatStyle = FlatStyle.Flat;
    }

    public override Size GetPreferredSize(Size proposedSize)
    {
        var size = TextRenderer.MeasureText(Text, Font, new Size(600, 40), TextFormatFlags.NoPadding);
        return new Size(size.Width + 28, 34);
    }

    protected override void OnEnabledChanged(EventArgs e)
    {
        base.OnEnabledChanged(e);
        Cursor = Enabled ? Cursors.Hand : Cursors.Default;
        if (!Enabled) hovered = pressed = false;
        Invalidate();
    }

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); if (Enabled) { hovered = true; Invalidate(); } }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hovered = pressed = false; Invalidate(); }
    protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (Enabled && e.Button == MouseButtons.Left) { pressed = true; Invalidate(); } }
    protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); if (pressed) { pressed = false; Invalidate(); } }
    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
    protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        if (Parent is not null) g.Clear(Parent.BackColor);

        Color bg, fg, border;
        if (!Enabled)
        {
            bg = EditorTheme.DisabledBg;
            fg = EditorTheme.DisabledFg;
            border = Color.FromArgb(228, 235, 240);
        }
        else if (primary)
        {
            bg = pressed || hovered ? EditorTheme.PrimaryHoverBg : EditorTheme.PrimaryBg;
            fg = Color.White;
            border = bg;
        }
        else
        {
            bg = pressed ? Color.FromArgb(223, 234, 242) : hovered ? EditorTheme.HoverBg : Color.White;
            fg = Theme.Ink;
            border = hovered ? Color.FromArgb(182, 200, 214) : EditorTheme.Border;
        }
        if (Focused && ShowFocusCues && Enabled) border = EditorTheme.ActiveBg;

        var rect = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        using (var path = EditorTheme.RoundedRect(rect, 8f))
        using (var fill = new SolidBrush(bg))
        using (var pen = new Pen(border, 1f))
        {
            g.FillPath(fill, path);
            g.DrawPath(pen, path);
        }
        TextRenderer.DrawText(g, Text, Font, ClientRectangle, fg,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding |
            TextFormatFlags.EndEllipsis);
    }
}

internal sealed class ModernToolButton : Control
{
    private readonly EditorIcon icon;
    private readonly bool primary;
    private readonly bool compact;
    private bool active;
    private bool hovered;
    private bool pressed;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal bool Active
    {
        get => active;
        set
        {
            if (active == value) return;
            active = value;
            Invalidate();
        }
    }

    internal ModernToolButton(string text, EditorIcon icon, Action onClick, bool primary = false, bool compact = false)
    {
        this.icon = icon;
        this.primary = primary;
        this.compact = compact;
        Text = text;
        Font = compact ? new Font("Microsoft YaHei UI", 8.5f) : Theme.Body;
        Cursor = Cursors.Hand;
        Margin = new Padding(0, 0, compact ? 4 : 6, 0);
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        RecalculateSize();
        Click += (_, _) => onClick();
    }

    private void RecalculateSize()
    {
        int iconW = icon == EditorIcon.None ? 0 : (compact ? 14 : 16);
        int gap = icon != EditorIcon.None && !string.IsNullOrEmpty(Text) ? 5 : 0;
        var textSize = string.IsNullOrEmpty(Text)
            ? Size.Empty
            : TextRenderer.MeasureText(Text, Font, new Size(400, 40), TextFormatFlags.NoPadding);
        int padX = compact ? 8 : 11;
        int height = compact ? 28 : 34;
        Size = new Size(padX * 2 + iconW + gap + textSize.Width, height);
    }

    protected override void OnTextChanged(EventArgs e)
    {
        base.OnTextChanged(e);
        RecalculateSize();
        Invalidate();
    }

    protected override void OnEnabledChanged(EventArgs e)
    {
        base.OnEnabledChanged(e);
        Cursor = Enabled ? Cursors.Hand : Cursors.Default;
        if (!Enabled) hovered = pressed = false;
        Invalidate();
    }

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); if (Enabled) { hovered = true; Invalidate(); } }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hovered = pressed = false; Invalidate(); }
    protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (Enabled && e.Button == MouseButtons.Left) { pressed = true; Invalidate(); } }
    protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); if (pressed) { pressed = false; Invalidate(); } }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        Color bg, fg, border;
        if (!Enabled)
        {
            bg = EditorTheme.DisabledBg;
            fg = EditorTheme.DisabledFg;
            border = Color.FromArgb(228, 235, 240);
        }
        else if (primary)
        {
            bg = pressed || hovered ? EditorTheme.PrimaryHoverBg : EditorTheme.PrimaryBg;
            fg = Color.White;
            border = bg;
        }
        else if (active)
        {
            bg = compact ? EditorTheme.PillActiveBg : (hovered ? EditorTheme.ActiveHoverBg : EditorTheme.ActiveBg);
            fg = compact ? EditorTheme.PillActiveFg : Color.White;
            border = compact ? EditorTheme.PillActiveBorder : bg;
        }
        else
        {
            bg = pressed ? Color.FromArgb(223, 234, 242) : hovered ? EditorTheme.HoverBg : Color.White;
            fg = Theme.Ink;
            border = hovered ? Color.FromArgb(182, 200, 214) : EditorTheme.Border;
        }

        var rect = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        using (var path = EditorTheme.RoundedRect(rect, compact ? 6f : 8f))
        using (var fill = new SolidBrush(bg))
        using (var pen = new Pen(border, 1f))
        {
            g.FillPath(fill, path);
            g.DrawPath(pen, path);
        }

        int iconSize = icon == EditorIcon.None ? 0 : (compact ? 14 : 15);
        int gap = icon != EditorIcon.None && !string.IsNullOrEmpty(Text) ? 5 : 0;
        var textSize = string.IsNullOrEmpty(Text)
            ? Size.Empty
            : TextRenderer.MeasureText(Text, Font, new Size(400, 40), TextFormatFlags.NoPadding);
        int totalW = iconSize + gap + textSize.Width;
        float startX = (Width - totalW) / 2f;

        if (icon != EditorIcon.None)
        {
            var iconRect = new RectangleF(startX, (Height - iconSize) / 2f, iconSize, iconSize);
            EditorTheme.DrawIcon(g, icon, iconRect, fg);
        }
        if (!string.IsNullOrEmpty(Text))
        {
            var textRect = new Rectangle((int)Math.Round(startX + iconSize + gap), 0, textSize.Width + 2, Height);
            TextRenderer.DrawText(g, Text, Font, textRect, fg,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPadding);
        }
    }
}

internal sealed class ColorSwatchPalette : Control
{
    private const int SwatchDiameter = 20;
    private const int SwatchGap = 6;
    private const int PadX = 4;
    private Color selectedColor;
    private Color? customColor;
    private int hoveredIndex = -1;

    internal event Action<Color>? ColorSelected;
    internal Color SelectedColor => selectedColor;

    internal ColorSwatchPalette(Color initial)
    {
        selectedColor = initial;
        if (!EditorTheme.PresetColors.Any(c => c.ToArgb() == initial.ToArgb()))
            customColor = initial;
        Height = 28;
        int totalItems = EditorTheme.PresetColors.Length + 1;
        Width = PadX * 2 + totalItems * SwatchDiameter + (totalItems - 1) * SwatchGap + 4;
        Margin = new Padding(0, 0, 6, 0);
        Cursor = Cursors.Hand;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
    }

    internal void SetColor(Color color)
    {
        selectedColor = color;
        if (!EditorTheme.PresetColors.Any(c => c.ToArgb() == color.ToArgb()))
            customColor = color;
        Invalidate();
    }

    private Rectangle SwatchRect(int index)
    {
        int x = PadX + index * (SwatchDiameter + SwatchGap);
        int y = (Height - SwatchDiameter) / 2;
        return new Rectangle(x, y, SwatchDiameter, SwatchDiameter);
    }

    private int HitTest(Point pt)
    {
        int count = EditorTheme.PresetColors.Length + 1;
        for (int i = 0; i < count; i++)
        {
            var r = Rectangle.Inflate(SwatchRect(i), 2, 2);
            if (r.Contains(pt)) return i;
        }
        return -1;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int hit = HitTest(e.Location);
        if (hit != hoveredIndex)
        {
            hoveredIndex = hit;
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (hoveredIndex != -1) { hoveredIndex = -1; Invalidate(); }
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (e.Button != MouseButtons.Left) return;
        int hit = HitTest(e.Location);
        if (hit < 0) return;

        if (hit < EditorTheme.PresetColors.Length)
        {
            selectedColor = EditorTheme.PresetColors[hit];
            Invalidate();
            ColorSelected?.Invoke(selectedColor);
        }
        else
        {
            using var dialog = new ColorDialog { Color = selectedColor, FullOpen = true };
            if (dialog.ShowDialog(FindForm()) == DialogResult.OK)
            {
                selectedColor = dialog.Color;
                customColor = dialog.Color;
                Invalidate();
                ColorSelected?.Invoke(selectedColor);
            }
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        bool selectedIsPreset = false;
        for (int i = 0; i < EditorTheme.PresetColors.Length; i++)
        {
            var color = EditorTheme.PresetColors[i];
            bool isSelected = color.ToArgb() == selectedColor.ToArgb();
            if (isSelected) selectedIsPreset = true;
            var r = SwatchRect(i);

            if (isSelected || hoveredIndex == i)
            {
                using var ring = new Pen(isSelected ? EditorTheme.ActiveBg : Color.FromArgb(148, 163, 184), isSelected ? 2f : 1.5f);
                g.DrawEllipse(ring, r.X - 2, r.Y - 2, r.Width + 4, r.Height + 4);
            }

            using var fill = new SolidBrush(color);
            g.FillEllipse(fill, r.X + 1, r.Y + 1, r.Width - 2, r.Height - 2);
            if (color.GetBrightness() > 0.88f)
            {
                using var border = new Pen(Color.FromArgb(196, 208, 218), 1f);
                g.DrawEllipse(border, r.X + 1, r.Y + 1, r.Width - 2, r.Height - 2);
            }
        }

        // 最后一个：自选颜色（彩虹环 + 加号，选中自定义色时内部填充该颜色）
        int customIdx = EditorTheme.PresetColors.Length;
        var cr = SwatchRect(customIdx);
        bool customActive = !selectedIsPreset;
        if (customActive || hoveredIndex == customIdx)
        {
            using var ring = new Pen(customActive ? EditorTheme.ActiveBg : Color.FromArgb(148, 163, 184), customActive ? 2f : 1.5f);
            g.DrawEllipse(ring, cr.X - 2, cr.Y - 2, cr.Width + 4, cr.Height + 4);
        }

        if (customActive && customColor is { } c)
        {
            using var fill = new SolidBrush(c);
            g.FillEllipse(fill, cr.X + 1, cr.Y + 1, cr.Width - 2, cr.Height - 2);
        }
        else
        {
            Color[] rainbow =
            [
                Color.FromArgb(239, 68, 68),
                Color.FromArgb(245, 158, 11),
                Color.FromArgb(34, 197, 94),
                Color.FromArgb(59, 130, 246),
                Color.FromArgb(168, 85, 247)
            ];
            for (int k = 0; k < rainbow.Length; k++)
            {
                using var segPen = new Pen(rainbow[k], 2.4f);
                g.DrawArc(segPen, cr.X + 2, cr.Y + 2, cr.Width - 4, cr.Height - 4, k * 72, 72);
            }
        }

        Color plusColor = customActive && customColor is { } cc && cc.GetBrightness() < 0.6f ? Color.White : Theme.Ink;
        using var plusPen = new Pen(plusColor, 1.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        float mx = cr.X + cr.Width / 2f;
        float my = cr.Y + cr.Height / 2f;
        g.DrawLine(plusPen, mx - 3.5f, my, mx + 3.5f, my);
        g.DrawLine(plusPen, mx, my - 3.5f, mx, my + 3.5f);
    }
}

internal static class EditorCursors
{
    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo
    {
        public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public nint hbmMask;
        public nint hbmColor;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetIconInfo(nint hIcon, out IconInfo info);

    [DllImport("user32.dll")]
    private static extern nint CreateIconIndirect(ref IconInfo icon);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(nint handle);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(nint handle);

    internal static (Cursor Cursor, nint Handle) CreatePencilCursor()
    {
        using var bmp = new Bitmap(32, 32, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Transparent);
            g.SmoothingMode = SmoothingMode.AntiAlias;

            // 笔尖（左下角 x=2, y=29 为热点）
            PointF[] tipWood = [new(2.5f, 29.5f), new(6.5f, 20.5f), new(11.5f, 25.5f)];
            using (var woodBrush = new SolidBrush(Color.FromArgb(245, 222, 179)))
                g.FillPolygon(woodBrush, tipWood);

            PointF[] graphite = [new(2.5f, 29.5f), new(4.3f, 25.2f), new(6.8f, 27.7f)];
            using (var leadBrush = new SolidBrush(Color.FromArgb(30, 41, 59)))
                g.FillPolygon(leadBrush, graphite);

            // 铅笔主体（黄色）
            PointF[] body = [new(6.5f, 20.5f), new(20.5f, 6.5f), new(25.5f, 11.5f), new(11.5f, 25.5f)];
            using (var bodyBrush = new SolidBrush(Color.FromArgb(250, 204, 21)))
                g.FillPolygon(bodyBrush, body);

            // 金属箍
            PointF[] ferrule = [new(20.5f, 6.5f), new(22.8f, 4.2f), new(27.8f, 9.2f), new(25.5f, 11.5f)];
            using (var metalBrush = new SolidBrush(Color.FromArgb(203, 213, 225)))
                g.FillPolygon(metalBrush, ferrule);

            // 橡皮擦（粉色）
            PointF[] eraser = [new(22.8f, 4.2f), new(25.2f, 2.0f), new(30.0f, 6.8f), new(27.8f, 9.2f)];
            using (var eraserBrush = new SolidBrush(Color.FromArgb(244, 114, 182)))
                g.FillPolygon(eraserBrush, eraser);

            // 清晰描边
            PointF[] outline = [new(2.5f, 29.5f), new(6.5f, 20.5f), new(25.2f, 2.0f), new(30.0f, 6.8f), new(11.5f, 25.5f)];
            using var outlinePen = new Pen(Color.FromArgb(30, 41, 59), 1.3f) { LineJoin = LineJoin.Round };
            g.DrawPolygon(outlinePen, outline);
            g.DrawLine(outlinePen, 6.5f, 20.5f, 11.5f, 25.5f);
            g.DrawLine(outlinePen, 20.5f, 6.5f, 25.5f, 11.5f);
        }

        nint hIcon = bmp.GetHicon();
        try
        {
            if (!GetIconInfo(hIcon, out var info)) return (Cursors.Cross, 0);
            try
            {
                info.fIcon = false;
                info.xHotspot = 2;
                info.yHotspot = 29;
                nint cursorHandle = CreateIconIndirect(ref info);
                if (cursorHandle == 0) return (Cursors.Cross, 0);
                return (new Cursor(cursorHandle), cursorHandle);
            }
            finally
            {
                if (info.hbmColor != 0) DeleteObject(info.hbmColor);
                if (info.hbmMask != 0) DeleteObject(info.hbmMask);
            }
        }
        finally
        {
            if (hIcon != 0) DestroyIcon(hIcon);
        }
    }

    internal static void Release(nint handle)
    {
        if (handle != 0) DestroyIcon(handle);
    }
}
