using System.Drawing.Drawing2D;

namespace TuxFan.Ui;

/// <summary>CPU temperature (left axis, °C) and fan speed (right axis, %) of the last 10 minutes.</summary>
public sealed class HistoryGraph : PaintedControl
{
    public const int Capacity = 600; // 10 min at 1 s
    private readonly List<(DateTime T, int Temp, int Fan, int? Target)> _samples = new();
    private Point? _mouse;

    public void Add(int temp, int fan, int? target)
    {
        _samples.Add((DateTime.Now, temp, fan, target));
        if (_samples.Count > Capacity)
            _samples.RemoveAt(0);
        Invalidate();
    }

    private RectangleF Plot
    {
        get
        {
            float s = S;
            return new RectangleF(40 * s, 30 * s, Width - 40 * s - 40 * s, Height - 30 * s - 24 * s);
        }
    }

    private float X(int i)
    {
        var r = Plot;
        return r.Right - (_samples.Count - 1 - i) * r.Width / (Capacity - 1);
    }

    private float Y(double v) => Plot.Bottom - (float)(Math.Clamp(v, 0, 100) / 100) * Plot.Height;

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
        using var tempText = new SolidBrush(Theme.Alpha(Theme.Temp, 200));
        using var fanText = new SolidBrush(Theme.Alpha(Theme.Fan, 200));
        using var gridPen = new Pen(Theme.Grid);
        for (int v = 0; v <= 100; v += 25)
        {
            float y = Y(v);
            g.DrawLine(gridPen, r.Left, y, r.Right, y);
            string lt = $"{v}°", rt = $"{v}%";
            var ls = g.MeasureString(lt, small);
            g.DrawString(lt, small, tempText, r.Left - ls.Width - 6 * s, y - ls.Height / 2);
            g.DrawString(rt, small, fanText, r.Right + 6 * s, y - ls.Height / 2);
        }
        foreach (var (min, label) in new[] { (10, "−10 min"), (5, "−5 min"), (0, "jetzt") })
        {
            float x = r.Right - min * 60 * r.Width / (Capacity - 1);
            g.DrawLine(gridPen, x, r.Top, x, r.Bottom);
            var ts = g.MeasureString(label, small);
            g.DrawString(label, small, muted, Math.Clamp(x - ts.Width / 2, r.Left, r.Right - ts.Width), r.Bottom + 5 * s);
        }

        // legend
        float lx = r.Left;
        foreach (var (name, c, dash) in new[] { ("CPU °C", Theme.Temp, false), ("Lüfter %", Theme.Fan, false), ("Soll %", Theme.Fan, true) })
        {
            using var pen = new Pen(c, 2.5f * s) { DashStyle = dash ? DashStyle.Dash : DashStyle.Solid };
            float ly = 12 * s;
            g.DrawLine(pen, lx, ly, lx + 16 * s, ly);
            var ts = g.MeasureString(name, small);
            g.DrawString(name, small, muted, lx + 21 * s, ly - ts.Height / 2);
            lx += 21 * s + ts.Width + 16 * s;
        }

        if (_samples.Count < 2)
            return;

        var state = g.Save();
        g.SetClip(RectangleF.Inflate(r, 0, 4 * s));

        PointF[] Line(Func<(DateTime T, int Temp, int Fan, int? Target), int> sel) =>
            _samples.Select((v, i) => new PointF(X(i), Y(sel(v)))).ToArray();

        // temperature area + line
        var temp = Line(v => v.Temp);
        using (var area = new GraphicsPath())
        {
            area.AddLines(temp);
            area.AddLine(temp[^1], new PointF(temp[^1].X, r.Bottom));
            area.AddLine(new PointF(temp[^1].X, r.Bottom), new PointF(temp[0].X, r.Bottom));
            area.CloseFigure();
            using var br = new LinearGradientBrush(new RectangleF(r.Left, r.Top - 1, r.Width, r.Height + 2),
                Theme.Alpha(Theme.Temp, 70), Theme.Alpha(Theme.Temp, 0), LinearGradientMode.Vertical);
            g.FillPath(br, area);
        }

        // target (dashed, only where set)
        using (var tp = new Pen(Theme.Alpha(Theme.Fan, 150), 1.5f * s) { DashStyle = DashStyle.Dash })
        {
            var seg = new List<PointF>();
            for (int i = 0; i <= _samples.Count; ++i)
            {
                if (i < _samples.Count && _samples[i].Target is int t)
                {
                    seg.Add(new PointF(X(i), Y(t)));
                    continue;
                }
                if (seg.Count > 1)
                    g.DrawLines(tp, seg.ToArray());
                seg.Clear();
            }
        }
        using (var fp = new Pen(Theme.Fan, 2.2f * s) { LineJoin = LineJoin.Round })
            g.DrawLines(fp, Line(v => v.Fan));
        using (var tl = new Pen(Theme.Temp, 2.2f * s) { LineJoin = LineJoin.Round })
            g.DrawLines(tl, temp);

        // last values as dots
        var lastT = temp[^1];
        using (var b = new SolidBrush(Theme.Temp))
            g.FillEllipse(b, lastT.X - 4 * s, lastT.Y - 4 * s, 8 * s, 8 * s);
        var lastF = new PointF(X(_samples.Count - 1), Y(_samples[^1].Fan));
        using (var b = new SolidBrush(Theme.Fan))
            g.FillEllipse(b, lastF.X - 4 * s, lastF.Y - 4 * s, 8 * s, 8 * s);
        g.Restore(state);

        // crosshair
        if (_mouse is Point m && r.Contains(m))
        {
            int i = _samples.Count - 1 - (int)Math.Round((r.Right - m.X) * (Capacity - 1) / r.Width);
            if (i >= 0 && i < _samples.Count)
            {
                var smp = _samples[i];
                float x = X(i);
                using var cp = new Pen(Theme.Alpha(Color.White, 70), 1f * s);
                g.DrawLine(cp, x, r.Top, x, r.Bottom);
                using (var b = new SolidBrush(Theme.Temp))
                    g.FillEllipse(b, x - 4 * s, Y(smp.Temp) - 4 * s, 8 * s, 8 * s);
                using (var b = new SolidBrush(Theme.Fan))
                    g.FillEllipse(b, x - 4 * s, Y(smp.Fan) - 4 * s, 8 * s, 8 * s);
                using var tf = Theme.Font(8.5f, FontStyle.Bold);
                string text = $"{smp.T:HH:mm:ss}   {smp.Temp} °C   Lüfter {smp.Fan} %" + (smp.Target is int t ? $"   Soll {t} %" : "");
                Theme.Tag(g, text, tf, new PointF(x, r.Top + 30 * s), Theme.Alpha(Theme.CardHi, 240), Theme.Text, s, true, r);
            }
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        _mouse = e.Location;
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        _mouse = null;
        Invalidate();
    }
}
