using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace TuxFan.Ui;

public static class Theme
{
    public static readonly Color Bg = Color.FromArgb(17, 18, 23);
    public static readonly Color Card = Color.FromArgb(27, 29, 36);
    public static readonly Color CardHi = Color.FromArgb(37, 40, 50);
    public static readonly Color Border = Color.FromArgb(44, 48, 59);
    public static readonly Color Grid = Color.FromArgb(38, 42, 52);
    public static readonly Color Text = Color.FromArgb(234, 236, 242);
    public static readonly Color Muted = Color.FromArgb(135, 142, 160);
    public static readonly Color Accent = Color.FromArgb(96, 142, 255);
    public static readonly Color Temp = Color.FromArgb(255, 112, 76);
    public static readonly Color Fan = Color.FromArgb(56, 200, 240);
    public static readonly Color Good = Color.FromArgb(64, 214, 150);
    public static readonly Color Warn = Color.FromArgb(255, 180, 70);
    public static readonly Color Danger = Color.FromArgb(255, 86, 86);

    public static readonly string FontName = "Segoe UI";
    public static Font Font(float pt, FontStyle style = FontStyle.Regular) => new(FontName, pt, style);

    public static Color Alpha(Color c, int a) => Color.FromArgb(Math.Clamp(a, 0, 255), c);

    public static Color Lerp(Color a, Color b, double f)
    {
        f = Math.Clamp(f, 0, 1);
        return Color.FromArgb(
            (int)(a.R + (b.R - a.R) * f), (int)(a.G + (b.G - a.G) * f), (int)(a.B + (b.B - a.B) * f));
    }

    private static readonly (double T, Color C)[] TempStops =
    [
        (45, Good), (65, Color.FromArgb(225, 215, 90)), (80, Warn), (92, Danger),
    ];

    /// <summary>Green - yellow - orange - red over the temperature.</summary>
    public static Color TempColor(double t)
    {
        if (t <= TempStops[0].T)
            return TempStops[0].C;
        for (int i = 1; i < TempStops.Length; ++i)
        {
            if (t <= TempStops[i].T)
                return Lerp(TempStops[i - 1].C, TempStops[i].C, (t - TempStops[i - 1].T) / (TempStops[i].T - TempStops[i - 1].T));
        }
        return TempStops[^1].C;
    }

    public static GraphicsPath Round(RectangleF r, float radius)
    {
        var p = new GraphicsPath();
        float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        if (d <= 0.5f)
        {
            p.AddRectangle(r);
            return p;
        }
        p.AddArc(r.Left, r.Top, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Top, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    public static void FillRound(Graphics g, Color c, RectangleF r, float radius)
    {
        using var path = Round(r, radius);
        using var b = new SolidBrush(c);
        g.FillPath(b, path);
    }

    public static void Quality(Graphics g)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
    }

    /// <summary>Text box with rounded background (tooltips, value tags).</summary>
    public static void Tag(Graphics g, string text, Font font, PointF anchor, Color bg, Color fg, float scale,
        bool above = true, RectangleF? clip = null)
    {
        var size = g.MeasureString(text, font);
        float padX = 7 * scale, padY = 3 * scale;
        var r = new RectangleF(anchor.X - size.Width / 2 - padX, above ? anchor.Y - size.Height - 2 * padY - 8 * scale : anchor.Y + 8 * scale,
            size.Width + 2 * padX, size.Height + 2 * padY);
        if (clip is RectangleF c)
        {
            if (r.Right > c.Right) r.X = c.Right - r.Width;
            if (r.Left < c.Left) r.X = c.Left;
            if (r.Top < c.Top) r.Y = anchor.Y + 8 * scale;
        }
        FillRound(g, bg, r, 6 * scale);
        using var b = new SolidBrush(fg);
        g.DrawString(text, font, b, r.Left + padX, r.Top + padY);
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    public static void DarkTitleBar(IntPtr hwnd)
    {
        int on = 1;
        DwmSetWindowAttribute(hwnd, 20, ref on, sizeof(int)); // DWMWA_USE_IMMERSIVE_DARK_MODE
        int caption = ColorTranslator.ToWin32(Bg);
        DwmSetWindowAttribute(hwnd, 35, ref caption, sizeof(int)); // DWMWA_CAPTION_COLOR (Windows 11)
    }
}

/// <summary>Base for the custom painted controls: double buffered, knows its DPI scale.</summary>
public abstract class PaintedControl : Control
{
    protected PaintedControl()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint |
                 ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Theme.Card;
        ForeColor = Theme.Text;
    }

    protected float S => DeviceDpi / 96f;
}

/// <summary>Rounded panel with a title; children go into the padded area.</summary>
public sealed class Card : Panel
{
    public Card(string title)
    {
        Title = title;
        DoubleBuffered = true;
        SetStyle(ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Bg;
        float s = DeviceDpi / 96f;
        Padding = new Padding((int)(16 * s), (int)(46 * s), (int)(16 * s), (int)(14 * s));
        Margin = new Padding((int)(6 * s));
    }

    public string Title { get; set; }
    public string? Note { get; set; }

    /// <summary>Lay children out top to bottom (their Height, full width, in Controls order).</summary>
    public bool Stack { get; set; }
    public int Gap { get; set; } = 6;

    /// <summary>Height the stacked content needs, including the padding.</summary>
    public int StackHeight => Padding.Vertical + Controls.Cast<Control>().Where(c => c.Visible).Sum(c => c.Height + Gap);

    protected override void OnLayout(LayoutEventArgs levent)
    {
        if (!Stack)
        {
            base.OnLayout(levent);
            return;
        }
        int y = Padding.Top;
        int w = Width - Padding.Horizontal;
        foreach (Control c in Controls)
        {
            if (!c.Visible)
                continue;
            c.SetBounds(Padding.Left, y, w, c.Height);
            y += c.Height + Gap;
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Theme.Quality(g);
        float s = DeviceDpi / 96f;
        var r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        using (var path = Theme.Round(r, 14 * s))
        {
            using var b = new SolidBrush(Theme.Card);
            g.FillPath(b, path);
            using var pen = new Pen(Theme.Border);
            g.DrawPath(pen, path);
        }
        using var f = Theme.Font(11f, FontStyle.Bold);
        using var tb = new SolidBrush(Theme.Text);
        g.DrawString(Title, f, tb, 16 * s, 13 * s);
        if (Note != null)
        {
            using var nf = Theme.Font(9f);
            using var nb = new SolidBrush(Theme.Muted);
            var size = g.MeasureString(Note, nf);
            g.DrawString(Note, nf, nb, Width - size.Width - 16 * s, 16 * s);
        }
    }
}
