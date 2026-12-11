using System.ComponentModel;
using System.Runtime.Intrinsics.X86;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace AutoResearch.PowerTuner.Services;

internal sealed class PackageEnergyMeter : IDisposable
{
    private static readonly Guid EnergyMeterInterface = new("45bd8344-7ed6-49cf-a440-c276c933b053");
    private const uint EmiRead = (0x22u << 16) | (1u << 14);
    private readonly SafeFileHandle _handle;
    private readonly byte[] _measurements;
    private readonly int _packageOffset;

    private PackageEnergyMeter(string path)
    {
        _handle = CreateFileW(path, 0x80000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        try
        {
            if (_handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
            var version = new byte[2];
            Fill(0, version);
            if (BitConverter.ToUInt16(version) != 2) throw new InvalidOperationException("EMI v2 is required.");

            var size = new byte[4];
            Fill(1, size);
            var length = BitConverter.ToUInt32(size);
            if (length is < 68 or > 65536) throw new InvalidOperationException("Invalid EMI metadata size.");
            var metadata = new byte[length];
            Fill(2, metadata);
            var channels = BitConverter.ToUInt16(metadata, 66);
            for (int channel = 0, offset = 68; channel < channels && offset <= metadata.Length - 6; channel++)
            {
                var unit = BitConverter.ToInt32(metadata, offset);
                var nameBytes = BitConverter.ToUInt16(metadata, offset + 4);
                if (nameBytes < 2 || nameBytes % 2 != 0 || nameBytes > metadata.Length - offset - 6) break;
                if (unit == 0 && Encoding.Unicode.GetString(metadata, offset + 6, nameBytes).TrimEnd('\0') == "RAPL_Package0_PKG")
                {
                    _measurements = new byte[channels * 16];
                    _packageOffset = channel * 16;
                    return;
                }
                offset += 6 + nameBytes;
            }
            throw new InvalidOperationException("The Intel RAPL package channel was not found.");
        }
        catch
        {
            _handle.Dispose();
            throw;
        }
    }

    public static PackageEnergyMeter Open()
    {
        Exception? lastError = null;
        foreach (var path in WindowsPowerService.GetDeviceInterfacePaths(EnergyMeterInterface))
        {
            try { return new PackageEnergyMeter(path); }
            catch (Exception error) when (error is Win32Exception or InvalidOperationException) { lastError = error; }
        }
        throw new InvalidOperationException("Intel CPU-package energy is not available through Windows EMI.", lastError);
    }

    public Reading Read()
    {
        Fill(3, _measurements);
        return new(BitConverter.ToUInt64(_measurements, _packageOffset), BitConverter.ToUInt64(_measurements, _packageOffset + 8));
    }

    internal readonly record struct Reading(ulong Energy, ulong Time)
    {
        // EMI v2 reports picowatt-hours and timestamps in 100 ns units.
        public double? JoulesSince(Reading first) => Time > first.Time && Energy > first.Energy
            ? (Energy - first.Energy) * 3.6e-9 : null;

        public double? WattsSince(Reading first, double expectedSeconds = 0)
        {
            if (Time <= first.Time) return null;
            var seconds = (Time - first.Time) * 1e-7;
            if (expectedSeconds > 0 && Math.Abs(seconds - expectedSeconds) > Math.Max(0.75, expectedSeconds * 0.1)) return null;
            return JoulesSince(first) / seconds;
        }
    }

    private void Fill(uint request, byte[] output)
    {
        if (!DeviceIoControl(_handle, EmiRead | (request << 2), IntPtr.Zero, 0, output,
                (uint)output.Length, out var written, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        if (written != output.Length) throw new InvalidOperationException("Unexpected EMI response size.");
    }

    public void Dispose() => _handle.Dispose();

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr attributes,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle file, uint code, IntPtr input, uint inputLength,
        [Out] byte[] output, uint outputLength, out uint written, IntPtr overlapped);
}

internal sealed class CalibrationThermals : IDisposable
{
    private readonly IntPtr _query;
    private readonly IntPtr _temperature;
    private readonly IntPtr _passiveLimit;
    private readonly IntPtr _throttleReasons;
    private IntPtr _buffer;
    private uint _capacity;

    public CalibrationThermals()
    {
        Check(PdhOpenQueryW(IntPtr.Zero, IntPtr.Zero, out _query));
        try
        {
            _temperature = Add("Temperature");
            _passiveLimit = Add("% Passive Limit");
            _throttleReasons = Add("Throttle Reasons");
        }
        catch { Dispose(); throw; }
    }

    public (double Celsius, bool Throttled) Read()
    {
        Check(PdhCollectQueryData(_query));
        var temperatures = Read(_temperature);
        var limits = Read(_passiveLimit);
        var reasons = Read(_throttleReasons);
        if (temperatures.Count == 0 || temperatures.Any(item => item.Value is < 273 or > 400 ||
            !limits.ContainsKey(item.Key) || !reasons.ContainsKey(item.Key)))
            throw new InvalidOperationException("Windows thermal-zone telemetry is missing or invalid. No further load will run.");
        return (temperatures.Values.Max() - 273.15, limits.Values.Any(value => value < 100) || reasons.Values.Any(value => value != 0));
    }

    private IntPtr Add(string counter)
    {
        Check(PdhAddEnglishCounterW(_query, $@"\Thermal Zone Information(*)\{counter}", IntPtr.Zero, out var handle));
        return handle;
    }

    private Dictionary<string, double> Read(IntPtr counter)
    {
        const uint format = 0x200; // PDH_FMT_DOUBLE
        uint size = _capacity;
        var status = PdhGetFormattedCounterArrayW(counter, format, ref size, out var count, _buffer);
        if (status == 0x800007D2 && size is > 0 and <= 65536) // PDH_MORE_DATA
        {
            _buffer = Marshal.ReAllocHGlobal(_buffer, (IntPtr)size);
            _capacity = size;
            status = PdhGetFormattedCounterArrayW(counter, format, ref size, out count, _buffer);
        }
        Check(status);
        var values = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < count; i++)
        {
            var item = Marshal.PtrToStructure<CounterItem>(_buffer + i * Marshal.SizeOf<CounterItem>());
            var name = Marshal.PtrToStringUni(item.Name);
            if (name != null && item.Status <= 1 && double.IsFinite(item.Value)) values[name] = item.Value;
        }
        return values;
    }

    private static void Check(uint status)
    {
        if (status != 0) throw new InvalidOperationException($"Windows thermal-zone counters are unavailable (PDH 0x{status:X8}).");
    }

    public void Dispose()
    {
        Marshal.FreeHGlobal(_buffer);
        _ = PdhCloseQuery(_query);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CounterItem
    {
        public IntPtr Name;
        public uint Status;
        public double Value;
    }

    [DllImport("pdh.dll", ExactSpelling = true)]
    private static extern uint PdhOpenQueryW(IntPtr source, IntPtr userData, out IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint PdhAddEnglishCounterW(IntPtr query, string path, IntPtr userData, out IntPtr counter);
    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll", ExactSpelling = true)]
    private static extern uint PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref uint size, out uint count, IntPtr buffer);
    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr query);
}

internal sealed class CalibrationClock : IDisposable
{
    internal sealed record Window(double Megahertz, double BusyPercent);

    private IntPtr _query;
    private IntPtr _frequency;
    private IntPtr _busy;
    private bool _primed;

    public static CalibrationClock? TryOpen(int logicalCpu)
    {
        var clock = new CalibrationClock();
        if (PdhOpenQueryW(IntPtr.Zero, IntPtr.Zero, out clock._query) == 0 &&
            clock.Add(logicalCpu, "Actual Frequency", out clock._frequency) &&
            clock.Add(logicalCpu, "% Processor Time", out clock._busy))
            return clock;
        clock.Dispose();
        return null;
    }

    private bool Add(int logicalCpu, string name, out IntPtr counter) =>
        PdhAddEnglishCounterW(_query, $@"\Processor Information(0,{logicalCpu})\{name}", IntPtr.Zero, out counter) == 0;

    public void Begin() => _primed = PdhCollectQueryData(_query) == 0;

    public Window? End()
    {
        if (!_primed || PdhCollectQueryData(_query) != 0) return null;
        const uint uncappedDouble = 0x8200;
        if (PdhGetFormattedCounterValue(_frequency, uncappedDouble, IntPtr.Zero, out var frequency) != 0 ||
            PdhGetFormattedCounterValue(_busy, uncappedDouble, IntPtr.Zero, out var busy) != 0 ||
            frequency.Status > 1 || busy.Status > 1 ||
            !double.IsFinite(frequency.Value) || !double.IsFinite(busy.Value) ||
            frequency.Value <= 0 || busy.Value is < 0 or > 101)
            return null;
        return new(frequency.Value, Math.Min(100, busy.Value));
    }

    public void Dispose()
    {
        if (_query == IntPtr.Zero) return;
        _ = PdhCloseQuery(_query);
        _query = IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CounterValue { public uint Status; public double Value; }

    [DllImport("pdh.dll", ExactSpelling = true)]
    private static extern uint PdhOpenQueryW(IntPtr source, IntPtr userData, out IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint PdhAddEnglishCounterW(IntPtr query, string path, IntPtr userData, out IntPtr counter);
    [DllImport("pdh.dll", ExactSpelling = true)]
    private static extern uint PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll", ExactSpelling = true)]
    private static extern uint PdhGetFormattedCounterValue(IntPtr counter, uint format, IntPtr type, out CounterValue value);
    [DllImport("pdh.dll", ExactSpelling = true)]
    private static extern uint PdhCloseQuery(IntPtr query);
}

internal static class CalibrationCores
{
    internal readonly record struct Cpu(int Index, int Cache, int Efficiency, int Scheduling, bool Parked, uint CpuSetId);
    internal readonly record struct CpuTime(long Idle, long Kernel, long User);

    public static Cpu[] Read()
    {
        _ = GetSystemCpuSetInformation(null, 0, out var length, IntPtr.Zero, 0);
        if (length is 0 or > 65536) return [];
        var buffer = new byte[length];
        if (!GetSystemCpuSetInformation(buffer, length, out length, IntPtr.Zero, 0)) return [];
        var result = new List<Cpu>();
        for (var i = 0; i + 8 <= length;)
        {
            var size = BitConverter.ToInt32(buffer, i);
            if (size < 8 || size > length - i) return [];
            if (size >= 24 && BitConverter.ToInt32(buffer, i + 4) == 0)
            {
                if (BitConverter.ToUInt16(buffer, i + 12) != 0) return [];
                result.Add(new(buffer[i + 14], buffer[i + 16], buffer[i + 18], buffer[i + 20],
                    (buffer[i + 19] & 1) != 0, BitConverter.ToUInt32(buffer, i + 8)));
            }
            i += size;
        }
        return result.OrderBy(cpu => cpu.Index).ToArray();
    }

    public static int[] FindLowPowerPair(Cpu[] cpus)
    {
        // Identify this Meteor Lake topology by its 2P + 8E + separate 2E cache group, not the power-policy class alone.
        if (!X86Base.IsSupported) return [];
        var vendor = X86Base.CpuId(0, 0);
        var signature = X86Base.CpuId(1, 0).Eax;
        var model = ((signature >> 12) & 0xf0) | ((signature >> 4) & 0xf);
        if (vendor.Ebx != 0x756e6547 || vendor.Edx != 0x49656e69 || vendor.Ecx != 0x6c65746e ||
            ((signature >> 8) & 0xf) != 6 || model is not (0xaa or 0xac)) return [];
        var p = cpus.Where(cpu => cpu.Efficiency == 1).ToArray();
        var e = cpus.Where(cpu => cpu.Efficiency == 0).ToArray();
        if (cpus.Length != 12 || p.Length != 2 || e.Length != 10 || p[0].Cache != p[1].Cache) return [];
        var onMainTile = e.Where(cpu => cpu.Cache == p[0].Cache).ToArray();
        var pair = e.Where(cpu => cpu.Cache != p[0].Cache).ToArray();
        if (onMainTile.Length != 8 || pair.Length != 2 || pair[0].Cache != pair[1].Cache ||
            pair.Max(cpu => cpu.Scheduling) >= onMainTile.Min(cpu => cpu.Scheduling)) return [];
        return pair.Select(cpu => cpu.Index).ToArray();
    }

    public static CpuTime[] ReadTimes(int count)
    {
        const int entrySize = 48;
        if (count is <= 0 or > 64) return [];
        var buffer = new byte[count * entrySize];
        if (NtQuerySystemInformation(8, buffer, buffer.Length, out var returned) != 0 || returned != buffer.Length) return [];
        var result = new CpuTime[count];
        for (var i = 0; i < result.Length; i++)
            result[i] = new(BitConverter.ToInt64(buffer, i * entrySize), BitConverter.ToInt64(buffer, i * entrySize + 8),
                BitConverter.ToInt64(buffer, i * entrySize + 16));
        return result;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemCpuSetInformation([Out] byte[]? buffer, uint size, out uint length,
        IntPtr process, uint flags);

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int informationClass, [Out] byte[] buffer, int size, out int returned);
}
