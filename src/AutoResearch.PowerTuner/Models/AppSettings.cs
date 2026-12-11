namespace AutoResearch.PowerTuner.Models;

public sealed class AppSettings
{
    public string? LastTierKey { get; set; }

    public string Watchlist { get; set; } = "Teams.exe, Discord.exe, OneDrive.exe";

    public bool QuietFan { get; set; }

    public bool EfficiencyEnabled { get; set; }

    public bool LaunchAtStartup { get; set; }

    public bool PowerTelemetryEnabled { get; set; } = true;

    public Dictionary<string, PowerTier> CpuPlans { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public PowerTier? LastAppliedCpuPlan { get; set; }
}
