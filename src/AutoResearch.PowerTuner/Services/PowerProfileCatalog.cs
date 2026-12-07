using AutoResearch.PowerTuner.Models;

namespace AutoResearch.PowerTuner.Services;

public static class PowerProfileCatalog
{
    public static IReadOnlyDictionary<string, PowerTier> DefaultTiers { get; } =
        new Dictionary<string, PowerTier>(StringComparer.OrdinalIgnoreCase)
        {
            ["high"] = new("high", "High Performance", 3200, 96, 35, 3, PowerOverlay.Performance)
            {
                AllowPerformanceCoreTurbo = true,
            },
            ["mid"] = new("mid", "Balanced", 2900, 99, 75, 3, PowerOverlay.Balanced, 70),
            ["low"] = new("low", "Power Saving", 1600, 70, 95, 0, PowerOverlay.Efficiency, 40, 4, 3),
        };

    private static PowerTier QuietTier { get; } = new(
        "quiet", "Quiet Fan", 2200, 95, 90, 0, PowerOverlay.Efficiency, 70, 4, 4);

    public static PowerTier Resolve(PowerTier tier, bool quietFan) =>
        quietFan && tier.Key != "low" ? QuietTier : tier;
}
