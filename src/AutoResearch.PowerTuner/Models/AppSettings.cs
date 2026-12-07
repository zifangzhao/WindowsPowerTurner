using AutoResearch.PowerTuner.Services;

namespace AutoResearch.PowerTuner.Models;

public sealed class AppSettings
{
    public string? LastTierKey { get; set; }

    public string Watchlist { get; set; } = "Teams.exe, Discord.exe, OneDrive.exe";

    public bool QuietFan { get; set; }

    public bool AutoSourceEnabled { get; set; }

    public string AcTierKey { get; set; } = "high";

    public string BatteryTierKey { get; set; } = "low";

    public bool EfficiencyEnabled { get; set; }

    public bool LaunchAtStartup { get; set; }

    public int SleepRestoreAcMinutes { get; set; } = 30;

    public int SleepRestoreDcMinutes { get; set; } = 15;

    public void Normalize()
    {
        if (!PowerProfileCatalog.DefaultTiers.ContainsKey(AcTierKey))
        {
            AcTierKey = "high";
        }

        if (!PowerProfileCatalog.DefaultTiers.ContainsKey(BatteryTierKey))
        {
            BatteryTierKey = "low";
        }
    }
}
