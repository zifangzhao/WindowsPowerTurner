using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using AutoResearch.PowerTuner.Models;

namespace AutoResearch.PowerTuner.Services;

internal enum CalibrationMode { Full, BatteryIdle, PackagePower, LowPowerBackground, CoreEfficiency, FullClockSweep, ParkingHeadroom, CorePlacement, EppSweep, GuidedPreset }
internal enum BackgroundScheduling { Default, EcoQos, LowPowerCpuSets, LowPowerPinned }

internal static partial class PowerCalibrationService
{
    private const double StartZoneCelsius = 80;
    private const double StopZoneCelsius = 86;
    private const double TargetPackageWatts = 2;
    private const double TargetLowPowerSamplesPercent = 90;
    private static readonly Guid AcDcPowerSource = new("5d3e9a59-e9d5-4b00-a6bd-ff34ff516548");
    private static readonly Guid EnergySaverStatus = new("550e8400-e29b-41d4-a716-446655440000");
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    internal sealed record Candidate(string Id, PowerTier Tier, bool PeripheralSaving = false,
        int? PerformanceClassMaxMhz = null, int? PerformanceClassMaxPercent = null,
        BackgroundScheduling? Background = null, bool BatchBackground = false)
    {
        public ParkingPolicy? Parking { get; init; }
        public int? ParkingHeadroomPercent { get; init; }
        public bool RequireStockParkingInterval { get; init; }
        public bool MeasureCoreCurve { get; init; }
        public string? SweepCore { get; init; }
    }
    internal sealed record CoreGroup(string Group, int Count, double? BusyPercent, double? ParkedPercent);
    internal sealed record IdleResult(double PackageWatts, double? BatteryWatts, double? CapacityDeltaWatts,
        double? CpuBusyPercent, CoreGroup[] Cores, double PeakZoneCelsius, double? AssistantCpuPercent, bool AssistantCpuPartial);
    internal sealed record InteractiveResult(double MedianMs, double P95Ms, double PackageMillijoulesPerTask,
        double WorkP95Ms, double? BatteryWatts, double? LowPowerCorePercent, double PeakZoneCelsius)
    {
        public double? MeterSeconds { get; init; }
        public double? StartZoneCelsius { get; init; }
    }
    internal sealed record BackgroundResult(IdleResult Window, BackgroundJobs? Jobs);
    internal sealed record BackgroundJobs(int Scheduled, int Completed, int OnTime, double DispatchDeadlineMs, double? P95Ms,
        int LowPowerSamples, int CpuSamples)
    {
        public double? LowPowerPercent => CpuSamples > 0 ? 100.0 * LowPowerSamples / CpuSamples : null;
    }
    internal sealed record LoadResult(double FirstGiBPerSecond, double TailGiBPerSecond, double GiBPerJoule, double TailGiBPerJoule,
        double FirstPackageWatts, double TailPackageWatts, double PeakPackageWatts, double? BatteryWatts,
        double StartZoneCelsius, double PeakZoneCelsius, int SecondsCompleted, string? StopReason, CoreGroup[] Cores,
        double[] GiBPerSecond, double?[] PackageWatts)
    {
        public CalibrationClock.Window? ObservedClock { get; init; }
    }

    internal sealed class Trial(Candidate candidate, PowerOverlay overlay, int round)
    {
        public Candidate Candidate { get; } = candidate;
        public PowerOverlay Overlay { get; } = overlay;
        public int Round { get; } = round;
        public bool? QuietFan { get; init; }
        public string? Stage { get; init; }
        public string? Warning { get; set; }
        public string? CurveWarning { get; set; }
        public IdleResult? Idle { get; set; }
        public BackgroundResult? Background { get; set; }
        public InteractiveResult? Interactive { get; set; }
        public LoadResult? Single { get; set; }
        public LoadResult? Sustained { get; set; }
        public List<CorePoint>? Curve { get; set; }
        public ParkingBurst[]? Bursts { get; set; }
        public ParkingPolicy? AppliedParking { get; set; }
    }

    private sealed record Report(DateTimeOffset Started, string Mode, bool Ac, bool? QuietFan, byte BatteryPercent, int WindowSeconds,
        string Processor, CalibrationCores.Cpu[] Topology, int[] LowPowerLogicalCpus, List<Trial> Trials)
    {
        public bool Completed { get; set; }
        public string[] Summary { get; set; } = [];
    }

    internal static bool AllowsAc(CalibrationMode mode) =>
        mode is CalibrationMode.Full or CalibrationMode.CoreEfficiency or CalibrationMode.FullClockSweep or CalibrationMode.EppSweep or CalibrationMode.GuidedPreset;

    public static string Run(string stateFolder, string outputFolder, bool quietFan, int rounds,
        int idleSeconds, int loadSeconds, CalibrationMode mode, Action<string> progress, CancellationToken token,
        string? candidateFilter = null, string eppTierKey = "mid")
    {
        if (mode == CalibrationMode.GuidedPreset)
            return RunGuided(stateFolder, outputFolder, rounds, idleSeconds, loadSeconds, progress, token, candidateFilter: candidateFilter);
        var path = ReportPath(outputFolder);
        RunPhase(stateFolder, quietFan, rounds, idleSeconds, loadSeconds, mode, progress, token,
            report => Save(path, report), candidateFilter, eppTierKey);
        progress($"Report: {path}");
        return path;
    }

    private static void RunPhase(string stateFolder, bool quietFan, int rounds, int idleSeconds, int loadSeconds,
        CalibrationMode mode, Action<string> progress, CancellationToken token, Action<Report> saveReport,
        string? candidateFilter = null, string eppTierKey = "mid", bool? expectedAc = null, bool benchmarkSweep = false)
    {
        token.ThrowIfCancellationRequested();
        if (rounds is < 1 or > 3 || idleSeconds is < 20 or > 180 || loadSeconds is < 30 or > 90)
            throw new ArgumentOutOfRangeException(nameof(rounds), "Calibration duration or repeat count is out of range.");
        using var lease = CalibrationLease.Acquire();
        var source = WindowsPowerService.ReadCalibrationPowerSource();
        if (expectedAc is bool expected && expected != source.Ac)
            throw new InvalidOperationException(expected ? "AC is no longer attached." : "Still on AC. Unplug before starting the battery phase.");
        if (!source.Ac && (source.BatteryPercent < 25 || source.BatteryPercent > 100 || source.EnergySaver))
            throw new InvalidOperationException("For a comparable battery test, start above 25% with Windows Energy Saver off.");

        if (source.Ac && !AllowsAc(mode))
            throw new InvalidOperationException("This comparison requires discharging battery power. Unplug AC and retry.");
        var eppSweep = mode == CalibrationMode.EppSweep;
        var guided = mode == CalibrationMode.GuidedPreset;
        if ((eppSweep || guided || benchmarkSweep) && source.EnergySaver)
            throw new InvalidOperationException("Turn Windows Energy Saver off before calibration.");
        var parkingComparison = mode is CalibrationMode.ParkingHeadroom or CalibrationMode.CorePlacement;
        using var sourceWatch = new PowerSettingWatch(AcDcPowerSource, source.Ac ? 0 : 1);
        using var saverWatch = (parkingComparison || eppSweep || guided || benchmarkSweep) && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100)
            ? new PowerSettingWatch(EnergySaverStatus, 0) : null;
        using var effectiveMode = benchmarkSweep ? new EffectiveModeWatch() : null;
        // The legacy battery-saver flag does not report every Windows 11 Energy Saver level.
        if (saverWatch != null) saverWatch.InitialValue.WaitAsync(TimeSpan.FromSeconds(2), token).GetAwaiter().GetResult();
        effectiveMode?.RequireAvailable(token);
        CheckSource();
        using var meter = PackageEnergyMeter.Open();
        using var thermals = new CalibrationThermals();
        var initial = thermals.Read();
        var cpus = CalibrationCores.Read();
        var lowPowerPair = CalibrationCores.FindLowPowerPair(cpus);
        if (mode == CalibrationMode.LowPowerBackground && lowPowerPair.Length != 2)
            throw new InvalidOperationException("Could not reliably identify the LP E-core pair on this processor. No settings were changed.");
        if (mode == CalibrationMode.CorePlacement && lowPowerPair.Length != 2)
            throw new InvalidOperationException("The E-core scheduling comparison requires recognized Meteor Lake topology with Hyper-Threading off.");
        if (parkingComparison) _ = WindowsPowerService.CalibrationPlan.ReadBatteryHeadroom();
        if (guided && (cpus.Length == 0 || cpus.Any(cpu => cpu.Index is < 0 or >= 64)))
            throw new InvalidOperationException("Guided calibration needs a readable topology in one processor group.");
        var coreCurve = mode is CalibrationMode.CoreEfficiency or CalibrationMode.FullClockSweep or CalibrationMode.EppSweep;
        var curveCores = coreCurve ? CurveCores(cpus, lowPowerPair) : [];
        var presetCandidates = mode switch
        {
            CalibrationMode.LowPowerBackground => BackgroundCandidates(),
            CalibrationMode.PackagePower => PackagePowerCandidates(lowPowerPair.Length == 2),
            CalibrationMode.CoreEfficiency => CoreEfficiencyCandidates(source.Ac),
            CalibrationMode.FullClockSweep => ClockSweepCandidates(curveCores),
            CalibrationMode.EppSweep => EppSweepCandidates(eppTierKey, quietFan, curveCores),
            CalibrationMode.ParkingHeadroom => HeadroomCandidates(),
            CalibrationMode.CorePlacement => CorePlacementCandidates(),
            CalibrationMode.GuidedPreset => [],
            CalibrationMode.BatteryIdle => BatteryIdleCandidates(),
            _ => Candidates(source.Ac, quietFan),
        };
        var candidates = presetCandidates.Where(candidate => string.IsNullOrEmpty(candidateFilter) ||
            candidate.Id.Contains(candidateFilter, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (!guided && candidates.Length == 0) throw new ArgumentException("No candidates matched the requested filter.");
        var report = new Report(DateTimeOffset.Now, mode.ToString(), source.Ac, guided ? null : quietFan, source.BatteryPercent, idleSeconds,
            Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? "Unknown", cpus, lowPowerPair, []);
        progress($"{(source.Ac ? "AC" : "Battery")} | thermal zone {initial.Celsius:F0} C | " +
            $"{cpus.Length} logical CPUs | LP E-core pair: {(lowPowerPair.Length == 0 ? "not identified" : string.Join(", ", lowPowerPair))}");

        var executionState = SetThreadExecutionState(0x80000003); // Keep the system and display awake during a trial.
        if (executionState == 0) throw new InvalidOperationException("Could not keep the system awake for calibration.");
        try
        {
            using var plan = benchmarkSweep
                ? WindowsPowerService.CalibrationPlan.ForComparison(stateFolder, WindowsPowerService.WindowsBalancedTemplate, nativeMode: false)
                : new WindowsPowerService.CalibrationPlan(stateFolder, comparePeripheralPower: mode == CalibrationMode.BatteryIdle);
            var benchmark = new CalibrationWorkload(meter, thermals, cpus, lowPowerPair, StopZoneCelsius, () =>
            {
                CheckSource();
                if (benchmarkSweep) plan.VerifyActive();
            }, token);
            if (guided)
                report.Summary = RunGuidedTrials(plan, benchmark, report, rounds, idleSeconds, loadSeconds, initial.Celsius,
                    progress, CheckSource, () => saveReport(report), candidateFilter);
            else for (var round = 1; round <= rounds; round++)
            {
                foreach (var candidate in round % 2 == 1 ? candidates : candidates.Reverse())
                {
                    CheckSource();
                    var tier = candidate.Tier;
                    var overlay = quietFan ? PowerOverlay.Efficiency : tier.Overlay;
                    var trial = new Trial(candidate, overlay, round);
                    report.Trials.Add(trial);
                    progress($"Round {round}/{rounds}: {candidate.Id}");
                    try
                    {
                        plan.Apply(candidate, source.Ac);
                        plan.SetMode(overlay, source.Ac);
                        var settleMilliseconds = parkingComparison || mode is CalibrationMode.PackagePower or CalibrationMode.LowPowerBackground ? 7000 : 2200;
                        benchmark.Wait(settleMilliseconds);
                        string? Mismatch() => plan.Mismatch(candidate, overlay, source.Ac) ?? effectiveMode?.Mismatch(overlay, requireEvidence: true);
                        if (Mismatch() is not null)
                        {
                            plan.SetMode(overlay, source.Ac);
                            plan.Apply(candidate, source.Ac);
                            benchmark.Wait(settleMilliseconds);
                        }
                        var mismatch = Mismatch();
                        if (mismatch != null) { trial.Warning = $"OEM/Windows did not retain {mismatch}. Not tested."; continue; }

                        if (coreCurve)
                        {
                            trial.AppliedParking = plan.ReadParking(source.Ac);
                            if (!candidate.MeasureCoreCurve)
                            {
                                benchmark.CoolDown(StartZoneCelsius);
                                trial.Idle = benchmark.MeasureIdle(10, trackAssistantCpu: true);
                                trial.Bursts = benchmark.MeasureParkingBursts();
                            }
                            else
                            {
                                trial.Curve = [];
                                var eligible = curveCores.Where(core => candidate.SweepCore == null || core.Label == candidate.SweepCore);
                                foreach (var (label, cpu) in round % 2 == 1 ? eligible : eligible.Reverse())
                                {
                                    benchmark.CoolDown(benchmarkSweep ? Math.Clamp(initial.Celsius + 3, 48, 65) : StartZoneCelsius);
                                    if (benchmarkSweep && Mismatch() is { } afterCooling)
                                    {
                                        trial.Warning = $"Policy changed while cooling: {afterCooling}. Not tested.";
                                        break;
                                    }
                                    var modeRevision = effectiveMode?.Revision;
                                    var point = benchmark.MeasureCorePoint(label, cpu, requireClock: mode != CalibrationMode.CoreEfficiency);
                                    trial.Curve.Add(point);
                                    if (point.Load.StopReason is string stopped) throw new CalibrationWorkload.ThermalStop(stopped);
                                    if (benchmarkSweep)
                                        trial.Warning = modeRevision != effectiveMode?.Revision ? "Effective Windows power mode changed during the sample."
                                            : CurvePointProblem(point, candidate.Tier.MaxFrequencyMhz);
                                    if (mode == CalibrationMode.CoreEfficiency) benchmark.Wait(2000);
                                }
                            }
                        }
                        else if (mode == CalibrationMode.LowPowerBackground)
                        {
                            benchmark.CoolDown(StartZoneCelsius);
                            trial.Background = benchmark.MeasureBackground(idleSeconds, candidate.Background, candidate.BatchBackground);
                        }
                        else
                        {
                            trial.Idle = benchmark.MeasureIdle(idleSeconds, parkingComparison || mode == CalibrationMode.PackagePower);
                            mismatch = Mismatch();
                            if (mismatch != null) { trial.Warning = $"Policy changed during idle: {mismatch}."; continue; }
                            progress($"{candidate.Id}: idle {trial.Idle.PackageWatts:F2} W package / {Watts(trial.Idle.BatteryWatts)} battery; " +
                                $"CPU busy {trial.Idle.CpuBusyPercent:F1}%");
                        }

                        if (parkingComparison || mode is CalibrationMode.PackagePower or CalibrationMode.Full)
                        {
                            benchmark.CoolDown(StartZoneCelsius);
                            trial.Interactive = benchmark.MeasureInteractive();
                        }
                        if (parkingComparison)
                        {
                            trial.AppliedParking = plan.ReadParking(source.Ac);
                            trial.Bursts = benchmark.MeasureParkingBursts();
                        }
                        if (mode == CalibrationMode.Full)
                        {
                            benchmark.CoolDown(StartZoneCelsius);
                            trial.Single = benchmark.MeasureLoad(1, 4);
                            if (trial.Single.StopReason != null)
                            {
                                mismatch = Mismatch();
                                trial.Warning = mismatch == null ? trial.Single.StopReason : $"Policy readback mismatch: {mismatch}. Exclude from comparisons.";
                                continue;
                            }
                            benchmark.Wait(10000);
                            benchmark.CoolDown(StartZoneCelsius);
                            trial.Sustained = benchmark.MeasureLoad(Environment.ProcessorCount, loadSeconds);
                            trial.Warning = trial.Sustained.StopReason;
                            progress(trial.Warning == null
                                ? $"{candidate.Id}: p95 {trial.Interactive!.P95Ms:F1} ms, first {trial.Sustained.FirstGiBPerSecond:F2} / " +
                                  $"tail {trial.Sustained.TailGiBPerSecond:F2} GiB/s at {trial.Sustained.TailPackageWatts:F2} W package"
                                : $"{candidate.Id}: recorded {trial.Sustained.SecondsCompleted}s before the thermal stop; not a sustained score.");
                        }
                        CheckSource();
                        mismatch = Mismatch();
                        if (mismatch != null) trial.Warning = $"Policy readback mismatch: {mismatch}. Exclude from comparisons.";
                    }
                    catch (CalibrationWorkload.ThermalStop error)
                    {
                        CheckSource();
                        var mismatch = plan.Mismatch(candidate, overlay, source.Ac);
                        trial.Warning = mismatch == null ? error.Message : $"Policy readback mismatch: {mismatch}. Exclude from comparisons.";
                    }
                    catch (CalibrationWorkload.BackgroundUnavailable error) { trial.Warning = $"Not tested: {error.Message}"; }
                    catch (CalibrationWorkload.InvalidEnergySample error) when (benchmarkSweep) { trial.Warning = error.Message; }
                    catch (Exception error) { trial.Warning = $"Interrupted: {error.Message}"; throw; }
                    finally
                    {
                        saveReport(report);
                        if (trial.Warning != null) progress($"{candidate.Id}: {trial.Warning}");
                    }
                }
            }
        }
        finally
        {
            _ = SetThreadExecutionState(executionState);
        }
        report.Completed = true;
        report.Summary = mode switch
        {
            CalibrationMode.LowPowerBackground => SummarizeBackground(report.Trials, rounds),
            CalibrationMode.CoreEfficiency or CalibrationMode.FullClockSweep or CalibrationMode.EppSweep =>
                SummarizeCoreEfficiency(report.Trials, rounds, eppSweep),
            CalibrationMode.ParkingHeadroom or CalibrationMode.CorePlacement => SummarizeParkingComparison(report.Trials, rounds,
                lowPowerPair.Length == 2 ? cpus.Where(cpu => cpu.Efficiency == 1).Select(cpu => cpu.Index).ToArray() : []),
            CalibrationMode.GuidedPreset => report.Summary,
            _ => Summarize(report.Trials, rounds, mode, source.Ac)
        };
        saveReport(report);
        foreach (var line in report.Summary) progress(line);
        progress("Original plan and power modes restored.");

        void CheckSource()
        {
            token.ThrowIfCancellationRequested();
            var current = WindowsPowerService.ReadCalibrationPowerSource();
            if (current.Ac != source.Ac || sourceWatch.Changed)
                throw new InvalidOperationException($"Power source changed from {(source.Ac ? "AC" : "battery")} during calibration, even if it has already returned.");
            if (saverWatch?.Changed == true)
                throw new InvalidOperationException("Keep Windows Energy Saver off throughout this comparison.");
            if (current.EnergySaver != source.EnergySaver)
                throw new InvalidOperationException("Windows Energy Saver changed during calibration. Keep it fixed and retry.");
            if (!current.Ac && (current.BatteryPercent < 25 || current.BatteryPercent > 100))
                throw new InvalidOperationException("Battery charge is below the calibration reserve.");
        }
    }

    internal static Candidate[] Candidates(bool ac, bool quietFan)
    {
        var tiers = PowerProfileCatalog.DefaultTiers;
        var high = PowerProfileCatalog.ForMode(tiers["high"], quietFan);
        var balanced = PowerProfileCatalog.ForMode(tiers["mid"], quietFan);
        return ac
            ? [new("High / current", high),
               new("Balanced / thermal headroom", balanced with { MaxFrequencyMhz = 2200, PerformanceCoreMaxFrequencyMhz = 3300, Epp = 75, MaxCoresPercent = 75 }),
               new("High / thermal headroom", high with { MaxFrequencyMhz = 2400, PerformanceCoreMaxFrequencyMhz = 3900, Epp = 45, ShortSchedPolicy = 2 }),
               new("Balanced / current", balanced)]
            : [new("Power Saving / current", tiers["low"]),
               new("Balanced / battery reference", balanced),
               new("Power Saving / automatic scheduler", tiers["low"] with { ShortSchedPolicy = 5, LongSchedPolicy = 5 })];
    }

    private static Candidate[] BatteryIdleCandidates()
    {
        var low = PowerProfileCatalog.DefaultTiers["low"];
        return [new("Power Saving / default peripheral policies", low),
            new("Power Saving / peripheral savings", low, PeripheralSaving: true)];
    }

    internal static Candidate[] PackagePowerCandidates(bool splitPerformanceClass)
    {
        var low = PowerProfileCatalog.DefaultTiers["low"];
        var current = new Candidate("Power Saving / current", low);
        var previous = new Candidate("Power Saving / previous (boost off)", PowerProfileCatalog.PreviousPowerSaving);
        return splitPerformanceClass
            ? [current, previous, new("Power Saving / lower P-core ceiling", low, PerformanceClassMaxMhz: 1700, PerformanceClassMaxPercent: 75)]
            : [current, previous];
    }

    private static Candidate[] BackgroundCandidates()
    {
        var low = PowerProfileCatalog.DefaultTiers["low"];
        return [new("Power Saving / no test workload", low),
            new("Power Saving / Windows default scheduling", low, Background: BackgroundScheduling.Default),
            new("Power Saving / EcoQoS", low, Background: BackgroundScheduling.EcoQos),
            new("Power Saving / EcoQoS + LP E-core CPU Sets", low, Background: BackgroundScheduling.LowPowerCpuSets),
            new("Power Saving / EcoQoS + pinned LP E-cores (diagnostic)", low, Background: BackgroundScheduling.LowPowerPinned),
            new("Power Saving / pinned LP E-cores + 5 s batches (diagnostic)", low,
                Background: BackgroundScheduling.LowPowerPinned, BatchBackground: true)];
    }

    private static string[] SummarizeBackground(List<Trial> trials, int rounds)
    {
        var summaries = new List<string>();
        foreach (var group in trials.GroupBy(trial => trial.Candidate))
        {
            var valid = group.Where(trial => trial.Warning == null).Select(trial => trial.Background).OfType<BackgroundResult>().ToArray();
            var scheduling = group.Key.Background;
            var line = $"{group.Key.Id}: {valid.Length}/{rounds} valid windows";
            if (valid.Length > 0)
            {
                line += $"; package {Range(valid.Select(result => result.Window.PackageWatts))} W";
                var battery = valid.Select(result => result.Window.BatteryWatts).OfType<double>().ToArray();
                if (battery.Length > 0) line += $"; battery gauge {Range(battery)} W";
                var assistant = valid.Select(result => result.Window.AssistantCpuPercent).OfType<double>().ToArray();
                if (assistant.Length > 0) line += $"; observed Codex/ChatGPT CPU {Range(assistant)}%";
                if (valid.Any(result => result.Window.AssistantCpuPartial)) line += " (partial coverage)";
            }

            if (scheduling != null && valid.Length > 0)
            {
                var jobs = valid.Select(result => result.Jobs!).ToArray();
                var placement = jobs.Select(result => result.LowPowerPercent).OfType<double>().ToArray();
                line += placement.Length > 0 ? $"; worker LP E-core samples {Range(placement)}%" : "; no worker CPU samples";
                line += $"; {jobs.Sum(job => job.OnTime)}/{jobs.Sum(job => job.Scheduled)} jobs on time" +
                    (group.Key.BatchBackground ? " (includes up to 4 s of batching delay)" : "");
                var latency = jobs.Select(job => job.P95Ms).OfType<double>().ToArray();
                if (latency.Length > 0) line += $"; completion p95 {Range(latency)} ms";
            }

            if (valid.Length < Math.Max(2, rounds)) line += "; not enough valid repeats to confirm the target";
            else if (scheduling == null)
                line += valid.All(result => result.Window.PackageWatts < TargetPackageWatts) ? "; baseline below 2 W" : "; baseline not consistently below 2 W";
            else
                line += valid.All(MeetsBackgroundTarget) ? "; below-2 W LP E-core target met for this workload" : "; below-2 W LP E-core target not met in every repeat";
            summaries.Add(line + ".");
        }
        summaries.Add("Workload: 2 MiB of SHA-256 per second. Target: every full window below 2 W package and at least 90% of work-block samples on LP E-cores. Every job must finish within 250 ms of its scheduled dispatch; batching sends five jobs together and adds up to 4 s of queue delay.");
        summaries.Add("Placement is sampled after each work block, not hardware C-state residency. The battery gauge and Codex CPU are context; neither is subtracted from package power.");
        summaries.Add("Only the test worker received scheduling changes. The pinned diagnostic cannot show where Windows would place other apps. Telemetry and saved presets were not changed.");
        return summaries.ToArray();
    }

    private static bool MeetsBackgroundTarget(BackgroundResult result) =>
        result.Window.PackageWatts < TargetPackageWatts && result.Jobs is { } jobs &&
        jobs.OnTime == jobs.Scheduled && jobs.LowPowerPercent >= TargetLowPowerSamplesPercent;

    public static bool Recover(string folder)
    {
        using var lease = CalibrationLease.Acquire();
        return WindowsPowerService.CalibrationPlan.Recover(folder);
    }

    private static string Watts(double? value) => value is double watts ? $"{watts:F2} W" : "unavailable";

    private static string[] Summarize(List<Trial> trials, int rounds, CalibrationMode mode, bool ac)
    {
        var summaries = new List<string>();
        foreach (var group in trials.GroupBy(trial => trial.Candidate.Id))
        {
            var valid = group.Where(trial => trial.Warning == null || trial.Warning.StartsWith("Stopped load", StringComparison.Ordinal) ||
                trial.Warning.StartsWith("Skipped load", StringComparison.Ordinal)).ToArray();
            var idle = valid.Select(trial => trial.Idle).OfType<IdleResult>().ToArray();
            var battery = idle.Where(sample => sample.BatteryWatts.HasValue).Select(sample => sample.BatteryWatts!.Value).ToArray();
            var sustained = valid.Select(trial => trial.Sustained).OfType<LoadResult>().Where(result => result.StopReason == null).ToArray();
            var interactive = valid.Select(trial => trial.Interactive).OfType<InteractiveResult>().ToArray();
            var text = $"{group.Key}: {idle.Length}/{rounds} idle runs";
            if (idle.Length > 0)
            {
                text += $", package {Range(idle.Select(result => result.PackageWatts))} W";
                if (battery.Length > 0) text += $", battery {Range(battery)} W";
                if (idle.Any(sample => sample.CpuBusyPercent == null || sample.CpuBusyPercent > 2))
                    text += " (background activity; not true idle)";
                var lowPower = idle.SelectMany(sample => sample.Cores).Where(core => core.Group.StartsWith("LP E", StringComparison.Ordinal))
                    .Select(core => core.ParkedPercent).OfType<double>().ToArray();
                if (lowPower.Length > 0) text += $"; LP E-core pair parked in {Range(lowPower)}% of samples";
                if (mode == CalibrationMode.PackagePower)
                {
                    var assistant = idle.Select(sample => sample.AssistantCpuPercent).OfType<double>().ToArray();
                    text += assistant.Length > 0 ? $"; observed Codex/ChatGPT CPU {Range(assistant)}%" : "; Codex/ChatGPT CPU unavailable";
                    if (idle.Any(sample => sample.AssistantCpuPartial)) text += " (partial coverage)";
                }
            }
            if (mode == CalibrationMode.Full)
            {
                text += $"; {sustained.Length}/{rounds} sustained runs";
                if (sustained.Length > 0)
                    text += $", final 10 s: {Range(sustained.Select(result => result.TailGiBPerSecond))} GiB/s at " +
                            $"{Range(sustained.Select(result => result.TailPackageWatts))} W package, " +
                            $"{Range(sustained.Select(result => result.TailGiBPerJoule))} GiB/J; " +
                            $"full run: {Range(sustained.Select(result => result.GiBPerJoule))} GiB/J";
            }
            if (interactive.Length > 0)
            {
                text += $"; response p95 {Range(interactive.Select(result => result.P95Ms))} ms";
                if (mode == CalibrationMode.PackagePower)
                    text += $", package {Range(interactive.Select(result => result.PackageMillijoulesPerTask))} mJ/task";
            }
            summaries.Add(text + ".");
        }
        if (!ac) summaries.Add("Rank battery life by repeatable whole-laptop discharge, not by CPU package watts. Overlapping ranges are inconclusive.");
        if (mode == CalibrationMode.PackagePower)
            summaries.Add("Codex/ChatGPT CPU time is context only. It is not subtracted from measured watts and does not include GPU activity.");
        summaries.Add(mode == CalibrationMode.Full
            ? "No preset was changed. Burst/tail power are observations, not readouts of PL2/PL1."
            : "No preset was changed.");
        return summaries.ToArray();
    }

    private static string Range(IEnumerable<double> values)
    {
        var data = values.ToArray();
        return data.Length == 1 ? $"{data[0]:F2}" : $"{data.Min():F2}-{data.Max():F2}";
    }

    private static string ReportPath(string outputFolder)
    {
        Directory.CreateDirectory(outputFolder);
        return Path.Combine(outputFolder, $"power-calibration-{DateTimeOffset.Now:yyyyMMdd-HHmmss-fff}.json");
    }

    private static void Save<T>(string path, T report)
    {
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(report, JsonOptions));
        File.Move(temp, path, overwrite: true);
    }

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);

    private sealed class PowerSettingWatch : IDisposable
    {
        private const uint PowerSettingChange = 0x8013;
        private readonly IntPtr _registration;
        private readonly PowerCallback _callback;
        private readonly TaskCompletionSource _initialValue = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _changed;

        public PowerSettingWatch(Guid setting, int expected)
        {
            _callback = (_, type, data) =>
            {
                if (type == PowerSettingChange && data != IntPtr.Zero && Marshal.ReadInt32(data, 16) == 4)
                {
                    if (Marshal.ReadInt32(data, 20) != expected) Interlocked.Exchange(ref _changed, 1);
                    _initialValue.TrySetResult();
                }
                return 0;
            };
            var subscriber = new Subscriber { Callback = Marshal.GetFunctionPointerForDelegate(_callback) };
            var result = PowerSettingRegisterNotification(setting, 2, ref subscriber, out _registration);
            if (result != 0) throw new System.ComponentModel.Win32Exception((int)result, "Could not monitor power-state changes during calibration.");
        }

        public Task InitialValue => _initialValue.Task;
        public bool Changed => Volatile.Read(ref _changed) != 0;

        public void Dispose()
        {
            _ = PowerSettingUnregisterNotification(_registration);
            GC.KeepAlive(_callback);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Subscriber { public IntPtr Callback; public IntPtr Context; }

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate uint PowerCallback(IntPtr context, uint type, IntPtr setting);

        [DllImport("powrprof.dll")]
        private static extern uint PowerSettingRegisterNotification(in Guid setting, uint flags, ref Subscriber recipient, out IntPtr handle);

        [DllImport("powrprof.dll")]
        private static extern uint PowerSettingUnregisterNotification(IntPtr handle);
    }

    private sealed class CalibrationLease : IDisposable
    {
        private readonly Mutex _mutex = new(false, @"Global\WindowsPowerTurnerCalibration");

        public static CalibrationLease Acquire()
        {
            var lease = new CalibrationLease();
            try { if (lease._mutex.WaitOne(0)) return lease; }
            catch (AbandonedMutexException) { return lease; }
            catch { lease._mutex.Dispose(); throw; }
            lease._mutex.Dispose();
            throw new InvalidOperationException("Another Windows Power Turner calibration is running.");
        }

        public void Dispose()
        {
            _mutex.ReleaseMutex();
            _mutex.Dispose();
        }
    }
}
