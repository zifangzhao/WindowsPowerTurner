using AutoResearch.PowerTuner.Models;

namespace AutoResearch.PowerTuner.Services;

public static class PowerProfileCatalog
{
    internal static PowerTier PreviousPowerSaving { get; } =
        new("low", "Power Saving", 1500, 64, 95, 0, PowerOverlay.Efficiency, 50, 4, 4);

    public static IReadOnlyDictionary<string, PowerTier> DefaultTiers { get; } =
        new Dictionary<string, PowerTier>(StringComparer.OrdinalIgnoreCase)
        {
            // Short and long are Windows thread classifications, not app-controlled phases.
            ["high"] = new("high", "High Performance", 3200, 100, 35, 3, PowerOverlay.Performance,
                ShortSchedPolicy: 2, LongSchedPolicy: 3)
            {
                AllowPerformanceCoreTurbo = true,
            },
            // The AC core sweep found an E-core efficiency plateau at 2.5-3.0 GHz and a P-core knee near the 3.5 GHz request.
            ["mid"] = new("mid", "Balanced", 3000, 100, 60, 3, PowerOverlay.Efficiency,
                ShortSchedPolicy: 4, LongSchedPolicy: 3)
            {
                AllowPerformanceCoreTurbo = true,
                PerformanceCoreMaxFrequencyMhz = 3500,
            },
            ["low"] = PreviousPowerSaving with
            {
                MaxFrequencyMhz = 2500,
                PerformanceCoreMaxFrequencyMhz = 2200,
                MinCpuPercent = 0,
                MaxCpuPercent = 100,
                MaxCoresPercent = 25,
                Epp = 80,
                BoostMode = 3,
                ShortSchedPolicy = 3,
                LongSchedPolicy = 3,
                ConsolidateCores = true,
            },
        };

    // Keep Quiet High distinct from Balanced so changes to the latter's P ceiling don't lower Quiet High.
    private static PowerTier QuietHigh { get; } = new("high", DefaultTiers["high"].Label, 3000, 100, 45, 3,
        PowerOverlay.Performance, ShortSchedPolicy: 4, LongSchedPolicy: 3)
    {
        AllowPerformanceCoreTurbo = true,
        PerformanceCoreMaxFrequencyMhz = 3700,
    };

    private static PowerTier QuietBalanced { get; } = DefaultTiers["mid"] with
    {
        MaxFrequencyMhz = 2800,
    };

    internal static PowerTier ForMode(PowerTier tier, bool quietFan) => quietFan
        ? tier.Key switch
        {
            "high" => QuietHigh,
            "mid" => QuietBalanced,
            _ => tier,
        }
        : tier;

    internal static string SettingsKey(string key, bool quietFan) => quietFan && key != "low" ? key + ":quiet" : key;

    internal static PowerOverlay WindowsMode(PowerTier tier, bool quietFan) => quietFan ? PowerOverlay.Efficiency : tier.Overlay;

    internal static PowerOverlay SavedMode(PowerTier preset, PowerTier edited) =>
        preset.Key == "low" && edited.Overlay == PowerOverlay.Balanced ? PowerOverlay.Balanced : preset.Overlay;

    internal static PowerTier Resolve(string key, bool quietFan, IReadOnlyDictionary<string, PowerTier>? settings)
    {
        var preset = ForMode(DefaultTiers[key], quietFan);
        return settings != null && settings.TryGetValue(SettingsKey(key, quietFan), out var edited) && IsValid(edited)
            ? edited with { Key = preset.Key, Label = preset.Label, Overlay = SavedMode(preset, edited), ConsolidateCores = preset.ConsolidateCores }
            : preset;
    }

    internal static bool IsValid(PowerTier? tier) => tier is
    {
        MaxFrequencyMhz: >= 0 and <= 10000, PerformanceCoreMaxFrequencyMhz: >= 0 and <= 10000,
        MinCpuPercent: >= 0 and <= 100, MaxCpuPercent: >= 1 and <= 100, Epp: >= 0 and <= 100,
        PerformanceCoreEpp: null or >= 0 and <= 100,
        BoostMode: >= 0 and <= 6, MaxCoresPercent: >= 1 and <= 100,
        ShortSchedPolicy: >= 0 and <= 5, LongSchedPolicy: >= 0 and <= 5,
        ParkingHeadroomPercent: null or >= 0 and <= 100, UnparkPolicy: null or >= 0 and <= 3,
        UnparkDelay: null or >= 1 and <= 100, HeterogeneousUnparkDelay: null or >= 1 and <= 100,
        ReparkDelay: null or >= 1 and <= 100, HeterogeneousReparkDelay: null or >= 1 and <= 100,
    } && tier.MinCpuPercent <= tier.MaxCpuPercent;
}
