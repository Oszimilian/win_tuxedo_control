using System.Drawing.Drawing2D;

namespace TuxFan.Ui;

/// <summary>Round gauge card: 270° arc, big value in the middle, caption on top, sub text below.</summary>
public sealed class Gauge : PaintedControl
{
    private double _value;
    private double _shown;
    private readonly System.Windows.Forms.Timer _anim = new() { Interval = 16 };

    public Gauge()
    {
        BackColor = Theme.Bg;
        _anim.Tick += (_, _) =>
        {
            double d = _value - _shown;
            _shown = Math.Abs(d) < 0.2 ? _value : _shown + d * 0.2;
            if (_shown == _value)
                _anim.Stop();
            Invalidate();
        };
    }

    public string Caption { get; set; } = "";
    public string Unit { get; set; } = "";
    public string? Sub { get; set; }
    public double Max { get; set; } = 100;
    public bool HasValue { get; set; }
    public Func<double, Color> ColorFor { get; set; } = _ => Theme.Fan;

    public double Value
    {
        get => _value;
        set
        {
            if (!HasValue)
                _shown = value;
            _value = value;
            HasValue = true;
            _anim.Start();
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Theme.Quality(g);
        float s = S;
        var card = new RectangleF(6 * s, 6 * s, Width - 12 * s, Height - 12 * s);
        using (var path = Theme.Round(card, 14 * s))
        {
            using var b = new SolidBrush(Theme.Card);
            g.FillPath(b, path);
            using var pen = new Pen(Theme.Border);
            g.DrawPath(pen, path);
        }

        using var capFont = Theme.Font(9.5f, FontStyle.Bold);
        using var muted = new SolidBrush(Theme.Muted);
        g.DrawString(Caption.ToUpperInvariant(), capFont, muted, card.Left + 14 * s, card.Top + 10 * s);

        float top = card.Top + 34 * s;
        float size = Math.Min(card.Width - 40 * s, card.Bottom - top - 14 * s);
        if (size < 20)
            return;
        var arc = new RectangleF(card.Left + (card.Width - size) / 2, top, size, size);
        float w = Math.Max(6 * s, size * 0.085f);
        arc.Inflate(-w / 2, -w / 2);

        using (var track = new Pen(Theme.CardHi, w) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            g.DrawArc(track, arc, 135, 270);

        var color = HasValue ? ColorFor(_shown) : Theme.Muted;
        float frac = HasValue ? (float)Math.Clamp(_shown / Max, 0, 1) : 0;
        if (frac > 0.002f)
        {
            // soft glow under the arc
            using (var glow = new Pen(Theme.Alpha(color, 45), w * 2.1f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                g.DrawArc(glow, arc, 135, 270 * frac);
            using var pen = new Pen(color, w) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawArc(pen, arc, 135, 270 * frac);
        }

        string text = HasValue ? Math.Round(_shown).ToString() : "--";
        using var valueFont = new Font(Theme.FontName, Math.Max(8f, size / s * 0.2f), FontStyle.Bold);
        using var unitFont = Theme.Font(Math.Max(7f, size / s * 0.075f));
        using var fg = new SolidBrush(Theme.Text);
        var vs = g.MeasureString(text, valueFont);
        var us = g.MeasureString(Unit, unitFont);
        float cx = arc.Left + arc.Width / 2, cy = arc.Top + arc.Height / 2;
        g.DrawString(text, valueFont, fg, cx - (vs.Width + us.Width * 0.85f) / 2, cy - vs.Height / 2);
        g.DrawString(Unit, unitFont, muted, cx - (vs.Width + us.Width * 0.85f) / 2 + vs.Width * 0.92f, cy - vs.Height / 2 + vs.Height * 0.18f);

        if (Sub != null)
        {
            using var subFont = Theme.Font(9f);
            var ss = g.MeasureString(Sub, subFont);
            g.DrawString(Sub, subFont, muted, cx - ss.Width / 2, arc.Bottom - ss.Height * 0.6f);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _anim.Dispose();
        base.Dispose(disposing);
    }
}

/// <summary>Segmented button bar (one of n).</summary>
public sealed class Segmented : PaintedControl
{
    private int _selected;
    private int _hover = -1;

    public Segmented(params string[] items)
    {
        Items = items;
        Cursor = Cursors.Hand;
    }

    public string[] Items { get; }
    public event Action? SelectedChanged;

    public int Selected
    {
        get => _selected;
        set
        {
            if (_selected == value)
                return;
            _selected = value;
            Invalidate();
        }
    }

    private RectangleF Seg(int i)
    {
        float s = S, pad = 4 * s;
        float w = (Width - 2 * pad) / Items.Length;
        return new RectangleF(pad + i * w, pad, w, Height - 2 * pad);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Theme.Quality(g);
        float s = S;
        Theme.FillRound(g, Theme.CardHi, new RectangleF(0, 0, Width - 1, Height - 1), 10 * s);
        using var f = Theme.Font(10f, FontStyle.Bold);
        for (int i = 0; i < Items.Length; ++i)
        {
            var r = Seg(i);
            if (i == _selected)
                Theme.FillRound(g, Enabled ? Theme.Accent : Theme.Muted, r, 8 * s);
            else if (i == _hover)
                Theme.FillRound(g, Theme.Alpha(Color.White, 14), r, 8 * s);
            using var b = new SolidBrush(i == _selected ? Color.White : Theme.Muted);
            var ts = g.MeasureString(Items[i], f);
            g.DrawString(Items[i], f, b, r.Left + (r.Width - ts.Width) / 2, r.Top + (r.Height - ts.Height) / 2);
        }
    }

    private int Hit(Point p)
    {
        for (int i = 0; i < Items.Length; ++i)
            if (Seg(i).Contains(p))
                return i;
        return -1;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        int h = Hit(e.Location);
        if (h != _hover)
        {
            _hover = h;
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        _hover = -1;
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        int h = Hit(e.Location);
        if (h >= 0 && h != _selected)
        {
            _selected = h;
            Invalidate();
            SelectedChanged?.Invoke();
        }
    }
}

/// <summary>Horizontal slider with a value bubble.</summary>
public sealed class Slider : PaintedControl
{
    private int _value;
    private bool _drag;
    private bool _hover;

    public Slider()
    {
        Cursor = Cursors.Hand;
        TabStop = true;
    }

    public int Minimum { get; set; }
    public int Maximum { get; set; } = 100;
    public int TickStep { get; set; } = 25;
    public Func<int, string> Format { get; set; } = v => v.ToString();
    public Color Color { get; set; } = Theme.Fan;
    public event Action? ValueChanged;
    public event Action? ValueCommitted;

    public int Value
    {
        get => _value;
        set
        {
            value = Math.Clamp(value, Minimum, Maximum);
            if (_value == value)
                return;
            _value = value;
            Invalidate();
        }
    }

    private RectangleF Track
    {
        get
        {
            float s = S, r = 11 * s;
            return new RectangleF(r + 2 * s, Height - 22 * s, Width - 2 * r - 4 * s, 6 * s);
        }
    }

    private float X(int v) => Track.Left + (v - Minimum) / (float)Math.Max(1, Maximum - Minimum) * Track.Width;

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Theme.Quality(g);
        float s = S;
        var t = Track;
        var color = Enabled ? Color : Theme.Muted;
        Theme.FillRound(g, Theme.CardHi, t, t.Height / 2);
        float x = X(_value);
        var fill = new RectangleF(t.Left, t.Top, x - t.Left, t.Height);
        if (fill.Width > 1)
        {
            using var br = new LinearGradientBrush(new RectangleF(t.Left - 1, t.Top, t.Width + 2, t.Height),
                Theme.Alpha(color, 120), color, LinearGradientMode.Horizontal);
            using var path = Theme.Round(fill, t.Height / 2);
            g.FillPath(br, path);
        }
        float r = (_drag || _hover ? 11 : 10) * s;
        float cy = t.Top + t.Height / 2;
        using (var glow = new SolidBrush(Theme.Alpha(color, _drag ? 70 : 40)))
            g.FillEllipse(glow, x - r - 4 * s, cy - r - 4 * s, 2 * r + 8 * s, 2 * r + 8 * s);
        using (var knob = new SolidBrush(Color.White))
            g.FillEllipse(knob, x - r, cy - r, 2 * r, 2 * r);
        using (var ring = new Pen(color, 3 * s))
            g.DrawEllipse(ring, x - r + 1.5f * s, cy - r + 1.5f * s, 2 * r - 3 * s, 2 * r - 3 * s);

        // tick labels
        using var f = Theme.Font(8.5f);
        using var muted = new SolidBrush(Theme.Muted);
        for (int v = Minimum; v <= Maximum; v += Math.Max(1, TickStep))
        {
            string text = Format(v);
            var ts = g.MeasureString(text, f);
            g.DrawString(text, f, muted, X(v) - ts.Width / 2, t.Top - ts.Height - 12 * s);
        }
    }

    private void SetFromX(int x)
    {
        var t = Track;
        int v = (int)Math.Round(Minimum + (x - t.Left) / t.Width * (Maximum - Minimum));
        v = Math.Clamp(v, Minimum, Maximum);
        if (v != _value)
        {
            _value = v;
            Invalidate();
            ValueChanged?.Invoke();
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left)
            return;
        Focus();
        _drag = true;
        SetFromX(e.X);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_drag)
            SetFromX(e.X);
        else if (!_hover)
        {
            _hover = true;
            Invalidate();
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (!_drag)
            return;
        _drag = false;
        Invalidate();
        ValueCommitted?.Invoke();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        _hover = false;
        Invalidate();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        Step(e.Delta > 0 ? 5 : -5);
    }

    private void Step(int d)
    {
        int v = Math.Clamp(_value + d, Minimum, Maximum);
        if (v == _value)
            return;
        _value = v;
        Invalidate();
        ValueChanged?.Invoke();
        ValueCommitted?.Invoke();
    }

    protected override bool IsInputKey(Keys keyData) => keyData is Keys.Left or Keys.Right or Keys.Up or Keys.Down || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode is Keys.Right or Keys.Up)
            Step(1);
        else if (e.KeyCode is Keys.Left or Keys.Down)
            Step(-1);
    }
}

/// <summary>Flat rounded button.</summary>
public sealed class PillButton : PaintedControl
{
    private bool _hover;
    private bool _down;

    public PillButton(string text)
    {
        Text = text;
        Cursor = Cursors.Hand;
    }

    public bool Highlight { get; set; }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Theme.Quality(g);
        float s = S;
        var r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        var bg = Highlight ? Theme.Alpha(Theme.Accent, _down ? 140 : _hover ? 110 : 80) :
            _down ? Theme.Border : _hover ? Theme.Alpha(Color.White, 22) : Theme.CardHi;
        Theme.FillRound(g, bg, r, Height / 2f);
        if (Highlight)
        {
            using var path = Theme.Round(r, Height / 2f);
            using var pen = new Pen(Theme.Accent, 1.2f * s);
            g.DrawPath(pen, path);
        }
        using var f = Theme.Font(9.5f, FontStyle.Bold);
        using var b = new SolidBrush(Highlight ? Color.White : Theme.Text);
        var ts = g.MeasureString(Text, f);
        g.DrawString(Text, f, b, (Width - ts.Width) / 2, (Height - ts.Height) / 2);
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; _down = false; Invalidate(); }
    protected override void OnMouseDown(MouseEventArgs e) { _down = true; Invalidate(); }
    protected override void OnMouseUp(MouseEventArgs e) { _down = false; Invalidate(); }
}

/// <summary>Number with − / + buttons.</summary>
public sealed class Stepper : PaintedControl
{
    private int _value;
    private int _hover = -1;

    public int Minimum { get; set; }
    public int Maximum { get; set; } = 100;
    public string Unit { get; set; } = "";
    public event Action? ValueChanged;

    public int Value
    {
        get => _value;
        set
        {
            _value = Math.Clamp(value, Minimum, Maximum);
            Invalidate();
        }
    }

    private RectangleF Btn(int i)
    {
        float h = Height - 1;
        return i == 0 ? new RectangleF(0, 0, h, h) : new RectangleF(Width - 1 - h, 0, h, h);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Theme.Quality(g);
        float s = S;
        Theme.FillRound(g, Theme.CardHi, new RectangleF(0, 0, Width - 1, Height - 1), Height / 2f);
        using var f = Theme.Font(13f, FontStyle.Bold);
        using var vf = Theme.Font(11f, FontStyle.Bold);
        for (int i = 0; i < 2; ++i)
        {
            var r = Btn(i);
            r.Inflate(-3 * s, -3 * s);
            Theme.FillRound(g, i == _hover ? Theme.Alpha(Theme.Accent, 110) : Theme.Alpha(Color.White, 10), r, r.Height / 2);
            string t = i == 0 ? "−" : "+";
            var ts = g.MeasureString(t, f);
            using var b = new SolidBrush(Theme.Text);
            g.DrawString(t, f, b, r.Left + (r.Width - ts.Width) / 2, r.Top + (r.Height - ts.Height) / 2);
        }
        string v = $"{_value} {Unit}";
        var vs = g.MeasureString(v, vf);
        using var vb = new SolidBrush(Theme.Text);
        g.DrawString(v, vf, vb, (Width - vs.Width) / 2, (Height - vs.Height) / 2);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        int h = Btn(0).Contains(e.Location) ? 0 : Btn(1).Contains(e.Location) ? 1 : -1;
        Cursor = h >= 0 ? Cursors.Hand : Cursors.Default;
        if (h != _hover)
        {
            _hover = h;
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        _hover = -1;
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        int d = Btn(0).Contains(e.Location) ? -1 : Btn(1).Contains(e.Location) ? 1 : 0;
        int v = Math.Clamp(_value + d, Minimum, Maximum);
        if (d == 0 || v == _value)
            return;
        _value = v;
        Invalidate();
        ValueChanged?.Invoke();
    }
}

/// <summary>On/off switch with label.</summary>
public sealed class Toggle : PaintedControl
{
    private bool _on;

    public Toggle(string text)
    {
        Text = text;
        Cursor = Cursors.Hand;
    }

    public event Action? Changed;

    public bool On
    {
        get => _on;
        set
        {
            _on = value;
            Invalidate();
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Theme.Quality(g);
        float s = S;
        float h = 20 * s, w = 36 * s, y = (Height - h) / 2;
        var r = new RectangleF(0, y, w, h);
        Theme.FillRound(g, _on ? Theme.Accent : Theme.CardHi, r, h / 2);
        float k = h - 6 * s;
        using (var b = new SolidBrush(Color.White))
            g.FillEllipse(b, _on ? r.Right - k - 3 * s : r.Left + 3 * s, y + 3 * s, k, k);
        using var f = Theme.Font(9.5f);
        using var tb = new SolidBrush(Theme.Text);
        var ts = g.MeasureString(Text, f);
        g.DrawString(Text, f, tb, w + 10 * s, (Height - ts.Height) / 2);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        _on = !_on;
        Invalidate();
        Changed?.Invoke();
    }
}

/// <summary>Plain painted label (no flicker, theme colours, wraps).</summary>
public sealed class TextLabel : PaintedControl
{
    public TextLabel(float pt = 9.5f, FontStyle style = FontStyle.Regular)
    {
        Font = Theme.Font(pt, style);
        ForeColor = Theme.Muted;
    }

    [System.Diagnostics.CodeAnalysis.AllowNull]
    public override string Text
    {
        get => base.Text;
        set
        {
            if (base.Text == value)
                return;
            base.Text = value;
            Invalidate();
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Theme.Quality(g);
        using var b = new SolidBrush(ForeColor);
        g.DrawString(Text, Font, b, new RectangleF(0, 0, Width, Height));
    }
}
