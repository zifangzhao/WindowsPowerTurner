using System.IO;
using System.Text.Json;

namespace AutoResearch.PowerTuner.Services;

internal static partial class PowerCalibrationService
{
    internal sealed record CoreBenchmarkResult(string ReportPath, bool Ac, CpuCurveSample[] Curve, int Compared, int Requested);

    internal static CoreBenchmarkResult RunCoreBenchmark(string stateFolder, string outputFolder, bool expectedAc,
        Action<string> progress, CancellationToken token)
    {
        Directory.CreateDirectory(outputFolder);
        var path = Path.Combine(outputFolder, $"core-benchmark-{DateTimeOffset.Now:yyyyMMdd-HHmmss-fff}.json");
        Report? measured = null;
        RunPhase(stateFolder, quietFan: false, rounds: 2, idleSeconds: 20, loadSeconds: 30, CalibrationMode.FullClockSweep,
            progress, token, report => { measured = report; Save(path, report); }, expectedAc: expectedAc, benchmarkSweep: true);
        var result = SummarizeCoreBenchmark(path, measured!);
        Save(CoreBenchmarkPath(outputFolder, result.Ac), result);
        return result;
    }

    private static CoreBenchmarkResult SummarizeCoreBenchmark(string path, Report report)
    {
        const int repeats = 2;
        var groups = report.Trials.GroupBy(trial => trial.Candidate.Id).ToArray();
        var samples = groups.Select(group => group
                .Where(trial => trial.Warning == null && trial.Curve is { Count: 1 } &&
                    trial.Curve[0].Load is { StopReason: null, SecondsCompleted: 12 } load &&
                    Positive(load.TailPackageWatts) && Positive(load.TailGiBPerSecond) && Positive(load.TailGiBPerJoule) &&
                    CurvePointProblem(trial.Curve[0], trial.Candidate.Tier.MaxFrequencyMhz) == null)
                .ToArray())
            .Where(trials => trials.Length == repeats && trials.Select(trial => trial.Round).Distinct().Count() == repeats &&
                trials.Max(Frequency) - trials.Min(Frequency) <= ClockToleranceMhz)
            .ToArray();
        var curve = samples.SelectMany(pair => pair.Select(trial =>
        {
            var point = trial.Curve![0];
            var load = point.Load;
            return new CpuCurveSample(point.Core, trial.Candidate.Tier.MaxFrequencyMhz, trial.Candidate.Tier.Epp,
                Frequency(trial), load.TailPackageWatts, load.TailGiBPerSecond, load.TailGiBPerJoule);
        })).ToArray();
        return new(path, report.Ac, curve, samples.Length, groups.Length);

        static double Frequency(Trial trial) => trial.Curve![0].Load.ObservedClock!.Megahertz;
    }

    internal static CoreBenchmarkResult? LoadCoreBenchmark(string folder, bool ac)
    {
        try
        {
            var path = CoreBenchmarkPath(folder, ac);
            return File.Exists(path) ? JsonSerializer.Deserialize<CoreBenchmarkResult>(File.ReadAllText(path)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private static string CoreBenchmarkPath(string folder, bool ac) => Path.Combine(folder, $"core-benchmark-latest-{(ac ? "ac" : "battery")}.json");
}
