using System.Runtime.InteropServices;
using Microsoft.Win32;
using TuxFan.Ui;

namespace TuxFan;

public sealed class MainForm : Form
{
    private readonly Controller _ctl;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };

    private readonly Gauge _gCpu = new() { Caption = "CPU", Unit = "°C", Max = 105 };
    private readonly Gauge _gFan1 = new() { Caption = "Lüfter 1", Unit = "%" };
    private readonly Gauge _gFan2 = new() { Caption = "Lüfter 2", Unit = "%" };
    private readonly Gauge _gPower = new() { Caption = "CPU-Leistung", Unit = "W", Max = 60 };
    private readonly GpuTile _gpu = new();
    private readonly CurveEditor _curve = new() { Dock = DockStyle.Fill };
    private readonly HistoryGraph _history = new() { Dock = DockStyle.Fill };

    private readonly Segmented _mode = new("Automatik", "Fest", "Kurve");
    private readonly TextLabel _fixedLabel = new(10f, FontStyle.Bold) { ForeColor = Theme.Text };
    private readonly Slider _fixed = new() { Minimum = 0, Maximum = 100, TickStep = 25, Format = v => $"{v}%" };
    private readonly TextLabel _safetyLabel = new() { Text = "Sicherheit: 100 % ab CPU-Temperatur" };
    private readonly Stepper _safety = new() { Minimum = 70, Maximum = 100, Unit = "°C" };
    private readonly TextLabel _status = new(9f);

    private readonly TextLabel _profileLabel = new() { Text = "Leistungsprofil des EC" };
    private readonly Segmented _profile = new("Standard", "Sparsam", "Ausgewogen", "Leistung");
    private const int LimitMin = 5, LimitMax = 65; // LimitMax = no limit
    private readonly TextLabel _limitLabel = new(10f, FontStyle.Bold) { ForeColor = Theme.Text };
    private readonly Slider _limit = new()
    {
        Minimum = LimitMin, Maximum = LimitMax, TickStep = 15, Color = Theme.Accent,
        Format = v => v >= LimitMax ? "aus" : $"{v} W",
    };
    private readonly TextLabel _limitHint = new(8.5f);
    private readonly ToolStripMenuItem _toTray = new("Minimieren in den Infobereich") { CheckOnClick = true };

    private readonly NotifyIcon _tray = new();
    private IntPtr _trayIconHandle;
    private bool _busy;
    private bool _again;
    private int _peak;
    private bool _closing;

    public MainForm(Controller ctl)
    {
        _ctl = ctl;
        AutoScaleMode = AutoScaleMode.None;
        Text = "TuxFan";
        Icon = SystemIcons.Application;
        BackColor = Theme.Bg;
        ForeColor = Theme.Text;
        Font = Theme.Font(9.5f);
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(Px(1280), Px(860));
        MinimumSize = new Size(Px(1080), Px(760));
        DoubleBuffered = true;

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2, Padding = new Padding(Px(8)), BackColor = Theme.Bg };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 63));
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 37));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, Px(168)));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        Controls.Add(root);

        // tiles
        var tiles = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 5, RowCount = 1, Margin = Padding.Empty, BackColor = Theme.Bg };
        for (int i = 0; i < 5; ++i)
            tiles.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 20));
        foreach (var c in new Control[] { _gCpu, _gPower, _gFan1, _gFan2, _gpu })
        {
            c.Dock = DockStyle.Fill;
            c.Margin = Padding.Empty;
            tiles.Controls.Add(c);
        }
        _gCpu.ColorFor = Theme.TempColor;
        _gFan1.ColorFor = _gFan2.ColorFor = _ => Theme.Fan;
        _gPower.ColorFor = w => Theme.TempColor(40 + w * 1.1); // 0 W green ... 50 W red
        _gpu.GpuName = _ctl.Gpu.Name ?? "";
        root.Controls.Add(tiles, 0, 0);
        root.SetColumnSpan(tiles, 2);

        // left: curve + history
        var left = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = Padding.Empty, BackColor = Theme.Bg };
        left.RowStyles.Add(new RowStyle(SizeType.Percent, 57));
        left.RowStyles.Add(new RowStyle(SizeType.Percent, 43));
        var curveCard = new Card("Lüfterkurve") { Dock = DockStyle.Fill, Note = "ziehen · Doppelklick: Punkt neu · Rechtsklick: löschen" };
        var curveBody = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, BackColor = Theme.Card, Margin = Padding.Empty };
        curveBody.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        curveBody.RowStyles.Add(new RowStyle(SizeType.Absolute, Px(44)));
        curveBody.Controls.Add(_curve, 0, 0);
        var presets = new FlowLayoutPanel { Dock = DockStyle.Fill, BackColor = Theme.Card, Margin = Padding.Empty, Padding = new Padding(Px(40), Px(6), 0, 0) };
        presets.Controls.Add(new TextLabel(9f) { Text = "Vorlagen:", Size = new Size(Px(70), Px(32)), Margin = new Padding(0, Px(7), Px(4), 0) });
        foreach (var (label, key) in new[] { ("Leise", "quiet"), ("Ausgewogen", "balanced"), ("Leistung", "performance") })
        {
            var b = new PillButton(label) { Size = new Size(Px(112), Px(30)), Margin = new Padding(0, 0, Px(8), 0) };
            b.Click += (_, _) => ApplyPreset(key);
            presets.Controls.Add(b);
        }
        curveBody.Controls.Add(presets, 0, 1);
        curveCard.Controls.Add(curveBody);
        left.Controls.Add(curveCard, 0, 0);
        var historyCard = new Card("Verlauf · 10 Minuten") { Dock = DockStyle.Fill };
        historyCard.Controls.Add(_history);
        left.Controls.Add(historyCard, 0, 1);
        root.Controls.Add(left, 0, 1);

        // right: fan + power cards
        var fanCard = new Card("Lüftersteuerung") { Stack = true, Dock = DockStyle.Fill };
        _mode.Height = Px(42);
        _fixedLabel.Height = Px(28);
        _fixed.Height = Px(54);
        _safetyLabel.Height = Px(22);
        _safety.Height = Px(36);
        _status.Height = Px(44);
        foreach (var c in new Control[] { _mode, Spacer(4), _fixedLabel, _fixed, Spacer(6), _safetyLabel, _safety, Spacer(4), _status })
            fanCard.Controls.Add(c);

        var powerCard = new Card("Leistung") { Stack = true, Dock = DockStyle.Fill };
        _profileLabel.Height = Px(22);
        _profile.Height = Px(42);
        _limitLabel.Height = Px(28);
        _limit.Height = Px(54);
        _limitHint.Height = Px(38);
        foreach (var c in new Control[] { _profileLabel, _profile, Spacer(6), _limitLabel, _limit, _limitHint })
            powerCard.Controls.Add(c);

        var right = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Margin = Padding.Empty, BackColor = Theme.Bg };
        right.RowStyles.Add(new RowStyle(SizeType.Absolute, fanCard.StackHeight + fanCard.Margin.Vertical));
        right.RowStyles.Add(new RowStyle(SizeType.Absolute, powerCard.StackHeight + powerCard.Margin.Vertical));
        right.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        right.Controls.Add(fanCard, 0, 0);
        right.Controls.Add(powerCard, 0, 1);
        root.Controls.Add(right, 1, 1);

        // tray
        _tray.Text = "TuxFan";
        _tray.Visible = true;
        _tray.Icon = SystemIcons.Application;
        _tray.DoubleClick += (_, _) => RestoreFromTray();
        var menu = new ContextMenuStrip();
        menu.Items.Add("Öffnen", null, (_, _) => RestoreFromTray());
        menu.Items.Add("Lüfter: Automatik", null, (_, _) => SetMode(FanMode.Auto));
        menu.Items.Add(_toTray);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Beenden", null, (_, _) => Close());
        _tray.ContextMenuStrip = menu;

        LoadSettingsIntoUi();
        _mode.SelectedChanged += () => SetMode((FanMode)_mode.Selected);
        _fixed.ValueChanged += () =>
        {
            _ctl.Settings.FixedPct = _fixed.Value;
            UpdateLabels();
            RunTick();
        };
        _fixed.ValueCommitted += Persist;
        _curve.CurveChanged += () =>
        {
            _ctl.Settings.Curve = _curve.GetCurve();
            RunTick();
        };
        _curve.CurveCommitted += Persist;
        _safety.ValueChanged += () =>
        {
            _ctl.Settings.SafetyTemp = _safety.Value;
            _curve.SafetyTemp = _safety.Value;
            _curve.Invalidate();
            Persist();
        };
        _profile.SelectedChanged += () =>
        {
            _ctl.Settings.Profile = (PowerProfile)(_profile.Selected - 1);
            Persist();
            RunTick();
        };
        _limit.ValueChanged += UpdateLabels;
        _limit.ValueCommitted += () =>
        {
            _ctl.Settings.PowerLimitW = _limit.Value >= LimitMax ? 0 : _limit.Value;
            Persist();
            RunTick();
        };
        _limit.Enabled = _ctl.HasRapl;
        _toTray.CheckedChanged += (_, _) =>
        {
            _ctl.Settings.MinimizeToTray = _toTray.Checked;
            Persist();
        };
        _gpu.Toggle += ToggleGpu;

        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        _timer.Tick += (_, _) =>
        {
            UpdateUi();
            RunTick();
        };
        _timer.Start();
        RunTick();
    }

    private int Px(int v) => (int)Math.Round(v * DeviceDpi / 96f);

    private Control Spacer(int h) => new Panel { Height = Px(h), BackColor = Theme.Card };

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Theme.DarkTitleBar(Handle);
    }

    private void LoadSettingsIntoUi()
    {
        var s = _ctl.Settings;
        _mode.Selected = (int)s.Mode;
        _fixed.Value = Math.Clamp(s.FixedPct, 0, 100);
        _safety.Value = s.SafetyTemp;
        _curve.SafetyTemp = s.SafetyTemp;
        _curve.SetCurve(s.Curve);
        _profile.Selected = (int)s.Profile + 1;
        _limit.Value = s.PowerLimitW <= 0 ? LimitMax : Math.Clamp(s.PowerLimitW, LimitMin, LimitMax - 1);
        _toTray.Checked = s.MinimizeToTray;
        UpdateLabels();
    }

    private void UpdateLabels()
    {
        _fixedLabel.Text = $"Feste Drehzahl: {_fixed.Value} %";
        _fixedLabel.ForeColor = _ctl.Settings.Mode == FanMode.Fixed ? Theme.Text : Theme.Muted;
        _fixed.Color = _ctl.Settings.Mode == FanMode.Fixed ? Theme.Fan : Theme.Muted;
        _fixed.Invalidate();
        _limitLabel.Text = _limit.Value >= LimitMax ? "CPU-Leistungslimit: aus (Standard)" : $"CPU-Leistungslimit: {_limit.Value} W";
        _limitLabel.ForeColor = _ctl.HasRapl ? Theme.Text : Theme.Muted;
        _curve.Active = _ctl.Settings.Mode == FanMode.Curve;
        _curve.Invalidate();
    }

    private void SetMode(FanMode mode)
    {
        _mode.Selected = (int)mode;
        if (_ctl.Settings.Mode == mode)
            return;
        _ctl.Settings.Mode = mode;
        UpdateLabels();
        Persist();
        RunTick();
    }

    private void ApplyPreset(string key)
    {
        var pts = Settings.Preset(key);
        _curve.SetCurve(pts);
        _ctl.Settings.Curve = pts;
        Persist();
        RunTick();
    }

    private void ToggleGpu()
    {
        bool turnOn = _ctl.GpuState == GpuState.Disabled;
        if (!turnOn)
        {
            var r = MessageBox.Show(this,
                "Die NVIDIA-Grafikkarte ausschalten?\n\nProgramme, die gerade auf ihr laufen, verlieren sie, und ein Monitor an einem " +
                "Anschluss der NVIDIA-GPU bleibt dunkel. Einschalten geht hier jederzeit wieder.",
                "TuxFan", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (r != DialogResult.Yes)
                return;
        }
        _ctl.RequestGpu(turnOn);
        UpdateUi();
        RunTick();
    }

    private void Persist()
    {
        try
        {
            _ctl.Settings.Save();
        }
        catch (Exception)
        {
        }
    }

    /// <summary>Runs Controller.Tick on a worker; requests while one runs are merged into one more run.</summary>
    private async void RunTick()
    {
        if (_closing)
            return;
        if (_busy)
        {
            _again = true;
            return;
        }
        _busy = true;
        try
        {
            do
            {
                _again = false;
                await Task.Run(_ctl.Tick);
                if (!IsDisposed && !_closing)
                    UpdateUi(addSample: true);
            } while (_again && !_closing);
        }
        finally
        {
            _busy = false;
        }
    }

    private void UpdateUi() => UpdateUi(addSample: false);

    private void UpdateUi(bool addSample)
    {
        var st = _ctl.Status;
        var s = _ctl.Settings;
        if (_ctl.HasStatus)
        {
            _peak = Math.Max(_peak, st.CpuTemp);
            _gCpu.Value = st.CpuTemp;
            _gCpu.Sub = $"Spitze {_peak} °C";
            _gFan1.Value = st.Fan1Pct;
            _gFan2.Value = st.Fan2Pct;
            string fanSub = _ctl.TargetPct is int t ? $"Soll {t} %" : "EC-Automatik";
            _gFan1.Sub = _gFan2.Sub = fanSub;
            foreach (var g in new[] { _gCpu, _gFan1, _gFan2 })
                g.Invalidate();
            if (addSample)
                _history.Add(st.CpuTemp, Math.Max(st.Fan1Pct, st.Fan2Pct), _ctl.TargetPct);
            if (_ctl.SmoothTemp is double sm)
            {
                _curve.LiveTemp = sm;
                _curve.LivePct = s.CurvePct(sm);
                _curve.Invalidate();
            }
            UpdateTray(st);
        }

        UpdatePower();
        _gpu.State = _ctl.GpuState;
        _gpu.Busy = _ctl.GpuBusy;
        _gpu.Message = _ctl.GpuMessage;
        _gpu.Invalidate();

        string text = s.Mode switch
        {
            FanMode.Fixed => $"Fest auf {_ctl.TargetPct ?? s.FixedPct} %",
            FanMode.Curve => $"Kurve: {_ctl.SmoothTemp:F0} °C → {_ctl.TargetPct} %",
            _ => "Der EC regelt die Lüfter selbst.",
        };
        if (_ctl.Switching)
            text = "Übernehme Lüftertabelle … (einige Sekunden)";
        if (_ctl.SafetyActive)
            text = $"SICHERHEIT: CPU ≥ {s.SafetyTemp} °C – Lüfter auf 100 %";
        if (_ctl.LastError is string err)
            text = "Fehler: " + err;
        _status.Text = text;
        _status.ForeColor = _ctl.LastError != null || _ctl.SafetyActive ? Theme.Danger : _ctl.Switching ? Theme.Accent : Theme.Muted;
    }

    private void UpdatePower()
    {
        if (_ctl.PackageW is double w)
            _gPower.Value = w;
        var bat = _ctl.BatteryState;
        string sys = bat is { OnAc: false, DischargeW: double d } ? $"System {d:F1} W (Akku)"
            : bat is { OnAc: true, ChargeW: double c } ? $"Netzteil · lädt {c:F0} W"
            : bat is { OnAc: true } ? "Netzteil" : "";
        _gPower.Sub = sys;
        _gPower.Invalidate();

        string hint;
        if (!_ctl.HasRapl)
            hint = "Nicht verfügbar: " + (_ctl.RaplError ?? "kein Zugriff auf die CPU-Register");
        else if (_ctl.RaplError is string err)
            hint = "Fehler: " + err;
        else if (_ctl.Limits is PowerLimits l)
            hint = $"Aktiv: PL1 {l.Pl1:F0} W · PL2 {l.Pl2:F0} W (Intel RAPL)"
                + (_ctl.LimitOverrides > 0 ? $" · {_ctl.LimitOverrides}× von Windows überschrieben, neu gesetzt" : "")
                + (_ctl.Settings.Profile == PowerProfile.Saver ? " · „Sparsam“ begrenzt zusätzlich" : "");
        else
            hint = "";
        _limitHint.Text = hint;
        _limitHint.ForeColor = _ctl.RaplError != null ? Theme.Warn : Theme.Muted;
    }

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);

    private void UpdateTray(FanStatus st)
    {
        _tray.Text = $"TuxFan - CPU {st.CpuTemp} °C" + (_ctl.PackageW is double w ? $" {w:F0} W" : "") + $", Lüfter {st.Fan1Pct}/{st.Fan2Pct} %";
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            Theme.FillRound(g, Theme.TempColor(st.CpuTemp), new RectangleF(0, 0, 32, 32), 7);
            using var f = new Font("Segoe UI", 17f, FontStyle.Bold, GraphicsUnit.Pixel);
            var text = Math.Min(st.CpuTemp, 99).ToString();
            var size = g.MeasureString(text, f);
            g.DrawString(text, f, Brushes.Black, (32 - size.Width) / 2, (32 - size.Height) / 2);
        }
        IntPtr h = bmp.GetHicon();
        _tray.Icon = Icon.FromHandle(h);
        if (_trayIconHandle != IntPtr.Zero)
            DestroyIcon(_trayIconHandle);
        _trayIconHandle = h;
    }

    public void RestoreFromTray()
    {
        if (_closing)
            return;
        Show();
        if (WindowState == FormWindowState.Minimized)
            WindowState = FormWindowState.Normal;
        Activate();
        BringToFront();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (WindowState == FormWindowState.Minimized && _ctl.Settings.MinimizeToTray)
            Hide();
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
            BeginInvoke(() =>
            {
                _ctl.Invalidate();
                RunTick();
            });
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _closing = true;
        _timer.Stop();
        Hide();
        _tray.Visible = false;
        // fans, profile and clock limit go back to the EC / Windows (waits for a running tick)
        _ctl.ReleaseToAuto();
        base.OnFormClosing(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _tray.Dispose();
        if (_trayIconHandle != IntPtr.Zero)
            DestroyIcon(_trayIconHandle);
        base.OnFormClosed(e);
    }
}
