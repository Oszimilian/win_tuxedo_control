using System.Management;
using System.Reflection;
using System.Runtime.InteropServices;

namespace TuxFan;

/// <summary>
/// MSR access through the PawnIO driver (installed e.g. with FanControl / LibreHardwareMonitor) and its signed
/// IntelMSR module (Resources/IntelMSR.bin, taken from LibreHardwareMonitorLib).
/// </summary>
public sealed class PawnIoMsr : IDisposable
{
    private const string LibPath = @"C:\Program Files\PawnIO\PawnIOLib.dll";

    [DllImport("PawnIOLib.dll")]
    private static extern int pawnio_open(out IntPtr handle);

    [DllImport("PawnIOLib.dll")]
    private static extern int pawnio_load(IntPtr handle, byte[] blob, UIntPtr size);

    [DllImport("PawnIOLib.dll", CharSet = CharSet.Ansi)]
    private static extern int pawnio_execute(IntPtr handle, string name, ulong[] input, UIntPtr inSize, ulong[] output,
        UIntPtr outSize, out UIntPtr returnSize);

    [DllImport("PawnIOLib.dll")]
    private static extern int pawnio_close(IntPtr handle);

    private readonly object _lock = new();
    private IntPtr _handle;

    private PawnIoMsr(IntPtr handle) => _handle = handle;

    /// <summary>Null when PawnIO is not installed or the module does not load (error in <paramref name="error"/>).</summary>
    public static PawnIoMsr? TryOpen(out string? error)
    {
        error = null;
        try
        {
            if (!File.Exists(LibPath))
            {
                error = "PawnIO ist nicht installiert (https://pawnio.eu).";
                return null;
            }
            NativeLibrary.Load(LibPath);
            int hr = pawnio_open(out var h);
            if (hr < 0)
            {
                error = $"PawnIO: open 0x{hr:X8}";
                return null;
            }
            using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("TuxFan.Resources.IntelMSR.bin")!;
            var blob = new byte[s.Length];
            s.ReadExactly(blob);
            hr = pawnio_load(h, blob, (UIntPtr)blob.Length);
            if (hr < 0)
            {
                pawnio_close(h);
                error = $"PawnIO: Modul 0x{hr:X8}";
                return null;
            }
            return new PawnIoMsr(h);
        }
        catch (Exception ex)
        {
            error = "PawnIO: " + ex.Message;
            return null;
        }
    }

    public ulong Read(uint msr)
    {
        lock (_lock)
        {
            var output = new ulong[1];
            int hr = pawnio_execute(_handle, "ioctl_read_msr", new ulong[] { msr }, 1, output, 1, out _);
            if (hr < 0)
                throw new InvalidOperationException($"MSR 0x{msr:X} lesen: 0x{hr:X8}");
            return output[0];
        }
    }

    public void Write(uint msr, ulong value)
    {
        lock (_lock)
        {
            int hr = pawnio_execute(_handle, "ioctl_write_msr", new ulong[] { msr, value }, 2, Array.Empty<ulong>(), 0, out _);
            if (hr < 0)
                throw new InvalidOperationException($"MSR 0x{msr:X} schreiben: 0x{hr:X8}");
        }
    }

    public void Dispose()
    {
        if (_handle != IntPtr.Zero)
        {
            pawnio_close(_handle);
            _handle = IntPtr.Zero;
        }
    }
}

public readonly record struct PowerLimits(double Pl1, double Pl2, bool Pl1On, bool Pl2On, bool Locked);

/// <summary>
/// Intel RAPL: package / core / platform power from the energy counters, PL1/PL2 in MSR_PKG_POWER_LIMIT (0x610).
/// </summary>
public sealed class Rapl
{
    private const uint MsrPowerUnit = 0x606, MsrPkgLimit = 0x610, MsrPkgEnergy = 0x611, MsrPp0Energy = 0x639,
        MsrPsysEnergy = 0x64D;

    private readonly PawnIoMsr _msr;
    private readonly double _powerUnit, _energyUnit;
    private readonly Dictionary<uint, (uint Raw, long Ticks)> _last = new();
    private ulong? _origLimit;
    private ulong? _written;

    public Rapl(PawnIoMsr msr)
    {
        _msr = msr;
        ulong u = msr.Read(MsrPowerUnit);
        _powerUnit = 1.0 / (1 << (int)(u & 0xF));
        _energyUnit = 1.0 / (1L << (int)((u >> 8) & 0x1F));
    }

    /// <summary>Average power since the previous call (W); null on the first call or if the counter is absent.</summary>
    private double? Power(uint msr)
    {
        uint raw;
        try
        {
            raw = (uint)_msr.Read(msr);
        }
        catch (Exception)
        {
            return null;
        }
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        double? result = null;
        if (_last.TryGetValue(msr, out var prev))
        {
            double dt = (now - prev.Ticks) / (double)System.Diagnostics.Stopwatch.Frequency;
            uint delta = unchecked(raw - prev.Raw);
            if (dt > 0.05 && raw != 0)
                result = delta * _energyUnit / dt;
        }
        _last[msr] = (raw, now);
        return result;
    }

    public double? PackageW() => Power(MsrPkgEnergy);
    public double? CoresW() => Power(MsrPp0Energy);
    /// <summary>Platform (PSys) power, if the board reports it.</summary>
    public double? PlatformW() => Power(MsrPsysEnergy);

    public PowerLimits ReadLimits()
    {
        ulong v = _msr.Read(MsrPkgLimit);
        return new PowerLimits(
            (v & 0x7FFF) * _powerUnit,
            ((v >> 32) & 0x7FFF) * _powerUnit,
            (v & (1UL << 15)) != 0,
            (v & (1UL << 47)) != 0,
            (v & (1UL << 63)) != 0);
    }

    /// <summary>
    /// Sets PL1 / PL2 (W) with enable + clamp, keeps the time windows. The value found first is kept for Restore().
    /// Returns false if the BIOS locked the register.
    /// </summary>
    public bool SetLimits(double pl1, double pl2)
    {
        ulong v = _msr.Read(MsrPkgLimit);
        if ((v & (1UL << 63)) != 0)
            return false;
        _origLimit ??= v;
        pl2 = Math.Max(pl2, pl1);
        ulong p1 = (ulong)Math.Clamp(Math.Round(pl1 / _powerUnit), 1, 0x7FFF);
        ulong p2 = (ulong)Math.Clamp(Math.Round(pl2 / _powerUnit), 1, 0x7FFF);
        ulong nv = _origLimit.Value;
        nv = (nv & ~0x7FFFUL) | p1 | (1UL << 15) | (1UL << 16);
        nv = (nv & ~(0x7FFFUL << 32)) | (p2 << 32) | (1UL << 47) | (1UL << 48);
        _msr.Write(MsrPkgLimit, nv);
        _written = nv;
        return true;
    }

    /// <summary>True if something (e.g. Intel IPF / DTT) changed the limit since SetLimits.</summary>
    public bool Overridden() => _written is ulong w && _msr.Read(MsrPkgLimit) != w;

    public void Restore()
    {
        if (_origLimit is ulong o)
            _msr.Write(MsrPkgLimit, o);
        _origLimit = null;
        _written = null;
    }
}

/// <summary>Battery charge / discharge power from root\WMI BatteryStatus (whole system when on battery).</summary>
public static class Battery
{
    public readonly record struct State(bool OnAc, double? DischargeW, double? ChargeW);

    public static State? Read()
    {
        try
        {
            using var s = new ManagementObjectSearcher(@"root\WMI", "SELECT PowerOnline, DischargeRate, ChargeRate FROM BatteryStatus");
            foreach (ManagementObject o in s.Get())
            {
                using (o)
                {
                    bool ac = o["PowerOnline"] is true;
                    double? dis = o["DischargeRate"] is uint d && d > 0 && d < 500000 ? d / 1000.0 : null;
                    double? chg = o["ChargeRate"] is uint c && c > 0 && c < 500000 ? c / 1000.0 : null;
                    return new State(ac, dis, chg);
                }
            }
        }
        catch (Exception)
        {
        }
        return null;
    }
}
