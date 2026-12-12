using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace SnapLink;

internal sealed class ImageEditorWindow : Form
{
    private readonly List<Bitmap> history = new();
    private readonly Bitmap initial;
    private readonly Shortcut textRecognitionShortcut;
    private readonly EditorCanvas canvas;
    private readonly Label hint = Theme.Label("", Theme.Muted);
    private readonly Label dimensions = Theme.Label("", Theme.Muted);
    private readonly Dictionary<EditorTool, ModernToolButton> tools = new();
    private readonly Dictionary<EditorShape, ModernToolButton> shapeButtons = new();
    private readonly TableLayoutPanel root;
    private readonly TableLayoutPanel headerLayout;
    private readonly FlowLayoutPanel shapeBar;
    private readonly ColorSwatchPalette colorPalette;
    private readonly Label strokeLabel;
    private readonly NumericUpDown stroke = new() { Minimum = 1, Maximum = 100, Value = 5, Width = 54 };
    private readonly Label fontSizeLabel;
    private readonly NumericUpDown fontSizeBox = new() { Minimum = 8, Maximum = 300, Value = 24, Width = 58 };
    private readonly ModernToolButton applyCrop;
    private readonly ModernToolButton cancelCrop;
    private readonly ModernToolButton confirmDraft;
    private readonly ModernToolButton cancelDraft;
    private readonly ModernToolButton fillToggle;
    private readonly Control fillDivider;
    private readonly ModernToolButton undo;
    private readonly ModernToolButton redo;
    private readonly ModernToolButton save;
    private readonly ToolTip tips = new();
    private int current;
    private EditorTool tool;
    private EditorShape shape = EditorShape.Rectangle;
    private bool shapeFilled;
    private Color ink = Color.FromArgb(227, 48, 53);
    private int textSize;

    internal Bitmap EditedImage => history[current];
    private bool Changed => EditedImage != initial || canvas.HasDraft;

    internal ImageEditorWindow(Bitmap image, string filename, Shortcut textRecognitionShortcut)
    {
        initial = image;
        this.textRecognitionShortcut = textRecognitionShortcut;
        history.Add(image);
        textSize = Math.Clamp(image.Width / 48, 18, 90);
        fontSizeBox.Value = textSize;

        Text = $"截图编辑 · {filename}";
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(1060, 710);
        MinimumSize = new Size(840, 500);
        Font = Theme.Body;
        BackColor = Color.FromArgb(236, 242, 246);

        root = Theme.Grid();
        root.Padding = new Padding(12, 10, 12, 8);
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 104));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));

        // 顶部现代圆角工具栏卡片
        var headerCard = new RoundedCardPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(10, 8, 10, 8),
            Margin = new Padding(0, 0, 0, 8),
            CardColor = EditorTheme.Surface,
            BorderColor = EditorTheme.Border
        };

        headerLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
            BackColor = Color.Transparent
        };
        headerLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        headerLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
        headerLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
        headerLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 0));

        // 第一行：主工具 + 识别 + 撤销/重做 + 保存/关闭
        var mainBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            WrapContents = false,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
            BackColor = Color.Transparent
        };
        AddTool(mainBar, EditorTool.View, "浏览", EditorIcon.Pointer);
        AddTool(mainBar, EditorTool.Crop, "裁剪", EditorIcon.Crop);
        AddTool(mainBar, EditorTool.Text, "文字", EditorIcon.Text);
        AddTool(mainBar, EditorTool.Pen, "画笔", EditorIcon.Pen);
        AddTool(mainBar, EditorTool.Shape, "图形", EditorIcon.Shape);
        mainBar.Controls.Add(CreateDivider(24));

        var qrBtn = new ModernToolButton("识别二维码", EditorIcon.QrCode, () => Recognize(RecognitionKind.QrCode));
        var ocrBtn = new ModernToolButton("图片识字", EditorIcon.Ocr, () => Recognize(RecognitionKind.Text));
        ocrBtn.AccessibleDescription = textRecognitionShortcut.ToString();
        tips.SetToolTip(ocrBtn, $"图片识字 ({textRecognitionShortcut})");
        mainBar.Controls.Add(qrBtn);
        mainBar.Controls.Add(ocrBtn);
        mainBar.Controls.Add(CreateDivider(24));

        undo = new ModernToolButton("撤销", EditorIcon.Undo, Undo);
        redo = new ModernToolButton("重做", EditorIcon.Redo, Redo);
        save = new ModernToolButton("保存并上传", EditorIcon.Upload, Save, primary: true);
        var closeBtn = new ModernToolButton("关闭", EditorIcon.Close, Close);
        tips.SetToolTip(undo, "撤销 (Ctrl + Z)");
        tips.SetToolTip(redo, "重做 (Ctrl + Y)");
        tips.SetToolTip(save, "保存修改并上传 (Ctrl + S)");
        mainBar.Controls.AddRange([undo, redo, save, closeBtn]);
        headerLayout.Controls.Add(mainBar, 0, 0);

        // 第二行：颜色色块 + 线宽/字号 + 上下文操作按钮
        var styleCard = new RoundedCardPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(8, 5, 8, 5),
            Margin = Padding.Empty,
            CardColor = EditorTheme.SubBar,
            BorderColor = Color.FromArgb(228, 236, 242),
            CornerRadius = 8
        };
        var styleBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            WrapContents = false,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
            BackColor = Color.Transparent
        };
        var colorTag = new Label
        {
            Text = "颜色", AutoSize = true, ForeColor = Theme.Muted, Font = new Font("Microsoft YaHei UI", 8.8f),
            Margin = new Padding(0, 6, 4, 0), BackColor = Color.Transparent
        };
        colorPalette = new ColorSwatchPalette(ink);
        colorPalette.ColorSelected += OnColorPicked;
        tips.SetToolTip(colorPalette, "点击色块直接选色，最右侧「+」自选任意颜色");
        styleBar.Controls.Add(colorTag);
        styleBar.Controls.Add(colorPalette);
        styleBar.Controls.Add(CreateDivider(20));

        strokeLabel = new Label
        {
            Text = "线宽", AutoSize = true, ForeColor = Theme.Muted, Font = new Font("Microsoft YaHei UI", 8.8f),
            Margin = new Padding(0, 6, 4, 0), BackColor = Color.Transparent
        };
        stroke.Margin = new Padding(0, 3, 8, 0);
        stroke.AccessibleName = "画笔和图形线宽";
        styleBar.Controls.Add(strokeLabel);
        styleBar.Controls.Add(stroke);

        fontSizeLabel = new Label
        {
            Text = "字号", AutoSize = true, ForeColor = Theme.Muted, Font = new Font("Microsoft YaHei UI", 8.8f),
            Margin = new Padding(0, 6, 4, 0), BackColor = Color.Transparent, Visible = false
        };
        fontSizeBox.Margin = new Padding(0, 3, 8, 0);
        fontSizeBox.AccessibleName = "文字字号";
        fontSizeBox.Visible = false;
        fontSizeBox.ValueChanged += (_, _) =>
        {
            textSize = (int)fontSizeBox.Value;
            canvas?.SetTextDraftFontSize(textSize);
        };
        styleBar.Controls.Add(fontSizeLabel);
        styleBar.Controls.Add(fontSizeBox);

        applyCrop = new ModernToolButton("应用裁剪", EditorIcon.Check, ApplyCrop, primary: true, compact: true) { Visible = false };
        cancelCrop = new ModernToolButton("取消选区", EditorIcon.Cancel, () => canvas?.ClearSelection(), compact: true) { Visible = false };
        confirmDraft = new ModernToolButton("确认放置", EditorIcon.Check, CommitActiveDraft, primary: true, compact: true) { Visible = false };
        cancelDraft = new ModernToolButton("取消", EditorIcon.Cancel, CancelActiveDraft, compact: true) { Visible = false };
        tips.SetToolTip(confirmDraft, "将当前文字/图形应用到图片 (Enter)");
        tips.SetToolTip(cancelDraft, "取消当前未落盘的文字/图形，不修改图片 (Esc / 右键)");
        styleBar.Controls.AddRange([applyCrop, cancelCrop, confirmDraft, cancelDraft]);
        styleCard.Controls.Add(styleBar);
        headerLayout.Controls.Add(styleCard, 0, 1);

        // 第三行：图形样式选择器（仅在图形工具或图形草稿激活时显示）
        shapeBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            WrapContents = false,
            Margin = new Padding(0, 6, 0, 0),
            Padding = new Padding(2, 0, 2, 0),
            BackColor = Color.Transparent,
            Visible = false
        };
        var shapeTag = new Label
        {
            Text = "图形样式", AutoSize = true, ForeColor = Theme.Muted, Font = new Font("Microsoft YaHei UI", 8.8f),
            Margin = new Padding(4, 6, 8, 0), BackColor = Color.Transparent
        };
        shapeBar.Controls.Add(shapeTag);
        foreach (EditorShape s in Enum.GetValues<EditorShape>())
        {
            var capturedShape = s;
            var btn = new ModernToolButton(EditorTheme.ShapeName(s), EditorTheme.ShapeIcon(s),
                () => SelectShape(capturedShape), compact: true);
            shapeButtons.Add(s, btn);
            shapeBar.Controls.Add(btn);
        }
        fillDivider = new Panel
        {
            Width = 1, Height = 18, BackColor = Color.FromArgb(218, 228, 236),
            Margin = new Padding(4, 5, 8, 0)
        };
        fillToggle = new ModernToolButton("空心描边", EditorIcon.ShapeRect, ToggleShapeFill, compact: true);
        tips.SetToolTip(fillToggle, "点击切换图形填充模式：空心描边 / 实心填充");
        shapeBar.Controls.Add(fillDivider);
        shapeBar.Controls.Add(fillToggle);
        headerLayout.Controls.Add(shapeBar, 0, 2);

        headerCard.Controls.Add(headerLayout);
        root.Controls.Add(headerCard, 0, 0);

        // 中部画布
        canvas = new EditorCanvas(image);
        canvas.GestureCompleted += FinishGesture;
        canvas.CropChanged += UpdateContextButtons;
        canvas.DraftChanged += OnDraftChanged;
        canvas.DraftCommitRequested += CommitActiveDraft;
        canvas.TextDraftEditRequested += EditExistingTextDraft;
        stroke.ValueChanged += (_, _) => canvas.SetInk(ink, (int)stroke.Value);
        root.Controls.Add(canvas, 0, 1);

        // 底部状态栏
        var footer = Theme.Grid(2);
        footer.Margin = new Padding(2, 4, 2, 0);
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 190));
        dimensions.TextAlign = ContentAlignment.MiddleRight;
        footer.Controls.Add(hint, 0, 0);
        footer.Controls.Add(dimensions, 1, 0);
        root.Controls.Add(footer, 0, 2);
        Controls.Add(root);

        SelectShape(EditorShape.Rectangle);
        SelectTool(EditorTool.View);
        canvas.SetInk(ink, (int)stroke.Value);
        RefreshImage();
    }

    private static Control CreateDivider(int height) => new Panel
    {
        Width = 1,
        Height = height,
        BackColor = Color.FromArgb(218, 228, 236),
        Margin = new Padding(4, (34 - height) / 2, 10, 0)
    };

    private void AddTool(FlowLayoutPanel actions, EditorTool value, string caption, EditorIcon icon)
    {
        var button = new ModernToolButton(caption, icon, () => SelectTool(value));
        tools.Add(value, button);
        actions.Controls.Add(button);
    }

    private void SelectTool(EditorTool value)
    {
        if (canvas.HasDraft && tool != value)
            CommitActiveDraft();

        tool = value;
        if (tool == EditorTool.Crop && shape == EditorShape.Arrow)
            SelectShape(EditorShape.Rectangle);
        canvas.SetTool(value);
        foreach (var (mode, button) in tools)
            button.Active = mode == value;

        UpdateHint();
        UpdateContextButtons();
    }

    private void SelectShape(EditorShape value)
    {
        shape = value;
        canvas.SetShape(value);
        foreach (var (s, btn) in shapeButtons)
            btn.Active = s == value;
        UpdateHint();
    }

    private void ToggleShapeFill()
    {
        shapeFilled = !shapeFilled;
        fillToggle.Active = shapeFilled;
        fillToggle.Text = shapeFilled ? "实心填充" : "空心描边";
        canvas.SetShapeFilled(shapeFilled);
        UpdateHint();
    }

    private void OnColorPicked(Color picked)
    {
        ink = picked;
        canvas.SetInk(ink, (int)stroke.Value);
    }

    private void OnDraftChanged()
    {
        if (canvas.ActiveTextDraft is { } td)
        {
            ink = td.Color;
            colorPalette.SetColor(ink);
            textSize = Math.Clamp(td.FontSize, (int)fontSizeBox.Minimum, (int)fontSizeBox.Maximum);
            fontSizeBox.Value = textSize;
        }
        UpdateHint();
        UpdateContextButtons();
        UpdateActionStates();
    }

    private void UpdateHint()
    {
        if (canvas.ActiveTextDraft is not null)
        {
            hint.Text = "拖动文字可调整位置，双击可改字；上方可直接换色/调字号，按 Enter 确认放置，Esc 或右键取消。";
            return;
        }
        if (canvas.ActiveShapeDraft is not null)
        {
            hint.Text = $"拖动「{EditorTheme.ShapeName(canvas.ActiveShapeDraft.Shape)}」可调整位置，上方可切换样式/颜色/线宽，按 Enter 确认，Esc 或右键取消。";
            return;
        }
        hint.Text = tool switch
        {
            EditorTool.Crop => $"框选要保留的「{EditorTheme.ShapeName(shape)}」区域（支持多图形透明背景裁剪），点击「应用裁剪」或按 Enter。",
            EditorTool.Text => "在图片上点击要添加文字的位置，添加后可用鼠标自由拖动位置。",
            EditorTool.Pen => "在图片上拖动绘制，可用 Ctrl + Z 随时撤销。",
            EditorTool.Shape => $"在图片上拖出「{EditorTheme.ShapeName(shape)}」；松开后仍可拖动调整，按 Esc 或右键可取消。",
            _ => "选择上方工具编辑图片，点击色块直接换色。"
        };
    }

    private void UpdateContextButtons()
    {
        Rectangle area = canvas.CropSelection;
        bool isCrop = tool == EditorTool.Crop;
        applyCrop.Visible = isCrop;
        applyCrop.Enabled = area.Width >= 2 && area.Height >= 2;
        cancelCrop.Visible = isCrop && area.Width > 0 && area.Height > 0;

        bool hasDraft = canvas.HasDraft;
        confirmDraft.Visible = hasDraft;
        cancelDraft.Visible = hasDraft;

        bool showFontSize = tool == EditorTool.Text || canvas.ActiveTextDraft is not null;
        fontSizeLabel.Visible = showFontSize;
        fontSizeBox.Visible = showFontSize;
        strokeLabel.Visible = !showFontSize;
        stroke.Visible = !showFontSize;

        bool showShapes = tool is EditorTool.Shape or EditorTool.Crop || canvas.ActiveShapeDraft is not null;
        bool isShapeMode = tool != EditorTool.Crop;
        if (shapeButtons.TryGetValue(EditorShape.Arrow, out var arrowBtn))
            arrowBtn.Visible = isShapeMode;
        fillDivider.Visible = isShapeMode;
        fillToggle.Visible = isShapeMode;
        shapeBar.Visible = showShapes;
        headerLayout.RowStyles[2].Height = showShapes ? 36 : 0;
        root.RowStyles[0].Height = showShapes ? 140 : 104;
    }

    internal void TriggerTextRecognition() => Recognize(RecognitionKind.Text);

    private void Recognize(RecognitionKind kind)
    {
        if (canvas.HasDraft) CommitActiveDraft();
        try
        {
            RecognitionDialog.Open(new Bitmap(EditedImage), kind);
        }
        catch (Exception error) when (error is ExternalException or ArgumentException or OutOfMemoryException)
        { hint.Text = "无法读取图片。"; }
    }

    private void FinishGesture(EditorTool mode, Point[] points)
    {
        if (mode == EditorTool.Text)
        {
            var value = RequestText("", textSize, ink);
            if (value is null) return;
            textSize = value.Value.Size;
            ink = value.Value.Color;
            colorPalette.SetColor(ink);
            fontSizeBox.Value = Math.Clamp(textSize, (int)fontSizeBox.Minimum, (int)fontSizeBox.Maximum);
            canvas.SetInk(ink, (int)stroke.Value);
            canvas.SetTextDraft(new TextDraft
            {
                Text = value.Value.Text,
                FontSize = textSize,
                Color = ink,
                Location = points[0]
            });
            return;
        }
        if (mode != EditorTool.Pen) return;
        float line = (float)stroke.Value;
        PaintImage(graphics =>
        {
            if (points.Length >= 2)
            {
                using var pen = new Pen(ink, line)
                { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
                graphics.DrawLines(pen, points);
            }
            else
            {
                using var brush = new SolidBrush(ink);
                graphics.FillEllipse(brush, points[0].X - line / 2, points[0].Y - line / 2, line, line);
            }
        });
    }

    private void EditExistingTextDraft(TextDraft draft)
    {
        var updated = RequestText(draft.Text, draft.FontSize, draft.Color);
        if (updated is null) return;
        draft.Text = updated.Value.Text;
        draft.FontSize = updated.Value.Size;
        draft.Color = updated.Value.Color;
        textSize = draft.FontSize;
        ink = draft.Color;
        colorPalette.SetColor(ink);
        fontSizeBox.Value = Math.Clamp(textSize, (int)fontSizeBox.Minimum, (int)fontSizeBox.Maximum);
        canvas.SetInk(ink, (int)stroke.Value);
        canvas.Invalidate();
    }

    private void CommitActiveDraft()
    {
        if (canvas.ActiveTextDraft is { } td)
        {
            canvas.ClearDraft();
            PaintImage(graphics =>
            {
                graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                using var font = new Font("Microsoft YaHei UI", td.FontSize, FontStyle.Regular, GraphicsUnit.Pixel);
                using var brush = new SolidBrush(td.Color);
                graphics.DrawString(td.Text, font, brush, td.Location);
            });
            return;
        }
        if (canvas.ActiveShapeDraft is { } sd)
        {
            canvas.ClearDraft();
            PaintImage(graphics =>
            {
                using var pen = new Pen(sd.Color, sd.LineWidth)
                { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
                EditorTheme.DrawShape(graphics, pen, sd.Shape, sd.Start, sd.End, sd.Filled);
            });
        }
    }

    private void CancelActiveDraft()
    {
        canvas.ClearDraft();
        UpdateActionStates();
    }

    private (string Text, int Size, Color Color)? RequestText(string initialText, int initialSize, Color initialColor)
    {
        using var dialog = new Form
        {
            Text = string.IsNullOrEmpty(initialText) ? "添加文字" : "编辑文字",
            ClientSize = new Size(490, 275),
            Font = Theme.Body,
            BackColor = Theme.Background,
            StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MinimizeBox = false,
            MaximizeBox = false,
            ShowInTaskbar = false
        };
        var layout = Theme.Grid();
        layout.Padding = new Padding(14);
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));

        var input = new TextBox
        {
            Text = initialText,
            Multiline = true,
            ScrollBars = ScrollBars.Vertical,
            AcceptsReturn = true,
            Dock = DockStyle.Fill,
            MaxLength = 5000,
            Font = new Font("Microsoft YaHei UI", 10.5f),
            AccessibleName = "要添加的文字"
        };

        Color chosenColor = initialColor;
        var colorRow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            WrapContents = false,
            Margin = new Padding(0, 6, 0, 0),
            Padding = Padding.Empty
        };
        colorRow.Controls.Add(new Label
        {
            Text = "文字颜色", AutoSize = true, ForeColor = Theme.Muted, Margin = new Padding(0, 6, 6, 0)
        });
        var palette = new ColorSwatchPalette(chosenColor);
        palette.ColorSelected += c => chosenColor = c;
        colorRow.Controls.Add(palette);

        var size = new NumericUpDown
        {
            Minimum = 8, Maximum = 300, Value = Math.Clamp(initialSize, 8, 300), Width = 64,
            Margin = new Padding(0, 6, 14, 0), AccessibleName = "字号，单位像素"
        };
        var actions = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            WrapContents = false,
            Padding = new Padding(0, 6, 0, 0),
            Margin = Padding.Empty
        };
        actions.Controls.Add(new Label { Text = "字号", AutoSize = true, ForeColor = Theme.Muted, Margin = new Padding(0, 9, 6, 0) });
        actions.Controls.Add(size);

        var insert = new ModernToolButton("确定（可拖动位置）", EditorIcon.Check, () => dialog.DialogResult = DialogResult.OK, primary: true);
        insert.Enabled = !string.IsNullOrWhiteSpace(initialText);
        input.TextChanged += (_, _) => insert.Enabled = !string.IsNullOrWhiteSpace(input.Text);
        input.KeyDown += (_, e) =>
        {
            if (e.Control && e.KeyCode == Keys.Enter && insert.Enabled)
            {
                e.SuppressKeyPress = true;
                dialog.DialogResult = DialogResult.OK;
            }
        };
        var cancel = new ModernToolButton("取消", EditorIcon.Cancel, () => dialog.DialogResult = DialogResult.Cancel);
        actions.Controls.Add(insert);
        actions.Controls.Add(cancel);

        layout.Controls.Add(input, 0, 0);
        layout.Controls.Add(colorRow, 0, 1);
        layout.Controls.Add(actions, 0, 2);
        dialog.Controls.Add(layout);
        dialog.ActiveControl = input;
        input.SelectionStart = input.Text.Length;
        return dialog.ShowDialog(this) == DialogResult.OK ? (input.Text, (int)size.Value, chosenColor) : null;
    }

    private void PaintImage(Action<Graphics> draw)
    {
        Bitmap? next = null;
        try
        {
            next = new Bitmap(EditedImage);
            using (var graphics = Graphics.FromImage(next))
            {
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                draw(graphics);
            }
            Commit(next);
            next = null;
        }
        catch (Exception error) when (error is ExternalException or ArgumentException or OutOfMemoryException)
        { hint.Text = "无法应用修改。"; }
        finally { next?.Dispose(); }
    }

    private void ApplyCrop()
    {
        Rectangle crop = canvas.CropSelection;
        if (crop.Width < 2 || crop.Height < 2) return;
        try
        {
            if (shape is EditorShape.Rectangle or EditorShape.Arrow)
            {
                Commit(EditedImage.Clone(crop, PixelFormat.Format32bppArgb));
                return;
            }
            var clipped = new Bitmap(crop.Width, crop.Height, PixelFormat.Format32bppArgb);
            try
            {
                using (var g = Graphics.FromImage(clipped))
                {
                    g.Clear(Color.Transparent);
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    using var path = EditorTheme.CreateShapePath(shape, new RectangleF(0, 0, crop.Width, crop.Height));
                    g.SetClip(path);
                    g.DrawImage(EditedImage, new Rectangle(0, 0, crop.Width, crop.Height), crop, GraphicsUnit.Pixel);
                }
                Commit(clipped);
                clipped = null;
            }
            finally { clipped?.Dispose(); }
        }
        catch (Exception error) when (error is ExternalException or ArgumentException or OutOfMemoryException)
        { hint.Text = "无法应用裁剪。"; }
    }

    private void Commit(Bitmap bitmap)
    {
        for (int index = history.Count - 1; index > current; index--)
        {
            history[index].Dispose();
            history.RemoveAt(index);
        }
        history.Add(bitmap);
        current++;
        long bytes = history.Sum(item => (long)item.Width * item.Height * 4);
        while (history.Count > 2 && (history.Count > 20 || bytes > 128L * 1024 * 1024))
        {
            Bitmap oldest = history[0];
            bytes -= (long)oldest.Width * oldest.Height * 4;
            history.RemoveAt(0);
            oldest.Dispose();
            current--;
        }
        RefreshImage();
    }

    private void Undo()
    {
        if (canvas.HasDraft)
        {
            CancelActiveDraft();
            return;
        }
        if (current <= 0) return;
        current--;
        RefreshImage();
    }

    private void Redo()
    {
        if (canvas.HasDraft) CancelActiveDraft();
        if (current >= history.Count - 1) return;
        current++;
        RefreshImage();
    }

    private void RefreshImage()
    {
        canvas.SetImage(EditedImage);
        dimensions.Text = $"{EditedImage.Width} × {EditedImage.Height} 像素";
        UpdateActionStates();
    }

    private void UpdateActionStates()
    {
        undo.Enabled = canvas.HasDraft || current > 0;
        redo.Enabled = !canvas.HasDraft && current < history.Count - 1;
        save.Enabled = Changed;
    }

    private void Save()
    {
        if (canvas.HasDraft) CommitActiveDraft();
        if (!Changed) return;
        DialogResult = DialogResult.OK;
        Close();
    }

    protected override bool ProcessCmdKey(ref Message message, Keys keyData)
    {
        if (Shortcut.FromKey(keyData) == textRecognitionShortcut)
        {
            Recognize(RecognitionKind.Text);
            return true;
        }
        switch (keyData)
        {
            case Keys.Control | Keys.Z: Undo(); return true;
            case Keys.Control | Keys.Y: Redo(); return true;
            case Keys.Control | Keys.S: Save(); return true;
            case Keys.Enter when canvas.HasDraft: CommitActiveDraft(); return true;
            case Keys.Enter when tool == EditorTool.Crop && applyCrop.Enabled: ApplyCrop(); return true;
            case Keys.Escape:
                if (canvas.HasDraft) CancelActiveDraft();
                else if (canvas.CropSelection.Width > 0) canvas.ClearSelection();
                else Close();
                return true;
            default: return base.ProcessCmdKey(ref message, keyData);
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing && DialogResult != DialogResult.OK && Changed)
        {
            var answer = MessageBox.Show(this, "保存修改并上传后关闭？", "关闭图片编辑",
                MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
            if (answer == DialogResult.Cancel)
            {
                DialogResult = DialogResult.None;
                e.Cancel = true;
            }
            else if (answer == DialogResult.Yes)
            {
                if (canvas.HasDraft) CommitActiveDraft();
                DialogResult = DialogResult.OK;
            }
            else
            {
                DialogResult = DialogResult.Cancel;
            }
        }
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            tips.Dispose();
            foreach (var bitmap in history) bitmap.Dispose();
        }
        base.Dispose(disposing);
    }
}

internal sealed class RoundedCardPanel : Panel
{
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color CardColor { get; set; } = Color.White;
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color BorderColor { get; set; } = EditorTheme.Border;
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int CornerRadius { get; set; } = 10;

    internal RoundedCardPanel()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var rect = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        using var path = EditorTheme.RoundedRect(rect, CornerRadius);
        using var fill = new SolidBrush(CardColor);
        using var pen = new Pen(BorderColor, 1f);
        g.FillPath(fill, path);
        g.DrawPath(pen, path);
    }
}
