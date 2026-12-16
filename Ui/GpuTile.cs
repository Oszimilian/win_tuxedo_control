namespace TuxFan.Ui;

/// <summary>Card with the dGPU state and an on/off button.</summary>
public sealed class GpuTile : PaintedControl
{
    private bool _hoverBtn;

    public GpuTile()
    {
        BackColor = Theme.Bg;
    }

    public GpuState State { get; set; } = GpuState.Unknown;
    public string GpuName { get; set; } = "";
    public bool Busy { get; set; }
    public string? Message { get; set; }
    public event Action? Toggle;

    private RectangleF Button
    {
        get
        {
            float s = S;
            return new RectangleF(20 * s, Height - 6 * s - 14 * s - 32 * s, Width - 40 * s, 32 * s);
        }
    }

    private bool CanToggle => !Busy && State is GpuState.Active or GpuState.Sleeping or GpuState.Disabled;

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
        g.DrawString("GRAFIKKARTE", capFont, muted, card.Left + 14 * s, card.Top + 10 * s);

        var (text, color) = State switch
        {
            GpuState.Active => ("aktiv", Theme.Warn),
            GpuState.Sleeping => ("schläft", Theme.Good),
            GpuState.Disabled => ("ausgeschaltet", Theme.Muted),
            GpuState.None => ("keine NVIDIA-GPU", Theme.Muted),
            _ => ("…", Theme.Muted),
        };
        if (Busy)
            (text, color) = ("schalte …", Theme.Accent);

        float y = card.Top + 42 * s;
        using (var halo = new SolidBrush(Theme.Alpha(color, 60)))
            g.FillEllipse(halo, card.Left + 14 * s, y + 2 * s, 18 * s, 18 * s);
        using (var dot = new SolidBrush(color))
            g.FillEllipse(dot, card.Left + 18 * s, y + 6 * s, 10 * s, 10 * s);
        using var big = Theme.Font(15f, FontStyle.Bold);
        using var fg = new SolidBrush(Theme.Text);
        g.DrawString(text, big, fg, card.Left + 38 * s, y - 4 * s);

        using var small = Theme.Font(8.5f);
        string sub = Message ?? GpuName.Replace("NVIDIA GeForce ", "");
        using (var subBrush = new SolidBrush(Message != null ? Theme.Warn : Theme.Muted))
            g.DrawString(sub, small, subBrush,
                new RectangleF(card.Left + 14 * s, y + 30 * s, card.Width - 28 * s, Button.Top - y - 30 * s));

        if (State == GpuState.None)
            return;
        var btn = Button;
        bool off = State == GpuState.Disabled;
        var bg = !CanToggle ? Theme.CardHi : off ? Theme.Alpha(Theme.Good, _hoverBtn ? 120 : 80) : Theme.Alpha(Theme.Danger, _hoverBtn ? 110 : 70);
        Theme.FillRound(g, bg, btn, btn.Height / 2);
        using var bf = Theme.Font(9.5f, FontStyle.Bold);
        string label = off ? "Einschalten" : "Ausschalten";
        var ts = g.MeasureString(label, bf);
        using var bt = new SolidBrush(CanToggle ? Color.White : Theme.Muted);
        g.DrawString(label, bf, bt, btn.Left + (btn.Width - ts.Width) / 2, btn.Top + (btn.Height - ts.Height) / 2);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        bool h = Button.Contains(e.Location) && CanToggle;
        Cursor = h ? Cursors.Hand : Cursors.Default;
        if (h != _hoverBtn)
        {
            _hoverBtn = h;
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        _hoverBtn = false;
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left && Button.Contains(e.Location) && CanToggle)
            Toggle?.Invoke();
    }
}
