namespace AutoResearch.PowerTuner.Models;

public sealed record LenovoBatteryCareStatus(
    bool SmartChargeSupported,
    bool SmartChargeEnabled,
    bool SmartChargeLimitActive,
    int? SmartChargeStart,
    int? SmartChargeStop,
    string? UnavailableReason = null)
{
    public bool IsAvailable => UnavailableReason is null;

    public string SmartChargeText => UnavailableReason is { } reason ? $"Smart Charge: unavailable ({reason})"
        : !SmartChargeSupported ? "Smart Charge: unavailable"
        : !SmartChargeEnabled ? "Smart Charge: off"
        : SmartChargeLimitActive ? $"Smart Charge: limit active{ChargeRange(SmartChargeStart, SmartChargeStop)}"
        : "Smart Charge: on (limit inactive)";

    internal static LenovoBatteryCareStatus Unavailable(string reason) =>
        new(false, false, false, null, null, reason);

    private static string ChargeRange(int? start, int? stop) =>
        start is >= 0 && stop is <= 100 && start < stop ? $" ({start}-{stop}%)" : "";
}
