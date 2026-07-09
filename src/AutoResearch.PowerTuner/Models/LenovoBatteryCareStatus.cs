namespace AutoResearch.PowerTuner.Models;

public sealed record LenovoBatteryCareStatus(
    bool IsAvailable,
    bool SmartChargeSupported,
    bool SmartChargeEnabled,
    bool ChargeThresholdSupported,
    bool ChargeThresholdEnabled,
    int? ChargeThresholdStart,
    int? ChargeThresholdStop,
    string Summary);
