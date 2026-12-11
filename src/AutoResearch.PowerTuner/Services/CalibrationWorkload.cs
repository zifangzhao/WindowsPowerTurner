using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using static AutoResearch.PowerTuner.Services.PowerCalibrationService;

namespace AutoResearch.PowerTuner.Services;

internal sealed partial class CalibrationWorkload(PackageEnergyMeter meter, CalibrationThermals thermals,
    CalibrationCores.Cpu[] cpus, int[] lowPowerPair, double stopCelsius, Action checkSource, CancellationToken token)
{
    private const int BlockBytes = 256 * 1024;
    private const double GiBPerBlock = BlockBytes / (1024.0 * 1024 * 1024);
    private readonly int _timeCount = cpus.Length > 0 && cpus[^1].Index < 64 ? cpus[^1].Index + 1 : 0;
    private sealed record ProcessSample(Dictionary<int, (long Started, long CpuTicks)> Processes, bool Partial);

    public void Wait(int milliseconds)
    {
        if (token.WaitHandle.WaitOne(milliseconds)) token.ThrowIfCancellationRequested();
        checkSource();
    }

    public void CoolDown(double maximumStart)
    {
        var timer = Stopwatch.StartNew();
        while (true)
        {
            var (temperature, throttled) = thermals.Read();
            if (!throttled && temperature <= maximumStart) return;
            if (timer.Elapsed.TotalSeconds >= 60)
                throw new ThermalStop($"Skipped load: thermal zone did not cool below {maximumStart:F0} C within 60 seconds (last {temperature:F0} C).");
            Wait(2000);
        }
    }

    public IdleResult MeasureIdle(int seconds, bool trackAssistantCpu) => MeasureWindow(seconds, trackAssistantCpu);

    private IdleResult MeasureWindow(int seconds, bool trackAssistantCpu, bool guardThermal = false, Action<long>? startWork = null)
    {
        var peak = guardThermal ? CheckThermalGuard() : thermals.Read().Celsius;
        var assistantBefore = trackAssistantCpu ? AssistantCpuSnapshot() : null;
        var first = meter.Read();
        var firstBattery = WindowsPowerService.ReadDischarge();
        var firstCpu = CalibrationCores.ReadTimes(_timeCount);
        var parked = new List<CalibrationCores.Cpu[]>();
        var batteryWatts = new List<double?>();
        var start = Stopwatch.GetTimestamp();
        var last = first;
        var previousSecond = 0;
        startWork?.Invoke(start);
        for (var second = 5; second <= seconds; second = Math.Min(second + 5, seconds))
        {
            WaitUntil(start, second);
            var next = meter.Read();
            _ = Require(next.WattsSince(last, second - previousSecond));
            last = next;
            previousSecond = second;
            parked.Add(CalibrationCores.Read());
            batteryWatts.Add(WindowsPowerService.ReadDischarge().Watts);
            peak = Math.Max(peak, guardThermal ? CheckThermalGuard() : thermals.Read().Celsius);
            if (second == seconds) break;
        }
        var lastCpu = CalibrationCores.ReadTimes(_timeCount);
        var lastBattery = WindowsPowerService.ReadDischarge();
        var lastCapacity = lastBattery.RemainingMwh;
        var assistantSeconds = Stopwatch.GetElapsedTime(start).TotalSeconds;
        var assistantAfter = trackAssistantCpu ? AssistantCpuSnapshot() : null;
        var (assistantCpu, assistantPartial) = AssistantCpuPercent(assistantBefore, assistantAfter, assistantSeconds);
        var capacityWatts = firstBattery.RemainingMwh is uint before && lastCapacity is uint after && before > after
            ? (before - after) * 3.6 / Stopwatch.GetElapsedTime(start).TotalSeconds : (double?)null;
        return new(Require(last.WattsSince(first, seconds)), AverageBattery(batteryWatts), capacityWatts,
            CpuBusy(firstCpu, lastCpu, cpus), ReadGroups(firstCpu, lastCpu, parked), peak,
            assistantCpu, assistantPartial);
    }

    private static ProcessSample AssistantCpuSnapshot()
    {
        var snapshot = new Dictionary<int, (long, long)>();
        var partial = false;
        var processes = Process.GetProcesses();
        try
        {
            foreach (var process in processes)
            {
                if (!process.ProcessName.StartsWith("codex", StringComparison.OrdinalIgnoreCase) &&
                    !process.ProcessName.StartsWith("chatgpt", StringComparison.OrdinalIgnoreCase)) continue;
                try { snapshot.Add(process.Id, (process.StartTime.ToUniversalTime().Ticks, process.TotalProcessorTime.Ticks)); }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { partial = true; }
            }
            return new(snapshot, partial);
        }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    private static (double? Percent, bool Partial) AssistantCpuPercent(ProcessSample? before, ProcessSample? after, double elapsed)
    {
        if (before == null || after == null || elapsed <= 0) return (null, false);
        long ticks = 0;
        var matched = 0;
        foreach (var (pid, first) in before.Processes)
        {
            if (!after.Processes.TryGetValue(pid, out var last) || last.Started != first.Started || last.CpuTicks < first.CpuTicks) continue;
            matched++;
            ticks += last.CpuTicks - first.CpuTicks;
        }
        var partial = before.Partial || after.Partial || matched != before.Processes.Count || matched != after.Processes.Count;
        return (matched == 0 && partial ? null : 100.0 * ticks / (TimeSpan.TicksPerSecond * elapsed * Environment.ProcessorCount), partial);
    }

    public InteractiveResult MeasureInteractive() => MeasureInteractive(32, 8, 0.25, 0);

    internal InteractiveResult MeasureStrategyBursts() => MeasureInteractive(StrategyBurstTasks,
        StrategyBurstMiB * 1024 * 1024 / BlockBytes, StrategyBurstCadence, StrategyBurstTail);

    private InteractiveResult MeasureInteractive(int tasks, int blocks, double cadence, double tailSeconds)
    {
        using var work = new HashWork();
        var elapsed = new double[tasks];
        var compute = new double[tasks];
        var battery = new List<double?>();
        var placement = 0;
        var initial = CheckThermalGuard();
        var peak = initial;
        var first = meter.Read();
        var timer = Stopwatch.GetTimestamp();
        for (var job = 0; job < tasks; job++)
        {
            if (tailSeconds > 0) token.ThrowIfCancellationRequested();
            var due = (job + 1) * cadence;
            WaitUntil(timer, due);
            var woke = Stopwatch.GetTimestamp();
            work.Hash(blocks);
            compute[job] = Stopwatch.GetElapsedTime(woke).TotalMilliseconds;
            elapsed[job] = Math.Max(0, (Stopwatch.GetElapsedTime(timer).TotalSeconds - due) * 1000);
            if (tailSeconds > 0 && elapsed[job] >= cadence * 1000)
                throw new BackgroundUnavailable("A fixed-work task missed the next dispatch; this pass is not comparable.");
            if (lowPowerPair.Contains((int)GetCurrentProcessorNumber())) placement++;
            if ((job + 1) % 4 == 0)
            {
                peak = Math.Max(peak, CheckThermalGuard());
                battery.Add(WindowsPowerService.ReadDischarge().Watts);
            }
        }
        var window = tasks * cadence + tailSeconds;
        if (tailSeconds > 0) WaitUntil(timer, window);
        var end = meter.Read();
        if (tailSeconds > 0) peak = Math.Max(peak, CheckThermalGuard());
        Array.Sort(elapsed);
        Array.Sort(compute);
        var energy = tailSeconds > 0 ? WindowJoules(first, end, window, StrategyMeterToleranceSeconds) : end.JoulesSince(first);
        return new(Percentile(elapsed, 0.5), Percentile(elapsed, 0.95), Require(energy) * 1000 / tasks,
            Percentile(compute, 0.95), AverageBattery(battery), lowPowerPair.Length > 0 ? 100.0 * placement / tasks : null, peak)
        {
            MeterSeconds = (end.Time - first.Time) * 1e-7, StartZoneCelsius = initial,
        };
    }

    private LoadResult MeasureLoad(int workers, int seconds, int? logicalCpu, long[]? placement, CalibrationClock? clock = null)
    {
        if (workers is < 1 or > 64) throw new InvalidOperationException("Calibration supports up to 64 logical CPUs.");
        var threads = new List<Thread>(workers);
        var counts = new long[workers][];
        var errors = new Exception?[workers];
        using var ready = new CountdownEvent(workers);
        using var start = new ManualResetEventSlim(false, 0);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var readings = new PackageEnergyMeter.Reading[seconds + 1];
        var watts = new double?[seconds];
        var battery = new List<double?>();
        var parked = new List<CalibrationCores.Cpu[]>();
        long epoch = 0;
        var completed = 0;
        CalibrationClock.Window? observedClock = null;
        string? stopReason = null;
        double initial = 0, peak = 0;
        CalibrationCores.CpuTime[] firstCpu = [];
        try
        {
            for (var i = 0; i < workers; i++)
            {
                var index = i;
                counts[index] = new long[seconds];
                var thread = new Thread(() =>
                {
                    var prepared = false;
                    try
                    {
                        using var work = new HashWork();
                        if (logicalCpu is int target) PinCurrentWorker(target);
                        ready.Signal();
                        prepared = true;
                        start.Wait(stop.Token);
                        while (!stop.IsCancellationRequested)
                        {
                            work.Hash(1);
                            var slot = (Stopwatch.GetTimestamp() - epoch) / Stopwatch.Frequency;
                            if (slot >= seconds) break;
                            counts[index][slot]++;
                            if (placement != null) placement[GetCurrentProcessorNumber()]++;
                        }
                    }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                    catch (Exception error) { errors[index] = error; stop.Cancel(); }
                    finally { if (!prepared) ready.Signal(); }
                }) { IsBackground = true };
                thread.Start();
                threads.Add(thread);
            }
            if (!ready.Wait(TimeSpan.FromSeconds(5), token)) throw new InvalidOperationException("CPU workers did not start.");
            checkSource();
            if (errors.FirstOrDefault(error => error != null) is Exception failure)
                throw new InvalidOperationException("Could not initialize a calibration worker.", failure);
            peak = initial = CheckThermalGuard();
            firstCpu = CalibrationCores.ReadTimes(_timeCount);
            readings[0] = meter.Read();
            epoch = Stopwatch.GetTimestamp();
            start.Set();
            for (var second = 1; second <= seconds; second++)
            {
                WaitUntil(epoch, second);
                readings[second] = meter.Read();
                if (clock != null && second == seconds - 10) clock.Begin();
                if (clock != null && second == seconds) observedClock = clock.End();
                watts[second - 1] = readings[second].WattsSince(readings[second - 1], 1);
                _ = Require(watts[second - 1]);
                completed = second;
                peak = Math.Max(peak, CheckThermalGuard());
                if (second % 5 == 0 || second == seconds)
                {
                    parked.Add(CalibrationCores.Read());
                    battery.Add(WindowsPowerService.ReadDischarge().Watts);
                }
                if (errors.FirstOrDefault(error => error != null) is Exception error)
                    throw new InvalidOperationException("A calibration worker failed.", error);
            }
        }
        catch (ThermalStop error) when (completed > 0)
        {
            stopReason = error.Message;
            peak = Math.Max(peak, error.Celsius);
        }
        finally
        {
            stop.Cancel();
            foreach (var thread in threads) thread.Join();
        }

        var throughput = Enumerable.Range(0, completed).Select(second => counts.Sum(worker => worker[second]) * GiBPerBlock).ToArray();
        var window = Math.Min(10, completed);
        var tailStart = readings[completed - window];
        var tailWork = throughput.TakeLast(window).Sum();
        if (throughput[^1] <= 0) throw new InvalidOperationException("The final workload interval did not complete.");
        return new(throughput.Take(window).Average(), tailWork / window,
            throughput.Sum() / Require(readings[completed].JoulesSince(readings[0])),
            tailWork / Require(readings[completed].JoulesSince(tailStart)),
            Require(readings[window].WattsSince(readings[0])), Require(readings[completed].WattsSince(tailStart)),
            Require(watts.Max()), AverageBattery(battery), initial, peak, completed, stopReason,
            ReadGroups(firstCpu, CalibrationCores.ReadTimes(_timeCount), parked), throughput, watts[..completed])
        {
            ObservedClock = observedClock
        };
    }

    public LoadResult MeasureLoad(int workers, int seconds) => MeasureLoad(workers, seconds, null, null);

    private double CheckThermalGuard()
    {
        var (temperature, throttled) = thermals.Read();
        if (throttled || temperature >= stopCelsius)
            throw new ThermalStop($"Stopped load at {temperature:F0} C ACPI zone" + (throttled ? " (zone reported throttling)." : "."), temperature);
        return temperature;
    }

    private void WaitUntil(long start, double seconds)
    {
        var remaining = seconds - Stopwatch.GetElapsedTime(start).TotalSeconds;
        if (remaining > 0) Wait((int)Math.Ceiling(remaining * 1000));
        else checkSource();
        if (Stopwatch.GetElapsedTime(start).TotalSeconds - seconds > 1.5)
            throw new InvalidOperationException("A calibration interval was interrupted or the system suspended.");
    }

    private CoreGroup[] ReadGroups(CalibrationCores.CpuTime[] first, CalibrationCores.CpuTime[] last,
        List<CalibrationCores.Cpu[]> samples) => cpus.GroupBy(cpu => lowPowerPair.Contains(cpu.Index) ? "LP E (separate cache group)"
            : $"Power class {cpu.Efficiency}, LLC {cpu.Cache}").Select(group =>
        {
            var members = group.ToArray();
            var ids = members.Select(cpu => cpu.Index).ToHashSet();
            var parked = samples.SelectMany(sample => sample.Where(cpu => ids.Contains(cpu.Index))).ToArray();
            return new CoreGroup(group.Key, members.Length, CpuBusy(first, last, members),
                parked.Length > 0 ? 100.0 * parked.Count(cpu => cpu.Parked) / parked.Length : null);
        }).ToArray();

    private static double? CpuBusy(CalibrationCores.CpuTime[] first, CalibrationCores.CpuTime[] last,
        CalibrationCores.Cpu[] members)
    {
        if (first.Length == 0 || first.Length != last.Length) return null;
        long total = 0, idle = 0;
        foreach (var cpu in members)
        {
            var before = first[cpu.Index];
            var after = last[cpu.Index];
            var elapsed = after.Kernel - before.Kernel + after.User - before.User;
            var sleeping = after.Idle - before.Idle;
            if (elapsed < 0 || sleeping < 0 || sleeping > elapsed) return null;
            total += elapsed;
            idle += sleeping;
        }
        return total > 0 ? 100.0 * (total - idle) / total : null;
    }

    private static double Percentile(IReadOnlyList<double> sorted, double fraction) => sorted[(int)Math.Ceiling(sorted.Count * fraction) - 1];
    private static double? AverageBattery(List<double?> samples) => samples.Count > 0 && samples.All(value => value.HasValue)
        ? samples.Average() : null;
    private static double Require(double? value) => value is double measured && double.IsFinite(measured) && measured > 0
        ? measured : throw new InvalidEnergySample();

    internal sealed class InvalidEnergySample() : InvalidOperationException("The package energy interval was invalid or its meter reset.");

    internal sealed class ThermalStop(string message, double celsius = 0) : Exception(message)
    {
        public double Celsius { get; } = celsius;
    }

    private sealed class HashWork : IDisposable
    {
        private readonly byte[] _buffer = new byte[BlockBytes];
        private readonly byte[] _digest = new byte[32];
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        public HashWork() { _buffer[0] = 1; Hash(1); }

        public void Hash(int blocks)
        {
            for (var block = 0; block < blocks; block++)
            {
                _hash.AppendData(_buffer);
                if (!_hash.TryGetHashAndReset(_digest, out _)) throw new InvalidOperationException("Could not hash the calibration input.");
            }
        }

        public void Dispose() => _hash.Dispose();
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentProcessorNumber();
}
