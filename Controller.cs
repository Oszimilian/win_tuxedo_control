using System.Text.Json;

namespace TuxFan;

public enum FanMode { Auto, Fixed, Curve }

public sealed class CurvePoint
{
    public int Temp { get; set; }
    public int Pct { get; set; }
}

public sealed class Settings
{
    public FanMode Mode { get; set; } = FanMode.Auto;
    public int FixedPct { get; set; } = 40;
    public List<CurvePoint> Curve { get; set; } = Preset("balanced");
    /// <summary>From this CPU temperature the fans run at 100 % in Fixed / Curve mode.</summary>
    public int SafetyTemp { get; set; } = 95;
    public bool MinimizeToTray { get; set; } = true;
    public PowerProfile Profile { get; set; } = PowerProfile.Unchanged;
    /// <summary>CPU package power limit (PL1 = PL2) in W, 0 = BIOS / EC default.</summary>
    public int PowerLimitW { get; set; }

    public static List<CurvePoint> Preset(string name) => (name switch
    {
        "quiet" => new[] { (45, 0), (60, 20), (75, 35), (85, 55), (95, 100) },
        "performance" => new[] { (40, 30), (55, 45), (68, 65), (78, 85), (88, 100) },
        _ => new[] { (45, 15), (60, 30), (72, 45), (82, 65), (92, 100) },
    }).Select(p => new CurvePoint { Temp = p.Item1, Pct = p.Item2 }).ToList();

    private static string Path => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TuxFan", "settings.json");

    public static Settings Load()
    {
        try
        {
            if (File.Exists(Path))
                return JsonSerializer.Deserialize<Settings>(File.ReadAllText(Path)) ?? new Settings();
        }
        catch (Exception)
        {
        }
        return new Settings();
    }

    public void Save()
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        File.WriteAllText(Path, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
    }

    public int CurvePct(double temp)
    {
        var pts = Curve.OrderBy(p => p.Temp).ToList();
        if (pts.Count == 0)
            return 100;
        if (temp <= pts[0].Temp)
            return pts[0].Pct;
        for (int i = 1; i < pts.Count; ++i)
        {
            if (temp <= pts[i].Temp)
            {
                var a = pts[i - 1];
                var b = pts[i];
                double f = (temp - a.Temp) / Math.Max(1, b.Temp - a.Temp);
                return (int)Math.Round(a.Pct + f * (b.Pct - a.Pct));
            }
        }
        return pts[^1].Pct;
    }
}

/// <summary>
/// Runs on a worker thread about once a second (every EC access is a slow ACPI call): reads the sensors, decides
/// the fan speed for the selected mode and writes it, applies the power settings, watches the GPU.
/// </summary>
public sealed class Controller
{
    private readonly FanHardware _hw;
    private readonly object _lock = new();
    private double? _smoothTemp;
    private int? _written;
    private DateTime _lastWrite = DateTime.MinValue;
    private DateTime _lastGpu = DateTime.MinValue;
    private bool _safetyActive;
    private bool _released;
    private PowerProfile? _appliedProfile;
    private int? _appliedLimit;
    private bool? _gpuRequest;
    private readonly Rapl? _rapl;
    private DateTime _lastBattery = DateTime.MinValue;

    public Controller(FanHardware hw, PowerControl power, GpuControl gpu, Settings settings, Rapl? rapl, string? raplError)
    {
        _hw = hw;
        Power = power;
        Gpu = gpu;
        Settings = settings;
        _rapl = rapl;
        RaplError = raplError;
    }

    public bool HasRapl => _rapl != null;
    /// <summary>Why power reading / limiting is not available (PawnIO missing ...).</summary>
    public string? RaplError { get; private set; }
    public double? PackageW { get; private set; }
    public double? CoresW { get; private set; }
    public Battery.State? BatteryState { get; private set; }
    public PowerLimits? Limits { get; private set; }
    /// <summary>How often something (Intel IPF / DTT) overwrote our limit and it was set again.</summary>
    public int LimitOverrides { get; private set; }

    public Settings Settings { get; }
    public PowerControl Power { get; }
    public GpuControl Gpu { get; }
    public FanStatus Status { get; private set; }
    public bool HasStatus { get; private set; }
    public int? TargetPct { get; private set; }
    public double? SmoothTemp => _smoothTemp;
    public bool SafetyActive => _safetyActive;
    public string? LastError { get; private set; }
    public GpuState GpuState { get; private set; } = GpuState.Unknown;
    public bool GpuBusy => _gpuRequest != null;
    public string? GpuMessage { get; private set; }
    public PowerProfile CurrentProfile { get; private set; } = PowerProfile.Unchanged;
    /// <summary>True while the fan table is being switched (takes a few seconds).</summary>
    public volatile bool Switching;

    /// <summary>Forces the next tick to write again (mode change, resume from sleep).</summary>
    public void Invalidate()
    {
        lock (_lock)
        {
            _written = null;
            _appliedProfile = null;
            _appliedLimit = null;
        }
    }

    public void RequestGpu(bool on)
    {
        _gpuRequest = on;
        GpuMessage = null;
    }

    public void Tick()
    {
        lock (_lock)
        {
            if (!_released)
                TickLocked();
        }
    }

    private void TickLocked()
    {
        try
        {
            Status = _hw.ReadStatus();
            HasStatus = true;
            _smoothTemp = _smoothTemp is double s ? s + 0.3 * (Status.CpuTemp - s) : Status.CpuTemp;
            ApplyFans();
            ApplyPower();
            LastError = null;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
        }

        TickPower();

        try
        {
            if (_gpuRequest is bool on)
            {
                GpuMessage = Gpu.SetEnabled(on);
                _gpuRequest = null;
                _lastGpu = DateTime.MinValue;
            }
            if ((DateTime.UtcNow - _lastGpu).TotalSeconds >= 3)
            {
                GpuState = Gpu.ReadState();
                _lastGpu = DateTime.UtcNow;
            }
        }
        catch (Exception ex)
        {
            GpuMessage = ex.Message;
            _gpuRequest = null;
        }
    }

    private void ApplyFans()
    {
        if (Settings.Mode == FanMode.Auto)
        {
            TargetPct = null;
            _safetyActive = false;
            // hand back once after start / mode change, then leave the EC alone
            if (_written != -1 && Status.Manual)
            {
                Switching = true;
                try { _hw.SetAuto(); } finally { Switching = false; }
            }
            _written = -1;
            return;
        }

        // safety: full speed above SafetyTemp until 10 K below it
        if (Status.CpuTemp >= Settings.SafetyTemp)
            _safetyActive = true;
        else if (Status.CpuTemp < Settings.SafetyTemp - 10)
            _safetyActive = false;

        int target = Settings.Mode == FanMode.Fixed ? Settings.FixedPct : Settings.CurvePct(_smoothTemp!.Value);
        if (Settings.Mode == FanMode.Curve && _written is int prev && prev >= 0 && !_safetyActive)
        {
            // curve: go up at once, go down only in steps of >= 3 % (no constant hunting)
            if (target < prev && prev - target < 3)
                target = prev;
        }
        if (_safetyActive)
            target = 100;
        TargetPct = target;

        // rewrite every 10 s too: the EC may have dropped the custom table (sleep, Fn key)
        bool stale = (DateTime.UtcNow - _lastWrite).TotalSeconds > 10 || !Status.Manual;
        if (_written != target || stale)
        {
            Switching = !Status.Manual;
            try { _hw.SetFixed(target); } finally { Switching = false; }
            _written = target;
            _lastWrite = DateTime.UtcNow;
        }
    }

    private void ApplyPower()
    {
        if (_appliedProfile != Settings.Profile)
        {
            Power.SetProfile(Settings.Profile);
            _appliedProfile = Settings.Profile;
        }
        CurrentProfile = Power.ReadProfile();
    }

    /// <summary>RAPL power + limit (MSR, independent of the EC) and the battery rate.</summary>
    private void TickPower()
    {
        if ((DateTime.UtcNow - _lastBattery).TotalSeconds >= 3)
        {
            BatteryState = Battery.Read();
            _lastBattery = DateTime.UtcNow;
        }
        if (_rapl == null)
            return;
        try
        {
            PackageW = _rapl.PackageW();
            CoresW = _rapl.CoresW();
            int want = Settings.PowerLimitW;
            if (_appliedLimit != want)
            {
                if (want > 0)
                {
                    if (!_rapl.SetLimits(want, want))
                        RaplError = "Das BIOS hat das Leistungslimit gesperrt.";
                }
                else
                {
                    _rapl.Restore();
                }
                _appliedLimit = want;
            }
            else if (want > 0 && _rapl.Overridden())
            {
                // Intel IPF / DTT may write its own value back
                _rapl.SetLimits(want, want);
                LimitOverrides++;
            }
            Limits = _rapl.ReadLimits();
        }
        catch (Exception ex)
        {
            RaplError = ex.Message;
        }
    }

    /// <summary>Hands fans and power back for good (exit); later ticks do nothing.</summary>
    public void ReleaseToAuto()
    {
        lock (_lock)
        {
            if (_released)
                return;
            _released = true;
            try
            {
                _hw.SetAuto();
            }
            catch (Exception)
            {
            }
            try
            {
                Power.RestoreProfile();
                Power.RestoreCpuMax();
                _rapl?.Restore();
            }
            catch (Exception)
            {
            }
        }
    }
}
