using System.ComponentModel;
using System.IO;
using AutoResearch.PowerTuner.Models;

namespace AutoResearch.PowerTuner.Services;

internal static partial class PowerCalibrationService
{
    internal const int QuickThreadSeconds = 20;
    internal const int QuickIdleSeconds = 15;
    private const int QuickRepeats = 2;

    internal enum QuickComparisonScope { AllPresets, DailyStrategy, BalancedTuning, ParkingBudget }
    internal sealed record QuickPlan(string Label, string Template, PowerOverlay? Mode, Candidate? Preset, bool QuietFan = false)
    {
        public bool EarlierUnpark { get; init; }
    }
    internal sealed record QuickTrial(QuickPlan Plan, int Round, LoadResult? Load, string? Warning)
    {
        public double? CooldownSeconds { get; init; }
        public IdleResult? Idle { get; init; }
        public LoadResult? Single { get; init; }
        public LoadResult? Multi { get; init; }
        public string? IdleWarning { get; init; }
        public string? SingleWarning { get; init; }
        public string? MultiWarning { get; init; }
        public InteractiveResult? Burst { get; init; }
        public string? BurstWarning { get; init; }
        public ParkingSetup? Parking { get; init; }
    }
    internal sealed record QuickComparisonReport(DateTimeOffset Started, string PowerSource, int Workers,
        int Seconds, int Repeats, List<QuickTrial> Trials)
    {
        public bool Completed { get; set; }
        public int IdleSeconds { get; init; }
        public int SingleSeconds { get; init; }
        public int MultiSeconds { get; init; }
        public int MultiWorkers { get; init; }
        public bool StrategyTest { get; init; }
        public bool BalancedTuning { get; init; }
        public bool ParkingBudgetTest { get; init; }
        public int BurstTasks { get; init; }
        public int BurstMiB { get; init; }
        public double BurstCadenceSeconds { get; init; }
        public double BurstTailSeconds { get; init; }
        public StrategyFinding? Decision { get; set; }
    }
    internal sealed record QuickComparisonResult(string ReportPath, QuickComparisonReport Report);
    internal sealed record QuickPoint(double Watts, double Throughput, double? GiBPerJoule = null);
    internal sealed record QuickSeries(QuickPlan Plan, QuickPoint? First, QuickPoint? Tail, int Valid, int Expected, string? Notes,
        double? IdleWatts, double? IdleBatteryWatts, double? IdleBusyPercent, int IdleValid, int IdleBusyRuns,
        QuickPoint? Single, int SingleValid, string? IdleNotes, string? SingleNotes,
        QuickPoint? Multi, int MultiValid, string? MultiNotes,
        double? BurstMillijoules, double? BurstP95Ms, int BurstValid, string? BurstNotes);

    internal static QuickPlan[] QuickPlans(IEnumerable<PowerSchemeInfo> installed, IReadOnlyDictionary<string, PowerTier> saved)
    {
        var available = new HashSet<string>(installed.Select(scheme => scheme.Guid), StringComparer.OrdinalIgnoreCase);
        const string balanced = WindowsPowerService.WindowsBalancedTemplate;
        if (!available.Contains(balanced))
            throw new InvalidOperationException("The Windows Balanced plan is missing. No settings were changed.");

        var plans = new List<QuickPlan>
        {
            new("Windows Best power efficiency", balanced, PowerOverlay.Efficiency, null),
            new("Windows Balanced", balanced, PowerOverlay.Balanced, null),
            new("Windows Best performance", balanced, PowerOverlay.Performance, null),
        };
        foreach (var (template, label) in new[]
        {
            (WindowsPowerService.WindowsPowerSaverTemplate, "Windows Power Saver (plan)"),
            (WindowsPowerService.WindowsHighPerformanceTemplate, "Windows High Performance (plan)"),
        })
            if (available.Contains(template)) plans.Add(new(label, template, null, null));

        foreach (var quiet in new[] { false, true })
            foreach (var key in CpuPlanKeys)
            {
                var tier = PowerProfileCatalog.Resolve(key, quiet, saved);
                var label = $"Turner {tier.Label}" + (quiet ? " + Quiet Fan" : "");
                plans.Add(new(label, balanced, PowerProfileCatalog.WindowsMode(tier, quiet), new(label, tier), quiet));
            }
        return plans.ToArray();
    }

    internal static QuickComparisonResult RunQuickComparison(string stateFolder, string outputFolder,
        IReadOnlyDictionary<string, PowerTier> settings, bool expectedAc, bool includeAllCore, QuickComparisonScope scope,
        Action<string> progress, CancellationToken token)
    {
        using var lease = CalibrationLease.Acquire();
        var dailyStrategy = scope != QuickComparisonScope.AllPresets;
        var balancedTuning = scope == QuickComparisonScope.BalancedTuning;
        var parkingBudget = scope == QuickComparisonScope.ParkingBudget;
        if (parkingBudget && !expectedAc)
            throw new InvalidOperationException("The 8 W / 16 W parking comparison requires AC power. No plans were changed.");
        var installed = new WindowsPowerService().ListSchemes();
        var managed = installed.FirstOrDefault(plan => plan.Name.Equals(WindowsPowerService.ManagedSchemeName, StringComparison.OrdinalIgnoreCase));
        var plans = QuickPlans(installed, settings)
            .Select(plan => plan.Preset != null && managed != null ? plan with { Template = managed.Guid } : plan).ToArray();
        if (parkingBudget) plans = ParkingBudgetPlans(plans);
        else if (balancedTuning) plans = BalancedTuningPlans(plans);
        else if (dailyStrategy) plans = DailyStrategyPlans(plans);
        var source = WindowsPowerService.ReadCalibrationPowerSource();
        if (source.Ac != expectedAc) throw new InvalidOperationException("The power source changed before the test started.");
        using var sourceWatch = new PowerSettingWatch(AcDcPowerSource, source.Ac ? 0 : 1);
        using var saverWatch = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100) ? new PowerSettingWatch(EnergySaverStatus, 0) : null;
        using var effectiveMode = new EffectiveModeWatch();
        if (saverWatch != null) saverWatch.InitialValue.WaitAsync(TimeSpan.FromSeconds(2), token).GetAwaiter().GetResult();
        effectiveMode.RequireAvailable(token);
        CheckSource();

        var cpus = CalibrationCores.Read();
        if (cpus.Length is < 1 or > 64)
            throw new InvalidOperationException("Benchmark requires a readable CPU topology in one processor group.");
        var workers = cpus.Length;
        var multiWorkers = QuickMultiWorkers(workers);
        if (parkingBudget && multiWorkers != 3)
            throw new InvalidOperationException("The parking comparison needs three logical processors for the target workload.");
        if (balancedTuning && multiWorkers == 0)
            throw new InvalidOperationException("Balanced CPU tuning requires at least two logical processors.");
        var runAllCore = includeAllCore && workers > Math.Max(1, multiWorkers);
        var lp = dailyStrategy ? CalibrationCores.FindLowPowerPair(cpus) : [];
        using var meter = PackageEnergyMeter.Open();
        using var thermals = new CalibrationThermals();
        var coolStart = Math.Clamp(thermals.Read().Celsius + 3, 48, 65);
        var idleSeconds = dailyStrategy ? StrategyIdleSeconds : QuickIdleSeconds;
        var repeats = dailyStrategy ? StrategyRepeats : QuickRepeats;
        var report = new QuickComparisonReport(DateTimeOffset.Now, source.Ac ? "AC" : "Battery",
            workers, runAllCore ? QuickThreadSeconds : 0, repeats, [])
        {
            IdleSeconds = idleSeconds, SingleSeconds = QuickThreadSeconds,
            MultiSeconds = multiWorkers > 0 ? QuickThreadSeconds : 0, MultiWorkers = multiWorkers, StrategyTest = dailyStrategy,
            BalancedTuning = balancedTuning, ParkingBudgetTest = parkingBudget,
            BurstTasks = dailyStrategy ? StrategyBurstTasks : 0, BurstMiB = dailyStrategy ? StrategyBurstMiB : 0,
            BurstCadenceSeconds = dailyStrategy ? StrategyBurstCadence : 0, BurstTailSeconds = dailyStrategy ? StrategyBurstTail : 0,
        };
        Directory.CreateDirectory(outputFolder);
        var kind = parkingBudget ? "parking-budget" : balancedTuning ? "balanced-tuning" : dailyStrategy ? "daily-strategy" : "power-plan-comparison";
        var path = Path.Combine(outputFolder, $"{kind}-{report.Started:yyyyMMdd-HHmmss-fff}.json");
        var executionState = SetThreadExecutionState(0x80000003);
        if (executionState == 0) throw new InvalidOperationException("Could not keep the system awake during the test.");
        try
        {
            for (var round = 1; round <= repeats; round++)
                foreach (var plan in QuickTrialOrder(plans, round))
                {
                    CheckSource();
                    progress($"{report.Trials.Count + 1}/{plans.Length * repeats}: {plan.Label} (pass {round}).");
                    var trial = Measure(plan, round);
                    report.Trials.Add(trial);
                    Save(path, report);
                    progress($"Idle: {trial.IdleWarning ?? (trial.Idle is { } idle ? $"{idle.PackageWatts:F2} W" : "unavailable")}; " +
                        $"one worker: {trial.SingleWarning ?? LoadSummary(trial.Single)}.");
                    if (multiWorkers > 0)
                        progress($"{multiWorkers} workers: {trial.MultiWarning ?? LoadSummary(trial.Multi)}.");
                    if (parkingBudget && trial.MultiWarning == null && trial.Multi is { } observed)
                        progress("System core groups (busy / unparked snapshots): " + string.Join("; ", observed.Cores.Select(g =>
                            $"{g.Group} ({g.Count}): {Percent(g.BusyPercent)} / {Percent(100 - g.ParkedPercent)}")));
                    if (dailyStrategy)
                        progress(trial.BurstWarning ?? (trial.Burst is { } burst
                            ? $"Fixed bursts: {burst.PackageMillijoulesPerTask:F0} mJ/task, p95 {burst.P95Ms:F1} ms." : "Fixed bursts unavailable."));
                    if (runAllCore)
                        progress($"All-core: {trial.Warning ?? LoadSummary(trial.Load)}.");
                }
        }
        finally { _ = SetThreadExecutionState(executionState); }
        report.Completed = true;
        if (dailyStrategy) report.Decision = DecideDailyStrategy(report);
        Save(path, report);
        progress("Original power plan and power modes restored.");
        if (report.Decision != null) progress(report.Decision.Summary);
        return new(path, report);

        QuickTrial Measure(QuickPlan plan, int round)
        {
            // Clone stock for Windows rows; start Turner rows from the managed plan if it has peripheral settings.
            using var temporary = WindowsPowerService.CalibrationPlan.ForComparison(stateFolder, plan.Template,
                nativeMode: plan.Mode == null);
            LoadResult? load = null;
            IdleResult? idle = null;
            LoadResult? single = null;
            LoadResult? multi = null;
            InteractiveResult? burst = null;
            string? idleWarning = null, singleWarning = null, multiWarning = null, burstWarning = null;
            double? cooldown = null;
            Func<string?>? policyCheck = null;
            ParkingSetup? parking = null;
            Func<string?>? verifyParking = null;
            var expectedPreset = plan.Preset;
            var nextPolicyCheck = long.MaxValue;
            var benchmark = new CalibrationWorkload(meter, thermals, cpus, lp, StopZoneCelsius, CheckActive, token);
            try
            {
                CheckSource();
                temporary.Activate();
                if (plan.Mode is { } mode) temporary.SetMode(mode, source.Ac);
                benchmark.Wait(2500);
                if (plan.Preset is { } preset)
                {
                    temporary.Apply(preset, source.Ac);
                    benchmark.Wait(2500);
                }
                var cooling = System.Diagnostics.Stopwatch.StartNew();
                benchmark.CoolDown(coolStart);
                benchmark.Wait(3000);
                cooldown = cooling.Elapsed.TotalSeconds;
                CheckActive();
                if (Mismatch() is { } before) return Unavailable($"Requested settings not retained: {before}.");
                if (parkingBudget)
                {
                    (parking, verifyParking) = temporary.PrepareParkingTest(source.Ac, plan.EarlierUnpark);
                    if (plan.EarlierUnpark && expectedPreset != null)
                        expectedPreset = expectedPreset with { Tier = expectedPreset.Tier with { ParkingHeadroomPercent = parking.TestedHeadroom } };
                    progress($"CPHEADROOM: {parking.OriginalHeadroom}% -> {parking.TestedHeadroom}% on the temporary plan.");
                    benchmark.Wait(2500);
                }
                idleWarning = MeasureStage(() => { idle = benchmark.MeasureIdle(idleSeconds, trackAssistantCpu: true); return null; });
                if (dailyStrategy) burstWarning = MeasureStage(() =>
                {
                    burst = benchmark.MeasureStrategyBursts();
                    return null;
                }, coolFirst: true);
                foreach (var count in round == 2 && multiWorkers > 0 ? new[] { multiWorkers, 1 } : new[] { 1, multiWorkers })
                {
                    if (count == 0) continue;
                    if (count == 1) singleWarning = MeasureThreads(1, out single);
                    else multiWarning = MeasureThreads(count, out multi);
                }
                var warning = runAllCore ? MeasureThreads(workers, out load) : null;
                return Trial(warning);
            }
            catch (Exception error) when (error is CalibrationWorkload.ThermalStop or CalibrationWorkload.InvalidEnergySample or CalibrationWorkload.BackgroundUnavailable
                or Win32Exception)
            {
                return Unavailable(error.Message);
            }

            string? MeasureThreads(int count, out LoadResult? result)
            {
                LoadResult? measured = null;
                var warning = MeasureStage(() =>
                {
                    measured = benchmark.MeasureLoad(count, QuickThreadSeconds);
                    return measured.StopReason;
                }, coolFirst: true);
                result = measured;
                return warning;
            }

            string? MeasureStage(Func<string?> measure, bool coolFirst = false)
            {
                try
                {
                    if (coolFirst) benchmark.CoolDown(coolStart);
                    CheckActive();
                    if (Mismatch() is { } start) return $"Requested settings not retained: {start}.";
                    if (verifyParking?.Invoke() is { } changed) return $"Requested settings not retained: {changed}.";
                    var verifyStock = verifyParking ?? (plan.Preset == null || dailyStrategy ? temporary.WatchCpuIndexes(source.Ac) : null);
                    var revision = effectiveMode.Revision;
                    if (dailyStrategy)
                    {
                        policyCheck = CheckPolicy;
                        nextPolicyCheck = Environment.TickCount64 + 5000;
                    }
                    return measure() ?? verifyStock?.Invoke() ?? (Mismatch() is { } end ? $"Settings changed: {end}."
                        : effectiveMode.Revision != revision ? "The effective Windows mode changed during the sample." : null);

                    string? CheckPolicy() => verifyStock?.Invoke() ?? Mismatch() ??
                        (effectiveMode.Revision != revision ? "effective Windows mode changed" : null);
                }
                catch (Exception error) when (error is CalibrationWorkload.ThermalStop or CalibrationWorkload.InvalidEnergySample or CalibrationWorkload.BackgroundUnavailable
                    or Win32Exception) { return error.Message; }
                finally { policyCheck = null; }
            }

            QuickTrial Unavailable(string warning)
            {
                idleWarning = singleWarning = warning;
                if (multiWorkers > 0) multiWarning = warning;
                if (dailyStrategy) burstWarning = warning;
                return Trial(runAllCore ? warning : null);
            }

            QuickTrial Trial(string? warning) => new(plan, round, load, warning)
            {
                CooldownSeconds = cooldown, Idle = idle, Single = single, IdleWarning = idleWarning, SingleWarning = singleWarning,
                Multi = multi, MultiWarning = multiWarning,
                Burst = burst, BurstWarning = burstWarning, Parking = parking,
            };

            void CheckActive()
            {
                CheckSource();
                temporary.VerifyActive();
                if (policyCheck != null && Environment.TickCount64 >= nextPolicyCheck)
                {
                    nextPolicyCheck = Environment.TickCount64 + 5000;
                    if (policyCheck() is { } changed)
                        throw new CalibrationWorkload.BackgroundUnavailable($"Policy changed during the sample: {changed}.");
                }
            }

            // Native legacy plans have no slider-mode target; check that the active plan and its indexes stay in place.
            string? Mismatch() => plan.Mode is not { } selected ? null
                : (expectedPreset is { } candidate
                    ? temporary.Mismatch(candidate, selected, source.Ac)
                    : temporary.ModeMismatch(selected, source.Ac))
                ?? effectiveMode.Mismatch(selected, requireEvidence: true);
        }

        void CheckSource()
        {
            token.ThrowIfCancellationRequested();
            var current = WindowsPowerService.ReadCalibrationPowerSource();
            if (current.Ac != source.Ac || sourceWatch.Changed)
                throw new InvalidOperationException("Power source changed during the test. Results from different sources are not combined.");
            if (current.EnergySaver || saverWatch?.Changed == true)
                throw new InvalidOperationException("Turn Windows Energy Saver off for the entire comparison.");
            if (!source.Ac && current.BatteryPercent is < 25 or > 100)
                throw new InvalidOperationException("The battery comparison requires at least 25% charge.");
        }
    }

    internal static int QuickMultiWorkers(int logicalProcessors) => logicalProcessors >= 2 ? Math.Min(3, logicalProcessors) : 0;

    private static string Percent(double? value) => value is double v ? $"{v:F0}%" : "n/a";

    private static string LoadSummary(LoadResult? load) => load is { } result
        ? $"{result.TailGiBPerSecond:F2} GiB/s at {result.TailPackageWatts:F2} W, {result.TailGiBPerJoule:F3} GiB/J in the final 10 s"
        : "unavailable";

    internal static QuickSeries[] SummarizeQuickComparison(QuickComparisonReport report) =>
        report.Trials.GroupBy(trial => trial.Plan.Label).Select(group =>
        {
            var valid = CompleteLoads(group.Select(trial => (trial.Load, trial.Warning)), report.Seconds)
                .Where(load => Positive(load.FirstPackageWatts) && Positive(load.FirstGiBPerSecond)).ToArray();
            var idle = group.Where(trial => trial.IdleWarning == null && trial.Idle is { } reading && Positive(reading.PackageWatts))
                .Select(trial => trial.Idle!).ToArray();
            var single = CompleteLoads(group.Select(trial => (trial.Single, trial.SingleWarning)), report.SingleSeconds);
            var multi = CompleteLoads(group.Select(trial => (trial.Multi, trial.MultiWarning)), report.MultiSeconds);
            var bursts = group.Where(trial => trial.BurstWarning == null && trial.Burst is { } point &&
                Positive(point.PackageMillijoulesPerTask) && Positive(point.P95Ms)).Select(trial => trial.Burst!).ToArray();
            return new QuickSeries(group.First().Plan,
                valid.Length == 0 ? null : new(valid.Average(load => load.FirstPackageWatts), valid.Average(load => load.FirstGiBPerSecond)),
                TailPoint(valid),
                valid.Length, report.Repeats, Notes(group.Select(trial => trial.Warning ?? trial.Load?.StopReason)),
                idle.Average(reading => (double?)reading.PackageWatts),
                idle.All(reading => reading.BatteryWatts.HasValue) ? idle.Average(reading => reading.BatteryWatts) : null,
                idle.Average(reading => reading.CpuBusyPercent), idle.Length, idle.Count(reading => reading.CpuBusyPercent is null or > 2),
                TailPoint(single),
                single.Length, Notes(group.Select(trial => trial.IdleWarning)),
                Notes(group.Select(trial => trial.SingleWarning ?? trial.Single?.StopReason)),
                TailPoint(multi), multi.Length, Notes(group.Select(trial => trial.MultiWarning ?? trial.Multi?.StopReason)),
                bursts.Average(point => (double?)point.PackageMillijoulesPerTask),
                bursts.Average(point => (double?)point.P95Ms), bursts.Length, Notes(group.Select(trial => trial.BurstWarning)));
        }).ToArray();

    private static LoadResult[] CompleteLoads(IEnumerable<(LoadResult? Load, string? Warning)> trials, int seconds) =>
        seconds == 0 ? [] : trials.Where(trial => trial.Warning == null && trial.Load is { StopReason: null } load &&
            load.SecondsCompleted == seconds && Positive(load.TailPackageWatts) && Positive(load.TailGiBPerSecond) &&
            Positive(load.TailGiBPerJoule)).Select(trial => trial.Load!).ToArray();

    private static QuickPoint? TailPoint(LoadResult[] loads)
    {
        if (loads.Length == 0) return null;
        var work = loads.Sum(load => load.TailGiBPerSecond);
        // Each complete sample uses the same final window; sum work and joules instead of averaging their ratios.
        return new(loads.Average(load => load.TailPackageWatts), work / loads.Length,
            work / loads.Sum(load => load.TailGiBPerSecond / load.TailGiBPerJoule));
    }

    private static string? Notes(IEnumerable<string?> messages)
    {
        var notes = messages.OfType<string>().Distinct().ToArray();
        return notes.Length == 0 ? null : string.Join(" ", notes);
    }

    private static bool Positive(double value) => double.IsFinite(value) && value > 0;
}
