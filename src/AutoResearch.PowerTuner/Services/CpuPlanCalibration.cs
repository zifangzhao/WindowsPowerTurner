using System.IO;
using System.Runtime.InteropServices;
using AutoResearch.PowerTuner.Models;

namespace AutoResearch.PowerTuner.Services;

internal static partial class PowerCalibrationService
{
    private const double ConfirmGain = 1.05;
    private const double ClockToleranceMhz = 150;
    private static readonly string[] CpuPlanKeys = ["high", "mid", "low"];
    private static readonly int[] ProfileEppLevels = [0, 35, 60, 90, 100];

    internal sealed record CpuPlanRecommendation(string Key, PowerTier Baseline, PowerTier? Recommended, string Reason);
    internal sealed record CpuCurveSample(string Core, int CapMhz, int Epp, double ObservedMhz, double Watts,
        double GiBPerSecond, double GiBPerJoule);
    internal sealed record CpuCalibrationResult(string ReportPath, bool Ac, bool QuietFan, CpuPlanRecommendation[] Recommendations,
        CpuCurveSample[] Curve, string[]? Findings = null);
    private sealed record CpuCalibrationReport(DateTimeOffset Started, bool Ac, bool QuietFan, byte BatteryPercent,
        string Processor, CalibrationCores.Cpu[] Topology, int[] LowPowerLogicalCpus, List<Trial> Trials)
    {
        public string Mode => "CpuPlanCalibration";
        public bool Completed { get; set; }
        public CpuPlanRecommendation[] Recommendations { get; set; } = [];
        public string[] Findings { get; set; } = [];
    }
    private sealed record ModeLoadComparison(PowerOverlay Mode, LoadResult[] Repeats);

    internal static CpuCalibrationResult RunCpuCalibration(string stateFolder, string outputFolder, bool quietFan,
        IReadOnlyDictionary<string, PowerTier> savedSettings, bool expectedAc, Action<string> progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var lease = CalibrationLease.Acquire();
        var source = WindowsPowerService.ReadCalibrationPowerSource();
        if (expectedAc != source.Ac) throw new InvalidOperationException("Power source changed before the calibration started.");
        using var sourceWatch = new PowerSettingWatch(AcDcPowerSource, source.Ac ? 0 : 1);
        using var saverWatch = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100) ? new PowerSettingWatch(EnergySaverStatus, 0) : null;
        using var effectiveMode = new EffectiveModeWatch();
        if (saverWatch != null) saverWatch.InitialValue.WaitAsync(TimeSpan.FromSeconds(2), token).GetAwaiter().GetResult();
        CheckSource();

        var cpus = CalibrationCores.Read();
        var lp = CalibrationCores.FindLowPowerPair(cpus);
        var cores = CpuProfileCores(cpus, lp);
        using var meter = PackageEnergyMeter.Open();
        using var thermals = new CalibrationThermals();
        var coolStart = Math.Clamp(thermals.Read().Celsius + 5, 48, 70);
        var report = new CpuCalibrationReport(DateTimeOffset.Now, source.Ac, quietFan, source.BatteryPercent,
            Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? "Unknown", cpus, lp, []);
        var path = ReportPath(outputFolder);
        var baselines = CpuPlanKeys.Select(key => PowerProfileCatalog.Resolve(key, quietFan, savedSettings)).ToArray();
        var roof = HighPerformanceEnvelope();
        var matrix = FrequencyEppMatrix(cores);
        var states = new Dictionary<string, Candidate[]>();
        var stopped = new HashSet<(string, string)>();
        var allowanceHeatStops = 0;
        WindowsPowerService.CalibrationPlan? activePlan = null;
        var benchmark = new CalibrationWorkload(meter, thermals, cpus, lp, StopZoneCelsius, CheckActiveSource, token);
        var executionState = SetThreadExecutionState(0x80000003);
        if (executionState == 0) throw new InvalidOperationException("Could not keep the system awake for calibration.");
        try
        {
            using var plan = new WindowsPowerService.CalibrationPlan(stateFolder, comparePeripheralPower: false, captureProcessorSettings: true);
            activePlan = plan;
            progress($"{(source.Ac ? "AC" : "Battery")} | {string.Join(", ", cores.Select(core => core.Label))}. Windows thermal and platform limits remain enforced.");
            progress($"1/3: Measuring {matrix.Length} frequency x EPP points in Best Performance.");
            foreach (var candidate in matrix)
                Measure(candidate, PowerOverlay.Performance, "curve", 1, corePoint: true);

            var curves = report.Trials.Where(trial => trial.Stage == "curve").ToArray();
            progress("2/3: Screening CPU policy settings with High Performance allowance.");
            foreach (var candidate in AllowanceCandidates(roof, cpus.Select(cpu => cpu.Efficiency).Distinct().Skip(1).Any()))
                Measure(candidate, PowerOverlay.Performance, "allowance", 1, corePoint: false);
            var allowance = report.Trials.Where(trial => trial.Stage == "allowance").ToArray();

            foreach (var baseline in baselines)
            {
                var variants = CandidateStates(baseline, roof, curves, cores, allowance).ToArray();
                var valid = variants.Select(candidate => Measure(candidate, PowerOverlay.Performance, "screen", 1, corePoint: false)).ToArray();
                var control = valid[0];
                var challengers = valid.Skip(1).Concat(baseline.Key == "high" ? allowance : []).ToArray();
                var shortlist = challengers
                    .Select(trial => (trial, gain: ScreeningGain(baseline.Key, control, trial, source.Ac)))
                    .Where(result => result.gain.HasValue)
                    .OrderByDescending(result => result.gain).Select(result => result.trial.Candidate)
                    .Where(candidate => candidate.Tier != baseline).DistinctBy(candidate => candidate.Tier).Take(2).ToArray();
                if (baseline.Key == "high" && control.Sustained?.StopReason != null && shortlist.Length == 0)
                    shortlist = challengers.Where(trial => trial.Warning == null && trial.Sustained != null && trial.Candidate.Tier != baseline)
                        .OrderByDescending(trial => trial.Sustained!.TailGiBPerSecond).Select(trial => trial.Candidate)
                        .DistinctBy(candidate => candidate.Tier).Take(2).ToArray();
                // A Best Performance screen may hide a mode-specific gain. Retest the measured curve point when nothing ranked.
                if (shortlist.Length == 0 && variants.Length > 1) shortlist = [variants[1]];
                states.Add(baseline.Key, [variants[0], .. shortlist]);
            }

            progress("3/3: Repeating finalists in their actual Windows modes, in reverse order on the second pass.");
            var finalists = states.Values.SelectMany(group => group).ToArray();
            for (var round = 1; round <= 2; round++)
                foreach (var candidate in round == 1 ? finalists : finalists.Reverse())
                    Measure(candidate, PowerProfileCatalog.WindowsMode(candidate.Tier, quietFan), "confirm", round, corePoint: false);

            progress("Comparing Windows efficiency, Balanced, and performance modes with identical Power Saving CPU settings.");
            var probe = new Candidate("Power Saving / Windows mode check", baselines[2])
                { SweepCore = lp.Length > 0 ? "LP E-core" : null, MeasureCoreCurve = lp.Length > 0 };
            PowerOverlay[] modes = [PowerOverlay.Efficiency, PowerOverlay.Balanced, PowerOverlay.Performance];
            for (var round = 1; round <= 2; round++)
            {
                foreach (var mode in round == 1 ? modes : modes.Reverse())
                    Measure(probe, mode, "Windows mode check", round, corePoint: false);
            }
            report.Recommendations = baselines.Select(baseline => Recommend(baseline, states[baseline.Key], report.Trials, source.Ac)).ToArray();
        }
        finally
        {
            activePlan = null;
            _ = SetThreadExecutionState(executionState);
        }

        report.Findings = [.. new[] { ReadLowPowerClockFinding(report.Trials), ReadModeLoadFinding(report.Trials) }.OfType<string>()];
        report.Completed = true;
        Save(path, report);
        WriteCpuCurveCsv(Path.ChangeExtension(path, ".csv"), report.Trials);
        foreach (var item in report.Recommendations) progress($"{item.Baseline.Label}: {item.Reason}");
        foreach (var finding in report.Findings) progress(finding);
        progress("Original Windows plan, CPU settings and modes restored. Recommendations have not been applied.");
        var result = new CpuCalibrationResult(path, source.Ac, quietFan, report.Recommendations, ReadCurveSamples(report.Trials), report.Findings);
        Save(CpuResultPath(outputFolder, source.Ac, quietFan), result);
        return result;

        Trial Measure(Candidate candidate, PowerOverlay overlay, string stage, int round, bool corePoint)
        {
            if (report.Trials.Count == 0) CheckSource();
            else CheckActiveSource();
            var plan = activePlan!;
            var trial = new Trial(candidate, overlay, round) { Stage = stage, QuietFan = stage == "confirm" && quietFan };
            report.Trials.Add(trial);
            try
            {
                var thermalKey = (stage, candidate.Id + "/" + overlay);
                if (stopped.Contains(thermalKey)) { trial.Warning = "Not repeated after a thermal stop."; return trial; }
                plan.Apply(candidate, source.Ac);
                plan.SetMode(overlay, source.Ac);
                benchmark.Wait(2200);
                if (Mismatch() != null)
                {
                    plan.SetMode(overlay, source.Ac);
                    plan.Apply(candidate, source.Ac);
                    benchmark.Wait(3000);
                }
                if (Mismatch() is { } before)
                {
                    trial.Warning = $"OEM/Windows did not retain {before}.";
                    return trial;
                }
                trial.AppliedParking = plan.ReadParking(source.Ac);
                benchmark.CoolDown(coolStart);
                if (corePoint)
                {
                    var core = cores.Single(core => core.Label == candidate.SweepCore);
                    var point = benchmark.MeasureCorePoint(core.Label, core.Cpu, requireClock: true);
                    trial.Curve = [point];
                    if (point.Load.StopReason is { } stop) throw new CalibrationWorkload.ThermalStop(stop);
                    trial.Warning = CurvePointProblem(point, candidate.Tier.MaxFrequencyMhz);
                }
                else
                {
                    var confirm = stage == "confirm";
                    var modeCheck = stage == "Windows mode check";
                    if (!modeCheck)
                    {
                        if (confirm || candidate.Tier.Key == "low")
                            trial.Idle = benchmark.MeasureIdle(confirm ? 25 : 15, trackAssistantCpu: true);
                        if (confirm) trial.Interactive = benchmark.MeasureInteractive();
                        trial.Bursts = benchmark.MeasureParkingBursts(confirm ? 2 : 1);
                        trial.Single = benchmark.MeasureLoad(1, 4);
                        if (trial.Single.StopReason is { } singleStop) throw new CalibrationWorkload.ThermalStop(singleStop);
                        benchmark.CoolDown(coolStart);
                    }
                    var workers = (confirm && candidate.Tier.Key == "high") || (stage == "allowance" && allowanceHeatStops == 0)
                        ? cpus.Length : Math.Min(3, cpus.Length);
                    trial.Sustained = benchmark.MeasureLoad(workers, confirm || modeCheck ? 45 : 15);
                    if (trial.Sustained.StopReason is { } tailStop) throw new CalibrationWorkload.ThermalStop(tailStop);
                    if (confirm) ValidateChangedCaps(candidate, trial);
                    else if (modeCheck && lp.Length > 0)
                    {
                        try
                        {
                            benchmark.CoolDown(coolStart);
                            trial.Curve = [benchmark.MeasureCorePoint("LP E-core", lp[0])];
                        }
                        catch (Exception error) when (error is CalibrationWorkload.BackgroundUnavailable or CalibrationWorkload.InvalidEnergySample)
                        {
                            trial.CurveWarning = error.Message;
                        }
                    }
                }
                if (Mismatch() is { } after)
                    trial.Warning = $"Policy changed during measurement: {after}.";
            }
            catch (CalibrationWorkload.ThermalStop error)
            {
                trial.Warning = error.Message;
                if (stage == "allowance" && trial.Sustained?.StopReason != null && allowanceHeatStops++ == 0)
                    progress("Full-core screening hit the thermal guard. Remaining allowance screens use up to three workers; High finalists still validate at full load.");
                stopped.Add((stage, candidate.Id + "/" + overlay));
            }
            catch (CalibrationWorkload.BackgroundUnavailable error) { trial.Warning = error.Message; }
            catch (CalibrationWorkload.InvalidEnergySample error) { trial.Warning = error.Message; }
            catch (Exception error) { trial.Warning = $"Interrupted: {error.Message}"; throw; }
            finally
            {
                Save(path, report);
                var count = report.Trials.Count(item => item.Stage == stage);
                if (stage != "curve" || count % 10 == 0 || count == matrix.Length)
                    progress(stage == "curve" ? $"Core curve: {count}/{matrix.Length} points recorded."
                        : $"{candidate.Id} ({stage} {round}, {overlay}): {trial.Warning ?? "measured"}");
            }
            return trial;

            string? Mismatch() => plan.Mismatch(candidate, overlay, source.Ac) ?? effectiveMode.Mismatch(overlay);
        }

        void ValidateChangedCaps(Candidate candidate, Trial trial)
        {
            var baseline = baselines.Single(tier => tier.Key == candidate.Tier.Key);
            foreach (var core in cores.Where(core => core.Label is "P-core" or "E-core" or "LP E-core"))
            {
                var performance = core.Label == "P-core";
                var requested = performance ? candidate.Tier.EffectivePCoreFrequency : candidate.Tier.MaxFrequencyMhz;
                var before = performance ? baseline.EffectivePCoreFrequency : baseline.MaxFrequencyMhz;
                var verifyChangedCap = requested > 0 && requested != before;
                if (!verifyChangedCap && !(candidate.Tier.Key == "low" && core.Label == "LP E-core")) continue;
                benchmark.CoolDown(coolStart);
                var measured = benchmark.MeasureCorePoint(core.Label, core.Cpu, requireClock: verifyChangedCap);
                (trial.Curve ??= []).Add(measured);
                if (measured.Load.StopReason is { } stopped) throw new CalibrationWorkload.ThermalStop(stopped);
                if (verifyChangedCap && CurvePointProblem(measured, requested) is { } problem) trial.Warning = $"{core.Label}: {problem}";
            }
        }

        void CheckActiveSource()
        {
            CheckSource();
            activePlan?.VerifyActive();
        }

        void CheckSource()
        {
            token.ThrowIfCancellationRequested();
            var current = WindowsPowerService.ReadCalibrationPowerSource();
            if (current.Ac != source.Ac || sourceWatch.Changed)
                throw new InvalidOperationException("The power source changed. Run calibration again on the chosen source.");
            if (current.EnergySaver || saverWatch?.Changed == true)
                throw new InvalidOperationException("Keep Windows Energy Saver off throughout calibration.");
            if (!current.Ac && current.BatteryPercent is < 25 or > 100)
                throw new InvalidOperationException("Calibration requires at least 25% battery charge.");
        }
    }

    private static (string Label, int Cpu)[] CpuProfileCores(CalibrationCores.Cpu[] cpus, int[] lp)
    {
        var recognized = CurveCores(cpus, lp);
        return lp.Length > 0 ? recognized : cpus.GroupBy(cpu => (cpu.Efficiency, cpu.Scheduling, cpu.Cache))
            .Select(group => ($"Class {group.Key.Efficiency}/{group.Key.Scheduling}, cache {group.Key.Cache}", group.First().Index)).ToArray();
    }

    private static PowerTier HighPerformanceEnvelope() => PowerProfileCatalog.DefaultTiers["high"] with
    {
        MaxFrequencyMhz = 0, PerformanceCoreMaxFrequencyMhz = 0, MaxCpuPercent = 100,
        MinCpuPercent = 5, Epp = 0, BoostMode = 1, MaxCoresPercent = 100,
        ShortSchedPolicy = 0, LongSchedPolicy = 0, ParkingHeadroomPercent = null,
        AllowPerformanceCoreTurbo = false,
    };

    private static Candidate[] FrequencyEppMatrix((string Label, int Cpu)[] cores)
    {
        var roof = HighPerformanceEnvelope();
        return (from core in cores
                from cap in core.Label switch
                {
                    "P-core" => new[] { 1700, 2200, 2800, 3500, 4200, 0 },
                    "E-core" => new[] { 1400, 1800, 2200, 2500, 3000, 0 },
                    "LP E-core" => new[] { 1100, 1400, 1700, 1900, 0 },
                    _ => new[] { 1200, 1800, 2400, 3000, 0 },
                }
                from epp in ProfileEppLevels
                select new Candidate($"{core.Label} / {(cap == 0 ? "uncapped" : $"{cap} MHz")} / EPP {epp}",
                    roof with { MaxFrequencyMhz = cap, Epp = epp }) { SweepCore = core.Label, MeasureCoreCurve = true }).ToArray();
    }

    private static IEnumerable<Candidate> AllowanceCandidates(PowerTier roof, bool hybrid)
    {
        yield return new("Allowance / uncapped", roof);
        yield return new("Allowance / min state 15%", roof with { MinCpuPercent = 15 });
        foreach (var state in new[] { 96, 99 })
            yield return new($"Allowance / max state {state}%", roof with { MaxCpuPercent = state });
        foreach (var boost in new[] { 0, 2, 3, 4, 5, 6 })
            yield return new($"Allowance / boost mode {boost}", roof with { BoostMode = boost });
        if (hybrid)
        {
            yield return new("Allowance / short prefer P", roof with { ShortSchedPolicy = 2 });
            yield return new("Allowance / short prefer E", roof with { ShortSchedPolicy = 4 });
            yield return new("Allowance / long E only", roof with { LongSchedPolicy = 3 });
        }
        var parking = roof with { MaxCoresPercent = 50 };
        yield return new("Allowance / 50% max unparked", parking);
        yield return new("Allowance / 25% max unparked", roof with { MaxCoresPercent = 25 });
        yield return new("Allowance / 85% headroom", parking with { ParkingHeadroomPercent = 85 });
        yield return new("Allowance / 95% headroom", parking with { ParkingHeadroomPercent = 95 });
        yield return new("Allowance / single-core unpark", parking with { UnparkPolicy = 1 });
        yield return new("Allowance / slow unpark", parking with { UnparkDelay = 8, HeterogeneousUnparkDelay = 4 });
        yield return new("Allowance / fast re-park", parking with { ReparkDelay = 1, HeterogeneousReparkDelay = 1 });
    }

    private static IEnumerable<Candidate> CandidateStates(PowerTier baseline, PowerTier roof, Trial[] curves,
        (string Label, int Cpu)[] cores, Trial[] allowance)
    {
        var prefix = baseline.Label + " / ";
        yield return new(prefix + "current", baseline);
        var winner = SelectCorePoint(curves, cores.FirstOrDefault(core => core.Label == (baseline.Key == "high" ? "P-core" : "E-core"), cores[0]).Label,
            baseline.Key);
        if (winner != null)
        {
            var point = winner.Candidate.Tier;
            var pPoint = SelectCorePoint(curves, "P-core", baseline.Key);
            var ePoint = SelectCorePoint(curves, "E-core", baseline.Key == "high" ? "mid" : baseline.Key);
            yield return new(prefix + "measured clock and EPP", baseline with
            {
                MaxFrequencyMhz = ePoint?.Candidate.Tier.MaxFrequencyMhz ?? point.MaxFrequencyMhz,
                PerformanceCoreMaxFrequencyMhz = pPoint?.Candidate.Tier.MaxFrequencyMhz ?? baseline.EffectivePCoreFrequency,
                SeparatePerformanceCoreFrequency = pPoint != null,
                MaxCpuPercent = 100, BoostMode = 1,
                Epp = ePoint?.Candidate.Tier.Epp ?? point.Epp,
                PerformanceCoreEpp = pPoint?.Candidate.Tier.Epp,
            });
        }
        if (baseline.Key == "high")
        {
            yield return new(prefix + "uncapped allowance", roof);
            yield return new(prefix + "lower sustained clocks", baseline with
            {
                MaxFrequencyMhz = 2500, PerformanceCoreMaxFrequencyMhz = 3500, SeparatePerformanceCoreFrequency = true,
            });
        }
        else
        {
            var low = baseline.Key == "low";
            var parked = allowance.Where(trial => trial.Warning == null && trial.Sustained != null && trial.Bursts is { Length: > 0 } &&
                    trial.Candidate.Tier.MaxCoresPercent <= 50)
                .OrderByDescending(trial => low ? 1 / trial.Bursts!.Average(burst => burst.CyclePackageJ) : trial.Sustained!.TailGiBPerJoule)
                .FirstOrDefault()?.Candidate.Tier;
            yield return new(prefix + "parking", baseline with
            {
                MaxCoresPercent = low ? Math.Min(parked?.MaxCoresPercent ?? 40, 40) : 50,
                ParkingHeadroomPercent = parked?.ParkingHeadroomPercent ?? (low ? 95 : 85),
                UnparkPolicy = parked?.UnparkPolicy ?? 1,
                UnparkDelay = parked?.UnparkDelay ?? (low ? 8 : 4), HeterogeneousUnparkDelay = parked?.HeterogeneousUnparkDelay ?? (low ? 4 : 2),
                ReparkDelay = parked?.ReparkDelay ?? 1, HeterogeneousReparkDelay = parked?.HeterogeneousReparkDelay ?? 1,
            });
            yield return new(prefix + "boost policy", baseline with { MaxCpuPercent = 100, BoostMode = baseline.BoostMode == 1 ? 3 : 1 });
            yield return new(prefix + "scheduler", baseline with { ShortSchedPolicy = baseline.ShortSchedPolicy == 3 ? 4 : 3 });
        }
        if (baseline.Key != "high")
        {
            yield return new(prefix + "lower max state", baseline with { MaxCpuPercent = baseline.MaxCpuPercent == 99 ? 100 : 99 });
        }
    }

    private static Trial? SelectCorePoint(Trial[] trials, string core, string key)
    {
        var valid = trials.Where(trial => trial.Warning == null && trial.Curve?.SingleOrDefault()?.Core == core).ToArray();
        if (valid.Length == 0) return null;
        LoadResult Load(Trial trial) => trial.Curve![0].Load;
        var fastest = valid.Max(trial => Load(trial).TailGiBPerSecond);
        return key switch
        {
            "high" => valid.OrderByDescending(trial => Load(trial).GiBPerSecond[0]).ThenByDescending(trial => Load(trial).TailGiBPerSecond).First(),
            "mid" => valid.Where(trial => Load(trial).TailGiBPerSecond >= fastest * 0.65)
                .OrderByDescending(trial => Load(trial).TailGiBPerJoule).First(),
            _ => valid.Where(trial => Load(trial).TailGiBPerSecond >= fastest * 0.50)
                .OrderBy(trial => Load(trial).TailPackageWatts).ThenByDescending(trial => Load(trial).TailGiBPerJoule).First(),
        };
    }

    private static string? CurvePointProblem(CorePoint point, int capMhz)
    {
        if (point.Load.ObservedClock is not { BusyPercent: >= 90 } clock) return "No valid >=90%-busy clock window.";
        if (capMhz > 0 && clock.Megahertz > capMhz + ClockToleranceMhz)
            return $"Observed {clock.Megahertz:F0} MHz above the requested {capMhz} MHz cap.";
        return null;
    }

    private static string? ReadLowPowerClockFinding(IEnumerable<Trial> trials)
    {
        var all = trials.ToArray();
        var paired = all.Where(trial => trial.Stage == "Windows mode check" && trial.Warning == null).ToArray();
        var efficiency = PairedClocks(PowerOverlay.Efficiency);
        var balanced = PairedClocks(PowerOverlay.Balanced);
        var performance = PairedClocks(PowerOverlay.Performance);
        if (efficiency.Length == 2 && (balanced.Length == 2 || performance.Length == 2))
        {
            var pieces = new List<string> { ModeClocks("Best power efficiency", efficiency) };
            if (balanced.Length == 2) pieces.Add(ModeClocks("Windows Balanced", balanced));
            if (performance.Length == 2) pieces.Add(ModeClocks("Best Performance", performance));
            var faster = new[] { (Name: "Windows Balanced", Clocks: balanced), (Name: "Best Performance", Clocks: performance) }
                .Where(item => item.Clocks.Length == 2 && item.Clocks.Min() > efficiency.Max() + 100).Select(item => item.Name).ToArray();
            return $"Loaded LP E-core, identical Power Saving CPU settings: {string.Join("; ", pieces)}. " +
                (faster.Length > 0 ? $"{string.Join(" and ", faster)} increased the clock in both repeats."
                    : "No tested mode showed a repeatable clock increase over Best power efficiency.");
        }
        var allowance = all.Where(trial => trial.Stage == "curve" && trial.Warning == null && trial.Candidate.Tier.MaxFrequencyMhz == 0)
            .SelectMany(trial => trial.Curve ?? []).Where(point => point.Core == "LP E-core")
            .Select(point => point.Load.ObservedClock?.Megahertz).OfType<double>().ToArray();
        var preset = all.Where(trial => trial.Stage == "confirm" && trial.Candidate.Id == "Power Saving / current" && trial.Warning == null)
            .SelectMany(trial => trial.Curve ?? []).Where(point => point.Core == "LP E-core" && point.Load.ObservedClock?.BusyPercent >= 90)
            .Select(point => point.Load.ObservedClock?.Megahertz).OfType<double>().ToArray();
        return allowance.Length > 0 && preset.Length > 0
            ? $"Loaded LP E-core: {Range(preset.Select(mhz => mhz / 1000))} GHz in current Power Saving; " +
              $"up to {allowance.Max() / 1000:F2} GHz in the uncapped Best Performance sweep. Other policy settings differ, so this is not an overlay-only comparison."
            : null;

        double[] PairedClocks(PowerOverlay overlay) => paired.Where(trial => trial.Overlay == overlay)
            .Select(trial => trial.Curve?.SingleOrDefault()).OfType<CorePoint>()
            .Where(point => point.Load.StopReason == null).Select(point => point.Load.ObservedClock).OfType<CalibrationClock.Window>()
            .Where(clock => clock.BusyPercent >= 90).Select(clock => clock.Megahertz).ToArray();
        static string ModeClocks(string name, double[] clocks) => $"{Range(clocks.Select(mhz => mhz / 1000))} GHz in {name}";
    }

    private static string? ReadModeLoadFinding(IEnumerable<Trial> trials)
    {
        var measured = trials.Where(trial => trial.Stage == "Windows mode check" && trial.Warning == null && trial.Sustained is { StopReason: null })
            .GroupBy(trial => trial.Overlay)
            .Select(group => new ModeLoadComparison(group.Key, group.Select(trial => trial.Sustained!).ToArray()))
            .Where(group => group.Repeats.Length == 2).ToArray();
        if (measured.Length < 2) return null;
        var results = measured.Select(group => $"{group.Mode}: {Range(group.Repeats.Select(load => load.TailGiBPerSecond))} GiB/s at " +
            $"{Range(group.Repeats.Select(load => load.TailPackageWatts))} W package");
        return "Same Power Saving settings, final 10 s: " + string.Join("; ", results) + ". Package watts do not read PL1.";
    }

    private sealed class EffectiveModeWatch : IDisposable
    {
        private readonly ModeCallback _callback;
        private readonly IntPtr _handle;
        private readonly TaskCompletionSource _initial = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _mode = -1;
        private int _revision;

        public EffectiveModeWatch()
        {
            _callback = (mode, _) =>
            {
                if (Interlocked.Exchange(ref _mode, mode) != mode) Interlocked.Increment(ref _revision);
                _initial.TrySetResult();
            };
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763))
                _ = PowerRegisterForEffectivePowerModeNotifications(1, _callback, IntPtr.Zero, out _handle);
        }

        public int Revision => Volatile.Read(ref _revision);

        public void RequireAvailable(CancellationToken token)
        {
            if (_handle == IntPtr.Zero)
                throw new InvalidOperationException("Windows effective power mode notifications are unavailable.");
            if (!_initial.Task.Wait(TimeSpan.FromSeconds(2), token))
                throw new InvalidOperationException("Windows did not report the effective power mode.");
        }

        public string? Mismatch(PowerOverlay overlay, bool requireEvidence = false)
        {
            var mode = Volatile.Read(ref _mode);
            if (mode == -1 && requireEvidence) return "effective Windows power mode unavailable";
            // V1 effective modes: saver (0), efficiency (1), balanced (2), legacy high (3), max (4).
            return mode == -1 || (overlay switch { PowerOverlay.Performance => mode is 3 or 4,
                PowerOverlay.Efficiency => mode == 1, _ => mode == 2 }) ? null : $"effective Windows mode {mode} for {overlay}";
        }

        public void Dispose()
        {
            if (_handle != IntPtr.Zero) _ = PowerUnregisterFromEffectivePowerModeNotifications(_handle);
            GC.KeepAlive(_callback);
        }

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void ModeCallback(int mode, IntPtr context);

        [DllImport("powrprof.dll", ExactSpelling = true)]
        private static extern int PowerRegisterForEffectivePowerModeNotifications(uint version, ModeCallback callback, IntPtr context, out IntPtr registration);

        [DllImport("powrprof.dll", ExactSpelling = true)]
        private static extern int PowerUnregisterFromEffectivePowerModeNotifications(IntPtr registration);
    }

    private static double? ScreeningGain(string key, Trial control, Trial candidate, bool ac)
    {
        var before = ReadGuidedMetrics(control, ac);
        var after = ReadGuidedMetrics(candidate, ac);
        return before != null && after != null ? GuidedGain(key, [before], [after]) : null;
    }

    private static CpuPlanRecommendation Recommend(PowerTier baseline, Candidate[] finalists, List<Trial> trials, bool ac)
    {
        var control = RepeatMetrics(finalists[0]);
        if (control.Length != 2)
        {
            if (baseline.Key == "high" && Trials(finalists[0]).FirstOrDefault(trial => trial.Sustained?.StopReason != null &&
                    trial.Warning == trial.Sustained.StopReason && trial.Single is { GiBPerSecond.Length: > 0 }) is { } hot)
            {
                var cooler = finalists.Skip(1).Select(candidate => (candidate, repeats: RepeatMetrics(candidate)))
                    .Where(item => item.repeats.Length == 2 && item.repeats.All(result =>
                        result.First >= hot.Single!.GiBPerSecond[0] * 0.95 &&
                        Math.Abs(result.StartCelsius - hot.Sustained!.StartZoneCelsius) <= 5))
                    .OrderByDescending(item => item.repeats.Min(result => result.Tail)).FirstOrDefault();
                if (cooler.candidate != null) return new(baseline.Key, baseline, cooler.candidate.Tier,
                    "Baseline hit the thermal guard. This setting completed both sustained runs with comparable burst speed.");
            }
            return new(baseline.Key, baseline, null, "Keep current: two valid baseline runs were not available.");
        }
        var ranked = finalists.Skip(1).Select(candidate => (candidate, gain: GuidedGain(baseline.Key, control, RepeatMetrics(candidate))))
            .Where(item => item.gain is >= ConfirmGain).OrderByDescending(item => item.gain).ToArray();
        if (ranked.Length == 0) return new(baseline.Key, baseline, null, "Keep current: no repeatable improvement of at least 5% without regression.");
        var (winner, gain) = ranked[0];
        var objective = baseline.Key switch { "high" => "throughput", "mid" => "work per joule", _ => ac ? "idle package power" : "idle battery draw" };
        return new(baseline.Key, baseline, winner.Tier,
            $"{(baseline.Key == "low" ? 1 - 1 / gain!.Value : gain!.Value - 1):P0} better {objective} in confirmation; {winner.Tier.PolicySummary}.");

        IEnumerable<Trial> Trials(Candidate candidate) => trials.Where(trial => trial.Stage == "confirm" && trial.Candidate == candidate);
        GuidedMetrics[] RepeatMetrics(Candidate candidate) => Trials(candidate)
            .OrderBy(trial => trial.Round).Select(trial => ReadGuidedMetrics(trial, ac)).OfType<GuidedMetrics>().ToArray();
    }

    internal static CpuCalibrationResult? LoadCpuCalibration(string outputFolder, bool ac, bool quietFan)
    {
        try
        {
            var path = CpuResultPath(outputFolder, ac, quietFan);
            return File.Exists(path) ? System.Text.Json.JsonSerializer.Deserialize<CpuCalibrationResult>(File.ReadAllText(path)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { return null; }
    }

    private static string CpuResultPath(string folder, bool ac, bool quietFan) =>
        Path.Combine(folder, $"cpu-recommendations-{(ac ? "ac" : "battery")}-{(quietFan ? "quiet" : "normal")}.json");

    private static CpuCurveSample[] ReadCurveSamples(IEnumerable<Trial> trials) =>
        (from trial in trials
         where trial.Stage == "curve" && trial.Warning == null
         from point in trial.Curve ?? []
         let clock = point.Load.ObservedClock
         where clock != null
         select new CpuCurveSample(point.Core, trial.Candidate.Tier.MaxFrequencyMhz, trial.Candidate.Tier.Epp,
             clock!.Megahertz, point.Load.TailPackageWatts, point.Load.TailGiBPerSecond, point.Load.TailGiBPerJoule)).ToArray();

    private static void WriteCpuCurveCsv(string path, IEnumerable<Trial> trials)
    {
        using var writer = new StreamWriter(path);
        writer.WriteLine("Core,LogicalCpu,RequestedMHz,EPP,ObservedMHz,BusyPercent,GiBPerSecond,PackageWatts,GiBPerJoule,BatteryWatts,Valid,Warning");
        foreach (var trial in trials.Where(trial => trial.Stage == "curve"))
        {
            var point = trial.Curve?.SingleOrDefault();
            var load = point?.Load;
            var clock = load?.ObservedClock;
            var warning = (trial.Warning ?? "").Replace("\"", "\"\"", StringComparison.Ordinal);
            writer.WriteLine(FormattableString.Invariant($"\"{trial.Candidate.SweepCore}\",{point?.LogicalCpu},{trial.Candidate.Tier.MaxFrequencyMhz},{trial.Candidate.Tier.Epp},{clock?.Megahertz:F1},{clock?.BusyPercent:F1},{load?.TailGiBPerSecond:F4},{load?.TailPackageWatts:F4},{load?.TailGiBPerJoule:F4},{load?.BatteryWatts:F4},{trial.Warning == null},\"{warning}\""));
        }
    }
}
