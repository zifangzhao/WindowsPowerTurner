namespace AutoResearch.PowerTuner.Models;

public enum PowerOverlay
{
    Balanced,
    Efficiency,
    Performance,
}

public sealed record PowerTier(
    string Key,
    string Label,
    int MaxFrequencyMhz,
    int MaxCpuPercent,
    int Epp,
    int BoostMode,
    PowerOverlay Overlay,
    int MaxCoresPercent = 100,
    int ShortSchedPolicy = 5,
    int LongSchedPolicy = 5)
{
    public bool AllowPerformanceCoreTurbo { get; init; }

    public string PolicySummary
    {
        get
        {
            if (AllowPerformanceCoreTurbo)
            {
                return $"P-core turbo, {MaxCpuPercent}% E-core max state";
            }

            var limit = $"{MaxFrequencyMhz / 1000.0:0.##} GHz requested max";
            if (MaxCpuPercent < 100)
            {
                limit += $", {MaxCpuPercent}% max state";
            }

            return BoostMode == 0 ? $"{limit}, boost off" : limit;
        }
    }
}
