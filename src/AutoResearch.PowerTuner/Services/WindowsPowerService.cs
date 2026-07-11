using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Reflection;
using System.Text.RegularExpressions;
using AutoResearch.PowerTuner.Models;
using Microsoft.Win32.SafeHandles;

namespace AutoResearch.PowerTuner.Services;

public sealed class WindowsPowerService
{
    private const string ManagedSchemeName = "Windows Power Turner";
    private const string LegacyManagedSchemeName = "AutoResearch Power Tuner";
    private const string BalancedSchemeGuid = "381b4222-f694-41f0-9685-ff5bb260df2e";
    private const string SubProcessor = "54533251-82be-4824-96c1-47b60b740d00";
    private const string SubWireless = "19cbb8fa-5279-450e-9fac-8a3d5fedd0c1";
    private const string SubInternetExplorer = "02f815b5-a5cf-4c84-bf20-649d1f75d3d8";
    private const string SubGraphics = "44f3beca-a7c0-460e-9df2-bb8b99e0cba6";
    private const string SubPciExpress = "501a4d13-42af-4429-9fd1-a8218c268e20";
    private const string SubMultimedia = "9596fb26-9850-41fd-ac3e-f7c3c00afd4b";
    private const string ProcThrottleMin = "893dee8e-2bef-41e0-89c6-b55d0929964c";
    private const string ProcThrottleMax = "bc5038f7-23e0-4960-96da-33abaf5935ec";
    private const string SystemCoolingPolicy = "94d3a615-a899-4ac5-ae2b-e4d8f634367f";
    private const string PerfEpp = "36687f9e-e3a5-4dbf-b1dc-15eb381c6863";
    private const string PerfBoostMode = "be337238-0d82-4146-a960-4f3749d470c7";
    private const string ShortSchedPolicy = "SHORTSCHEDPOLICY";
    private const string SchedPolicy = "SCHEDPOLICY";
    private const string HeteroPolicy = "HETEROPOLICY";
    private const string CpMinCores = "CPMINCORES";
    private const string IdleDisable = "IDLEDISABLE";
    private const string ShortThreadArchClassLowerThreshold = "SHORTTHREADARCHCLASSLOWERTHRESHOLD";
    private const string ShortThreadArchClassUpperThreshold = "SHORTTHREADARCHCLASSUPPERTHRESHOLD";
    private const string LongThreadArchClassLowerThreshold = "LONGTHREADARCHCLASSLOWERTHRESHOLD";
    private const string LongThreadArchClassUpperThreshold = "LONGTHREADARCHCLASSUPPERTHRESHOLD";
    private const string SubSleep = "238c9fa8-0aad-41ed-83f4-97be242c8f20";
    private const string StandbyIdle = "29f6c1db-86da-48c5-9fdb-f2b67b1f44da";
    private const char SettingPathSeparator = '|';

    private const uint ProcessSetInformation = 0x0200;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint IdlePriorityClass = 0x00000040;
    private const uint NormalPriorityClass = 0x00000020;
    private const uint ProcessPowerThrottlingCurrentVersion = 1;
    private const uint ProcessPowerThrottlingExecutionSpeed = 0x1;
    private const int ProcessPowerThrottlingClass = 4;
    private const int SystemBatteryStateInformationLevel = 5;
    private const uint BatteryFlagCharging = 0x08;
    private const uint BatteryFlagNoBattery = 0x80;
    private const byte BatteryPercentageUnknown = 255;
    private const uint BatteryLifeTimeUnknown = uint.MaxValue;
    private const int LenovoBatterySlot = 1;
    private const string LenovoPowerRpcClientTypeName = "ThinkPowerClient.RpcClient";
    private const string LenovoPowerRpcClientFileName = "Lenovo.Vantage.PowerRpcClient.dll";
    private const string LenovoPowerRpcRoot = @"C:\ProgramData\Lenovo\Vantage\Addins\MultimediaAddin";
    private static readonly Guid PowerModeBestEfficiency = new("961cc777-2547-4f9d-8174-7d86181b8a7a");
    private static readonly Guid PowerModeBalanced = Guid.Empty;
    private static readonly Guid PowerModeBestPerformance = new("ded574b5-45a0-4f42-8737-46345c09c238");

    private static readonly Regex GuidPattern = new("([0-9a-fA-F-]{36})", RegexOptions.Compiled);

    public IReadOnlyList<PowerSchemeInfo> ListSchemes()
    {
        var output = RunCommand("powercfg", "/l");
        var schemes = new List<PowerSchemeInfo>();

        foreach (var line in output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries))
        {
            var match = GuidPattern.Match(line);
            if (!match.Success)
            {
                continue;
            }

            var guid = match.Groups[1].Value;
            var nameMatch = Regex.Match(line, @"\((.*?)\)");
            var name = nameMatch.Success ? nameMatch.Groups[1].Value : guid;
            schemes.Add(new PowerSchemeInfo(guid, name, line.Contains('*')));
        }

        return schemes;
    }

    public PowerSchemeInfo GetActiveScheme()
    {
        var scheme = ListSchemes().FirstOrDefault(item => item.Active);
        return scheme ?? throw new InvalidOperationException("Could not determine the active power scheme.");
    }

    public PowerSchemeInfo ApplyTier(PowerTier tier, int cpuMaxPercent, bool quietFanEnabled = false)
    {
        var scheme = EnsureManagedScheme();

        SetValue(scheme.Guid, "ac", ProcThrottleMin, tier.MinCpuPercent);
        SetValue(scheme.Guid, "dc", ProcThrottleMin, tier.MinCpuPercent);
        SetValue(scheme.Guid, "ac", ProcThrottleMax, cpuMaxPercent);
        SetValue(scheme.Guid, "dc", ProcThrottleMax, cpuMaxPercent);
        SetValue(scheme.Guid, "ac", PerfEpp, tier.Epp);
        SetValue(scheme.Guid, "dc", PerfEpp, tier.Epp);
        SetValue(scheme.Guid, "ac", PerfBoostMode, tier.BoostMode);
        SetValue(scheme.Guid, "dc", PerfBoostMode, tier.BoostMode);
        SetValue(scheme.Guid, "ac", SystemCoolingPolicy, tier.CoolingPolicy);
        SetValue(scheme.Guid, "dc", SystemCoolingPolicy, tier.CoolingPolicy);
        if (tier.HeteroPolicy is not null)
        {
            TrySetOptionalValue(scheme.Guid, "ac", HeteroPolicy, tier.HeteroPolicy.Value);
            TrySetOptionalValue(scheme.Guid, "dc", HeteroPolicy, tier.HeteroPolicy.Value);
        }
        TrySetOptionalValue(scheme.Guid, "ac", ShortSchedPolicy, tier.ShortSchedPolicy);
        TrySetOptionalValue(scheme.Guid, "dc", ShortSchedPolicy, tier.ShortSchedPolicy);
        TrySetOptionalValue(scheme.Guid, "ac", SchedPolicy, tier.LongSchedPolicy);
        TrySetOptionalValue(scheme.Guid, "dc", SchedPolicy, tier.LongSchedPolicy);

        if (tier.MinCoresPercent is not null)
        {
            TrySetOptionalValue(scheme.Guid, "ac", CpMinCores, tier.MinCoresPercent.Value);
            TrySetOptionalValue(scheme.Guid, "dc", CpMinCores, tier.MinCoresPercent.Value);
        }

        if (tier.IdleDisable is not null)
        {
            TrySetOptionalValue(scheme.Guid, "ac", IdleDisable, tier.IdleDisable.Value);
            TrySetOptionalValue(scheme.Guid, "dc", IdleDisable, tier.IdleDisable.Value);
        }

        if (tier.ShortThreadArchClassLowerThreshold is not null)
        {
            TrySetOptionalValue(scheme.Guid, "ac", ShortThreadArchClassLowerThreshold, tier.ShortThreadArchClassLowerThreshold.Value);
            TrySetOptionalValue(scheme.Guid, "dc", ShortThreadArchClassLowerThreshold, tier.ShortThreadArchClassLowerThreshold.Value);
        }

        if (tier.ShortThreadArchClassUpperThreshold is not null)
        {
            TrySetOptionalValue(scheme.Guid, "ac", ShortThreadArchClassUpperThreshold, tier.ShortThreadArchClassUpperThreshold.Value);
            TrySetOptionalValue(scheme.Guid, "dc", ShortThreadArchClassUpperThreshold, tier.ShortThreadArchClassUpperThreshold.Value);
        }

        if (tier.LongThreadArchClassLowerThreshold is not null)
        {
            TrySetOptionalValue(scheme.Guid, "ac", LongThreadArchClassLowerThreshold, tier.LongThreadArchClassLowerThreshold.Value);
            TrySetOptionalValue(scheme.Guid, "dc", LongThreadArchClassLowerThreshold, tier.LongThreadArchClassLowerThreshold.Value);
        }

        if (tier.LongThreadArchClassUpperThreshold is not null)
        {
            TrySetOptionalValue(scheme.Guid, "ac", LongThreadArchClassUpperThreshold, tier.LongThreadArchClassUpperThreshold.Value);
            TrySetOptionalValue(scheme.Guid, "dc", LongThreadArchClassUpperThreshold, tier.LongThreadArchClassUpperThreshold.Value);
        }

        if (tier.AdditionalProcessorSettings is not null)
        {
            foreach (var (settingAlias, value) in tier.AdditionalProcessorSettings)
            {
                TrySetOptionalValue(scheme.Guid, "ac", settingAlias, value);
                TrySetOptionalValue(scheme.Guid, "dc", settingAlias, value);
            }
        }

        ActivateScheme(scheme.Guid);
        TrySetUserConfiguredPowerMode(tier, quietFanEnabled);
        return scheme with { Active = true };
    }

    public bool? IsOnAcPower()
    {
        if (!GetSystemPowerStatus(out var status))
        {
            return null;
        }

        return status.ACLineStatus switch
        {
            0 => false,
            1 => true,
            _ => null,
        };
    }

    public BatteryEstimate GetBatteryEstimate()
    {
        if (!GetSystemPowerStatus(out var status))
        {
            return new BatteryEstimate(false, null, false, false, null, null, null, "unavailable");
        }

        var hasBattery = (status.BatteryFlag & BatteryFlagNoBattery) == 0;
        var isCharging = (status.BatteryFlag & BatteryFlagCharging) != 0;
        var onAcPower = status.ACLineStatus switch
        {
            0 => false,
            1 => true,
            _ => (bool?)null,
        };

        var percent = status.BatteryLifePercent == BatteryPercentageUnknown
            ? (int?)null
            : status.BatteryLifePercent;

        TimeSpan? remainingTime = null;
        if (isCharging)
        {
            remainingTime = TryReadSystemChargeCompletionTime();
            remainingTime ??= TryGetLenovoChargeCompletionTime();
        }
        else if (status.BatteryLifeTime is > 0 and < BatteryLifeTimeUnknown)
        {
            remainingTime = TimeSpan.FromSeconds(status.BatteryLifeTime);
        }
        else if (hasBattery && onAcPower == false)
        {
            remainingTime = TryGetLenovoRemainingTime();
        }

        var batteryRateWatts = TryReadBatteryRateWatts();
        var summary = BuildBatterySummary(hasBattery, onAcPower, isCharging, percent, remainingTime);
        return new BatteryEstimate(true, onAcPower, isCharging, hasBattery, percent, remainingTime, batteryRateWatts, summary);
    }

    public LenovoBatteryCareStatus GetLenovoBatteryCareStatus()
    {
        if (!IsAdministrator())
        {
            return new LenovoBatteryCareStatus(false, false, false, false, false, null, null, "administrator required");
        }

        var assemblyPath = GetLenovoPowerRpcAssemblyPath();
        if (assemblyPath is null)
        {
            return new LenovoBatteryCareStatus(false, false, false, false, false, null, null, "Lenovo battery RPC not installed");
        }

        try
        {
            return WithLenovoRpcClient<LenovoBatteryCareStatus>((client, clientType) =>
            {
                var smartChargeArgs = new object?[] { false, false, false, 0, 0, 0, 0 };
                var smartChargeResult = InvokeLenovoMethod(clientType, client, "ClientGetSmartCharge", smartChargeArgs);
                var smartChargeSupported = (bool)smartChargeArgs[0]!;
                var smartChargeEnabled = (bool)smartChargeArgs[1]!;

                var thresholdArgs = new object?[] { LenovoBatterySlot, false, false, 0, 0 };
                var thresholdResult = InvokeLenovoMethod(clientType, client, "ClientGetChargeThreshold", thresholdArgs);
                var thresholdSupported = (bool)thresholdArgs[1]!;
                var thresholdEnabled = (bool)thresholdArgs[2]!;
                var start = thresholdEnabled ? (int?)thresholdArgs[3]! : null;
                var stop = thresholdEnabled ? (int?)thresholdArgs[4]! : null;

                var summary = BuildBatteryCareSummary(
                    smartChargeResult == 0 && smartChargeSupported,
                    smartChargeEnabled,
                    thresholdResult == 0 && thresholdSupported,
                    thresholdEnabled,
                    start,
                    stop);

                return new LenovoBatteryCareStatus(
                    true,
                    smartChargeResult == 0 && smartChargeSupported,
                    smartChargeEnabled,
                    thresholdResult == 0 && thresholdSupported,
                    thresholdEnabled,
                    start,
                    stop,
                    summary);
            });
        }
        catch (Exception ex)
        {
            return new LenovoBatteryCareStatus(false, false, false, false, false, null, null, ex.Message);
        }
    }

    public void SetLenovoChargeThreshold(bool enabled, int startPercent = 75, int stopPercent = 80)
    {
        if (!IsAdministrator())
        {
            throw new InvalidOperationException("Lenovo battery care changes require administrator privileges.");
        }

        WithLenovoRpcClient<int>((client, clientType) =>
        {
            var start = enabled ? startPercent : 0;
            var stop = enabled ? stopPercent : 0;
            var result = InvokeLenovoMethod(clientType, client, "ClientSetChargeThreshold", [LenovoBatterySlot, start, stop]);
            if (result != 0)
            {
                throw new InvalidOperationException($"Lenovo charge threshold update failed with code {result}.");
            }

            return 0;
        });
    }

    public IReadOnlyList<(int Pid, string Name)> ListProcesses()
    {
        return Process.GetProcesses()
            .Where(process => !string.IsNullOrWhiteSpace(process.ProcessName))
            .Select(process => (process.Id, process.ProcessName + ".exe"))
            .ToList();
    }

    public void EnableEfficiencyMode(int pid)
    {
        using var handle = OpenProcess(ProcessSetInformation | ProcessQueryLimitedInformation, false, (uint)pid);
        if (handle.IsInvalid)
        {
            throw CreateWin32Error($"Could not open PID {pid}");
        }

        if (!SetPriorityClass(handle, IdlePriorityClass))
        {
            throw CreateWin32Error($"Could not lower priority for PID {pid}");
        }

        var state = new ProcessPowerThrottlingState
        {
            Version = ProcessPowerThrottlingCurrentVersion,
            ControlMask = ProcessPowerThrottlingExecutionSpeed,
            StateMask = ProcessPowerThrottlingExecutionSpeed,
        };

        if (!SetProcessInformation(
                handle,
                ProcessPowerThrottlingClass,
                ref state,
                (uint)Marshal.SizeOf<ProcessPowerThrottlingState>()))
        {
            throw CreateWin32Error($"Could not enable efficiency mode for PID {pid}");
        }
    }

    public void DisableEfficiencyMode(int pid)
    {
        using var handle = OpenProcess(ProcessSetInformation | ProcessQueryLimitedInformation, false, (uint)pid);
        if (handle.IsInvalid)
        {
            throw CreateWin32Error($"Could not open PID {pid}");
        }

        if (!SetPriorityClass(handle, NormalPriorityClass))
        {
            throw CreateWin32Error($"Could not restore priority for PID {pid}");
        }

        var state = new ProcessPowerThrottlingState
        {
            Version = ProcessPowerThrottlingCurrentVersion,
            ControlMask = ProcessPowerThrottlingExecutionSpeed,
            StateMask = 0,
        };

        if (!SetProcessInformation(
                handle,
                ProcessPowerThrottlingClass,
                ref state,
                (uint)Marshal.SizeOf<ProcessPowerThrottlingState>()))
        {
            throw CreateWin32Error($"Could not disable efficiency mode for PID {pid}");
        }
    }

    public (int? AcMinutes, int? DcMinutes) GetSleepTimeoutMinutes(string? schemeGuid = null)
    {
        var guid = string.IsNullOrWhiteSpace(schemeGuid) ? GetActiveScheme().Guid : schemeGuid;
        var output = RunCommand("powercfg", "/query", guid, SubSleep, StandbyIdle);
        int? ac = null;
        int? dc = null;

        foreach (var line in output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (line.StartsWith("Current AC Power Setting Index:", StringComparison.OrdinalIgnoreCase))
            {
                ac = ParsePowercfgIndex(line);
            }
            else if (line.StartsWith("Current DC Power Setting Index:", StringComparison.OrdinalIgnoreCase))
            {
                dc = ParsePowercfgIndex(line);
            }
        }

        return (ac, dc);
    }

    public void SetSleepTimeoutMinutes(string schemeGuid, int acMinutes, int dcMinutes)
    {
        SetValue(schemeGuid, "ac", SubSleep, StandbyIdle, acMinutes);
        SetValue(schemeGuid, "dc", SubSleep, StandbyIdle, dcMinutes);
    }

    private PowerSchemeInfo EnsureManagedScheme()
    {
        var schemes = ListSchemes();
        var existing = schemes.FirstOrDefault(item => item.Name.Equals(ManagedSchemeName, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            return existing;
        }

        var legacy = schemes.FirstOrDefault(item => item.Name.Equals(LegacyManagedSchemeName, StringComparison.OrdinalIgnoreCase));
        if (legacy is not null)
        {
            RunCommand("powercfg", "/changename", legacy.Guid, ManagedSchemeName);
            return new PowerSchemeInfo(legacy.Guid, ManagedSchemeName, legacy.Active);
        }

        var output = RunCommand("powercfg", "/duplicatescheme", BalancedSchemeGuid);
        var match = GuidPattern.Match(output);
        if (!match.Success)
        {
            throw new InvalidOperationException("Windows duplicated a scheme but did not return the new GUID.");
        }

        var guid = match.Groups[1].Value;
        RunCommand("powercfg", "/changename", guid, ManagedSchemeName);
        return new PowerSchemeInfo(guid, ManagedSchemeName, false);
    }

    private void ActivateScheme(string guid) => RunCommand("powercfg", "/setactive", guid);

    private static void TrySetUserConfiguredPowerMode(PowerTier tier, bool quietFanEnabled)
    {
        var desiredMode = quietFanEnabled
            ? PowerModeBestEfficiency
            : tier.Key.ToLowerInvariant() switch
        {
            "high" => PowerModeBestPerformance,
            "low" => PowerModeBestEfficiency,
            _ => PowerModeBalanced,
        };

        try
        {
            _ = PowerSetUserConfiguredACPowerMode(ref desiredMode);
            _ = PowerSetUserConfiguredDCPowerMode(ref desiredMode);
        }
        catch (DllNotFoundException)
        {
        }
        catch (EntryPointNotFoundException)
        {
        }
    }

    private void SetValue(string schemeGuid, string mode, string settingGuid, int value) =>
        SetValue(schemeGuid, mode, SubProcessor, settingGuid, value);

    private void SetValue(string schemeGuid, string mode, string subgroupGuid, string settingGuid, int value)
    {
        if (mode.Equals("ac", StringComparison.OrdinalIgnoreCase))
        {
            RunCommand("powercfg", "/setacvalueindex", schemeGuid, subgroupGuid, settingGuid, value.ToString(CultureInfo.InvariantCulture));
            return;
        }

        RunCommand("powercfg", "/setdcvalueindex", schemeGuid, subgroupGuid, settingGuid, value.ToString(CultureInfo.InvariantCulture));
    }

    private void TrySetOptionalValue(string schemeGuid, string mode, string settingGuid, int value)
    {
        try
        {
            var (subgroupGuid, resolvedSettingGuid) = ResolveSettingPath(settingGuid);
            SetValue(schemeGuid, mode, subgroupGuid, resolvedSettingGuid, value);
        }
        catch
        {
        }
    }

    private static (string SubgroupGuid, string SettingGuid) ResolveSettingPath(string settingGuid)
    {
        var separatorIndex = settingGuid.IndexOf(SettingPathSeparator);
        if (separatorIndex <= 0 || separatorIndex >= settingGuid.Length - 1)
        {
            return (SubProcessor, settingGuid);
        }

        return (settingGuid[..separatorIndex], settingGuid[(separatorIndex + 1)..]);
    }

    private static string RunCommand(string fileName, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)
                            ?? throw new InvalidOperationException($"Could not start {fileName}.");
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(stderr) ? stdout.Trim() : stderr.Trim());
        }

        return stdout.Trim();
    }

    private static int? ParsePowercfgIndex(string line)
    {
        var indexText = line[(line.LastIndexOf(':') + 1)..].Trim();
        if (indexText.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(indexText[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hexValue))
        {
            return hexValue;
        }

        return int.TryParse(indexText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
    }

    private static InvalidOperationException CreateWin32Error(string prefix)
    {
        var exception = new Win32Exception(Marshal.GetLastWin32Error());
        return new InvalidOperationException($"{prefix}. {exception.Message}");
    }

    private static bool IsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        return principal.IsInRole(WindowsBuiltInRole.Administrator);
    }

    private static string? GetLenovoPowerRpcAssemblyPath()
    {
        if (!Directory.Exists(LenovoPowerRpcRoot))
        {
            return null;
        }

        var candidate = Directory.GetDirectories(LenovoPowerRpcRoot)
            .OrderByDescending(path => ParseVersionDirectory(path))
            .Select(path => Path.Combine(path, LenovoPowerRpcClientFileName))
            .FirstOrDefault(File.Exists);

        return candidate;
    }

    private static Version ParseVersionDirectory(string path)
    {
        var name = Path.GetFileName(path);
        return Version.TryParse(name, out var version) ? version : new Version(0, 0);
    }

    private static T WithLenovoRpcClient<T>(Func<object, Type, T> action)
    {
        var assemblyPath = GetLenovoPowerRpcAssemblyPath()
                           ?? throw new InvalidOperationException("Lenovo battery RPC client is not installed.");
        var assembly = Assembly.LoadFrom(assemblyPath);
        var clientType = assembly.GetType(LenovoPowerRpcClientTypeName)
                         ?? throw new InvalidOperationException("Lenovo battery RPC type was not found.");
        var client = Activator.CreateInstance(clientType)
                     ?? throw new InvalidOperationException("Could not create the Lenovo battery RPC client.");
        var initializeResult = InvokeLenovoMethod(clientType, client, "ClientInitialize", []);
        if (initializeResult != 0)
        {
            throw new InvalidOperationException($"Lenovo battery RPC initialize failed with code {initializeResult}.");
        }

        return action(client, clientType);
    }

    private static int InvokeLenovoMethod(Type clientType, object client, string methodName, object?[] arguments)
    {
        var method = clientType.GetMethod(methodName)
                     ?? throw new InvalidOperationException($"Lenovo battery RPC method '{methodName}' was not found.");
        var result = method.Invoke(client, arguments);
        return result is int value
            ? value
            : throw new InvalidOperationException($"Lenovo battery RPC method '{methodName}' returned an invalid result.");
    }

    private static TimeSpan? TryGetLenovoRemainingTime()
    {
        if (!IsAdministrator())
        {
            return null;
        }

        try
        {
            return WithLenovoRpcClient<TimeSpan?>((client, clientType) =>
            {
                var args = new object?[] { LenovoBatterySlot, 0, false };
                var result = InvokeLenovoMethod(clientType, client, "ClientGetRemainingTime", args);
                if (result != 0 || !(bool)args[2]!)
                {
                    return null;
                }

                var minutes = (int)args[1]!;
                return minutes > 0 ? TimeSpan.FromMinutes(minutes) : null;
            });
        }
        catch
        {
            return null;
        }
    }

    private static TimeSpan? TryGetLenovoChargeCompletionTime()
    {
        if (!IsAdministrator())
        {
            return null;
        }

        try
        {
            return WithLenovoRpcClient<TimeSpan?>((client, clientType) =>
            {
                var args = new object?[] { LenovoBatterySlot, 0, false };
                var result = InvokeLenovoMethod(clientType, client, "ClientGetChargeCompletionTime", args);
                if (result != 0 || !(bool)args[2]!)
                {
                    return null;
                }

                var minutes = (int)args[1]!;
                return minutes > 0 ? TimeSpan.FromMinutes(minutes) : null;
            });
        }
        catch
        {
            return null;
        }
    }

    private static TimeSpan? TryReadSystemChargeCompletionTime()
    {
        if (!TryReadSystemBatteryState(out var batteryState) || !batteryState.BatteryPresent || !batteryState.Charging)
        {
            return null;
        }

        if (batteryState.MaxCapacity == 0 || batteryState.RemainingCapacity >= batteryState.MaxCapacity)
        {
            return null;
        }

        var rate = Math.Abs((double)batteryState.Rate);
        if (rate <= 0)
        {
            return null;
        }

        var remainingCapacity = batteryState.MaxCapacity - batteryState.RemainingCapacity;
        var hoursToFull = remainingCapacity / rate;
        if (double.IsNaN(hoursToFull) || double.IsInfinity(hoursToFull) || hoursToFull <= 0)
        {
            return null;
        }

        return TimeSpan.FromHours(hoursToFull);
    }

    private static string BuildBatterySummary(bool hasBattery, bool? onAcPower, bool isCharging, int? percentage, TimeSpan? remainingTime)
    {
        if (!hasBattery)
        {
            return "no battery detected";
        }

        if (isCharging && remainingTime is not null)
        {
            var timeText = FormatRemainingTime(remainingTime.Value);
            return percentage is int percent
                ? $"{timeText} to full ({percent}%)"
                : $"{timeText} to full";
        }

        if (onAcPower == true)
        {
            return percentage is int percent
                ? $"AC power ({percent}%)"
                : "AC power";
        }

        if (onAcPower == false && remainingTime is not null)
        {
            var timeText = FormatRemainingTime(remainingTime.Value);
            return percentage is int percent
                ? $"{timeText} left ({percent}%)"
                : $"{timeText} left";
        }

        if (percentage is int percentOnly)
        {
            return isCharging ? $"charging ({percentOnly}%)" : $"{percentOnly}% remaining";
        }

        return "battery status unavailable";
    }

    private static string FormatRemainingTime(TimeSpan remainingTime)
    {
        var totalMinutes = Math.Max(1, (int)Math.Round(remainingTime.TotalMinutes, MidpointRounding.AwayFromZero));
        if (totalMinutes < 60)
        {
            return $"{totalMinutes}m";
        }

        var hours = totalMinutes / 60;
        var minutes = totalMinutes % 60;
        return minutes == 0
            ? $"{hours}h"
            : $"{hours}h {minutes}m";
    }

    private static string BuildBatteryCareSummary(
        bool smartChargeSupported,
        bool smartChargeEnabled,
        bool chargeThresholdSupported,
        bool chargeThresholdEnabled,
        int? start,
        int? stop)
    {
        var smartChargeText = smartChargeSupported
            ? $"smart charge {(smartChargeEnabled ? "on" : "off")}"
            : "smart charge unavailable";

        var thresholdText = chargeThresholdSupported
            ? chargeThresholdEnabled && start is not null && stop is not null
                ? $"threshold {start}-{stop}%"
                : "threshold off"
            : "threshold unavailable";

        return $"{smartChargeText} | {thresholdText}";
    }

    private static double? TryReadBatteryRateWatts()
    {
        if (!TryReadSystemBatteryState(out var batteryState))
        {
            return null;
        }

        if (!batteryState.BatteryPresent || batteryState.Rate == 0)
        {
            return null;
        }

        if (batteryState.Discharging && batteryState.Rate < 0)
        {
            return batteryState.Rate / 1000.0;
        }

        if (batteryState.Charging && batteryState.Rate > 0)
        {
            return batteryState.Rate / 1000.0;
        }

        return null;
    }

    private static bool TryReadSystemBatteryState(out SystemBatteryState batteryState)
    {
        batteryState = default;
        return CallNtPowerInformation(
                   SystemBatteryStateInformationLevel,
                   IntPtr.Zero,
                   0,
                   out batteryState,
                   Marshal.SizeOf<SystemBatteryState>()) == 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessPowerThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte Reserved1;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemBatteryState
    {
        [MarshalAs(UnmanagedType.U1)]
        public bool AcOnLine;
        [MarshalAs(UnmanagedType.U1)]
        public bool BatteryPresent;
        [MarshalAs(UnmanagedType.U1)]
        public bool Charging;
        [MarshalAs(UnmanagedType.U1)]
        public bool Discharging;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 3)]
        public byte[] Spare1;

        public byte Tag;
        public uint MaxCapacity;
        public uint RemainingCapacity;
        public int Rate;
        public uint EstimatedTime;
        public uint DefaultAlert1;
        public uint DefaultAlert2;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus systemPowerStatus);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetPriorityClass(SafeProcessHandle process, uint priorityClass);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessInformation(
        SafeProcessHandle hProcess,
        int processInformationClass,
        ref ProcessPowerThrottlingState processInformation,
        uint processInformationSize);

    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern uint PowerSetUserConfiguredACPowerMode(ref Guid powerModeGuid);

    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern uint PowerSetUserConfiguredDCPowerMode(ref Guid powerModeGuid);

    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern uint CallNtPowerInformation(
        int informationLevel,
        IntPtr inputBuffer,
        int inputBufferLength,
        out SystemBatteryState outputBuffer,
        int outputBufferLength);
}
