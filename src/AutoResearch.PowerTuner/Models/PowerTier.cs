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
    public int PerformanceCoreMaxFrequencyMhz { get; init; }
    public bool SeparatePerformanceCoreFrequency { get; init; }
    public int MinCpuPercent { get; init; } = 5;
    public int? PerformanceCoreEpp { get; init; }
    public int? ParkingHeadroomPercent { get; init; }
    public int? UnparkPolicy { get; init; }
    public int? UnparkDelay { get; init; }
    public int? HeterogeneousUnparkDelay { get; init; }
    public int? ReparkDelay { get; init; }
    public int? HeterogeneousReparkDelay { get; init; }
    internal bool ConsolidateCores { get; init; }
    internal int EffectivePCoreFrequency => SeparatePerformanceCoreFrequency || AllowPerformanceCoreTurbo ||
        PerformanceCoreMaxFrequencyMhz > 0 ? PerformanceCoreMaxFrequencyMhz : MaxFrequencyMhz;

    public string PolicySummary
    {
        get
        {
            var stateLimit = MaxCpuPercent < 100
                ? $", {MaxCpuPercent}% {(AllowPerformanceCoreTurbo ? "E-core " : "")}max state"
                : "";
            if (PerformanceCoreMaxFrequencyMhz > 0)
                return $"{PerformanceCoreMaxFrequencyMhz / 1000.0:0.##} GHz P / " +
                    (MaxFrequencyMhz == 0 ? "uncapped E" : $"{MaxFrequencyMhz / 1000.0:0.##} GHz E requested") + stateLimit;
            if (SeparatePerformanceCoreFrequency || AllowPerformanceCoreTurbo)
                return MaxFrequencyMhz == 0 ? $"No clock ceiling requested{stateLimit}"
                    : $"P-core uncapped, {MaxFrequencyMhz / 1000.0:0.##} GHz E requested{stateLimit}";

            if (MaxFrequencyMhz == 0) return $"No clock ceiling requested{stateLimit}";

            var limit = $"{MaxFrequencyMhz / 1000.0:0.##} GHz requested max{stateLimit}";
            return BoostMode == 0 ? $"{limit}, boost off" : limit;
        }
    }
}
