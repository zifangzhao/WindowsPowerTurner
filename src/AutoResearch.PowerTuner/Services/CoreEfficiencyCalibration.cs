using System.Diagnostics;
using System.Numerics;
using AutoResearch.PowerTuner.Models;
using static AutoResearch.PowerTuner.Services.PowerCalibrationService;

namespace AutoResearch.PowerTuner.Services;

internal static partial class PowerCalibrationService
{
    internal sealed record ParkingPolicy(int? CheckMs = null, int? IncreasePolicy = null, int? DecreaseChecks = null,
        int? HeterogeneousDecreaseChecks = null, int? HeadroomPercent = null);

    internal sealed record CorePoint(string Core, int LogicalCpu, LoadResult Load, long[] BlockSamples,
        double? AssistantCpuPercent, bool AssistantCpuPartial);

    internal sealed record ParkingSnapshot(double ElapsedAfterWorkMs, int Parked, int AdditionalUnparked);

    internal sealed record ParkingBurst(int Workers, int MiB, double CompletionMs, double CyclePackageJ,
        double? ActivePackageJ, double? PostWork250MsJ, double? PostWork1sJ, ParkingSnapshot[] Parking,
        long[] BlockSamples, double PeakZoneCelsius)
    {
        public double PreviouslyUnparkedWorkPercent { get; init; }
    }

    private static Candidate[] HeadroomCandidates()
    {
        const int preset = WindowsPowerService.PowerSavingHeadroomPercent;
        var control = new Candidate($"Power Saving / CPHEADROOM {preset}% (current)", PowerProfileCatalog.DefaultTiers["low"])
            { ParkingHeadroomPercent = preset };
        return [control, control with { Id = "Power Saving / CPHEADROOM 90% (previous default)", ParkingHeadroomPercent = 90 }];
    }

    private static Candidate[] CorePlacementCandidates()
    {
        var control = new Candidate("Power Saving / efficient processors only (current)", PowerProfileCatalog.DefaultTiers["low"])
            { ParkingHeadroomPercent = WindowsPowerService.PowerSavingHeadroomPercent };
        return [control,
            control with { Id = "Power Saving / prefer E-cores for short threads", Tier = control.Tier with { ShortSchedPolicy = 4 } },
            control with { Id = "Power Saving / automatic short threads", Tier = control.Tier with { ShortSchedPolicy = 5 } }];
    }

    private static string[] SummarizeParkingComparison(List<Trial> trials, int rounds, int[] performanceCpus)
    {
        var result = new List<string>();
        foreach (var group in trials.GroupBy(trial => trial.Candidate.Id))
        {
            var valid = group.Where(trial => trial.Warning == null && trial is { Idle: not null, Interactive: not null, Bursts: not null }).ToArray();
            result.Add($"{group.Key}: {valid.Length}/{rounds} valid trials.");
            if (valid.Length == 0) continue;
            var parking = valid[0].AppliedParking;
            var battery = valid.Select(trial => trial.Idle!.BatteryWatts).OfType<double>().ToArray();
            var capacity = valid.Select(trial => trial.Idle!.CapacityDeltaWatts).OfType<double>().ToArray();
            result.Add($"  Readback: {parking?.HeadroomPercent}%; {parking?.CheckMs} ms checks. " +
                $"Idle package {Range(valid.Select(trial => trial.Idle!.PackageWatts))} W; " +
                $"battery {(battery.Length == 0 ? "unavailable" : Range(battery) + " W")}; " +
                $"battery from capacity change {(capacity.Length == 0 ? "unavailable" : Range(capacity) + " W")}; " +
                $"response p95 {Range(valid.Select(trial => trial.Interactive!.P95Ms))} ms.");
            foreach (var bursts in valid.SelectMany(trial => trial.Bursts!).GroupBy(burst => burst.Workers))
            {
                var pCorePlacement = performanceCpus.Length == 0 ? "" :
                    $"; {Range(bursts.Select(burst => 100.0 * performanceCpus.Sum(cpu => burst.BlockSamples[cpu]) / burst.BlockSamples.Sum()))}% on P-cores";
                result.Add($"  {bursts.Key} worker(s): {Range(bursts.Select(burst => burst.CyclePackageJ))} J per 2 s cycle; " +
                    $"completion {Range(bursts.Select(burst => burst.CompletionMs))} ms; " +
                    $"{Range(bursts.Select(burst => burst.PreviouslyUnparkedWorkPercent))}% of work samples on CPUs unparked before dispatch" +
                    pCorePlacement + ".");
            }
        }
        result.Add("Battery watts are idle whole-laptop readings. Burst joules cover the CPU package and include the post-work tail. CPU placement is sampled, not C-state residency.");
        if (performanceCpus.Length > 0)
            result.Add("P-core shares describe the test workload only. Scheduling policies do not disable cores or exclude all system work.");
        result.Add("Prefer repeatable energy savings with no response penalty. Overlapping results are inconclusive; no preset was changed.");
        return result.ToArray();
    }

    private static Candidate[] CoreEfficiencyCandidates(bool ac)
    {
        var low = PowerProfileCatalog.PreviousPowerSaving;
        var curve = new Candidate("Curve", low) { MeasureCoreCurve = true, Parking = new() };
        var parking = new Candidate("Parking / Power Saving defaults", low) { Parking = new() };
        var fasterCheck = ac ? 8 : 15;
        return
        [
            curve with { Id = "Curve / 1000 MHz", Tier = low with { MaxFrequencyMhz = 1000, MaxCpuPercent = 100 } },
            curve with { Id = "Curve / 1500 MHz", Tier = low with { MaxFrequencyMhz = 1500, MaxCpuPercent = 100 } },
            curve with { Id = "Curve / 2000 MHz", Tier = low with { MaxFrequencyMhz = 2000, MaxCpuPercent = 100 } },
            parking,
            parking with { Id = "Parking / one at a time", Parking = new(IncreasePolicy: 1) },
            parking with { Id = $"Parking / {fasterCheck} ms checks", Parking = new(CheckMs: fasterCheck) },
            parking with { Id = "Parking / 60 ms checks", Parking = new(CheckMs: 60) },
            parking with { Id = "Parking / four-check re-park delay", Parking = new(DecreaseChecks: 4, HeterogeneousDecreaseChecks: 4) },
        ];
    }

    private static Candidate[] ClockSweepCandidates((string Label, int Cpu)[] cores)
    {
        var low = PowerProfileCatalog.PreviousPowerSaving;
        return cores.SelectMany(core =>
        {
            int[] caps = core.Label switch
            {
                "P-core" => [800, 1200, 1700, 2200, 2800, 3500, 4200, 0],
                "E-core" => [800, 1200, 1500, 2000, 2500, 3000, 0],
                "LP E-core" => [700, 900, 1200, 1500, 1800, 0],
                _ => [800, 1200, 1500, 2000, 2800, 0],
            };
            return caps.Select(cap => new Candidate(
                $"Sweep / {core.Label} / {(cap == 0 ? "uncapped" : $"{cap} MHz")}",
                low with { MaxCpuPercent = 100, MaxFrequencyMhz = cap, BoostMode = 1, Epp = 0, MaxCoresPercent = 100 })
            {
                MeasureCoreCurve = true,
                SweepCore = core.Label,
            });
        }).ToArray();
    }

    private static Candidate[] EppSweepCandidates(string tierKey, bool quietFan, (string Label, int Cpu)[] cores)
    {
        var tier = PowerProfileCatalog.ForMode(PowerProfileCatalog.DefaultTiers[tierKey], quietFan);
        int[] levels = [0, 25, 45, 60, 75, 90, 100];
        var values = levels.Append(tier.Epp).Distinct().Order();
        return (from core in cores
                from epp in values
                select new Candidate($"EPP / {tier.Label} / {core.Label} / {epp}{(epp == tier.Epp ? " (preset)" : "")}",
                    tier with { Epp = epp })
                {
                    MeasureCoreCurve = true,
                    SweepCore = core.Label,
                }).ToArray();
    }

    internal static (string Label, int Cpu)[] CurveCores(CalibrationCores.Cpu[] cpus, int[] lowPowerPair)
    {
        if (cpus.Length == 0 || cpus.Any(cpu => cpu.Index < 0 || cpu.Index >= IntPtr.Size * 8))
            throw new InvalidOperationException("A single processor group with a readable CPU topology is required for the core curve.");
        if (lowPowerPair.Length == 2)
            return [("P-core", cpus.First(cpu => cpu.Efficiency == 1).Index),
                ("E-core", cpus.First(cpu => cpu.Efficiency == 0 && !lowPowerPair.Contains(cpu.Index)).Index),
                ("LP E-core", lowPowerPair[0])];

        return cpus.GroupBy(cpu => (cpu.Efficiency, cpu.Scheduling))
            .Select(group => ($"Class {group.Key.Efficiency}/{group.Key.Scheduling}", group.First().Index)).ToArray();
    }

    private static string[] SummarizeCoreEfficiency(List<Trial> trials, int rounds, bool eppSweep)
    {
        var result = new List<string>();
        foreach (var group in trials.GroupBy(trial => trial.Candidate.Id))
        {
            var valid = group.Where(trial => trial.Warning == null).ToArray();
            if (valid.Length == 0) { result.Add($"{group.Key}: no valid trials."); continue; }
            result.Add($"{group.Key}: {valid.Length}/{rounds} valid trials.");
            if (group.First().Candidate.MeasureCoreCurve)
            {
                foreach (var points in valid.SelectMany(trial => trial.Curve ?? []).GroupBy(point => point.Core))
                {
                    var clock = points.Select(point => point.Load.ObservedClock).OfType<CalibrationClock.Window>().ToArray();
                    var observed = clock.Length == 0 ? "" :
                        $"; observed {Range(clock.Select(window => window.Megahertz / 1000))} GHz" +
                        (clock.Any(window => window.BusyPercent < 90) ? " (below 90% busy in at least one window)" : "");
                    result.Add($"  {points.Key} (CPU {points.First().LogicalCpu}): " +
                        $"{Range(points.Select(point => point.Load.TailGiBPerSecond))} GiB/s at " +
                        $"{Range(points.Select(point => point.Load.TailPackageWatts))} W, " +
                        $"{Range(points.Select(point => point.Load.TailGiBPerJoule))} GiB/J{observed}.");
                    if (eppSweep)
                        result.Add($"    First second: {Range(points.Select(point => point.Load.GiBPerSecond[0]))} GiB/s at " +
                            $"{Range(points.Select(point => point.Load.PackageWatts[0]!.Value))} W package.");
                }
            }
            else
            {
                var policy = valid[0].AppliedParking;
                result.Add($"  Readback: {policy?.CheckMs} ms checks; unpark policy {policy?.IncreasePolicy}; " +
                    $"re-park delays {policy?.DecreaseChecks}/{policy?.HeterogeneousDecreaseChecks} checks.");
                result.Add($"  No test work: {Range(valid.Select(trial => trial.Idle!.PackageWatts))} W package.");
                foreach (var bursts in valid.SelectMany(trial => trial.Bursts ?? []).GroupBy(burst => burst.Workers))
                {
                    var latency = bursts.Select(burst => burst.CompletionMs).ToArray();
                    var tail = bursts.Select(burst => burst.PostWork1sJ).OfType<double>().ToArray();
                    var parked = bursts.Select(burst => burst.Parking
                        .SkipWhile(sample => sample.AdditionalUnparked == 0)
                        .SkipWhile(sample => sample.AdditionalUnparked != 0)
                        .FirstOrDefault()).OfType<ParkingSnapshot>().Count();
                    result.Add($"  {bursts.Key} worker(s): mean {bursts.Average(burst => burst.CyclePackageJ):F2} J per 2 s cycle; " +
                        $"completion {Range(latency)} ms; approx. 1 s after work {(tail.Length == 0 ? "unavailable" : $"{tail.Average():F2} J")}; " +
                        $"additional unparked count returned to baseline in {parked}/{bursts.Count()} bursts (sampled).");
                }
            }
        }
        result.Add("Curve: one pinned worker per representative core type; SHA-256 throughput, package energy, and Windows Actual Frequency in the final 10 s. A requested cap is not a measured clock. Package energy includes the rest of the system's activity in the package and is not per-core energy.");
        if (eppSweep)
            result.Add("EPP is the verified Windows power-plan setting, not a direct hardware register reading. Pinning isolates a core type; it does not measure normal scheduler placement.");
        if (trials.Any(trial => !trial.Candidate.MeasureCoreCurve))
            result.Add("Parking: unpinned equal-work bursts. The check interval also affects performance-state decisions. The post-work tail is not isolated parking overhead, and parked flags do not measure C-state residency.");
        result.Add("Do not rank overlapping repeats. No preset was changed.");
        return result.ToArray();
    }
}

internal sealed partial class CalibrationWorkload
{
    public CorePoint MeasureCorePoint(string label, int logicalCpu, bool requireClock = false)
    {
        using var clock = CalibrationClock.TryOpen(logicalCpu);
        if (requireClock && clock == null) throw new BackgroundUnavailable("Windows Actual Frequency counter is unavailable.");
        var before = AssistantCpuSnapshot();
        var start = Stopwatch.GetTimestamp();
        var placement = new long[64];
        var result = MeasureLoad(1, 12, logicalCpu, placement, clock);
        var (assistant, partial) = AssistantCpuPercent(before, AssistantCpuSnapshot(), Stopwatch.GetElapsedTime(start).TotalSeconds);
        if (placement[logicalCpu] == 0 || placement[logicalCpu] != placement.Sum())
            throw new BackgroundUnavailable("The worker did not run exclusively on the requested logical CPU.");
        if (requireClock && result.StopReason == null && result.ObservedClock == null)
            throw new BackgroundUnavailable("Windows did not return a valid frequency for the measurement window.");
        return new(label, logicalCpu, result, placement, assistant, partial);
    }

    public ParkingBurst[] MeasureParkingBursts() => MeasureParkingBursts(3);

    internal ParkingBurst[] MeasureParkingBursts(int repetitions)
    {
        if (cpus.Length == 0 || cpus.Any(cpu => cpu.Index is < 0 or >= 64))
            throw new BackgroundUnavailable("A readable CPU topology within one processor group is required for the parking test.");
        var bursts = new List<ParkingBurst>(2 * repetitions);
        for (var i = 0; i < repetitions; i++)
        {
            bursts.Add(MeasureParkingBurst(1));
            bursts.Add(MeasureParkingBurst(Math.Min(3, cpus.Length)));
        }
        return bursts.ToArray();
    }

    private ParkingBurst MeasureParkingBurst(int workers)
    {
        const int blocks = 256; // 64 MiB per worker.
        using var ready = new CountdownEvent(workers);
        using var done = new CountdownEvent(workers);
        using var begin = new ManualResetEventSlim(false, 0);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var threads = new List<Thread>(workers);
        var placement = new long[workers][];
        var errors = new Exception?[workers];
        var finishes = new long[workers];
        try
        {
            for (var worker = 0; worker < workers; worker++)
            {
                var index = worker;
                placement[index] = new long[64];
                var thread = new Thread(() =>
                {
                    var initialized = false;
                    try
                    {
                        using var work = new HashWork();
                        ready.Signal();
                        initialized = true;
                        begin.Wait(stop.Token);
                        for (var block = 0; block < blocks; block++)
                        {
                            stop.Token.ThrowIfCancellationRequested();
                            work.Hash(1);
                            placement[index][GetCurrentProcessorNumber()]++;
                        }
                        finishes[index] = Stopwatch.GetTimestamp();
                    }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                    catch (Exception error) { errors[index] = error; }
                    finally
                    {
                        if (!initialized) ready.Signal();
                        done.Signal();
                    }
                }) { IsBackground = true };
                thread.Start();
                threads.Add(thread);
            }
            if (!ready.Wait(TimeSpan.FromSeconds(5), token)) throw new InvalidOperationException("Burst workers did not initialize.");
            if (errors.FirstOrDefault(error => error != null) is { } initError) throw initError;
            Wait(750);
            var peak = CheckThermalGuard();
            var baseline = ParkedMask();
            var first = meter.Read();
            var start = Stopwatch.GetTimestamp();
            begin.Set();
            if (!done.Wait(TimeSpan.FromMilliseconds(900), token))
                throw new BackgroundUnavailable("Fixed burst exceeded its 900 ms measurement budget.");
            var active = meter.Read();
            if (errors.FirstOrDefault(error => error != null) is { } workerError) throw workerError;
            var finish = finishes.Max();
            var captureDelay = Stopwatch.GetElapsedTime(finish).TotalSeconds;
            var snapshots = new List<ParkingSnapshot>(4);
            CaptureParking();
            WaitUntil(finish, 0.10);
            CaptureParking();
            WaitUntil(finish, 0.25);
            var tail250 = meter.Read();
            CaptureParking();
            WaitUntil(finish, 1.0);
            var tail1s = meter.Read();
            CaptureParking();
            WaitUntil(start, 2.0);
            var last = meter.Read();
            var cycleJoules = WindowJoules(first, last, 2, 0.12)
                ?? throw new BackgroundUnavailable("Fixed burst cycle was interrupted.");
            peak = Math.Max(peak, CheckThermalGuard());
            var samples = Enumerable.Range(0, 64).Select(cpu => placement.Sum(counts => counts[cpu])).ToArray();
            var previouslyUnparked = samples.Where((_, cpu) => (baseline & (1UL << cpu)) == 0).Sum();
            return new(workers, workers * blocks * BlockBytes / (1024 * 1024),
                Stopwatch.GetElapsedTime(start, finish).TotalMilliseconds, cycleJoules,
                captureDelay <= 0.05 ? active.JoulesSince(first) : null,
                captureDelay <= 0.05 ? WindowJoules(active, tail250, 0.25, 0.06) : null,
                captureDelay <= 0.05 ? WindowJoules(active, tail1s, 1, 0.12) : null,
                snapshots.ToArray(), samples, peak)
            {
                PreviouslyUnparkedWorkPercent = 100.0 * previouslyUnparked / samples.Sum(),
            };

            void CaptureParking()
            {
                var parked = ParkedMask();
                snapshots.Add(new(Stopwatch.GetElapsedTime(finish).TotalMilliseconds,
                    BitOperations.PopCount(parked), BitOperations.PopCount(baseline & ~parked)));
            }
        }
        finally
        {
            stop.Cancel();
            foreach (var thread in threads) thread.Join();
        }
    }

    private static double? WindowJoules(PackageEnergyMeter.Reading first, PackageEnergyMeter.Reading last,
        double seconds, double tolerance) =>
        last.Time > first.Time && Math.Abs((last.Time - first.Time) * 1e-7 - seconds) <= tolerance
            ? last.JoulesSince(first) : null;

    private ulong ParkedMask()
    {
        var current = CalibrationCores.Read();
        if (current.Length != cpus.Length) throw new InvalidOperationException("The logical CPU topology changed.");
        ulong mask = 0;
        foreach (var cpu in current)
            if (cpu.Parked) mask |= 1UL << cpu.Index;
        return mask;
    }
}
