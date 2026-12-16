using System.Drawing.Drawing2D;

namespace TuxFan.Ui;

/// <summary>
/// Interactive fan curve (lookup table temperature -> fan %): drag points, double-click adds one, right-click
/// removes one. Shows the live operating point and the safety zone.
/// </summary>
public sealed class CurveEditor : PaintedControl
{
    private const int TMin = 20, TMax = 100;
    private List<Point> _pts = new(); // X = °C, Y = %
    private int _drag = -1;
    private int _hover = -1;
    private Point? _mouse;

    public double? LiveTemp { get; set; }
    public int? LivePct { get; set; }
    public int SafetyTemp { get; set; } = 95;
    public bool Active { get; set; } = true;

    public event Action? CurveChanged;
    public event Action? CurveCommitted;

    public CurveEditor()
    {
        TabStop = true;
    }

    public void SetCurve(IEnumerable<CurvePoint> pts)
    {
        _pts = pts.Select(p => new Point(Math.Clamp(p.Temp, TMin, TMax), Math.Clamp(p.Pct, 0, 100)))
            .GroupBy(p => p.X).Select(g => g.First()).OrderBy(p => p.X).ToList();
        _drag = _hover = -1;
        Invalidate();
    }

    public List<CurvePoint> GetCurve() => _pts.Select(p => new CurvePoint { Temp = p.X, Pct = p.Y }).ToList();

    private RectangleF Plot
    {
        get
        {
            float s = S;
            return new RectangleF(44 * s, 12 * s, Width - 44 * s - 14 * s, Height - 12 * s - 30 * s);
        }
    }

    private PointF ToScreen(double t, double p)
    {
        var r = Plot;
        return new PointF(r.Left + (float)((t - TMin) / (TMax - TMin)) * r.Width, r.Bottom - (float)(p / 100) * r.Height);
    }

    private (double T, double P) FromScreen(PointF s)
    {
        var r = Plot;
        return (TMin + (s.X - r.Left) / r.Width * (TMax - TMin), (r.Bottom - s.Y) / r.Height * 100);
    }

    private int HitTest(Point m)
    {
        float lim = 13 * S;
        int best = -1;
        float bestD = lim;
        for (int i = 0; i < _pts.Count; ++i)
        {
            var p = ToScreen(_pts[i].X, _pts[i].Y);
            float d = MathF.Sqrt((p.X - m.X) * (p.X - m.X) + (p.Y - m.Y) * (p.Y - m.Y));
            if (d < bestD)
            {
                bestD = d;
                best = i;
            }
        }
        return best;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Theme.Quality(g);
        float s = S;
        var r = Plot;
        if (r.Width < 20 || r.Height < 20)
            return;

        using var small = Theme.Font(8.5f);
        using var muted = new SolidBrush(Theme.Muted);
        using var gridPen = new Pen(Theme.Grid, 1f);

        // plot background
        Theme.FillRound(g, Theme.Alpha(Color.Black, 40), RectangleF.Inflate(r, 2 * s, 2 * s), 8 * s);

        // safety zone
        if (SafetyTemp < TMax)
        {
            var a = ToScreen(SafetyTemp, 100);
            var zone = new RectangleF(a.X, r.Top, r.Right - a.X, r.Height);
            using (var hatch = new HatchBrush(HatchStyle.WideUpwardDiagonal, Theme.Alpha(Theme.Danger, 40), Color.Transparent))
                g.FillRectangle(hatch, zone);
            using (var zb = new SolidBrush(Theme.Alpha(Theme.Danger, 18)))
                g.FillRectangle(zb, zone);
            using var zp = new Pen(Theme.Alpha(Theme.Danger, 140), 1.2f * s) { DashStyle = DashStyle.Dash };
            g.DrawLine(zp, a.X, r.Top, a.X, r.Bottom);
            using var zf = Theme.Font(8f, FontStyle.Bold);
            using var zt = new SolidBrush(Theme.Alpha(Theme.Danger, 220));
            var label = "100 %";
            var ls = g.MeasureString(label, zf);
            if (zone.Width > ls.Width + 4 * s)
                g.DrawString(label, zf, zt, a.X + (zone.Width - ls.Width) / 2, r.Top + 4 * s);
        }

        // grid + axes
        for (int p = 0; p <= 100; p += 20)
        {
            var y = ToScreen(TMin, p).Y;
            g.DrawLine(gridPen, r.Left, y, r.Right, y);
            string t = $"{p}%";
            var ts = g.MeasureString(t, small);
            g.DrawString(t, small, muted, r.Left - ts.Width - 6 * s, y - ts.Height / 2);
        }
        for (int t = TMin; t <= TMax; t += 10)
        {
            var x = ToScreen(t, 0).X;
            g.DrawLine(gridPen, x, r.Top, x, r.Bottom);
            string tt = $"{t}°";
            var ts = g.MeasureString(tt, small);
            g.DrawString(tt, small, muted, x - ts.Width / 2, r.Bottom + 6 * s);
        }

        if (_pts.Count == 0)
            return;

        var lineColor = Active ? Theme.Fan : Theme.Muted;
        var first = ToScreen(TMin, _pts[0].Y);
        var last = ToScreen(TMax, _pts[^1].Y);
        var pts = _pts.Select(p => ToScreen(p.X, p.Y)).ToList();

        // area under the curve
        using (var area = new GraphicsPath())
        {
            var poly = new List<PointF> { new(first.X, r.Bottom), first };
            poly.AddRange(pts);
            poly.Add(last);
            poly.Add(new PointF(last.X, r.Bottom));
            area.AddPolygon(poly.ToArray());
            using var br = new LinearGradientBrush(new RectangleF(r.Left, r.Top - 1, r.Width, r.Height + 2),
                Theme.Alpha(lineColor, Active ? 110 : 50), Theme.Alpha(lineColor, 6), LinearGradientMode.Vertical);
            g.FillPath(br, area);
        }

        // flat extensions + curve
        using (var ext = new Pen(Theme.Alpha(lineColor, 150), 2f * s) { DashStyle = DashStyle.Dash })
        {
            g.DrawLine(ext, first, pts[0]);
            g.DrawLine(ext, pts[^1], last);
        }
        using (var glow = new Pen(Theme.Alpha(lineColor, 50), 7f * s) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round })
            if (pts.Count > 1)
                g.DrawLines(glow, pts.ToArray());
        using (var line = new Pen(lineColor, 2.6f * s) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round })
            if (pts.Count > 1)
                g.DrawLines(line, pts.ToArray());

        // live operating point
        if (LiveTemp is double lt && LivePct is int lp)
        {
            var c = Theme.TempColor(lt);
            var at = ToScreen(Math.Clamp(lt, TMin, TMax), lp);
            using var lpPen = new Pen(Theme.Alpha(c, 170), 1.3f * s) { DashStyle = DashStyle.Dot };
            g.DrawLine(lpPen, at.X, r.Bottom, at.X, at.Y);
            g.DrawLine(lpPen, r.Left, at.Y, at.X, at.Y);
            using (var halo = new SolidBrush(Theme.Alpha(c, 60)))
                g.FillEllipse(halo, at.X - 11 * s, at.Y - 11 * s, 22 * s, 22 * s);
            using (var dot = new SolidBrush(c))
                g.FillEllipse(dot, at.X - 5.5f * s, at.Y - 5.5f * s, 11 * s, 11 * s);
            if (_drag < 0)
            {
                using var tf = Theme.Font(8.5f, FontStyle.Bold);
                Theme.Tag(g, $"jetzt {lt:F0} °C → {lp} %", tf, at, Theme.Alpha(Theme.CardHi, 235), c, s, true, r);
            }
        }

        // handles
        for (int i = 0; i < pts.Count; ++i)
        {
            bool hot = i == _hover || i == _drag;
            float rad = (hot ? 8 : 6) * s;
            var p = pts[i];
            if (hot)
            {
                using var halo = new SolidBrush(Theme.Alpha(lineColor, 70));
                g.FillEllipse(halo, p.X - rad - 5 * s, p.Y - rad - 5 * s, 2 * (rad + 5 * s), 2 * (rad + 5 * s));
            }
            using (var fill = new SolidBrush(Theme.Card))
                g.FillEllipse(fill, p.X - rad, p.Y - rad, 2 * rad, 2 * rad);
            using (var ring = new Pen(hot ? Color.White : lineColor, 2.4f * s))
                g.DrawEllipse(ring, p.X - rad, p.Y - rad, 2 * rad, 2 * rad);
        }

        // value tag of the handle under the mouse
        int tagIdx = _drag >= 0 ? _drag : _hover;
        if (tagIdx >= 0 && tagIdx < _pts.Count)
        {
            using var tf = Theme.Font(9f, FontStyle.Bold);
            Theme.Tag(g, $"{_pts[tagIdx].X} °C  ·  {_pts[tagIdx].Y} %", tf, pts[tagIdx], Theme.Accent, Color.White, s, true, r);
        }
        else if (_mouse is Point m && r.Contains(m) && _drag < 0)
        {
            var (t, _) = FromScreen(m);
            using var hint = Theme.Font(8f);
            Theme.Tag(g, $"{Math.Round(t)} °C – Doppelklick: Punkt hinzufügen", hint,
                new PointF(m.X, r.Bottom - 2 * s), Theme.Alpha(Theme.CardHi, 220), Theme.Muted, s, true, r);
        }

        if (!Active)
        {
            using var f = Theme.Font(9f, FontStyle.Bold);
            string t = "inaktiv – Modus „Kurve“ wählen";
            var ts = g.MeasureString(t, f);
            Theme.FillRound(g, Theme.Alpha(Theme.CardHi, 230), new RectangleF(r.Left + 8 * s, r.Top + 8 * s, ts.Width + 12 * s, ts.Height + 6 * s), 6 * s);
            g.DrawString(t, f, muted, r.Left + 14 * s, r.Top + 11 * s);
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        Focus();
        int hit = HitTest(e.Location);
        if (e.Button == MouseButtons.Left && hit >= 0)
        {
            _drag = hit;
            Invalidate();
        }
        else if (e.Button == MouseButtons.Right && hit >= 0 && _pts.Count > 2)
        {
            _pts.RemoveAt(hit);
            _hover = -1;
            Invalidate();
            CurveChanged?.Invoke();
            CurveCommitted?.Invoke();
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        _mouse = e.Location;
        if (_drag >= 0)
        {
            var (t, p) = FromScreen(e.Location);
            int lo = _drag > 0 ? _pts[_drag - 1].X + 1 : TMin;
            int hi = _drag < _pts.Count - 1 ? _pts[_drag + 1].X - 1 : TMax;
            var np = new Point(Math.Clamp((int)Math.Round(t), lo, hi), Math.Clamp((int)Math.Round(p), 0, 100));
            if (np != _pts[_drag])
            {
                _pts[_drag] = np;
                CurveChanged?.Invoke();
            }
            Invalidate();
            return;
        }
        int h = HitTest(e.Location);
        Cursor = h >= 0 ? Cursors.Hand : Plot.Contains(e.Location) ? Cursors.Cross : Cursors.Default;
        _hover = h;
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (_drag < 0)
            return;
        _drag = -1;
        Invalidate();
        CurveCommitted?.Invoke();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        _mouse = null;
        _hover = -1;
        Invalidate();
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left || HitTest(e.Location) >= 0 || !Plot.Contains(e.Location) || _pts.Count >= 16)
            return;
        var (t, p) = FromScreen(e.Location);
        var np = new Point(Math.Clamp((int)Math.Round(t), TMin, TMax), Math.Clamp((int)Math.Round(p), 0, 100));
        if (_pts.Any(q => q.X == np.X))
            return;
        _pts.Add(np);
        _pts.Sort((a, b) => a.X.CompareTo(b.X));
        _hover = _pts.IndexOf(np);
        Invalidate();
        CurveChanged?.Invoke();
        CurveCommitted?.Invoke();
    }
}
