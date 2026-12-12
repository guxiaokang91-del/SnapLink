namespace SnapLink;

internal sealed class CookieDialog : Form
{
    private readonly TextBox input = new()
    {
        Dock = DockStyle.Top, UseSystemPasswordChar = true, MaxLength = 24576
    };

    public List<(string Name, string Value)> Cookies { get; private set; } = new();

    public CookieDialog()
    {
        Text = "导入头条登录 Cookie";
        Font = Theme.Body;
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        ClientSize = new Size(570, 220);
        var layout = Theme.Grid();
        layout.Padding = new Padding(22);
        foreach (int height in new[] { 32, 36, 36, 28, 40 }) layout.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
        layout.Controls.Add(Theme.Label("粘贴你自己账号发往 mp.toutiao.com 的整条 Cookie 请求标头。"), 0, 0);
        layout.Controls.Add(input, 0, 1);
        layout.Controls.Add(Theme.Label("头条可能会要求重新验证。登录失效时可在内置窗口重新登录。", Theme.Muted), 0, 2);
        var status = Theme.Label("", Theme.Error);
        layout.Controls.Add(status, 0, 3);
        var buttons = Theme.Flow();
        buttons.Controls.Add(Theme.Button("导入", () =>
        {
            if (!TryParse(input.Text, out var cookies))
            {
                status.Text = "格式无效。示例  name=value; other=value";
                return;
            }
            Cookies = cookies;
            input.Clear();
            DialogResult = DialogResult.OK;
        }, primary: true));
        layout.Controls.Add(buttons, 0, 4);
        Controls.Add(layout);
    }

    internal static bool TryParse(string input, out List<(string Name, string Value)> cookies)
    {
        cookies = new();
        if (input.Any(c => c is '\r' or '\n')) return false;
        input = input.Trim();
        if (input.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase)) input = input[7..];
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (string fragment in input.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            int split = fragment.IndexOf('=');
            if (split <= 0) return false;
            string name = fragment[..split];
            string value = fragment[(split + 1)..];
            if (!name.All(c => char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^`_|~".Contains(c)) ||
                value.Any(c => c <= 32 || c >= 127) || !names.Add(name))
                return false;
            cookies.Add((name, value));
        }
        return cookies.Count > 0;
    }
}
