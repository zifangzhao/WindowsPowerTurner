using System.ComponentModel;
using System.Diagnostics;

namespace AutoResearch.PowerTuner.Services;

internal sealed class PackagePowerSampler : IDisposable
{
    private PackageEnergyMeter? _meter;
    private PackageEnergyMeter.Reading? _previous;
    private long _previousTime;
    private long? _lastFailure;
    private double? _watts;

    public bool IsAvailable => _meter != null;

    public double? Sample()
    {
        var now = Stopwatch.GetTimestamp();
        if (_lastFailure is long failure && Stopwatch.GetElapsedTime(failure, now).TotalMinutes < 5) return null;
        var seconds = Stopwatch.GetElapsedTime(_previousTime, now).TotalSeconds;
        if (_previous.HasValue && seconds < 9) return _watts;

        try
        {
            _meter ??= PackageEnergyMeter.Open();
            var current = _meter.Read();
            _watts = _previous is { } previous && seconds <= 60 ? current.WattsSince(previous, seconds) : null;
            _previous = current;
            _previousTime = Stopwatch.GetTimestamp();
            _lastFailure = null;
            return _watts;
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        {
            Dispose();
            _lastFailure = now;
            return null;
        }
    }

    public void ResetWindow()
    {
        _previous = null;
        _watts = null;
    }

    public void Dispose()
    {
        _meter?.Dispose();
        _meter = null;
        ResetWindow();
    }
}
