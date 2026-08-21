using System.Drawing;
using System.Drawing.Drawing2D;
using WinForms = System.Windows.Forms;

namespace ClipTray.Services;

/// <summary>The tray icon's menu. WinForms menus do not theme themselves, and the stock
/// "professional" renderer paints selected text in the system colour - dark text on a dark
/// highlight - so we draw the states ourselves and set the text colour explicitly.</summary>
public static class TrayMenu
{
    private static readonly Color Background = Color.FromArgb(0x1D, 0x1D, 0x24);
    private static readonly Color BorderColor = Color.FromArgb(0x45, 0x45, 0x52);
    private static readonly Color Highlight = Color.FromArgb(0x4A, 0x43, 0xA8);
    private static readonly Color Text = Color.FromArgb(0xF0, 0xF0, 0xF4);
    private static readonly Color SelectedText = Color.White;
    private static readonly Color DisabledText = Color.FromArgb(0x77, 0x77, 0x83);
    private static readonly Color ShortcutText = Color.FromArgb(0xA0, 0xA0, 0xAE);
    private static readonly Color SeparatorColor = Color.FromArgb(0x3A, 0x3A, 0x46);
    private static readonly Color Accent = Color.FromArgb(0x9A, 0x8C, 0xFF);

    public static WinForms.ContextMenuStrip Create() => new()
    {
        Renderer = new DarkRenderer(),
        BackColor = Background,
        ForeColor = Text,
        Font = new Font("Segoe UI", 9f),
        ShowImageMargin = false,
        ShowCheckMargin = true,     // the pause / startup items need a visible tick
        Padding = new WinForms.Padding(3, 4, 3, 4)
    };

    public static WinForms.ToolStripMenuItem Item(string text, EventHandler onClick, bool bold = false)
    {
        var item = new WinForms.ToolStripMenuItem(text, null, onClick)
        {
            ForeColor = Text,
            Padding = new WinForms.Padding(2, 4, 2, 4)
        };
        if (bold) item.Font = new Font("Segoe UI", 9f, FontStyle.Bold);
        return item;
    }

    public static WinForms.ToolStripSeparator Separator() => new();

    private sealed class DarkRenderer : WinForms.ToolStripProfessionalRenderer
    {
        public DarkRenderer() : base(new DarkColors()) { RoundedEdges = false; }

        protected override void OnRenderToolStripBackground(WinForms.ToolStripRenderEventArgs e)
        {
            using var brush = new SolidBrush(Background);
            e.Graphics.FillRectangle(brush, e.AffectedBounds);
        }

        protected override void OnRenderToolStripBorder(WinForms.ToolStripRenderEventArgs e)
        {
            using var pen = new Pen(BorderColor);
            var r = e.AffectedBounds;
            e.Graphics.DrawRectangle(pen, r.X, r.Y, r.Width - 1, r.Height - 1);
        }

        protected override void OnRenderImageMargin(WinForms.ToolStripRenderEventArgs e)
        {
            using var brush = new SolidBrush(Background);
            e.Graphics.FillRectangle(brush, e.AffectedBounds);
        }

        protected override void OnRenderMenuItemBackground(WinForms.ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Selected || !e.Item.Enabled) return;

            var rect = new Rectangle(3, 1, e.Item.Width - 6, e.Item.Height - 2);
            var saved = e.Graphics.SmoothingMode;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var brush = new SolidBrush(Highlight))
            using (var path = Rounded(rect, 5))
                e.Graphics.FillPath(brush, path);
            e.Graphics.SmoothingMode = saved;
        }

        protected override void OnRenderItemText(WinForms.ToolStripItemTextRenderEventArgs e)
        {
            // This is called twice per menu item: once for the label, once for the
            // right-aligned shortcut text, which gets a dimmer colour.
            bool isShortcut = e.Item is WinForms.ToolStripMenuItem m
                && !string.IsNullOrEmpty(m.ShortcutKeyDisplayString)
                && e.Text == m.ShortcutKeyDisplayString;

            e.TextColor = !e.Item.Enabled ? DisabledText
                : e.Item.Selected ? SelectedText
                : isShortcut ? ShortcutText
                : Text;

            // Vertically centre in the full row height; horizontal placement is left to
            // the defaults (label on the left, shortcut in its own right-aligned box).
            e.TextRectangle = new Rectangle(e.TextRectangle.X, 0, e.TextRectangle.Width, e.Item.Height);
            e.TextFormat |= WinForms.TextFormatFlags.VerticalCenter;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderSeparator(WinForms.ToolStripSeparatorRenderEventArgs e)
        {
            using var pen = new Pen(SeparatorColor);
            int y = e.Item.Height / 2;
            e.Graphics.DrawLine(pen, 12, y, e.Item.Width - 12, y);
        }

        protected override void OnRenderItemCheck(WinForms.ToolStripItemImageRenderEventArgs e)
        {
            var r = e.ImageRectangle;
            var saved = e.Graphics.SmoothingMode;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var pen = new Pen(e.Item.Selected ? Color.White : Accent, 1.9f);
            var a = new PointF(r.Left + r.Width * 0.22f, r.Top + r.Height * 0.52f);
            var b = new PointF(r.Left + r.Width * 0.42f, r.Top + r.Height * 0.74f);
            var c = new PointF(r.Left + r.Width * 0.80f, r.Top + r.Height * 0.26f);
            e.Graphics.DrawLines(pen, new[] { a, b, c });
            e.Graphics.SmoothingMode = saved;
        }

        private static GraphicsPath Rounded(Rectangle r, int radius)
        {
            int d = radius * 2;
            var path = new GraphicsPath();
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }

    /// <summary>Colours for the few bits the base renderer still draws.</summary>
    private sealed class DarkColors : WinForms.ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => Background;
        public override Color MenuBorder => BorderColor;
        public override Color MenuItemBorder => Highlight;
        public override Color MenuItemSelected => Highlight;
        public override Color MenuItemSelectedGradientBegin => Highlight;
        public override Color MenuItemSelectedGradientEnd => Highlight;
        public override Color MenuItemPressedGradientBegin => Highlight;
        public override Color MenuItemPressedGradientEnd => Highlight;
        public override Color ImageMarginGradientBegin => Background;
        public override Color ImageMarginGradientMiddle => Background;
        public override Color ImageMarginGradientEnd => Background;
        public override Color SeparatorDark => SeparatorColor;
        public override Color SeparatorLight => Background;
        public override Color CheckBackground => Background;
        public override Color CheckSelectedBackground => Highlight;
        public override Color CheckPressedBackground => Highlight;
    }
}
