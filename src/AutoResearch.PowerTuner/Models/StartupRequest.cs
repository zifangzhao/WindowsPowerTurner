namespace AutoResearch.PowerTuner.Models;

public sealed record StartupRequest(
    string? TierKey = null,
    bool EnableEfficiency = false,
    string? Watchlist = null,
    bool QuietFan = false,
    bool StartMinimized = false)
{
    public static StartupRequest Parse(IReadOnlyList<string> args)
    {
        string? tierKey = null;
        var enableEfficiency = false;
        string? watchlist = null;
        var quietFan = false;
        var startMinimized = false;

        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--startup-tier" when i + 1 < args.Count:
                    tierKey = args[++i];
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
                case "--startup-minimized":
                    startMinimized = true;
                    break;
            }
        }

        return new StartupRequest(
            tierKey,
            enableEfficiency,
            watchlist,
            quietFan,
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

        if (StartMinimized)
        {
            args.Add("--startup-minimized");
        }

        return args;
    }
}
