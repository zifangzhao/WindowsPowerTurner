namespace AutoResearch.PowerTuner.Models;

public sealed record PowerTier(
    string Key,
    string Label,
    double TargetWatts,
    int MinCpuPercent,
    int MaxCpuPercent,
    int StartCpuPercent,
    int Epp,
    int BoostMode,
    int CoolingPolicy,
    int? HeteroPolicy,
    int ShortSchedPolicy,
    int LongSchedPolicy,
    int? MinCoresPercent,
    int? IdleDisable,
    int? ShortThreadArchClassLowerThreshold,
    int? ShortThreadArchClassUpperThreshold,
    int? LongThreadArchClassLowerThreshold,
    int? LongThreadArchClassUpperThreshold,
    IReadOnlyDictionary<string, int>? AdditionalProcessorSettings,
    string Description)
{
    public const int BoostDisabled = 0;
    public const int BoostEfficientEnabled = 3;
    public const int BoostEfficientAggressive = 4;

    public const int CoolingPassive = 0;
    public const int CoolingActive = 1;

    public PowerTier WithTarget(double targetWatts) => this with { TargetWatts = targetWatts };

    public PowerTier WithPowerBudget(double targetWatts)
    {
        var referenceTargetWatts = TargetWatts > 0 ? TargetWatts : targetWatts;
        var ratio = referenceTargetWatts > 0 ? targetWatts / referenceTargetWatts : 1.0;
        ratio = Math.Clamp(ratio, 0.5, 1.5);

        var additional = AdditionalProcessorSettings is null
            ? new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, int>(AdditionalProcessorSettings, StringComparer.OrdinalIgnoreCase);

        var adjustedMinCpuPercent = ClampPercent((int)Math.Round(MinCpuPercent * ratio), 0, 100);
        var adjustedMaxCpuPercent = ClampPercent((int)Math.Round(MaxCpuPercent * ratio), adjustedMinCpuPercent, 100);
        var adjustedStartCpuPercent = ClampPercent((int)Math.Round(StartCpuPercent * ratio), adjustedMinCpuPercent, adjustedMaxCpuPercent);
        int? adjustedMinCoresPercent = MinCoresPercent is null
            ? null
            : ClampPercent((int)Math.Round(MinCoresPercent.Value * ratio), 0, 100);
        var inverseRatio = referenceTargetWatts / targetWatts;
        var adjustedEpp = Epp == 0
            ? 0
            : ClampPercent((int)Math.Round(Epp * inverseRatio), 0, 100);

        ApplyIfPresent(additional, "PROCTHROTTLEMIN1", adjustedMinCpuPercent);
        ApplyIfPresent(additional, "PROCTHROTTLEMIN2", adjustedMinCpuPercent);
        ApplyIfPresent(additional, "PROCTHROTTLEMAX1", adjustedMaxCpuPercent);
        ApplyIfPresent(additional, "PROCTHROTTLEMAX2", adjustedMaxCpuPercent);
        ApplyScaledPercentIfPresent(additional, "CPMINCORES", ratio);
        ApplyScaledPercentIfPresent(additional, "CPMINCORES1", ratio);
        ApplyScaledPercentIfPresent(additional, "CPMAXCORES", ratio);
        ApplyScaledPercentIfPresent(additional, "CPMAXCORES1", ratio);
        ApplyScaledFrequencyCapIfPresent(additional, "PROCFREQMAX", ratio);
        ApplyScaledFrequencyCapIfPresent(additional, "PROCFREQMAX1", ratio);
        ApplyScaledFrequencyCapIfPresent(additional, "PROCFREQMAX2", ratio);
        ApplyScaledPercentIfPresent(additional, "PERFBOOSTPOL", inverseRatio);
        ApplyScaledPercentIfPresent(additional, "PERFBOOSTPOL1", inverseRatio);
        ApplyScaledPercentIfPresent(additional, "PERFBOOSTPOL2", inverseRatio);
        ApplyScaledPercentIfPresent(additional, "PERFEPP1", inverseRatio);
        ApplyScaledPercentIfPresent(additional, "PERFEPP2", inverseRatio);
        ApplyScaledPercentIfPresent(additional, "LATENCYHINTEPP", inverseRatio);
        ApplyScaledPercentIfPresent(additional, "LATENCYHINTEPP1", inverseRatio);
        ApplyScaledPercentIfPresent(additional, "LATENCYHINTEPP2", inverseRatio);

        return this with
        {
            TargetWatts = targetWatts,
            MinCpuPercent = adjustedMinCpuPercent,
            MaxCpuPercent = adjustedMaxCpuPercent,
            StartCpuPercent = adjustedStartCpuPercent,
            Epp = adjustedEpp,
            AdditionalProcessorSettings = additional,
        };
    }

    public PowerTier WithQuietFanBias()
    {
        return this;
    }

    private static int ClampPercent(int value, int min, int max) => Math.Clamp(value, min, max);

    private static void ApplyScaledPercentIfPresent(IDictionary<string, int> settings, string key, double scale)
    {
        if (settings.TryGetValue(key, out var value))
        {
            settings[key] = ClampPercent((int)Math.Round(value * scale), 0, 100);
        }
    }

    private static void ApplyScaledFrequencyCapIfPresent(IDictionary<string, int> settings, string key, double scale)
    {
        if (settings.TryGetValue(key, out var value))
        {
            settings[key] = value == 0
                ? 0
                : Math.Clamp((int)Math.Round(value * scale), 400, 5000);
        }
    }

    private static void ApplyIfPresent(IDictionary<string, int> settings, string key, int? value)
    {
        if (value is not null && settings.ContainsKey(key))
        {
            settings[key] = value.Value;
        }
    }
}
