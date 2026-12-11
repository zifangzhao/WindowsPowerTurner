using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using AutoResearch.PowerTuner.Models;

namespace AutoResearch.PowerTuner.Services;

public sealed partial class WindowsPowerService
{
    internal const string WindowsBalancedTemplate = BalancedSchemeGuid;
    internal const string WindowsHighPerformanceTemplate = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c";
    internal const string WindowsPowerSaverTemplate = "a1841308-3541-4fab-bc81-f71556f20b4a";

    internal static (bool Ac, byte BatteryPercent, bool EnergySaver) ReadCalibrationPowerSource()
    {
        if (!GetSystemPowerStatus(out var status) || status.ACLineStatus > 1)
            throw new InvalidOperationException("The current AC/battery power source is unavailable.");
        return (status.ACLineStatus == 1, status.BatteryLifePercent, status.SystemStatusFlag != 0);
    }

    internal static (double? Watts, uint? RemainingMwh) ReadDischarge() =>
        TryReadSystemBatteryState(out var battery) && battery.BatteryPresent && !battery.AcOnLine &&
        battery.Discharging && !battery.Charging && battery.Rate < 0 && battery.Rate != int.MinValue
            ? (-battery.Rate / 1000.0, battery.RemainingCapacity) : (null, null);

    private static Guid ActiveSchemeGuid()
    {
        CheckPowerResult(PowerGetActiveScheme(IntPtr.Zero, out var pointer));
        try { return Marshal.PtrToStructure<Guid>(pointer); }
        finally { _ = LocalFree(pointer); }
    }

    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern uint PowerGetActiveScheme(IntPtr root, out IntPtr scheme);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr LocalFree(IntPtr pointer);

    internal sealed class CalibrationPlan : IDisposable
    {
        private static readonly Guid PerformanceCheckInterval = new("4d2b0152-7d5c-498b-88e2-34345392a2c5");
        private readonly string _journal;
        private readonly PlanState _state;
        private readonly bool _comparePeripheralPower;
        private readonly bool _copyActivePeripherals;
        private static readonly HashSet<Guid> KnownProcessorIndexes = ProcessorMinState.Concat(ProcessorMaxState)
            .Concat(ProcessorMaxFrequency).Concat(ProcessorEnergyPreference)
            .Concat([ProcessorBoostMode, SystemCoolingPolicy, CoreParkingMax, CoreParkingMaxClass1,
                ShortSchedulingPolicy, LongSchedulingPolicy, ParkingHeadroom, ParkingIncreasePolicy, ParkingDecreaseTime,
                HeterogeneousDecreaseTime, ParkingIncreaseTime, HeterogeneousIncreaseTime, PerformanceCheckInterval]).ToHashSet();

        public CalibrationPlan(string folder) : this(folder, comparePeripheralPower: false) { }

        public CalibrationPlan(string folder, bool comparePeripheralPower) : this(folder, comparePeripheralPower, false) { }

        public CalibrationPlan(string folder, bool comparePeripheralPower, bool captureProcessorSettings)
            : this(folder, comparePeripheralPower, captureProcessorSettings, null, false) { }

        internal static CalibrationPlan ForComparison(string folder, string template, bool nativeMode) =>
            new(folder, false, true, template, nativeMode);

        private CalibrationPlan(string folder, bool comparePeripheralPower, bool captureProcessorSettings,
            string? template, bool nativeMode)
        {
            _comparePeripheralPower = comparePeripheralPower;
            _copyActivePeripherals = template == null;
            Directory.CreateDirectory(folder);
            _journal = JournalPath(folder);
            Recover(folder);
            CheckPowerResult(PowerGetUserConfiguredACPowerMode(out var ac));
            CheckPowerResult(PowerGetUserConfiguredDCPowerMode(out var dc));
            var active = ActiveSchemeGuid();
            _state = new(active, Guid.NewGuid(), ac, dc, captureProcessorSettings ? SnapshotProcessorSettings(active) : null,
                RestoreModesOnOriginal: nativeMode, VerifyStable: template != null);
            WriteJournal(_journal, _state);
            try
            {
                RunCommand("powercfg", "/duplicatescheme", template ?? BalancedSchemeGuid, _state.Temporary.ToString("D"));
                RunCommand("powercfg", "/changename", _state.Temporary.ToString("D"), "Windows Power Turner Calibration (temporary)");
                if (_copyActivePeripherals)
                    foreach (var policy in PeripheralPolicies)
                        foreach (var acPower in new[] { true, false })
                            if (TryReadIndex(_state.Original, acPower, policy.Group, policy.Setting, out var current))
                                WriteIndex(_state.Temporary, acPower, policy.Group, policy.Setting, current, optional: false);
            }
            catch { Dispose(); throw; }
        }

        public void SetMode(PowerOverlay overlay, bool ac)
        {
            var desired = PowerModeFor(overlay);
            if (ReadMode(ac) != desired) SetMode(desired, ac);
        }

        public void VerifyActive()
        {
            if (ActiveSchemeGuid() != _state.Temporary)
                throw new InvalidOperationException("The active power plan was changed during calibration.");
        }

        internal void Activate() => CheckPowerResult(PowerSetActiveScheme(IntPtr.Zero, _state.Temporary));

        internal string? ModeMismatch(PowerOverlay? overlay, bool ac)
        {
            VerifyActive();
            return overlay is { } mode && ReadMode(ac) != PowerModeFor(mode) ? "Windows power mode" : null;
        }

        internal Func<string?> WatchCpuIndexes(bool ac)
        {
            VerifyActive();
            var indexes = SnapshotProcessorSettings(_state.Temporary).Where(index => index.Ac == ac).ToArray();
            if (indexes.Length == 0) throw new InvalidOperationException("Windows did not expose the stock plan CPU settings.");
            return () => indexes.FirstOrDefault(index => !Matches(_state.Temporary, index)) is { } changed
                ? $"Windows changed a plan CPU setting during measurement: {changed.Setting:D}" : null;
        }

        internal (PowerCalibrationService.ParkingSetup Setup, Func<string?> Verify) PrepareParkingTest(bool ac, bool earlier)
        {
            VerifyActive();
            var indexes = SnapshotProcessorSettings(_state.Temporary).Where(index => index.Ac == ac)
                .OrderBy(index => index.Setting).ToArray();
            var pos = Array.FindIndex(indexes, index => index.Setting == ParkingHeadroom);
            if (pos < 0 || indexes[pos].Value > 100)
                throw new CalibrationWorkload.BackgroundUnavailable("Windows did not expose a valid CPHEADROOM.");
            var original = (int)indexes[pos].Value;
            var tested = earlier ? PowerCalibrationService.EarlierHeadroom(original) : original;
            if (earlier)
            {
                if (tested == original)
                    throw new CalibrationWorkload.BackgroundUnavailable("CPHEADROOM is already at its minimum.");
                WriteIndex(_state.Temporary, ac, ProcessorSettings, ParkingHeadroom, (uint)tested, optional: false);
                indexes[pos] = indexes[pos] with { Value = (uint)tested };
                Activate();
            }
            // Compare the other tracked indexes between passes as well as during each sample.
            var others = string.Join(";", indexes.Where(i => i.Setting != ParkingHeadroom).Select(i => $"{i.Setting:D}={i.Value}"));
            return (new(original, tested, others), () => indexes.FirstOrDefault(i => !Matches(_state.Temporary, i)) is { } drift
                ? $"processor setting {drift.Setting:D} no longer matches the test setup" : null);
        }

        public void Apply(PowerCalibrationService.Candidate candidate, bool ac)
        {
            foreach (var (setting, value, optional) in CandidateSettings(candidate, ac))
                WriteIndex(_state.Temporary, ac, ProcessorSettings, setting, (uint)value, optional);

            foreach (var (policy, value) in PeripheralIndexes(candidate, ac))
                WriteIndex(_state.Temporary, ac, policy.Group, policy.Setting, value, optional: false);

            Activate();
        }

        public string? Mismatch(PowerCalibrationService.Candidate candidate, PowerOverlay overlay, bool ac)
        {
            if (ModeMismatch(overlay, ac) is { } mismatch) return mismatch;
            foreach (var (setting, value, optional) in CandidateSettings(candidate, ac))
            {
                if (TryReadIndex(_state.Temporary, ac, ProcessorSettings, setting, out var read))
                {
                    if (read != value) return $"processor setting {setting:D}: expected {value}, read {read}";
                }
                else if (!optional) return $"required processor setting {setting:D} is unavailable";
            }
            foreach (var (policy, value) in PeripheralIndexes(candidate, ac))
                if (!TryReadIndex(_state.Temporary, ac, policy.Group, policy.Setting, out var read) || read != value)
                    return $"peripheral setting {policy.Setting:D}";
            return null;
        }

        private IEnumerable<(PeripheralPolicy Policy, uint Value)> PeripheralIndexes(PowerCalibrationService.Candidate candidate, bool ac)
        {
            foreach (var policy in PeripheralPolicies)
            {
                // The dedicated idle test compares plan indexes only, not brightness or transmit power.
                if (_comparePeripheralPower)
                {
                    if (TryReadIndex(Guid.Parse(BalancedSchemeGuid), ac, policy.Group, policy.Setting, out var normal))
                        yield return (policy, candidate.PeripheralSaving ? policy.Target(ac) : normal);
                }
                else if (_copyActivePeripherals && TryReadIndex(_state.Original, ac, policy.Group, policy.Setting, out var current))
                    yield return (policy, current);
            }
        }

        public PowerCalibrationService.ParkingPolicy ReadParking(bool ac) => new(
            ReadIndex(PerformanceCheckInterval, ac), ReadIndex(ParkingIncreasePolicy, ac),
            ReadIndex(ParkingDecreaseTime, ac), ReadIndex(HeterogeneousDecreaseTime, ac), ReadIndex(ParkingHeadroom, ac));

        public static int ReadBatteryHeadroom() =>
            TryReadIndex(Guid.Parse(BalancedSchemeGuid), false, ProcessorSettings, ParkingHeadroom, out var value) && value <= 100
                ? (int)value : throw new InvalidOperationException("Windows does not expose a valid battery CPHEADROOM baseline.");

        private int? ReadIndex(Guid setting, bool ac) =>
            TryReadIndex(_state.Temporary, ac, ProcessorSettings, setting, out var value) ? (int)value : null;

        private static IEnumerable<(Guid Setting, int Value, bool Optional)> CandidateSettings(PowerCalibrationService.Candidate candidate, bool ac)
        {
            foreach (var (setting, value, optional) in TierSettings(candidate.Tier, ac))
            {
                // The parking experiment owns these indexes when present, including its control case.
                if (candidate.Parking != null &&
                    (setting == ParkingIncreasePolicy || setting == ParkingDecreaseTime || setting == HeterogeneousDecreaseTime))
                    continue;
                if (setting == ParkingHeadroom && candidate.ParkingHeadroomPercent.HasValue)
                    continue;
                if (setting == ProcessorMaxFrequency[1] && candidate.PerformanceClassMaxMhz is int mhz)
                    yield return (setting, mhz, false);
                else if (setting == ProcessorMaxState[1] && candidate.PerformanceClassMaxPercent is int percent)
                    yield return (setting, percent, false);
                else
                {
                    var requireSchedulingReadback = candidate.ParkingHeadroomPercent.HasValue &&
                        (setting == ShortSchedulingPolicy || setting == LongSchedulingPolicy);
                    yield return (setting, value, optional && !requireSchedulingReadback);
                }
            }
            if (candidate.ParkingHeadroomPercent is int headroom)
            {
                yield return (ParkingHeadroom, headroom, false);
                if (!TryReadIndex(Guid.Parse(BalancedSchemeGuid), ac, ProcessorSettings, ParkingHeadroom, out _))
                    throw new CalibrationWorkload.BackgroundUnavailable("Windows does not expose parking headroom.");
            }
            if (candidate.ParkingHeadroomPercent.HasValue || candidate.RequireStockParkingInterval)
            {
                if (TryReadIndex(Guid.Parse(BalancedSchemeGuid), ac, ProcessorSettings, PerformanceCheckInterval, out var interval))
                    yield return (PerformanceCheckInterval, (int)interval, false);
                else if (candidate.ParkingHeadroomPercent.HasValue)
                    throw new CalibrationWorkload.BackgroundUnavailable("Windows does not expose the parking check interval.");
            }
            if (candidate.Parking is not { } parking) yield break;
            var balanced = Guid.Parse(BalancedSchemeGuid);
            foreach (var (setting, requested) in new (Guid, int?)[]
            {
                (PerformanceCheckInterval, parking.CheckMs),
                (ParkingIncreasePolicy, parking.IncreasePolicy),
                (ParkingDecreaseTime, parking.DecreaseChecks),
                (HeterogeneousDecreaseTime, parking.HeterogeneousDecreaseChecks),
            })
            {
                if (TryReadIndex(balanced, ac, ProcessorSettings, setting, out var standard))
                    yield return (setting, requested ?? (int)standard, false);
                else if (requested.HasValue)
                    throw new CalibrationWorkload.BackgroundUnavailable($"Windows does not expose parking setting {setting:D}.");
            }
        }

        public void Dispose() => Restore(_journal, _state);

        public static bool Recover(string folder)
        {
            var path = JournalPath(folder);
            if (!File.Exists(path)) return false;
            var state = JsonSerializer.Deserialize<PlanState>(File.ReadAllText(path));
            if (state is null || state.Original == Guid.Empty || state.Temporary == Guid.Empty || state.Original == state.Temporary)
                throw new InvalidDataException($"Invalid calibration recovery file: {path}");
            if (state.ProcessorSettings is { } indexes)
            {
                if (indexes.Length > 2 * KnownProcessorIndexes.Count ||
                    indexes.Any(index => index == null || !KnownProcessorIndexes.Contains(index.Setting)))
                    throw new InvalidDataException($"Invalid CPU indexes in calibration recovery file: {path}");
            }
            Restore(path, state);
            return true;
        }

        private static void Restore(string path, PlanState state)
        {
            // Let the OEM handle mode transitions on the disposable scheme when possible.
            if (!state.RestoreModesOnOriginal && ActiveSchemeGuid() == state.Temporary)
            {
                try { RestoreModes(state); }
                finally { CheckPowerResult(PowerSetActiveScheme(IntPtr.Zero, state.Original)); }
            }
            if (ActiveSchemeGuid() != state.Original) CheckPowerResult(PowerSetActiveScheme(IntPtr.Zero, state.Original));
            RestoreModes(state);
            if (state.VerifyStable) VerifyRestoration(path, state);
            else if (state.ProcessorSettings is { Length: > 0 } snapshot)
            {
                // Mode changes can rewrite the managed processor indexes on Lenovo systems.
                Thread.Sleep(2500);
                var changed = snapshot.Where(index => !Matches(state.Original, index)).ToArray();
                foreach (var index in changed)
                    WriteIndex(state.Original, index.Ac, ProcessorSettings, index.Setting, index.Value, optional: false);
                if (changed.Length > 0)
                {
                    CheckPowerResult(PowerSetActiveScheme(IntPtr.Zero, state.Original));
                    Thread.Sleep(2000);
                    if (snapshot.Any(index => !Matches(state.Original, index)))
                        throw new InvalidOperationException($"The original CPU settings could not be restored. Recovery file: {path}");
                }
            }
            if (ActiveSchemeGuid() != state.Original || ReadMode(true) != state.Ac || ReadMode(false) != state.Dc)
                throw new InvalidOperationException($"The original power plan or modes were not restored. Recovery file: {path}");

            var result = PowerDeleteScheme(IntPtr.Zero, state.Temporary);
            if (result is not (2 or 3 or 1168)) CheckPowerResult(result);
            File.Delete(path);
        }

        private static void RestoreModes(PlanState state)
        {
            if (ReadMode(true) != state.Ac) SetMode(state.Ac, true);
            if (ReadMode(false) != state.Dc) SetMode(state.Dc, false);
        }

        private static void VerifyRestoration(string path, PlanState state)
        {
            // Allow delayed OEM rewrites to settle before discarding the comparison journal.
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var lastRepair = TimeSpan.Zero;
            while (timer.Elapsed < TimeSpan.FromSeconds(18))
            {
                if (ActiveSchemeGuid() != state.Original)
                    throw new InvalidOperationException($"The active plan changed during restoration. Recovery file: {path}");
                var modeChanged = ReadMode(true) != state.Ac || ReadMode(false) != state.Dc;
                if (modeChanged) RestoreModes(state);
                var changed = state.ProcessorSettings?.Where(index => !Matches(state.Original, index)).ToArray() ?? [];
                if (changed.Length > 0)
                {
                    foreach (var index in changed)
                        WriteIndex(state.Original, index.Ac, ProcessorSettings, index.Setting, index.Value, optional: false);
                    CheckPowerResult(PowerSetActiveScheme(IntPtr.Zero, state.Original));
                }
                if (modeChanged || changed.Length > 0) lastRepair = timer.Elapsed;
                if (timer.Elapsed.TotalSeconds >= 6 && timer.Elapsed - lastRepair >= TimeSpan.FromSeconds(3)) return;
                Thread.Sleep(500);
            }
            throw new InvalidOperationException($"The original power settings did not stabilize. Recovery file: {path}");
        }

        private static string JournalPath(string folder) => Path.Combine(folder, "calibration-restore.json");

        private static ProcessorIndex[] SnapshotProcessorSettings(Guid scheme) =>
            (from ac in new[] { true, false }
             from setting in KnownProcessorIndexes
             select TryReadIndex(scheme, ac, ProcessorSettings, setting, out var value)
                 ? new ProcessorIndex(ac, setting, value) : null).OfType<ProcessorIndex>().ToArray();

        private static bool Matches(Guid scheme, ProcessorIndex index) =>
            TryReadIndex(scheme, index.Ac, ProcessorSettings, index.Setting, out var value) && value == index.Value;

        private static void WriteJournal(string path, PlanState state)
        {
            var temp = path + ".tmp";
            using (var stream = File.Create(temp))
            {
                JsonSerializer.Serialize(stream, state);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, path);
        }

        private static Guid ReadMode(bool ac)
        {
            Guid mode;
            CheckPowerResult(ac ? PowerGetUserConfiguredACPowerMode(out mode) : PowerGetUserConfiguredDCPowerMode(out mode));
            return mode;
        }

        private static void SetMode(Guid mode, bool ac) =>
            CheckPowerResult(ac ? PowerSetUserConfiguredACPowerMode(ref mode) : PowerSetUserConfiguredDCPowerMode(ref mode));

        private sealed record ProcessorIndex(bool Ac, Guid Setting, uint Value);
        private sealed record PlanState(Guid Original, Guid Temporary, Guid Ac, Guid Dc, ProcessorIndex[]? ProcessorSettings = null,
            bool RestoreModesOnOriginal = false, bool VerifyStable = false);

        [DllImport("powrprof.dll", ExactSpelling = true)]
        private static extern uint PowerDeleteScheme(IntPtr root, in Guid scheme);
    }

    private static bool TryReadIndex(Guid scheme, bool ac, Guid group, Guid setting, out uint value)
    {
        var status = ac ? PowerReadACValueIndex(IntPtr.Zero, scheme, group, setting, out value)
            : PowerReadDCValueIndex(IntPtr.Zero, scheme, group, setting, out value);
        if (status is 2 or 3 or 50 or 87 or 1168) return false;
        CheckPowerResult(status);
        return true;
    }

    private static void WriteIndex(Guid scheme, bool ac, Guid group, Guid setting, uint value, bool optional)
    {
        var status = ac ? PowerWriteACValueIndex(IntPtr.Zero, scheme, group, setting, value)
            : PowerWriteDCValueIndex(IntPtr.Zero, scheme, group, setting, value);
        if (!optional || status is not (2 or 3 or 50 or 87 or 1168)) CheckPowerResult(status);
    }
}
