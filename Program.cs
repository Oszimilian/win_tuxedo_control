using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace TuxFan;

internal static class Program
{
    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int pid);

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);

    private const string GuiMutexName = @"Global\TuxFan.Gui";
    /// <summary>Set by a second start: the running instance shows its window.</summary>
    private const string ShowEventName = @"Global\TuxFan.Show";

    private static bool GuiRunning()
    {
        try
        {
            using var m = Mutex.OpenExisting(GuiMutexName);
            return true;
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            return false;
        }
    }

    /// <summary>
    /// No arguments: GUI. Otherwise a command (output to the parent console, or to a file with --out FILE):
    ///   status            temperatures, fan speeds, mode
    ///   auto              hand the fans back to the EC
    ///   set PCT           fixed speed for both fans (0..100)
    ///   dump [FROM TO]    hex dump of EC RAM (default 0x0F00..0x0F60)
    /// </summary>
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length > 0)
            return RunCli(args);

        ApplicationConfiguration.Initialize();
        // only one regulating instance: two would fight over the fan table
        using var guiMutex = new Mutex(true, GuiMutexName, out bool first);
        if (!first)
        {
            // already running (maybe hidden in the tray): bring its window to the front instead
            try
            {
                using var show = EventWaitHandle.OpenExisting(ShowEventName);
                AllowSetForegroundWindow(-1);
                show.Set();
                return 0;
            }
            catch (Exception)
            {
                MessageBox.Show("TuxFan läuft bereits (siehe Infobereich).", "TuxFan", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return 1;
            }
        }
        using var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        UniwillEc ec;
        FanHardware hw;
        try
        {
            ec = new UniwillEc();
            hw = new FanHardware(ec);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "TuxFan", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }

        var msr = PawnIoMsr.TryOpen(out var raplError);
        Rapl? rapl = null;
        try
        {
            rapl = msr != null ? new Rapl(msr) : null;
        }
        catch (Exception ex)
        {
            raplError = ex.Message;
        }
        var ctl = new Controller(hw, new PowerControl(ec), new GpuControl(), Settings.Load(), rapl, raplError);
        // whatever happens: the EC gets the fans back
        AppDomain.CurrentDomain.UnhandledException += (_, _) => ctl.ReleaseToAuto();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => ctl.ReleaseToAuto();
        SystemEvents.SessionEnding += (_, _) => ctl.ReleaseToAuto();
        Application.ThreadException += (_, e) =>
        {
            ctl.ReleaseToAuto();
            MessageBox.Show(e.Exception.ToString(), "TuxFan", MessageBoxButtons.OK, MessageBoxIcon.Error);
            Application.Exit();
        };

        var form = new MainForm(ctl);
        var wait = ThreadPool.RegisterWaitForSingleObject(showEvent, (_, _) =>
        {
            if (form.IsHandleCreated && !form.IsDisposed)
                form.BeginInvoke(form.RestoreFromTray);
        }, null, Timeout.Infinite, executeOnlyOnce: false);
        Application.Run(form);
        wait.Unregister(null);
        ec.Dispose();
        msr?.Dispose();
        return 0;
    }

    private static int RunCli(string[] args)
    {
        string? outFile = null;
        var list = args.ToList();
        int o = list.IndexOf("--out");
        if (o >= 0 && o + 1 < list.Count)
        {
            outFile = list[o + 1];
            list.RemoveRange(o, 2);
        }
        var output = new StringWriter();
        int rc = 0;
        try
        {
            string cmd = list.FirstOrDefault() ?? "";
            if (cmd is "rapl" or "pltest")
                rc = RunRapl(list, output);
            else
                rc = RunEc(cmd, list, output);
        }
        catch (Exception ex)
        {
            output.WriteLine("Fehler: " + ex.Message);
            rc = 1;
        }

        if (outFile != null)
        {
            File.WriteAllText(outFile, output.ToString(), new System.Text.UTF8Encoding(true));
        }
        else
        {
            AttachConsole(-1);
            Console.Out.Write(output.ToString());
        }
        return rc;
    }

    private static int RunEc(string cmd, List<string> list, StringWriter output)
    {
        int rc = 0;
        {
            if (cmd is "set" or "auto" && GuiRunning())
                throw new InvalidOperationException("Das TuxFan-Fenster läuft und regelt die Lüfter - dort umstellen oder es erst beenden.");
            using var ec = new UniwillEc();
            var hw = new FanHardware(ec);
            switch (cmd)
            {
                case "status":
                    break;
                case "bench":
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    for (int i = 0; i < 20; ++i)
                        ec.Read(0x043E);
                    output.WriteLine($"EC-Lesezugriff: {sw.Elapsed.TotalMilliseconds / 20:F1} ms ({(ec.Fast ? "direkt" : "WMI-Dienst")})");
                    break;
                case "auto":
                    hw.SetAuto();
                    break;
                case "set" when list.Count > 1 && int.TryParse(list[1], out int pct):
                    hw.SetFixed(Math.Clamp(pct, 0, 100));
                    Thread.Sleep(3000); // let the fans settle so status shows the effect
                    break;
                case "dump":
                    ushort from = list.Count > 2 ? ParseAddr(list[1]) : (ushort)0x0F00;
                    ushort to = list.Count > 2 ? ParseAddr(list[2]) : (ushort)0x0F60;
                    output.Write(hw.Dump(from, to));
                    break;
                default:
                    output.WriteLine("Aufruf: TuxFan [status | auto | set PCT | dump [FROM TO]] [--out DATEI]");
                    rc = 2;
                    break;
            }
            if (rc == 0)
            {
                var st = hw.ReadStatus();
                output.WriteLine($"EC-Instanz: {ec.InstanceName}, Zugriff: {(ec.Fast ? "direkt" : "WMI-Dienst")}, Universal-Lüftersteuerung: {hw.Universal}");
                output.WriteLine($"CPU: {st.CpuTemp} °C  Lüfter 1: {st.Fan1Pct} %  Lüfter 2: {st.Fan2Pct} %  Modus: {(st.Manual ? "manuell" : "Automatik")}  Profil: {new PowerControl(ec).ReadProfile()}");
                var gpu = new GpuControl();
                output.WriteLine($"GPU: {gpu.Name ?? "-"}  Zustand: {gpu.ReadState()}");
            }
        }
        return rc;
    }

    /// <summary>rapl: limits + power for 2 s. pltest W: full load, PL1/PL2 = W for 8 s, then the original back.</summary>
    private static int RunRapl(List<string> args, StringWriter output)
    {
        using var msr = PawnIoMsr.TryOpen(out var err);
        if (msr == null)
        {
            output.WriteLine("Fehler: " + err);
            return 1;
        }
        var rapl = new Rapl(msr);
        var lim = rapl.ReadLimits();
        output.WriteLine($"PL1 {lim.Pl1:F1} W (an: {lim.Pl1On})  PL2 {lim.Pl2:F1} W (an: {lim.Pl2On})  gesperrt: {lim.Locked}");

        string Sample(int seconds)
        {
            rapl.PackageW(); rapl.CoresW(); rapl.PlatformW();
            Thread.Sleep(seconds * 1000);
            double? pkg = rapl.PackageW(), cores = rapl.CoresW(), psys = rapl.PlatformW();
            return $"Paket {pkg:F1} W, Kerne {cores:F1} W, Plattform {(psys is double p ? $"{p:F1} W" : "-")}";
        }

        if (args[0] == "rapl")
        {
            output.WriteLine("Leerlauf: " + Sample(2));
            return 0;
        }

        double w = args.Count > 1 && double.TryParse(args[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 10;
        var end = DateTime.UtcNow.AddSeconds(40);
        for (int i = 0; i < Environment.ProcessorCount; ++i)
            new Thread(() => { double x = 0; while (DateTime.UtcNow < end) x = Math.Sqrt(x + 1.5); }) { IsBackground = true }.Start();
        try
        {
            Thread.Sleep(3000);
            output.WriteLine("Last, original:   " + Sample(4));
            if (!rapl.SetLimits(w, w))
            {
                output.WriteLine("MSR 0x610 ist vom BIOS gesperrt.");
                return 1;
            }
            var set = rapl.ReadLimits();
            output.WriteLine($"gesetzt: PL1 {set.Pl1:F1} W  PL2 {set.Pl2:F1} W");
            Thread.Sleep(2000);
            output.WriteLine($"Last, Limit {w} W: " + Sample(4));
            output.WriteLine($"Last, Limit {w} W: " + Sample(4) + (rapl.Overridden() ? "  (Limit wurde überschrieben!)" : ""));
        }
        finally
        {
            rapl.Restore();
        }
        var back = rapl.ReadLimits();
        output.WriteLine($"zurück: PL1 {back.Pl1:F1} W  PL2 {back.Pl2:F1} W");
        Thread.Sleep(1000);
        output.WriteLine("Last, original:   " + Sample(4));
        end = DateTime.UtcNow;
        return 0;
    }

    private static ushort ParseAddr(string s) => s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
        ? ushort.Parse(s[2..], NumberStyles.HexNumber)
        : ushort.Parse(s, NumberStyles.HexNumber);
}
