using System.Diagnostics;
using System.Management;

namespace TuxFan;

public enum PowerProfile { Unchanged = -1, Saver = 0, Balanced = 1, Performance = 2 }

/// <summary>
/// EC performance profile (0x0751, bits 0xA0 / 0x10 as in tuxedo_io uw_set_performance_profile_v1:
/// power save = 0xA0, enthusiast = 0x00, overboost = 0x10) and a CPU cap through the Windows power plan.
/// The EC TDP registers 0x0783/0x0784 are not used: on the InfinityBook Pro Gen7 under Windows they had no effect.
/// </summary>
public sealed class PowerControl
{
    private const ushort RegMode = 0x0751;
    private const byte ProfileMask = 0xB0;
    private readonly UniwillEc _ec;
    private byte? _origProfileBits;
    private int? _appliedFreq;

    public PowerControl(UniwillEc ec) => _ec = ec;

    public PowerProfile ReadProfile()
    {
        byte v = _ec.Read(RegMode);
        if ((v & 0xA0) == 0xA0)
            return PowerProfile.Saver;
        return (v & 0x10) != 0 ? PowerProfile.Performance : PowerProfile.Balanced;
    }

    public void SetProfile(PowerProfile p)
    {
        if (p == PowerProfile.Unchanged)
        {
            RestoreProfile();
            return;
        }
        using var _ = UniwillEc.Exclusive();
        byte v = _ec.Read(RegMode);
        _origProfileBits ??= (byte)(v & ProfileMask);
        byte bits = p switch { PowerProfile.Saver => 0xA0, PowerProfile.Performance => 0x10, _ => 0x00 };
        byte nv = (byte)((v & ~ProfileMask) | bits);
        if (nv != v)
            _ec.Write(RegMode, nv);
    }

    public void RestoreProfile()
    {
        if (_origProfileBits is not byte o)
            return;
        using var _ = UniwillEc.Exclusive();
        byte v = _ec.Read(RegMode);
        byte nv = (byte)((v & ~ProfileMask) | o);
        if (nv != v)
            _ec.Write(RegMode, nv);
        _origProfileBits = null;
    }

    private (int Ac, int Dc)? _origMaxState;

    /// <summary>
    /// "Maximum processor state" of the active power plan (PROCTHROTTLEMAX, %, AC and DC); 100 = no cap.
    /// The value found before the first change is restored by RestoreCpuMax(). (PROCFREQMAX had no effect here.)
    /// </summary>
    public void SetCpuMax(int pct)
    {
        pct = Math.Clamp(pct, 5, 100);
        if (_appliedFreq == pct)
            return;
        _origMaxState ??= ReadMaxState();
        if (_origMaxState == null && pct == 100)
        {
            _appliedFreq = pct;
            return;
        }
        WriteMaxState(pct, pct);
        _appliedFreq = pct;
    }

    public void RestoreCpuMax()
    {
        if (_origMaxState is (int ac, int dc))
            WriteMaxState(ac, dc);
        _origMaxState = null;
        _appliedFreq = null;
    }

    private static void WriteMaxState(int ac, int dc)
    {
        PowerCfg($"/setacvalueindex SCHEME_CURRENT SUB_PROCESSOR PROCTHROTTLEMAX {ac}");
        PowerCfg($"/setdcvalueindex SCHEME_CURRENT SUB_PROCESSOR PROCTHROTTLEMAX {dc}");
        PowerCfg("/setactive SCHEME_CURRENT");
    }

    /// <summary>Current AC / DC value: the last two hex numbers of "powercfg /q" (language independent).</summary>
    private static (int, int)? ReadMaxState()
    {
        var hex = System.Text.RegularExpressions.Regex.Matches(PowerCfg("/q SCHEME_CURRENT SUB_PROCESSOR PROCTHROTTLEMAX"), @"0x([0-9a-fA-F]{8})")
            .Select(m => Convert.ToInt32(m.Groups[1].Value, 16)).ToList();
        return hex.Count >= 2 ? (hex[^2], hex[^1]) : null;
    }

    private static string PowerCfg(string args)
    {
        using var p = Process.Start(new ProcessStartInfo("powercfg.exe", args)
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
        });
        if (p == null)
            return "";
        string text = p.StandardOutput.ReadToEnd();
        p.WaitForExit(5000);
        return text;
    }
}

public enum GpuState { None, Active, Sleeping, Disabled, Unknown }

/// <summary>NVIDIA dGPU: state from PnP (does not wake the GPU), on/off by enabling / disabling the device.</summary>
public sealed class GpuControl
{
    public GpuControl()
    {
        try
        {
            using var s = new ManagementObjectSearcher(
                "SELECT Name, PNPDeviceID FROM Win32_PnPEntity WHERE PNPClass = 'Display' AND PNPDeviceID LIKE 'PCI\\\\VEN_10DE%'");
            foreach (ManagementObject o in s.Get())
            {
                using (o)
                {
                    Name = (string)o["Name"];
                    InstanceId = (string)o["PNPDeviceID"];
                }
                break;
            }
        }
        catch (Exception)
        {
        }
    }

    public string? Name { get; }
    public string? InstanceId { get; }

    public GpuState ReadState()
    {
        if (InstanceId == null)
            return GpuState.None;
        try
        {
            string id = InstanceId.Replace("\\", "\\\\");
            using var s = new ManagementObjectSearcher($"SELECT * FROM Win32_PnPEntity WHERE PNPDeviceID = '{id}'");
            foreach (ManagementObject o in s.Get())
            {
                using (o)
                {
                    if (o["ConfigManagerErrorCode"] is uint code && code == 22)
                        return GpuState.Disabled;
                    var inParams = o.GetMethodParameters("GetDeviceProperties");
                    inParams["devicePropertyKeys"] = new[] { "DEVPKEY_Device_PowerData" };
                    var outParams = o.InvokeMethod("GetDeviceProperties", inParams, null);
                    if (outParams?["deviceProperties"] is ManagementBaseObject[] props && props.Length > 0 &&
                        props[0]["Data"] is byte[] data && data.Length >= 8)
                    {
                        int dstate = BitConverter.ToInt32(data, 4); // PD_MostRecentPowerState: 1 = D0 ... 4 = D3
                        return dstate == 1 ? GpuState.Active : GpuState.Sleeping;
                    }
                    return GpuState.Unknown;
                }
            }
        }
        catch (Exception)
        {
        }
        return GpuState.Unknown;
    }

    /// <summary>Enables or disables the device; null on success, else an error text.</summary>
    public string? SetEnabled(bool on)
    {
        if (InstanceId == null)
            return "Keine NVIDIA-GPU gefunden.";
        using var p = Process.Start(new ProcessStartInfo("pnputil.exe", $"{(on ? "/enable-device" : "/disable-device")} \"{InstanceId}\"")
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
        })!;
        p.StandardOutput.ReadToEnd();
        p.StandardError.ReadToEnd();
        p.WaitForExit(30000);
        return p.ExitCode switch
        {
            0 => null,
            3010 => "Erledigt - Windows braucht einen Neustart, damit es wirkt.",
            _ => $"pnputil meldet Fehler {p.ExitCode} (wird die GPU gerade benutzt?)",
        };
    }
}
