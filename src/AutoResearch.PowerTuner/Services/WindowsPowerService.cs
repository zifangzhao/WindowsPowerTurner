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
    internal const string ManagedSchemeName = "Windows Power Turner Calibrated";
    private const string PreviousManagedSchemeName = "Windows Power Turner";
    private const string LegacyManagedSchemeName = "AutoResearch Power Tuner";
    private const string BalancedSchemeGuid = "381b4222-f694-41f0-9685-ff5bb260df2e";
    private const string SubSleep = "238c9fa8-0aad-41ed-83f4-97be242c8f20";
    private const string StandbyIdle = "29f6c1db-86da-48c5-9fdb-f2b67b1f44da";
    private static readonly Guid ProcessorSettings = new("54533251-82be-4824-96c1-47b60b740d00");
    private static readonly Guid SystemCoolingPolicy = new("94d3a615-a899-4ac5-ae2b-e4d8f634367f");
    private static readonly Guid ProcessorBoostMode = new("be337238-0d82-4146-a960-4f3749d470c7");
    private static readonly Guid CoreParkingMax = new("ea062031-0e34-4ff1-9b6d-eb1059334028");
    private static readonly Guid CoreParkingMaxClass1 = new("ea062031-0e34-4ff1-9b6d-eb1059334029");
    private static readonly Guid ShortSchedulingPolicy = new("bae08b81-2d5e-4688-ad6a-13243356654b");
    private static readonly Guid LongSchedulingPolicy = new("93b8b6dc-0698-4d1c-9ee4-0644e900c85d");
    private static readonly Guid[] ProcessorMinState =
    [
        new("893dee8e-2bef-41e0-89c6-b55d0929964c"),
        new("893dee8e-2bef-41e0-89c6-b55d0929964d"),
        new("893dee8e-2bef-41e0-89c6-b55d0929964e"),
    ];
    private static readonly Guid[] ProcessorMaxState =
    [
        new("bc5038f7-23e0-4960-96da-33abaf5935ec"),
        new("bc5038f7-23e0-4960-96da-33abaf5935ed"),
        new("bc5038f7-23e0-4960-96da-33abaf5935ee"),
    ];
    private static readonly Guid[] ProcessorMaxFrequency =
    [
        new("75b0ae3f-bce0-45a7-8c89-c9611c25e100"),
        new("75b0ae3f-bce0-45a7-8c89-c9611c25e101"),
        new("75b0ae3f-bce0-45a7-8c89-c9611c25e102"),
    ];
    private static readonly Guid[] ProcessorEnergyPreference =
    [
        new("36687f9e-e3a5-4dbf-b1dc-15eb381c6863"),
        new("36687f9e-e3a5-4dbf-b1dc-15eb381c6864"),
        new("36687f9e-e3a5-4dbf-b1dc-15eb381c6865"),
    ];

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
    private const string TabletWacomDevice = @"ACPI\WACF2200\4&1537A7DD&0";
    private const string TabletSensorDevice = @"PCI\VEN_8086&DEV_7E45&SUBSYS_232A17AA&REV_20\3&11583659&1&90";
    private const int SmConvertibleSlateMode = 0x2003;
    private const uint PresentDeviceInterfaces = 0;
    private const uint ConfigManagerBufferSmall = 0x1A;
    private const uint GenericWrite = 0x40000000;
    private const uint OpenExisting = 3;
    private const uint DeviceStarted = 0x00000008;
    private const uint DeviceHasProblem = 0x00000400;
    private const uint DeviceProblemDisabled = 22;
    private const string LenovoPowerRpcClientTypeName = "ThinkPowerClient.RpcClient";
    private const string LenovoPowerRpcClientFileName = "Lenovo.Vantage.PowerRpcClient.dll";
    private const string LenovoPowerRpcRoot = @"C:\ProgramData\Lenovo\Vantage\Addins\MultimediaAddin";
    private static readonly Guid LaptopSlateIndicatorInterface = new("317fc439-3f77-41c8-b09e-08ad63272aa3");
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

    public PowerSchemeInfo ApplyTier(PowerTier tier)
    {
        var scheme = EnsureManagedScheme();
        WriteTierSettings(scheme.Guid, tier);
        CheckPowerResult(PowerSetActiveScheme(IntPtr.Zero, Guid.Parse(scheme.Guid)));
        TrySetUserConfiguredPowerMode(tier.Overlay);
        return scheme with { Active = true };
    }

    internal void WriteTierSettings(string guid, PowerTier tier)
    {
        var scheme = Guid.Parse(guid);
        for (var i = 0; i < ProcessorMinState.Length; i++)
        {
            // Older systems may not expose the extra processor efficiency classes.
            var optional = i != 0;
            var turbo = i == 1 && tier.AllowPerformanceCoreTurbo;
            WriteProcessorValue(scheme, ProcessorMinState[i], 5, optional);
            WriteProcessorValue(scheme, ProcessorMaxState[i], turbo ? 100 : tier.MaxCpuPercent, optional);
            WriteProcessorValue(scheme, ProcessorMaxFrequency[i], turbo ? 0 : tier.MaxFrequencyMhz, optional);
            WriteProcessorValue(scheme, ProcessorEnergyPreference[i], tier.Epp, optional);
        }

        WriteProcessorValue(scheme, ProcessorBoostMode, tier.BoostMode);
        WriteProcessorValue(scheme, SystemCoolingPolicy, tier.Overlay == PowerOverlay.Efficiency ? 0 : 1);
        WriteProcessorValue(scheme, CoreParkingMax, tier.MaxCoresPercent);
        WriteProcessorValue(scheme, CoreParkingMaxClass1, tier.MaxCoresPercent, optional: true);
        WriteProcessorValue(scheme, ShortSchedulingPolicy, tier.ShortSchedPolicy, optional: true);
        WriteProcessorValue(scheme, LongSchedulingPolicy, tier.LongSchedPolicy, optional: true);
    }

    private static void WriteProcessorValue(Guid scheme, Guid setting, int value, bool optional = false)
    {
        var acResult = PowerWriteACValueIndex(IntPtr.Zero, scheme, ProcessorSettings, setting, (uint)value);
        var dcResult = PowerWriteDCValueIndex(IntPtr.Zero, scheme, ProcessorSettings, setting, (uint)value);
        if (!optional)
        {
            CheckPowerResult(acResult);
            CheckPowerResult(dcResult);
        }
    }

    private static void CheckPowerResult(uint result)
    {
        if (result != 0)
        {
            throw new Win32Exception((int)result);
        }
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

    public (bool Available, bool? Enabled) GetTabletModeState()
    {
        var wacom = GetDeviceState(TabletWacomDevice);
        if (!wacom.Present)
        {
            return (false, null);
        }

        var sensor = GetDeviceState(TabletSensorDevice);
        bool? enabled = wacom.Started && sensor.Started ? true
            : wacom.Disabled && !sensor.Present ? false
            : null;
        return (true, enabled);
    }

    public static bool? IsWindowsInTabletPosture() => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)
        ? GetSystemMetrics(SmConvertibleSlateMode) == 0
        : null;

    public string? SetTabletMode(bool enabled)
    {
        if (!IsAdministrator())
        {
            throw new InvalidOperationException("Tablet mode changes require administrator privileges.");
        }

        var (available, _) = GetTabletModeState();
        if (!available)
        {
            throw new InvalidOperationException("The configured tablet-mode hardware was not found.");
        }

        var pnpUtil = Path.Combine(Environment.SystemDirectory, "pnputil.exe");
        if (enabled)
        {
            if (!GetDeviceState(TabletWacomDevice).Started)
            {
                RunCommand(pnpUtil, "/enable-device", TabletWacomDevice);
            }

            // Rescan first when the sensor was removed by the disable action.
            if (!GetDeviceState(TabletSensorDevice).Present)
            {
                RunCommand(pnpUtil, "/scan-devices");
            }

            if (!GetDeviceState(TabletSensorDevice).Started)
            {
                RunCommand(pnpUtil, "/enable-device", TabletSensorDevice);
            }
        }
        else
        {
            if (!GetDeviceState(TabletWacomDevice).Disabled)
            {
                RunCommand(pnpUtil, "/disable-device", TabletWacomDevice);
            }

            if (GetDeviceState(TabletSensorDevice).Present)
            {
                RunCommand(pnpUtil, "/remove-device", TabletSensorDevice);
            }
        }

        if (GetTabletModeState().Enabled != enabled)
        {
            throw new InvalidOperationException("Windows reported an incomplete tablet-mode change. Check the device status before retrying.");
        }

        return enabled ? null : TryExitWindowsTabletPosture();
    }

    private static string? TryExitWindowsTabletPosture()
    {
        if (IsWindowsInTabletPosture() != true)
        {
            return null;
        }

        try
        {
            var path = GetLaptopSlateIndicatorPath();
            using var indicator = CreateFileW(path, GenericWrite, 0, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
            if (indicator.IsInvalid)
            {
                throw CreateWin32Error("Could not open the Windows laptop/slate indicator");
            }

            if (IsWindowsInTabletPosture() != true)
            {
                return null;
            }

            // Exactly one byte requests a toggle. The byte value does not select the posture.
            byte toggle = 0;
            if (!WriteFile(indicator, ref toggle, 1, out var written, IntPtr.Zero))
            {
                throw CreateWin32Error("Could not toggle the Windows laptop/slate indicator");
            }

            if (written != 1)
            {
                return "The Windows laptop/slate indicator did not accept the toggle.";
            }
        }
        catch (InvalidOperationException ex)
        {
            return ex.Message;
        }

        // The shell can receive the posture change after the write completes.
        for (var attempt = 0; attempt < 10 && IsWindowsInTabletPosture() == true; attempt++)
        {
            Thread.Sleep(100);
        }

        return IsWindowsInTabletPosture() == true ? "Windows still reports tablet posture." : null;
    }

    private static string GetLaptopSlateIndicatorPath()
    {
        var interfaceClass = LaptopSlateIndicatorInterface;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var result = CM_Get_Device_Interface_List_SizeW(out var length, ref interfaceClass, null, PresentDeviceInterfaces);
            if (result != 0)
            {
                throw new InvalidOperationException($"Could not query Windows laptop/slate indicators (ConfigMgr 0x{result:X}).");
            }

            var buffer = new char[length];
            result = CM_Get_Device_Interface_ListW(ref interfaceClass, null, buffer, length, PresentDeviceInterfaces);
            if (result == ConfigManagerBufferSmall)
            {
                continue;
            }

            if (result != 0)
            {
                throw new InvalidOperationException($"Could not list Windows laptop/slate indicators (ConfigMgr 0x{result:X}).");
            }

            var paths = new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries);
            return paths.Length switch
            {
                0 => throw new InvalidOperationException("No Windows laptop/slate indicator was found."),
                1 => paths[0],
                _ => throw new InvalidOperationException("More than one Windows laptop/slate indicator was found."),
            };
        }

        throw new InvalidOperationException("The Windows laptop/slate indicator list changed. Try again.");
    }

    private static (bool Present, bool Started, bool Disabled) GetDeviceState(string instanceId)
    {
        if (CM_Locate_DevNodeW(out var device, instanceId, 0) != 0)
        {
            return (false, false, false);
        }

        if (CM_Get_DevNode_Status(out var status, out var problem, device, 0) != 0)
        {
            return (true, false, false);
        }

        return (true, (status & DeviceStarted) != 0,
            (status & DeviceHasProblem) != 0 && problem == DeviceProblemDisabled);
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

        // Start from Windows defaults so older presets cannot leave hidden CPU settings behind.
        var output = RunCommand("powercfg", "/duplicatescheme", BalancedSchemeGuid);
        var match = GuidPattern.Match(output);
        if (!match.Success)
        {
            throw new InvalidOperationException("Windows duplicated a scheme but did not return the new GUID.");
        }

        var guid = match.Groups[1].Value;
        var previous = schemes.FirstOrDefault(item => item.Active &&
            (item.Name.Equals(PreviousManagedSchemeName, StringComparison.OrdinalIgnoreCase) ||
             item.Name.Equals(LegacyManagedSchemeName, StringComparison.OrdinalIgnoreCase)));
        if (previous is not null)
        {
            var (ac, dc) = GetSleepTimeoutMinutes(previous.Guid);
            if (ac is int acValue) SetValue(guid, "ac", SubSleep, StandbyIdle, acValue);
            if (dc is int dcValue) SetValue(guid, "dc", SubSleep, StandbyIdle, dcValue);
        }

        RunCommand("powercfg", "/changename", guid, ManagedSchemeName);
        return new PowerSchemeInfo(guid, ManagedSchemeName, false);
    }

    private static void TrySetUserConfiguredPowerMode(PowerOverlay overlay)
    {
        var desiredMode = overlay switch
        {
            PowerOverlay.Performance => PowerModeBestPerformance,
            PowerOverlay.Efficiency => PowerModeBestEfficiency,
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

    private void SetValue(string schemeGuid, string mode, string subgroupGuid, string settingGuid, int value)
    {
        if (mode.Equals("ac", StringComparison.OrdinalIgnoreCase))
        {
            RunCommand("powercfg", "/setacvalueindex", schemeGuid, subgroupGuid, settingGuid, value.ToString(CultureInfo.InvariantCulture));
            return;
        }

        RunCommand("powercfg", "/setdcvalueindex", schemeGuid, subgroupGuid, settingGuid, value.ToString(CultureInfo.InvariantCulture));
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

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Locate_DevNodeW(out uint device, string instanceId, uint flags);

    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern uint CM_Get_DevNode_Status(out uint status, out uint problem, uint device, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Get_Device_Interface_List_SizeW(out uint length, ref Guid interfaceClass, string? deviceId, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Get_Device_Interface_ListW(ref Guid interfaceClass, string? deviceId, [Out] char[] buffer, uint length, uint flags);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetSystemMetrics(int index);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint access, uint shareMode, IntPtr securityAttributes,
        uint creationDisposition, uint flags, IntPtr templateFile);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WriteFile(SafeFileHandle file, ref byte buffer, uint length, out uint written, IntPtr overlapped);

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
    private static extern uint PowerWriteACValueIndex(IntPtr root, in Guid scheme, in Guid subgroup, in Guid setting, uint value);

    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern uint PowerWriteDCValueIndex(IntPtr root, in Guid scheme, in Guid subgroup, in Guid setting, uint value);

    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern uint PowerSetActiveScheme(IntPtr root, in Guid scheme);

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
