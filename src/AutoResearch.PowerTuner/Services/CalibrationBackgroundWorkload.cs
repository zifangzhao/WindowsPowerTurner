using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using static AutoResearch.PowerTuner.Services.PowerCalibrationService;

namespace AutoResearch.PowerTuner.Services;

internal sealed partial class CalibrationWorkload
{
    public BackgroundResult MeasureBackground(int seconds, BackgroundScheduling? scheduling, bool batch = false)
    {
        if (scheduling == null) return new(MeasureWindow(seconds, trackAssistantCpu: true, guardThermal: true), null);

        const int blocks = 8;
        const double deadlineSeconds = 0.25;
        const int batchSeconds = 5;
        var jobsPerBatch = batch ? batchSeconds : 1;
        var latencies = new List<double>(seconds);
        var samples = 0;
        var onLowPower = 0;
        var onTime = 0;
        Exception? error = null;
        long start = 0;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var ready = new ManualResetEventSlim(false, 0);
        using var begin = new ManualResetEventSlim(false, 0);
        var worker = new Thread(() =>
        {
            try
            {
                using var work = new HashWork();
                ConfigureBackgroundThread(scheduling.Value);
                ready.Set();
                begin.Wait(stop.Token);
                for (var first = 0; first < seconds; first += jobsPerBatch)
                {
                    var count = Math.Min(jobsPerBatch, seconds - first);
                    // Queue the same work; the oldest item can wait up to four extra seconds.
                    var due = first + count - 0.5;
                    var remaining = due - Stopwatch.GetElapsedTime(start).TotalSeconds;
                    if (remaining > 0) stop.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(remaining));
                    stop.Token.ThrowIfCancellationRequested();
                    if (Stopwatch.GetElapsedTime(start).TotalSeconds >= due + deadlineSeconds) continue;

                    for (var job = 0; job < count; job++)
                    {
                        var lowPowerBlocks = 0;
                        for (var block = 0; block < blocks; block++)
                        {
                            stop.Token.ThrowIfCancellationRequested();
                            work.Hash(1);
                            if (lowPowerPair.Contains((int)GetCurrentProcessorNumber())) lowPowerBlocks++;
                        }
                        var finished = Stopwatch.GetElapsedTime(start).TotalSeconds;
                        if (finished >= seconds) return;
                        var latency = finished - (first + job + 0.5);
                        latencies.Add(Math.Max(0, latency * 1000));
                        if (finished <= due + deadlineSeconds) onTime++;
                        samples += blocks;
                        onLowPower += lowPowerBlocks;
                    }
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception failure) { error = failure; }
            finally { ready.Set(); }
        }) { IsBackground = true, Name = "LP E-core calibration worker" };

        worker.Start();
        try
        {
            if (!ready.Wait(TimeSpan.FromSeconds(5), token)) throw new BackgroundUnavailable("The background worker did not start.");
            if (error != null) ExceptionDispatchInfo.Throw(error);
            var window = MeasureWindow(seconds, trackAssistantCpu: true, guardThermal: true, startWork: epoch =>
            {
                start = epoch;
                begin.Set();
            });
            JoinWorker();
            if (error != null) ExceptionDispatchInfo.Throw(error);
            latencies.Sort();
            return new(window, new(seconds, latencies.Count, onTime, deadlineSeconds * 1000,
                latencies.Count > 0 ? Percentile(latencies, 0.95) : null, onLowPower, samples));
        }
        finally
        {
            if (worker.IsAlive) JoinWorker();
        }

        void JoinWorker()
        {
            stop.Cancel();
            worker.Join();
        }
    }

    private void ConfigureBackgroundThread(BackgroundScheduling scheduling)
    {
        if (scheduling == BackgroundScheduling.Default) return;
        var thread = GetCurrentThread();
        const int threadPowerThrottling = 3;
        var ecoQos = new ThreadPowerThrottlingState(1, 1, 1); // Version, execution-speed control mask, enabled state mask.
        if (!SetThreadInformation(thread, threadPowerThrottling, in ecoQos, (uint)Marshal.SizeOf<ThreadPowerThrottlingState>()))
            throw new BackgroundUnavailable($"Windows did not enable EcoQoS (error {Marshal.GetLastWin32Error()}).");

        if (scheduling == BackgroundScheduling.LowPowerCpuSets)
        {
            var sets = cpus.Where(cpu => lowPowerPair.Contains(cpu.Index)).Select(cpu => cpu.CpuSetId).Distinct().ToArray();
            if (sets.Length != 2 || !SetThreadSelectedCpuSets(thread, sets, (uint)sets.Length))
                throw new BackgroundUnavailable("Windows did not accept the two LP E-core CPU Sets for the worker.");
        }
        else if (scheduling == BackgroundScheduling.LowPowerPinned)
        {
            if (lowPowerPair.Length != 2 || lowPowerPair.Any(cpu => cpu < 0 || cpu >= IntPtr.Size * 8))
                throw new BackgroundUnavailable("The LP E-core pair does not fit the worker's affinity mask.");
            var mask = ((nuint)1 << lowPowerPair[0]) | ((nuint)1 << lowPowerPair[1]);
            PinCurrentWorker(mask);
        }
    }

    private static void PinCurrentWorker(int logicalCpu)
    {
        if (logicalCpu < 0 || logicalCpu >= IntPtr.Size * 8)
            throw new BackgroundUnavailable("The logical CPU does not fit the worker's affinity mask.");
        PinCurrentWorker((nuint)1 << logicalCpu);
    }

    private static void PinCurrentWorker(nuint mask)
    {
        if (SetThreadAffinityMask(GetCurrentThread(), mask) == 0)
            throw new BackgroundUnavailable($"Windows did not accept benchmark worker affinity (error {Marshal.GetLastWin32Error()}).");
    }

    internal sealed class BackgroundUnavailable(string message) : Exception(message);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct ThreadPowerThrottlingState(uint Version, uint ControlMask, uint StateMask);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetThreadInformation(IntPtr thread, int informationClass, in ThreadPowerThrottlingState state, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetThreadSelectedCpuSets(IntPtr thread, [In] uint[] cpuSetIds, uint count);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nuint SetThreadAffinityMask(IntPtr thread, nuint mask);
}
