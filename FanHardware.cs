using System.Text;

namespace TuxFan;

public readonly record struct FanStatus(int CpuTemp, int Fan1Pct, int Fan2Pct, bool Manual);

/// <summary>
/// Temperature and fan registers of the Uniwill EC (register map and procedure from tuxedo-drivers / tuxedo_io).
/// Devices with "universal EC fan control" (bit 6 of 0x078E, e.g. InfinityBook Pro Gen7) are driven through the
/// custom fan table: row 0 covers every temperature with a fixed speed. Older devices use the "full fan" bit of
/// 0x0751 and write the duty registers directly.
/// </summary>
public sealed class FanHardware
{
    private const ushort RegCpuTemp = 0x043E;
    private const ushort RegGpuTemp = 0x044F;
    private const ushort RegFan1Duty = 0x1804;
    private const ushort RegFan2Duty = 0x1809;
    private const ushort RegFanMode = 0x0751;
    private const byte FullFanBit = 0x40;
    private const ushort RegFeatures = 0x078E;
    private const byte UniversalFanBit = 0x40;
    private const ushort RegCustomTable0 = 0x07C5;
    private const byte CustomTable0Bit = 1 << 7;
    private const ushort RegCustomTable1 = 0x07C6;
    private const byte CustomTable1Bit = 1 << 2;
    private const ushort TableBase = 0x0F00; // 6 x 16 bytes: CPU end/start/speed, GPU end/start/speed
    private const ushort TableCpuEnd = 0x0F00, TableCpuStart = 0x0F10, TableCpuSpeed = 0x0F20;
    private const ushort TableGpuEnd = 0x0F30, TableGpuStart = 0x0F40, TableGpuSpeed = 0x0F50;
    private const int TableSize = 0x60;

    public const int MaxDuty = 200; // EC duty scale: 0..200 = 0..100 %

    private readonly UniwillEc _ec;

    public FanHardware(UniwillEc ec)
    {
        _ec = ec;
        Universal = (_ec.Read(RegFeatures) & UniversalFanBit) != 0;
    }

    public bool Universal { get; }

    public static string BackupPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TuxFan", "ec-fan-table-backup.txt");

    public FanStatus ReadStatus()
    {
        using var _ = UniwillEc.Exclusive();
        return new(
            _ec.Read(RegCpuTemp),
            DutyToPct(_ec.Read(RegFan1Duty)),
            DutyToPct(_ec.Read(RegFan2Duty)),
            IsManual());
    }

    public bool IsManual() => Universal
        ? (_ec.Read(RegCustomTable0) & CustomTable0Bit) != 0
        : (_ec.Read(RegFanMode) & FullFanBit) != 0;

    public static int DutyToPct(int duty) => duty <= 1 ? 0 : (int)Math.Round(duty * 100.0 / MaxDuty);
    public static byte PctToDuty(int pct) => (byte)Math.Round(Math.Clamp(pct, 0, 100) * MaxDuty / 100.0);

    /// <summary>Sets both fans to a fixed speed (0..100 %).</summary>
    public void SetFixed(int pct)
    {
        using var _ = UniwillEc.Exclusive();
        byte duty = PctToDuty(pct);
        if (Universal)
        {
            // in the custom table 0 does not mean "off": tuxedo_io writes 1 for a stopped fan
            if (duty == 0)
                duty = 1;
            if (EnsureCustomTable(duty))
                return;
            _ec.Write(TableCpuSpeed, duty);
            _ec.Write(TableGpuSpeed, duty);
            return;
        }

        byte mode = _ec.Read(RegFanMode);
        if ((mode & FullFanBit) == 0)
        {
            _ec.Write(RegFanMode, (byte)(mode | FullFanBit));
            // write both fans quickly before the EC ramps them up to full speed
            for (int i = 0; i < 10; ++i)
            {
                _ec.Write(RegFan1Duty, duty);
                _ec.Write(RegFan2Duty, duty);
                Thread.Sleep(10);
            }
        }
        else
        {
            _ec.Write(RegFan1Duty, duty);
            _ec.Write(RegFan2Duty, duty);
        }
    }

    /// <summary>Hands the fans back to the EC (restores the fan table found before the first manual write).</summary>
    public void SetAuto()
    {
        using var _ = UniwillEc.Exclusive();
        if (!Universal)
        {
            byte mode = _ec.Read(RegFanMode);
            if ((mode & FullFanBit) != 0)
                _ec.Write(RegFanMode, (byte)(mode & ~FullFanBit));
            return;
        }

        byte c0 = _ec.Read(RegCustomTable0);
        byte c1 = _ec.Read(RegCustomTable1);
        if ((c0 & CustomTable0Bit) == 0)
            return; // not in manual mode

        // first hand control back, then restore the original table
        _ec.Write(RegCustomTable0, (byte)(c0 & ~CustomTable0Bit));
        _ec.Write(RegCustomTable1, (byte)(c1 & ~CustomTable1Bit));

        var backup = LoadBackup();
        if (backup == null)
            return;
        _ec.WriteBlock(TableBase, backup.Value.Table);
        if (backup.Value.Table1Bit)
        {
            c1 = _ec.Read(RegCustomTable1);
            _ec.Write(RegCustomTable1, (byte)(c1 | CustomTable1Bit));
        }
    }

    /// <summary>Switches to the custom table with row 0 = duty; false if it was active already.</summary>
    private bool EnsureCustomTable(byte duty)
    {
        byte c0 = _ec.Read(RegCustomTable0);
        byte c1 = _ec.Read(RegCustomTable1);
        if ((c0 & CustomTable0Bit) != 0 && (c1 & CustomTable1Bit) != 0)
            return false;

        if ((c0 & CustomTable0Bit) == 0)
            SaveBackup((c1 & CustomTable1Bit) != 0); // EC is in its own mode: this is the state to restore later

        // row 0: every temperature at the wanted speed (no dip while switching), row 1..15 unused
        var table = new byte[TableSize];
        for (int i = 0; i < 16; ++i)
        {
            table[TableCpuEnd - TableBase + i] = 0xFF;
            table[TableCpuStart - TableBase + i] = (byte)(i == 0 ? 0x00 : 0xFF);
            table[TableCpuSpeed - TableBase + i] = i == 0 ? duty : (byte)0;
            table[TableGpuEnd - TableBase + i] = 0xFF;
            table[TableGpuStart - TableBase + i] = (byte)(i == 0 ? 0x00 : 0xFF);
            table[TableGpuSpeed - TableBase + i] = i == 0 ? duty : (byte)0;
        }
        _ec.WriteBlock(TableBase, table);
        _ec.Write(RegCustomTable0, (byte)(_ec.Read(RegCustomTable0) | CustomTable0Bit));
        _ec.Write(RegCustomTable1, (byte)(_ec.Read(RegCustomTable1) | CustomTable1Bit));
        return true;
    }

    private readonly record struct Backup(byte[] Table, bool Table1Bit);

    private void SaveBackup(bool table1Bit)
    {
        var table = _ec.ReadBlock(TableBase, TableSize);
        // TuxFan's own pattern (row 0 = all temperatures, row 1 unused): not an EC table, keep the old backup
        bool own = table[TableCpuEnd - TableBase] == 0xFF && table[TableCpuStart - TableBase + 1] == 0xFF &&
                   table[TableGpuEnd - TableBase] == 0xFF && table[TableGpuStart - TableBase + 1] == 0xFF;
        if (own)
            return;
        Directory.CreateDirectory(Path.GetDirectoryName(BackupPath)!);
        var sb = new StringBuilder();
        sb.AppendLine("# TuxFan: EC fan table 0x0F00..0x0F5F before manual control");
        sb.AppendLine($"table1bit={(table1Bit ? 1 : 0)}");
        sb.AppendLine("table=" + Convert.ToHexString(table));
        File.WriteAllText(BackupPath, sb.ToString());
    }

    private static Backup? LoadBackup()
    {
        try
        {
            if (!File.Exists(BackupPath))
                return null;
            byte[]? table = null;
            bool bit = false;
            foreach (var line in File.ReadAllLines(BackupPath))
            {
                if (line.StartsWith("table1bit="))
                    bit = line.EndsWith("1");
                else if (line.StartsWith("table="))
                    table = Convert.FromHexString(line["table=".Length..]);
            }
            return table is { Length: TableSize } ? new Backup(table, bit) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Hex dump of an EC range (diagnostics).</summary>
    public string Dump(ushort from, ushort to)
    {
        var sb = new StringBuilder();
        for (int line = from & ~0xF; line < to; line += 16)
        {
            sb.Append($"{line:X4}:");
            foreach (var b in _ec.ReadBlock((ushort)line, 16))
                sb.Append($" {b:X2}");
            sb.AppendLine();
        }
        return sb.ToString();
    }
}
