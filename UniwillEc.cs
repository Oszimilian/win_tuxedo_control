using System.Management;
using System.Runtime.InteropServices;

namespace TuxFan;

/// <summary>
/// Access to the embedded controller RAM of Uniwill/TongFang based TUXEDO laptops through the vendor WMI
/// interface (GUID ABBC0F6F-8EA1-11D1-00A0-C90629100000, class root\WMI:AcpiTest_MULong, method GetSetULong = id 4).
/// Argument layout as in tuxedo-drivers (uniwill_wmi.c):
///   byte 0/1 = address low/high, byte 2/3 = data low/high, byte 5 = 1 for read.
/// The low byte of the result is the value at the address.
///
/// Fast path: the method is executed directly on the ACPI WMI data block (advapi32 WmiOpenBlock /
/// WmiExecuteMethodW), a few milliseconds per call. Fallback: the WMI service (System.Management), ~150 ms per call.
/// </summary>
public sealed class UniwillEc : IDisposable
{
    private static Guid MgmtGuid = new("ABBC0F6F-8EA1-11D1-00A0-C90629100000");
    private const uint MethodGetSetULong = 4;
    private const uint WmiGuidQuery = 0x0000;
    private const uint WmiGuidExecute = 0x0010;

    [DllImport("advapi32.dll")]
    private static extern uint WmiOpenBlock(ref Guid guid, uint desiredAccess, out IntPtr handle);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "WmiExecuteMethodW")]
    private static extern uint WmiExecuteMethod(IntPtr handle, string instanceName, uint methodId, uint inputSize,
        ref ulong input, ref uint outputSize, [Out] byte[] output);

    [DllImport("advapi32.dll")]
    private static extern uint WmiCloseBlock(IntPtr handle);

    private readonly object _lock = new();
    private readonly ManagementObject? _obj;
    private ManagementBaseObject? _inParams;
    private IntPtr _block;
    private readonly byte[] _outBuf = new byte[64];

    // Two processes calling the WMI method at the same time get each other's data (the firmware method is not
    // serialized), so every access - and every multi-step operation via Exclusive() - runs under a system-wide mutex.
    private static readonly Mutex GlobalLock = new(false, @"Global\TuxFan.EC");

    private sealed class Releaser : IDisposable
    {
        public void Dispose() => GlobalLock.ReleaseMutex();
    }

    /// <summary>Holds the system-wide EC lock until disposed (re-entrant on the same thread).</summary>
    public static IDisposable Exclusive()
    {
        try
        {
            GlobalLock.WaitOne();
        }
        catch (AbandonedMutexException)
        {
            // the previous owner died; we own it now
        }
        return new Releaser();
    }

    public UniwillEc()
    {
        var scope = new ManagementScope(@"root\WMI");
        try
        {
            scope.Connect();
        }
        catch (UnauthorizedAccessException)
        {
            throw new InvalidOperationException("Kein Zugriff auf root\\WMI - TuxFan muss als Administrator laufen.");
        }
        using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT * FROM AcpiTest_MULong"));
        ManagementObject? first = null;
        foreach (ManagementObject o in searcher.Get())
        {
            if (first == null && o["Active"] is true)
                first = o;
            else
                o.Dispose();
        }
        _obj = first ?? throw new InvalidOperationException(
            "Uniwill-WMI-Schnittstelle (AcpiTest_MULong) nicht gefunden - kein Uniwill/TongFang-Gerät?");
        InstanceName = (string)_obj["InstanceName"];

        // try the direct path; keep it only if it answers like the WMI service does
        if (WmiOpenBlock(ref MgmtGuid, WmiGuidQuery | WmiGuidExecute, out var block) == 0)
        {
            _block = block;
            try
            {
                uint viaService = CallService(0x078E | (1UL << 40));
                uint direct = CallDirect(0x078E | (1UL << 40));
                if ((direct & 0xFF) == (viaService & 0xFF))
                    Fast = true;
            }
            catch (Exception)
            {
            }
            if (!Fast)
            {
                WmiCloseBlock(_block);
                _block = IntPtr.Zero;
            }
        }
    }

    public string InstanceName { get; }

    /// <summary>True when the direct ACPI WMI path is used.</summary>
    public bool Fast { get; }

    private uint CallDirect(ulong data)
    {
        uint outSize = (uint)_outBuf.Length;
        uint rc = WmiExecuteMethod(_block, InstanceName, MethodGetSetULong, sizeof(ulong), ref data, ref outSize, _outBuf);
        if (rc != 0)
            throw new InvalidOperationException($"WmiExecuteMethod: Fehler {rc}");
        return BitConverter.ToUInt32(_outBuf, 0);
    }

    private uint CallService(ulong data)
    {
        // fetching the parameter class is a WMI round trip: do it once
        _inParams ??= _obj!.GetMethodParameters("GetSetULong");
        _inParams["Data"] = data;
        using var outParams = _obj!.InvokeMethod("GetSetULong", _inParams, null);
        return Convert.ToUInt32(outParams["Return"]);
    }

    private uint Call(ulong data)
    {
        using var _ = Exclusive();
        lock (_lock)
            return Fast ? CallDirect(data) : CallService(data);
    }

    public byte Read(ushort addr) => (byte)(Call(addr | (1UL << 40)) & 0xFF);

    /// <summary>Reads a range; one call returns addr (bits 0-7) and addr + 1 (bits 8-15).</summary>
    public byte[] ReadBlock(ushort start, int count)
    {
        var r = new byte[count];
        using var _ = Exclusive();
        for (int i = 0; i < count; i += 2)
        {
            uint v = Call((ushort)(start + i) | (1UL << 40));
            r[i] = (byte)v;
            if (i + 1 < count)
                r[i + 1] = (byte)(v >> 8);
        }
        return r;
    }

    /// <summary>
    /// Writes one byte. The data high byte is set to the current value of addr + 1, so the neighbour keeps its
    /// value even if the firmware should write both data bytes.
    /// </summary>
    public void Write(ushort addr, byte value)
    {
        using var _ = Exclusive();
        lock (_lock)
            Write(addr, value, Read((ushort)(addr + 1)));
    }

    /// <summary>Writes one byte with a known value for addr + 1 as data high byte.</summary>
    public void Write(ushort addr, byte value, byte next) =>
        Call(addr | ((ulong)value << 16) | ((ulong)next << 24));

    /// <summary>Writes a contiguous block in ascending order (one call per byte, no reads but one).</summary>
    public void WriteBlock(ushort start, byte[] values)
    {
        using var _ = Exclusive();
        lock (_lock)
        {
            for (int i = 0; i < values.Length; ++i)
            {
                ushort addr = (ushort)(start + i);
                if (i + 1 < values.Length)
                    Write(addr, values[i], values[i + 1]);
                else
                    Write(addr, values[i]);
            }
        }
    }

    public void Dispose()
    {
        if (_block != IntPtr.Zero)
        {
            WmiCloseBlock(_block);
            _block = IntPtr.Zero;
        }
        _inParams?.Dispose();
        _obj?.Dispose();
    }
}
