using System.Drawing.Drawing2D;

namespace CodexAutoResume;

internal static class Appearance
{
    internal static bool IsDay(string dataDir)
    {
        var file = Path.Combine(dataDir, "theme.txt");
        try { return !File.Exists(file) || File.ReadAllText(file).Trim() != "dark"; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warn("无法读取主题偏好，本次使用浅色。");
            return true;
        }
    }
}

/// <summary>Retain native tray keyboard behavior, using the same surface colors as the dashboard.</summary>
internal sealed class TrayTheme(bool day) : ToolStripProfessionalRenderer
{
    private readonly Color _paper = day ? Color.White : Color.FromArgb(20, 30, 48);
    private readonly Color _text = day ? Color.FromArgb(25, 42, 69) : Color.FromArgb(239, 245, 255);
    private readonly Color _selected = day ? Color.FromArgb(232, 248, 244) : Color.FromArgb(23, 45, 60);
    private readonly Color _accent = day ? Color.FromArgb(0, 120, 100) : Color.FromArgb(82, 224, 193);
    private readonly Color _line = day ? Color.FromArgb(223, 231, 240) : Color.FromArgb(45, 59, 79);

    protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e) => e.Graphics.Clear(_paper);
    protected override void OnRenderImageMargin(ToolStripRenderEventArgs e) { }
    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
    {
        using var pen = new Pen(_line);
        e.Graphics.DrawRectangle(pen, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
    }

    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
    {
        if (!e.Item.Selected || !e.Item.Enabled) return;
        var scale = e.Graphics.DpiX / 96f;
        int radius = (int)(6 * scale);
        var rect = new Rectangle(0, 0, e.Item.Width, e.Item.Height);
        rect.Inflate(-(int)(4 * scale), -(int)scale);
        using var shape = new GraphicsPath();
        shape.AddRoundedRectangle(rect, new Size(radius, radius));
        using var brush = new SolidBrush(_selected);
        var before = e.Graphics.Save();
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        e.Graphics.FillPath(brush, shape);
        e.Graphics.Restore(before);
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = !e.Item.Enabled ? Color.FromArgb(127, 141, 161) : e.Item.Selected ? _accent : _text;
        base.OnRenderItemText(e);
    }

    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
    {
        int margin = (int)(10 * e.Graphics.DpiX / 96f);
        using var pen = new Pen(_line);
        e.Graphics.DrawLine(pen, margin, e.Item.Height / 2, e.Item.Width - margin, e.Item.Height / 2);
    }

    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        var box = e.ImageRectangle;
        var state = e.Graphics.Save();
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var pen = new Pen(_accent, 2 * e.Graphics.DpiX / 96f)
        {
            LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round
        };
        e.Graphics.DrawLines(pen, new PointF[]
        {
            new(box.Left + .20f * box.Width, box.Top + .5f * box.Height),
            new(box.Left + .42f * box.Width, box.Top + .72f * box.Height),
            new(box.Left + .82f * box.Width, box.Top + .28f * box.Height)
        });
        e.Graphics.Restore(state);
    }
}
