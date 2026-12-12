namespace SnapLink;

internal static class Theme
{
    internal static readonly Color Background = Color.FromArgb(239, 244, 247);
    internal static readonly Color Ink = Color.FromArgb(22, 39, 52);
    internal static readonly Color Muted = Color.FromArgb(71, 93, 108);
    internal static readonly Color Accent = Color.FromArgb(0, 106, 89);
    internal static readonly Color Line = Color.FromArgb(196, 212, 221);
    internal static readonly Color Error = Color.FromArgb(161, 49, 45);
    internal static readonly Color Canvas = Color.FromArgb(20, 35, 48);
    internal static readonly Font Body = new("Microsoft YaHei UI", 9.5f);
    internal static readonly Font Title = new("Microsoft YaHei UI", 23f, FontStyle.Bold);
    internal static readonly Font Heading = new("Microsoft YaHei UI", 12.5f, FontStyle.Bold);

    internal static Label Label(string text, Color? color = null, Font? font = null) => new()
    {
        Text = text, ForeColor = color ?? Ink, Font = font ?? Body, Dock = DockStyle.Fill,
        TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true, Margin = Padding.Empty
    };

    internal static Button Button(string text, Action action, bool primary = false)
    {
        var button = new ModernButton(text, primary);
        button.Click += (_, _) => action();
        return button;
    }

    internal static FlowLayoutPanel Flow() => new()
    {
        Dock = DockStyle.Fill, WrapContents = false, Margin = Padding.Empty
    };

    internal static TableLayoutPanel Grid(int cols = 1) => new()
    {
        Dock = DockStyle.Fill, ColumnCount = cols, Margin = Padding.Empty
    };
}
