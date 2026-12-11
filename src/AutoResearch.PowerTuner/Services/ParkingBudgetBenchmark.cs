using AutoResearch.PowerTuner.Models;

namespace AutoResearch.PowerTuner.Services;

internal static partial class PowerCalibrationService
{
    internal sealed record ParkingSetup(int OriginalHeadroom, int TestedHeadroom, string OtherCpuIndexes);

    internal static int EarlierHeadroom(int original) => Math.Max(0, original - 15);

    internal static QuickPlan[] ParkingBudgetPlans(QuickPlan[] plans)
    {
        var quiet = plans.Single(plan => plan.Preset?.Tier.Key == "mid" && plan.QuietFan);
        var stock = plans.Single(plan => plan.Preset == null && plan.Mode == PowerOverlay.Efficiency);
        return [quiet, Earlier(quiet), stock, Earlier(stock)];

        static QuickPlan Earlier(QuickPlan plan) => plan with { Label = plan.Label + ": earlier unpark", EarlierUnpark = true };
    }

    private static StrategyFinding DecideParkingBudgets(QuickComparisonReport report)
    {
        if (!report.Completed || !report.StrategyTest || report.PowerSource != "AC" || report.MultiWorkers != 3)
            return new(null, "Inconclusive: the parking comparison needs a completed three-worker AC test.");

        return new(null, Decide(8, quiet: true) + Environment.NewLine + Decide(16, quiet: false));

        string Decide(int watts, bool quiet)
        {
            var rows = report.Trials.Where(t => quiet ? t.Plan.Preset?.Tier.Key == "mid" && t.Plan.QuietFan
                : t.Plan.Preset == null && t.Plan.Mode == PowerOverlay.Efficiency).ToArray();
            var prefix = $"{watts} W ({(quiet ? "Balanced + Quiet Fan" : "Windows Best power efficiency")}): ";
            var controls = rows.Where(t => !t.Plan.EarlierUnpark).OrderBy(t => t.Round).ToArray();
            var variants = rows.Where(t => t.Plan.EarlierUnpark).OrderBy(t => t.Round).ToArray();
            var rounds = Enumerable.Range(1, StrategyRepeats);
            if (!controls.Select(t => t.Round).SequenceEqual(rounds) || !variants.Select(t => t.Round).SequenceEqual(rounds))
                return prefix + "inconclusive; three matched passes are required.";

            string? miss = null;
            double minGain = double.PositiveInfinity;
            foreach (var (control, variant) in controls.Zip(variants))
            {
                var pass = control.Round;
                if (control.Parking is not { } setup || variant.Parking is not { } changed ||
                    setup != controls[0].Parking || setup.OriginalHeadroom != setup.TestedHeadroom ||
                    changed.OriginalHeadroom != setup.OriginalHeadroom || changed.TestedHeadroom != EarlierHeadroom(setup.OriginalHeadroom) ||
                    changed.TestedHeadroom >= setup.TestedHeadroom || changed.OtherCpuIndexes != setup.OtherCpuIndexes)
                    return prefix + $"inconclusive; the CPU policies were not a matched headroom-only pair in pass {pass}.";
                var baseline = ReadStrategyMetrics(control, battery: false);
                var test = ReadStrategyMetrics(variant, battery: false);
                if (baseline?.Multi is not { } a || test?.Multi is not { } b ||
                    Math.Abs(a.StartZoneCelsius - b.StartZoneCelsius) > 5 ||
                    Math.Abs(baseline.BurstStartCelsius - test.BurstStartCelsius) > 5 ||
                    Math.Abs(baseline.BurstMeterSeconds - test.BurstMeterSeconds) > StrategyMeterToleranceSeconds)
                    return prefix + $"inconclusive; pass {pass} lacks valid, temperature-matched workloads.";
                if (a.TailPackageWatts < watts * .95 || a.TailPackageWatts > watts * 1.05)
                    return prefix + $"inconclusive; control used {a.TailPackageWatts:F2} W in pass {pass}, outside the target band.";
                var gain = b.TailGiBPerJoule / a.TailGiBPerJoule - 1;
                minGain = Math.Min(minGain, gain);
                if (b.TailPackageWatts > a.TailPackageWatts)
                    miss ??= $"pass {pass} used {b.TailPackageWatts:F2} W vs {a.TailPackageWatts:F2} W for the control";
                else if (b.TailGiBPerSecond < a.TailGiBPerSecond || b.TailGiBPerJoule < a.TailGiBPerJoule * 1.05)
                    miss ??= $"pass {pass} did not retain throughput and gain at least 5% in GiB/J";
                else if (!MeetsDailyGuardrails(baseline, test, tuning: true))
                    miss ??= $"idle, burst or single-thread performance fell outside the limits in pass {pass}";
            }
            return miss != null ? prefix + "keep current parking; " + miss + "."
                : prefix + $"retest CPHEADROOM {controls[0].Parking!.OriginalHeadroom}% -> {variants[0].Parking!.TestedHeadroom}%; " +
                    $"at least {minGain:P0} more GiB/J without more watts or less throughput in all three passes. Not applied.";
        }
    }
}
