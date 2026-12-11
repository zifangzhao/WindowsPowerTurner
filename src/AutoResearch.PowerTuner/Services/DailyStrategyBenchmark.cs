using AutoResearch.PowerTuner.Models;

namespace AutoResearch.PowerTuner.Services;

internal static partial class PowerCalibrationService
{
    internal const int StrategyIdleSeconds = 45;
    internal const int StrategyRepeats = 3;
    internal const int StrategyBurstTasks = 24;
    internal const int StrategyBurstMiB = 32;
    internal const double StrategyBurstCadence = 0.75;
    internal const double StrategyBurstTail = 2;
    internal const double StrategyMeterToleranceSeconds = 0.12;
    internal const string TurnerBalancedControl = "Turner Balanced";

    internal sealed record StrategyFinding(QuickPlan? Candidate, string Summary);

    internal static QuickPlan[] DailyStrategyPlans(QuickPlan[] plans)
    {
        var control = plans.Single(plan => plan.Preset?.Tier.Key == "mid" && !plan.QuietFan);
        var daily = plans.Where(plan => plan.Preset?.Tier.Key == "mid" ||
            (plan.Preset == null && plan.Mode is PowerOverlay.Balanced or PowerOverlay.Efficiency)).ToList();
        foreach (var stock in plans.Where(plan => plan.Preset == null && plan.Mode != null && plan.Mode != control.Mode))
        {
            // Keep the requested CPU policy and managed-plan template identical to the control.
            daily.Add(control with { Label = $"Turner Balanced with {stock.Label}", Mode = stock.Mode });
        }
        return daily.ToArray();
    }

    internal static QuickPlan[] BalancedTuningPlans(QuickPlan[] plans)
    {
        var control = plans.Single(plan => plan.Preset?.Tier.Key == "mid" && !plan.QuietFan);
        var preset = control.Preset!;
        var tier = preset.Tier;
        const int limit = 96;
        var pMax = tier.AllowPerformanceCoreTurbo ? 100 : tier.MaxCpuPercent;
        if (tier.MinCpuPercent > limit || (tier.MaxCpuPercent <= limit && pMax <= limit))
            throw new InvalidOperationException("Balanced CPU tuning needs a minimum state at or below 96% and at least one CPU class above 96%. No settings were changed.");

        var cases = plans.Where(plan => plan.Preset?.Tier.Key == "mid" ||
            (plan.Preset == null && plan.Mode == PowerOverlay.Efficiency)).ToList();
        var capped = tier with { MaxCpuPercent = Math.Min(tier.MaxCpuPercent, limit) };
        if (tier.MaxCpuPercent > limit)
            Add("Balanced: E-class 96%, P unchanged", pMax);
        if (pMax > limit)
            Add("Balanced: P and E classes at most 96%", limit);
        return cases.ToArray();

        void Add(string label, int pState) => cases.Add(control with
        {
            Label = label,
            Preset = preset with { Id = label, Tier = capped, PerformanceClassMaxPercent = pState },
        });
    }

    internal static IEnumerable<QuickPlan> QuickTrialOrder(QuickPlan[] plans, int round) => round switch
    {
        2 => plans.Reverse(),
        3 => plans.Skip(plans.Length / 2).Concat(plans.Take(plans.Length / 2)),
        _ => plans,
    };

    internal sealed record StrategyMetrics(double IdlePower, double BurstMillijoules, double BurstP95Ms, double SingleRate,
        double BurstMeterSeconds, double BurstStartCelsius, LoadResult? Multi);

    internal static StrategyMetrics? ReadStrategyMetrics(QuickTrial trial, bool battery)
    {
        if (trial.IdleWarning != null || trial.BurstWarning != null || trial.SingleWarning != null ||
            trial.Idle is not { CpuBusyPercent: >= 0 and <= 2 } idle ||
            trial.Burst is not { MeterSeconds: double meterSeconds, StartZoneCelsius: double startCelsius } burst ||
            trial.Single is not { StopReason: null, SecondsCompleted: QuickThreadSeconds } single) return null;
        var idlePower = battery ? idle.BatteryWatts : idle.PackageWatts;
        var multi = trial.MultiWarning == null && trial.Multi is { StopReason: null, SecondsCompleted: QuickThreadSeconds } load &&
            Positive(load.TailGiBPerSecond) && Positive(load.TailGiBPerJoule) && Positive(load.TailPackageWatts) &&
            double.IsFinite(load.StartZoneCelsius) ? load : null;
        const double expected = StrategyBurstTasks * StrategyBurstCadence + StrategyBurstTail;
        return idlePower is double watts && Positive(watts) && Positive(burst.PackageMillijoulesPerTask) &&
            Positive(burst.P95Ms) && Positive(single.TailGiBPerSecond) && double.IsFinite(startCelsius) &&
            Math.Abs(meterSeconds - expected) <= StrategyMeterToleranceSeconds
            ? new(watts, burst.PackageMillijoulesPerTask, burst.P95Ms, single.TailGiBPerSecond, meterSeconds, startCelsius, multi) : null;
    }

    internal static bool MeetsDailyGuardrails(StrategyMetrics baseline, StrategyMetrics test, bool tuning) =>
        Math.Abs(test.BurstMeterSeconds - baseline.BurstMeterSeconds) <= StrategyMeterToleranceSeconds &&
        Math.Abs(test.BurstStartCelsius - baseline.BurstStartCelsius) <= 5 &&
        test.BurstMillijoules <= baseline.BurstMillijoules * (tuning ? 1.05 : 0.95) &&
        test.BurstP95Ms <= baseline.BurstP95Ms * 1.10 &&
        test.SingleRate >= baseline.SingleRate * 0.90 &&
        test.IdlePower <= baseline.IdlePower * 1.05;

    private static bool MeetsBalancedTuningGuardrails(LoadResult baseline, LoadResult test) =>
        Math.Abs(test.StartZoneCelsius - baseline.StartZoneCelsius) <= 5 &&
        test.TailGiBPerSecond >= baseline.TailGiBPerSecond * 0.95 &&
        test.TailGiBPerJoule >= baseline.TailGiBPerJoule * 1.05;

    internal static StrategyFinding DecideDailyStrategy(QuickComparisonReport report)
    {
        if (report.ParkingBudgetTest) return DecideParkingBudgets(report);
        var battery = report.PowerSource == "Battery";
        var tuning = report.BalancedTuning;
        var workloads = tuning ? "idle, burst, single-thread, and multithread" : "idle, burst, and single-thread";
        var groups = report.Trials.GroupBy(trial => trial.Plan.Label).ToArray();
        if (!report.Completed || !report.StrategyTest ||
            !TryRepeats(groups.FirstOrDefault(group => group.Key == TurnerBalancedControl), out var baseline))
            return new(null, $"Inconclusive: Turner Balanced needs {StrategyRepeats} valid {workloads} passes.");

        var tested = groups.Where(group => group.Key != TurnerBalancedControl &&
                (!tuning || group.First().Plan.Preset?.PerformanceClassMaxPercent != null))
            .Select(group =>
            {
                if (!TryRepeats(group, out var measured)) return (Plan: (QuickPlan?)null, Eligible: false, Gain: 0.0);
                var pairs = baseline.Zip(measured).ToArray();
                return (Plan: (QuickPlan?)group.First().Plan,
                    Eligible: pairs.All(pair => MeetsDailyGuardrails(pair.First, pair.Second, tuning) &&
                        (!tuning || MeetsBalancedTuningGuardrails(pair.First.Multi!, pair.Second.Multi!))),
                    Gain: pairs.Min(pair => tuning ? pair.Second.Multi!.TailGiBPerJoule / pair.First.Multi!.TailGiBPerJoule - 1
                        : 1 - pair.Second.BurstMillijoules / pair.First.BurstMillijoules));
            }).Where(item => item.Plan != null).ToArray();
        var winner = tested.Where(item => item.Eligible).OrderByDescending(item => item.Gain).FirstOrDefault();
        if (winner.Plan == null)
            return new(null, tested.Length == 0
                ? $"Inconclusive: no alternative has three valid {workloads} passes."
                : tuning ? "No clear Balanced upgrade: no CPU variant met the idle, burst, single-thread, and multithread targets in all three passes."
                : "No clear improvement over Turner Balanced: no setting met the energy, idle, response and test-condition limits in all three passes.");

        if (tuning)
            return new(winner.Plan, $"Balanced CPU candidate to retest: {winner.Plan.Label}. Multithread GiB/J improved by at least {winner.Gain:P0} " +
                "and throughput stayed at or above 95% of saved Balanced in every pass. Short-task energy and latency, idle draw, and single-thread speed stayed within limits. No settings were applied.");

        return new(winner.Plan, $"Daily-use candidate to retest: {winner.Plan.Label}. It saved at least {winner.Gain:P0} package energy per short task in every pass " +
            $"without a material loss in responsiveness, single-thread speed, or idle {(battery ? "battery" : "package")} power. " +
            "Check multithread results separately. No settings were applied.");

        bool TryRepeats(IEnumerable<QuickTrial>? group, out StrategyMetrics[] metrics)
        {
            metrics = [];
            var trials = group?.OrderBy(trial => trial.Round).ToArray();
            if (trials == null || !trials.Select(trial => trial.Round).SequenceEqual(Enumerable.Range(1, StrategyRepeats))) return false;
            metrics = trials.Select(trial => ReadStrategyMetrics(trial, battery)).OfType<StrategyMetrics>().ToArray();
            return metrics.Length == StrategyRepeats && (!tuning || metrics.All(metric => metric.Multi != null));
        }
    }
}
