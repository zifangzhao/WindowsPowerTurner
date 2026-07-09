using System.Globalization;

namespace AutoResearch.PowerTuner.Models;

public sealed record StartupRequest(
    string? TierKey = null,
    double? TierTargetWatts = null,
    bool EnableEfficiency = false,
    string? Watchlist = null,
    bool QuietFan = false,
    bool AutoSourceEnabled = false,
    string? AutoSourceAcTier = null,
    string? AutoSourceBatteryTier = null,
    bool StartMinimized = false)
{
    public static StartupRequest Parse(IReadOnlyList<string> args)
    {
        string? tierKey = null;
        double? tierTargetWatts = null;
        var enableEfficiency = false;
        string? watchlist = null;
        var quietFan = false;
        var autoSource = false;
        string? autoAc = null;
        string? autoBattery = null;
        var startMinimized = false;

        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--startup-tier" when i + 1 < args.Count:
                    tierKey = args[++i];
                    break;
                case "--startup-tier-watts" when i + 1 < args.Count &&
                                                double.TryParse(args[++i], NumberStyles.Float, CultureInfo.InvariantCulture, out var watts):
                    tierTargetWatts = watts;
                    break;
                case "--startup-enable-efficiency":
                    enableEfficiency = true;
                    break;
                case "--startup-watchlist" when i + 1 < args.Count:
                    watchlist = args[++i];
                    break;
                case "--startup-quiet-fan":
                    quietFan = true;
                    break;
                case "--startup-auto-source":
                    autoSource = true;
                    break;
                case "--startup-ac-tier" when i + 1 < args.Count:
                    autoAc = args[++i];
                    break;
                case "--startup-battery-tier" when i + 1 < args.Count:
                    autoBattery = args[++i];
                    break;
                case "--startup-minimized":
                    startMinimized = true;
                    break;
            }
        }

        return new StartupRequest(
            tierKey,
            tierTargetWatts,
            enableEfficiency,
            watchlist,
            quietFan,
            autoSource,
            autoAc,
            autoBattery,
            startMinimized);
    }

    public IReadOnlyList<string> ToArguments()
    {
        var args = new List<string>();

        if (!string.IsNullOrWhiteSpace(TierKey))
        {
            args.Add("--startup-tier");
            args.Add(TierKey);
        }

        if (TierTargetWatts is not null)
        {
            args.Add("--startup-tier-watts");
            args.Add(TierTargetWatts.Value.ToString("0.##", CultureInfo.InvariantCulture));
        }

        if (EnableEfficiency)
        {
            args.Add("--startup-enable-efficiency");
        }

        if (!string.IsNullOrWhiteSpace(Watchlist))
        {
            args.Add("--startup-watchlist");
            args.Add(Watchlist);
        }

        if (QuietFan)
        {
            args.Add("--startup-quiet-fan");
        }

        if (AutoSourceEnabled)
        {
            args.Add("--startup-auto-source");
        }

        if (!string.IsNullOrWhiteSpace(AutoSourceAcTier))
        {
            args.Add("--startup-ac-tier");
            args.Add(AutoSourceAcTier);
        }

        if (!string.IsNullOrWhiteSpace(AutoSourceBatteryTier))
        {
            args.Add("--startup-battery-tier");
            args.Add(AutoSourceBatteryTier);
        }

        if (StartMinimized)
        {
            args.Add("--startup-minimized");
        }

        return args;
    }
}
