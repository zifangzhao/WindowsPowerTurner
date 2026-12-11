using AutoResearch.PowerTuner.Models;

namespace AutoResearch.PowerTuner.Services;

internal static partial class PowerCalibrationService
{
    private const double GuidedScreenGain = 1.02;
    private const double GuidedConfirmGain = 1.05;

    private sealed record GuidedReport(DateTimeOffset Started, string Mode, List<Report> Phases)
    {
        public bool Completed { get; set; }
    }

    private sealed record GuidedPreset(bool Quiet, Candidate[] Candidates)
    {
        public Candidate Control => Candidates[0];
    }

    internal sealed record GuidedMetrics(double First, double Tail, double TailEfficiency, double BurstJoules,
        double BurstMs, double? ResponseMs, double? IdleWatts, double StartCelsius);

    private static string RunGuided(string stateFolder, string outputFolder, int rounds, int idleSeconds,
        int loadSeconds, Action<string> progress, CancellationToken token, string? candidateFilter) =>
        RunGuidedAsync(stateFolder, outputFolder, rounds, idleSeconds, loadSeconds, progress, token,
            candidateFilter: candidateFilter, runInBackground: false).GetAwaiter().GetResult();

    internal static async Task<string> RunGuidedAsync(string stateFolder, string outputFolder, int rounds, int idleSeconds,
        int loadSeconds, Action<string> progress, CancellationToken token, bool? expectedAc = null,
        Func<CancellationToken, Task<bool>>? continueOnBattery = null, string? candidateFilter = null, bool runInBackground = true)
    {
        var path = ReportPath(outputFolder);
        var session = new GuidedReport(DateTimeOffset.Now, CalibrationMode.GuidedPreset.ToString(), []);
        try
        {
            await RunSource(expectedAc).ConfigureAwait(continueOnBattery != null);
            if (session.Phases[0].Ac && continueOnBattery != null && await continueOnBattery(token))
                await RunSource(false);
            session.Completed = true;
            return path;
        }
        finally
        {
            if (session.Phases.Count > 0)
            {
                Save(path, session);
                progress($"Report: {path}");
            }
        }

        Task RunSource(bool? ac)
        {
            if (runInBackground) return Task.Run(Run, token);
            Run();
            return Task.CompletedTask;

            void Run() => RunPhase(stateFolder, false, rounds, idleSeconds, loadSeconds, CalibrationMode.GuidedPreset,
                progress, token, phase =>
            {
                if (session.Phases.LastOrDefault() != phase) session.Phases.Add(phase);
                Save(path, session);
            }, candidateFilter, expectedAc: ac);
        }
    }

    private static GuidedPreset[] GuidedPresets(bool ac)
    {
        return [Make("high", false), Make("mid", false), Make("high", true), Make("mid", true), Make("low", true)];

        GuidedPreset Make(string key, bool quiet)
        {
            var tier = PowerProfileCatalog.ForMode(PowerProfileCatalog.DefaultTiers[key], quiet);
            var suffix = key == "low" ? " (both fan states)" : quiet ? " + Quiet Fan" : " (Quiet Fan off)";
            var name = tier.Label + suffix;
            var control = new Candidate($"{name} / current", tier) { RequireStockParkingInterval = true };
            var epp = key == "high" ? (quiet ? 60 : 25) : 75;
            var clocks = key == "high"
                ? tier with { PerformanceCoreMaxFrequencyMhz = quiet ? 4000 : 4100 }
                : tier with { MaxFrequencyMhz = key == "mid" ? 2600 : 2300 };
            var headroom = key switch { "high" => 65, "mid" => 85, _ => ac ? 75 : 90 };
            return new(quiet,
            [
                control,
                control with { Id = $"{name} / EPP {epp}", Tier = tier with { Epp = epp } },
                control with { Id = $"{name} / clock ceiling", Tier = clocks },
                control with { Id = $"{name} / headroom {headroom}%", ParkingHeadroomPercent = headroom },
            ]);
        }
    }

    private static string[] RunGuidedTrials(WindowsPowerService.CalibrationPlan plan, CalibrationWorkload benchmark,
        Report report, int rounds, int idleSeconds, int loadSeconds, double initialCelsius,
        Action<string> progress, Action checkSource, Action save, string? candidateFilter)
    {
        var groups = GuidedPresets(report.Ac).Where(group => string.IsNullOrEmpty(candidateFilter) ||
            group.Control.Id.Contains(candidateFilter, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (groups.Length == 0) throw new ArgumentException("No guided presets matched the requested filter.");
        var cores = CurveCores(report.Topology, report.LowPowerLogicalCpus);
        var coolStart = Math.Clamp(initialCelsius + 5, 48, 70);
        var finalists = new List<(GuidedPreset Group, Candidate Candidate)>();
        var thermalStops = new HashSet<string>();
        var summary = new List<string> { report.Ac ? "AC recommendations (CPU-package energy)" : "Battery recommendations (whole-laptop idle discharge for Power Saving)" };
        progress($"Screening {groups.Length} preset/fan combinations for EPP, clock and parking changes.");
        foreach (var group in groups)
        {
            var screening = group.Candidates.Select(candidate => Measure(group.Quiet, candidate, 1, confirm: false)).ToArray();
            var baseline = ReadGuidedMetrics(screening[0], report.Ac);
            var ranked = screening.Skip(1).Where(trial => trial.AppliedParking?.HeadroomPercent != screening[0].AppliedParking?.HeadroomPercent ||
                    !trial.Candidate.ParkingHeadroomPercent.HasValue)
                .Select(trial => (Trial: trial, Metrics: ReadGuidedMetrics(trial, report.Ac)))
                .Where(result => baseline != null && result.Metrics != null)
                .Select(result => (result.Trial.Candidate, Gain: GuidedGain(group.Control.Tier.Key, [baseline!], [result.Metrics!])))
                .Where(result => result.Gain >= GuidedScreenGain)
                .OrderByDescending(result => result.Gain).Take(2).Select(result => result.Candidate).ToArray();

            finalists.Add((group, group.Control));
            if (ranked.Length == 0) continue;
            finalists.Add((group, ranked[0]));
            if (ranked.Length == 2)
                finalists.Add((group, CombineGuidedChanges(group.Control, ranked[0], ranked[1])));
        }

        progress($"Confirming {finalists.Count} cases, including current presets, in opposite order.");
        for (var round = 1; round <= rounds; round++)
        {
            var order = round % 2 == 1 ? finalists : finalists.AsEnumerable().Reverse();
            foreach (var (group, candidate) in order)
                Measure(group.Quiet, candidate, round, confirm: true);
        }

        foreach (var group in groups)
        {
            var current = Confirmations(group.Control);
            var control = current.Select(trial => ReadGuidedMetrics(trial, report.Ac)).OfType<GuidedMetrics>().ToArray();
            var prefix = group.Control.Id[..^" / current".Length];
            if (rounds < 2 || control.Length != rounds)
            {
                summary.Add($"{prefix}: keep current; not enough valid baseline repeats.");
                continue;
            }
            var idle = control.Select(result => result.IdleWatts).OfType<double>().ToArray();
            if (group.Control.Tier.Key == "low" && idle.Length != rounds)
            {
                summary.Add($"{prefix}: keep current; no valid idle power reading in every baseline repeat.");
                continue;
            }

            var winners = finalists.Where(item => item.Group == group && item.Candidate != group.Control)
                .Select(item =>
                {
                    var trials = Confirmations(item.Candidate);
                    var result = trials.Select(trial => ReadGuidedMetrics(trial, report.Ac)).OfType<GuidedMetrics>().ToArray();
                    var gain = result.Length == rounds && ClockChangeObserved(group.Control, item.Candidate, current, trials)
                        ? GuidedGain(group.Control.Tier.Key, control, result) : null;
                    return (item.Candidate, Gain: gain);
                }).Where(item => item.Gain >= GuidedConfirmGain).OrderByDescending(item => item.Gain).ToArray();
            if (winners.Length == 0)
                summary.Add($"{prefix}: keep current; no repeatable improvement of at least 5% without a material regression.");
            else
            {
                var (winner, gain) = winners[0];
                var objective = winner.Tier.Key switch
                {
                    "high" => "first-second or sustained throughput",
                    "mid" => "equal-work or sustained efficiency",
                    _ => report.Ac ? "lower idle package power" : "lower idle battery draw",
                };
                var improvement = winner.Tier.Key == "low" ? 1 - 1 / gain!.Value : gain!.Value - 1;
                summary.Add($"{prefix}: try EPP {winner.Tier.Epp}, {winner.Tier.PolicySummary}, " +
                    $"parking headroom {(winner.ParkingHeadroomPercent is int value ? $"{value}%" : "unchanged")} " +
                    $"({improvement:P0} or better in {objective} across repeats).");
            }

            summary.Add($"  Current: first second {Range(control.Select(result => result.First))} GiB/s; final 10 s " +
                $"{Range(control.Select(result => result.Tail))} GiB/s at {Range(control.Select(result => result.TailEfficiency))} GiB/J; " +
                $"{Range(control.Select(result => result.BurstJoules))} J per fixed burst (one/three-worker mix)" +
                (idle.Length > 0 ? $"; idle {(report.Ac ? "package" : "battery")} {Range(idle)} W" : "") + ".");
            var observed = current.Select(trial => trial.Curve?.SingleOrDefault()?.Load.ObservedClock?.Megahertz).OfType<double>().ToArray();
            var clock = current.FirstOrDefault()?.Curve?.SingleOrDefault();
            var cap = GuidedClockCap(group.Control.Tier, clock?.Core);
            if (observed.Length > 0)
                summary.Add($"  Current {clock!.Core} measured {Range(observed.Select(mhz => mhz / 1000))} GHz" +
                    (cap > 0 && observed.Any(mhz => mhz > cap + 100) ? $"; exceeded the requested {cap} MHz ceiling" : "") + ".");
        }
        summary.Add("Short work is unpinned; the clock check pins one representative core. Balanced and Power Saving sustain three workers (or fewer if unavailable); High uses all logical CPUs.");
        summary.Add("Results apply to this source and workload only. Settings were not applied. Power Saving's AC reading is not a battery-life estimate.");
        return summary.ToArray();

        Trial[] Confirmations(Candidate candidate) =>
            report.Trials.Where(trial => trial.Stage == "confirmation" && trial.Candidate == candidate).OrderBy(trial => trial.Round).ToArray();

        Trial Measure(bool quiet, Candidate candidate, int round, bool confirm)
        {
            checkSource();
            var overlay = quiet ? PowerOverlay.Efficiency : candidate.Tier.Overlay;
            var trial = new Trial(candidate, overlay, round) { QuietFan = quiet, Stage = confirm ? "confirmation" : "screening" };
            report.Trials.Add(trial);
            progress($"{trial.Stage} {round}: {candidate.Id}");
            try
            {
                if (thermalStops.Contains(candidate.Id))
                {
                    trial.Warning = "Not repeated after a thermal stop.";
                    return trial;
                }
                plan.Apply(candidate, report.Ac);
                plan.SetMode(overlay, report.Ac);
                benchmark.Wait(5000);
                if (Mismatch() != null)
                {
                    plan.SetMode(overlay, report.Ac);
                    plan.Apply(candidate, report.Ac);
                    benchmark.Wait(5000);
                }
                if (Mismatch() is { } before)
                {
                    trial.Warning = $"OEM/Windows did not retain {before}. Not tested.";
                    return trial;
                }

                trial.AppliedParking = plan.ReadParking(report.Ac);
                benchmark.CoolDown(coolStart);
                if (confirm || candidate.Tier.Key == "low")
                {
                    benchmark.Wait(5000);
                    trial.Idle = benchmark.MeasureIdle(idleSeconds, trackAssistantCpu: true);
                }
                if (confirm) trial.Interactive = benchmark.MeasureInteractive();
                trial.Bursts = benchmark.MeasureParkingBursts(confirm ? 3 : 1);
                trial.Single = benchmark.MeasureLoad(1, 4);
                if (trial.Single.StopReason is { } singleStop) throw new CalibrationWorkload.ThermalStop(singleStop);
                if (confirm)
                {
                    var core = cores.FirstOrDefault(item => item.Label == (candidate.Tier.Key == "high" ? "P-core" : "E-core"), cores[0]);
                    benchmark.CoolDown(coolStart);
                    var point = benchmark.MeasureCorePoint(core.Label, core.Cpu);
                    trial.Curve = [point];
                    if (point.Load.StopReason is { } coreStop) throw new CalibrationWorkload.ThermalStop(coreStop);
                }
                benchmark.CoolDown(coolStart);
                benchmark.Wait(3000);
                var workers = candidate.Tier.Key == "high" ? report.Topology.Length : Math.Min(3, report.Topology.Length);
                trial.Sustained = benchmark.MeasureLoad(workers, confirm ? loadSeconds : 15);
                trial.Warning = trial.Sustained.StopReason;
                if (trial.Sustained.StopReason != null) thermalStops.Add(candidate.Id);
                checkSource();
                if (Mismatch() is { } after) trial.Warning = $"Policy changed during measurement: {after}.";
            }
            catch (CalibrationWorkload.ThermalStop error)
            {
                if (error.Message.StartsWith("Stopped load", StringComparison.Ordinal)) thermalStops.Add(candidate.Id);
                trial.Warning = error.Message;
            }
            catch (CalibrationWorkload.BackgroundUnavailable error) { trial.Warning = $"Not tested: {error.Message}"; }
            catch (Exception error) { trial.Warning = $"Interrupted: {error.Message}"; throw; }
            finally
            {
                save();
                if (trial.Warning != null) progress($"{candidate.Id}: {trial.Warning}");
            }
            return trial;

            string? Mismatch() => plan.Mismatch(candidate, overlay, report.Ac);
        }
    }

    private static Candidate CombineGuidedChanges(Candidate control, Candidate first, Candidate second)
    {
        var tier = control.Tier;
        return control with
        {
            Id = control.Id[..^" / current".Length] + " / combined",
            ParkingHeadroomPercent = first.ParkingHeadroomPercent ?? second.ParkingHeadroomPercent,
            Tier = tier with
            {
                Epp = first.Tier.Epp != tier.Epp ? first.Tier.Epp : second.Tier.Epp,
                MaxFrequencyMhz = first.Tier.MaxFrequencyMhz != tier.MaxFrequencyMhz ? first.Tier.MaxFrequencyMhz : second.Tier.MaxFrequencyMhz,
                PerformanceCoreMaxFrequencyMhz = first.Tier.PerformanceCoreMaxFrequencyMhz != tier.PerformanceCoreMaxFrequencyMhz
                    ? first.Tier.PerformanceCoreMaxFrequencyMhz : second.Tier.PerformanceCoreMaxFrequencyMhz,
            },
        };
    }

    private static int GuidedClockCap(PowerTier tier, string? core) => core switch
    {
        "P-core" => tier.PerformanceCoreMaxFrequencyMhz,
        "E-core" => tier.MaxFrequencyMhz,
        _ => 0,
    };

    private static bool ClockChangeObserved(Candidate control, Candidate candidate, Trial[] baseline, Trial[] changed)
    {
        if (candidate.Tier.MaxFrequencyMhz == control.Tier.MaxFrequencyMhz &&
            candidate.Tier.PerformanceCoreMaxFrequencyMhz == control.Tier.PerformanceCoreMaxFrequencyMhz) return true;
        return baseline.Zip(changed).All(pair =>
        {
            var before = pair.First.Curve?.SingleOrDefault();
            var after = pair.Second.Curve?.SingleOrDefault();
            if (before?.Load.ObservedClock is not { BusyPercent: >= 90 } stock ||
                after?.Load.ObservedClock is not { BusyPercent: >= 90 } measured) return false;
            var cap = GuidedClockCap(candidate.Tier, after.Core);
            var stockCap = GuidedClockCap(control.Tier, before.Core);
            var direction = stockCap > 0 && cap > stockCap ? 1 : -1;
            return cap > 0 && cap != stockCap && measured.Megahertz <= cap + 100 &&
                direction * (measured.Megahertz - stock.Megahertz) >= 100;
        });
    }

    private static GuidedMetrics? ReadGuidedMetrics(Trial trial, bool ac)
    {
        if (trial.Warning != null || trial.Single is not { GiBPerSecond.Length: > 0 } single ||
            trial.Sustained is not { } tail || trial.Bursts is not { Length: > 0 } bursts ||
            (trial.Stage == "confirmation" && trial.Interactive == null)) return null;
        var idle = trial.Idle is { CpuBusyPercent: <= 2 } sample ? (ac ? sample.PackageWatts : sample.BatteryWatts) : null;
        return new(single.GiBPerSecond[0], tail.TailGiBPerSecond, tail.TailGiBPerJoule,
            bursts.Average(burst => burst.CyclePackageJ), bursts.Average(burst => burst.CompletionMs),
            trial.Interactive?.P95Ms, idle, tail.StartZoneCelsius);
    }

    internal static double? GuidedGain(string key, GuidedMetrics[] baseline, GuidedMetrics[] candidate)
    {
        if (baseline.Length == 0 || baseline.Length != candidate.Length) return null;
        var pairs = baseline.Zip(candidate).ToArray();
        if (pairs.Any(pair =>
            Math.Abs(pair.First.StartCelsius - pair.Second.StartCelsius) > 5 ||
            pair.Second.First < pair.First.First * 0.95 || pair.Second.Tail < pair.First.Tail * 0.95 ||
            pair.Second.BurstMs > pair.First.BurstMs * 1.10 ||
            (pair.First.ResponseMs is double before && (pair.Second.ResponseMs is not double after || after > before * 1.10 + 3))))
            return null;

        if (key == "high")
            return Math.Max(pairs.Min(pair => pair.Second.First / pair.First.First), pairs.Min(pair => pair.Second.Tail / pair.First.Tail));
        if (pairs.Any(pair => pair.Second.TailEfficiency < pair.First.TailEfficiency * 0.95 ||
            pair.Second.BurstJoules > pair.First.BurstJoules * 1.05)) return null;
        if (key == "mid")
            return Math.Max(pairs.Min(pair => pair.First.BurstJoules / pair.Second.BurstJoules),
                pairs.Min(pair => pair.Second.TailEfficiency / pair.First.TailEfficiency));
        if (pairs.Any(pair => pair.First.IdleWatts is not > 0 || pair.Second.IdleWatts is not > 0)) return null;
        // Idle readings must separate across all repeats, not just within shuffled pairs.
        return baseline.Min(result => result.IdleWatts!.Value) / candidate.Max(result => result.IdleWatts!.Value);
    }
}
