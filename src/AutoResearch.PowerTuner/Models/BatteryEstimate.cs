namespace AutoResearch.PowerTuner.Models;

public sealed record BatteryEstimate(
    bool IsAvailable,
    bool? IsOnAcPower,
    bool IsCharging,
    bool HasBattery,
    int? Percentage,
    TimeSpan? RemainingTime,
    double? BatteryRateWatts,
    string Summary);
