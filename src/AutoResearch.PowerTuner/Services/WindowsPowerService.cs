using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Reflection;
using System.Text.RegularExpressions;
using AutoResearch.PowerTuner.Models;
using Microsoft.Win32.SafeHandles;

namespace AutoResearch.PowerTuner.Services;

public sealed partial class WindowsPowerService
{
    internal const string ManagedSchemeName = "Windows Power Turner Calibrated";
    private const string PreviousManagedSchemeName = "Windows Power Turner";
    private const string LegacyManagedSchemeName = "AutoResearch Power Tuner";
    private const string BalancedSchemeGuid = "381b4222-f694-41f0-9685-ff5bb260df2e";
    private static readonly Guid SleepSettings = new("238c9fa8-0aad-41ed-83f4-97be242c8f20");
    private static readonly Guid StandbyIdle = new("29f6c1db-86da-48c5-9fdb-f2b67b1f44da");
    private static readonly Guid ProcessorSettings = new("54533251-82be-4824-96c1-47b60b740d00");
    private static readonly Guid SystemCoolingPolicy = new("94d3a615-a899-4ac5-ae2b-e4d8f634367f");
    private static readonly Guid ProcessorBoostMode = new("be337238-0d82-4146-a960-4f3749d470c7");
    private static readonly Guid CoreParkingMax = new("ea062031-0e34-4ff1-9b6d-eb1059334028");
    private static readonly Guid CoreParkingMaxClass1 = new("ea062031-0e34-4ff1-9b6d-eb1059334029");
    private static readonly Guid ParkingIncreasePolicy = new("c7be0679-2817-4d69-9d02-519a537ed0c6");
    private static readonly Guid ParkingHeadroom = new("f735a673-2066-4f80-a0c5-ddee0cf1bf5d");
    private const int BalancedHeadroomPercent = 75;
    internal const int PowerSavingHeadroomPercent = 95;
    private static readonly Guid ParkingDecreaseTime = new("dfd10d17-d5eb-45dd-877a-9a34ddd15c82");
    private static readonly Guid HeterogeneousDecreaseTime = new("7f2492b6-60b1-45e5-ae55-773f8cd5caec");
    private static readonly Guid ParkingIncreaseTime = new("2ddd5a84-5a71-437e-912a-db0b8c788732");
    private static readonly Guid HeterogeneousIncreaseTime = new("4009efa7-e72d-4cba-9edf-91084ea8cbc3");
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

    public PowerSchemeInfo ApplyTier(PowerTier tier, bool quietFan) =>
        ApplyResolvedTier(PowerProfileCatalog.ForMode(tier, quietFan), quietFan);

    internal PowerSchemeInfo ApplyResolvedTier(PowerTier tier, bool quietFan)
    {
        var scheme = EnsureManagedScheme();
        ApplyResolvedTierToScheme(scheme.Guid, tier, quietFan);
        return scheme with { Active = true };
    }

    internal void ApplyTierToScheme(string guid, PowerTier tier, bool quietFan) =>
        ApplyResolvedTierToScheme(guid, PowerProfileCatalog.ForMode(tier, quietFan), quietFan);

    private void ApplyResolvedTierToScheme(string guid, PowerTier tier, bool quietFan)
    {
        var scheme = Guid.Parse(guid);
        WriteTierSettings(guid, tier);
        CheckPowerResult(PowerSetActiveScheme(IntPtr.Zero, scheme));
        var modeChanged = TrySetUserConfiguredPowerMode(PowerProfileCatalog.WindowsMode(tier, quietFan));
        if (modeChanged && tier.Key != "low" && tier.PerformanceCoreMaxFrequencyMhz > 0)
        {
            // Lenovo can replace the split frequency caps after a power-mode transition.
            Thread.Sleep(2000);
            WriteTierSettings(guid, tier);
            CheckPowerResult(PowerSetActiveScheme(IntPtr.Zero, scheme));
        }
    }

    internal bool ReconcilePowerSavingCpuPolicy(string guid) =>
        ReconcileResolvedPowerSavingCpuPolicy(guid, PowerProfileCatalog.DefaultTiers["low"], quietFan: false);

    internal bool ReconcileResolvedPowerSavingCpuPolicy(string guid, PowerTier tier, bool quietFan)
    {
        var scheme = Guid.Parse(guid);
        var expectedMode = PowerModeFor(PowerProfileCatalog.WindowsMode(tier, quietFan));
        if (!IsStillPowerSaving()) return false;

        if (!Mismatch(true) && !Mismatch(false)) return false;
        if (!IsStillPowerSaving()) return false;
        WriteTierSettings(guid, tier);
        if (!IsStillPowerSaving()) return false;
        CheckPowerResult(PowerSetActiveScheme(IntPtr.Zero, scheme));
        return true;

        bool Mismatch(bool ac)
        {
            foreach (var (setting, value, optional) in TierSettings(tier, ac))
            {
                if (TryReadIndex(scheme, ac, ProcessorSettings, setting, out var actual))
                {
                    if (actual != value) return true;
                }
                else if (!optional) throw new InvalidOperationException($"Missing processor setting {setting:D}.");
            }
            return false;
        }

        bool IsStillPowerSaving() => ActiveSchemeGuid() == scheme &&
            PowerGetUserConfiguredACPowerMode(out var acMode) == 0 && acMode == expectedMode &&
            PowerGetUserConfiguredDCPowerMode(out var dcMode) == 0 && dcMode == expectedMode;
    }

    internal void WriteTierSettings(string guid, PowerTier tier)
    {
        var scheme = Guid.Parse(guid);
        foreach (var ac in new[] { true, false })
            foreach (var (setting, value, optional) in TierSettings(tier, ac))
                WriteIndex(scheme, ac, ProcessorSettings, setting, (uint)value, optional);
    }

    private static IEnumerable<(Guid Setting, int Value, bool Optional)> TierSettings(PowerTier tier, bool ac)
    {
        for (var i = 0; i < ProcessorMinState.Length; i++)
        {
            // Older systems may not expose the extra processor efficiency classes.
            var optional = i != 0;
            var turbo = i == 1 && tier.AllowPerformanceCoreTurbo;
            yield return (ProcessorMinState[i], tier.MinCpuPercent, optional);
            yield return (ProcessorMaxState[i], turbo ? 100 : tier.MaxCpuPercent, optional);
            var frequency = i == 1 ? tier.EffectivePCoreFrequency : tier.MaxFrequencyMhz;
            yield return (ProcessorMaxFrequency[i], frequency, optional);
            yield return (ProcessorEnergyPreference[i], i == 1 ? tier.PerformanceCoreEpp ?? tier.Epp : tier.Epp, optional);
        }

        yield return (ProcessorBoostMode, tier.BoostMode, false);
        // Keep Balanced's active cooling policy when its Windows power mode changes.
        var passiveCooling = tier.Key == "low" || (tier.Key != "mid" && tier.Overlay == PowerOverlay.Efficiency);
        yield return (SystemCoolingPolicy, passiveCooling ? 0 : 1, false);
        yield return (CoreParkingMax, tier.MaxCoresPercent, false);
        yield return (CoreParkingMaxClass1, tier.MaxCoresPercent, true);
        yield return (ShortSchedulingPolicy, tier.ShortSchedPolicy, true);
        yield return (LongSchedulingPolicy, tier.LongSchedPolicy, true);

        // Restore the stock value when switching away from a tier that overrides it.
        var balanced = Guid.Parse(BalancedSchemeGuid);
        if (TryReadIndex(balanced, ac, ProcessorSettings, ParkingHeadroom, out var headroom))
        {
            var threshold = tier.ParkingHeadroomPercent ?? (tier.Key == "mid" ? BalancedHeadroomPercent
                : tier.ConsolidateCores ? PowerSavingHeadroomPercent : (int)headroom);
            yield return (ParkingHeadroom, threshold, false);
        }
        foreach (var (setting, requested, saving) in new (Guid, int?, int)[]
        {
            (ParkingIncreasePolicy, tier.UnparkPolicy, 1),
            (ParkingIncreaseTime, tier.UnparkDelay, 8),
            (HeterogeneousIncreaseTime, tier.HeterogeneousUnparkDelay, 4),
            (ParkingDecreaseTime, tier.ReparkDelay, 1),
            (HeterogeneousDecreaseTime, tier.HeterogeneousReparkDelay, 1),
        })
            if (TryReadIndex(balanced, ac, ProcessorSettings, setting, out var standard))
                yield return (setting, requested ?? (tier.ConsolidateCores ? saving : (int)standard), false);
    }

    private static void CheckPowerResult(uint result)
    {
        if (result != 0)
        {
            throw new Win32Exception((int)result);
        }
    }

    public BatteryEstimate GetBatteryEstimate(bool includeBatteryPower = true)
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

        var batteryState = hasBattery && (includeBatteryPower || isCharging) && TryReadSystemBatteryState(out var state)
            ? state : (SystemBatteryState?)null;
        TimeSpan? remainingTime = null;
        if (isCharging)
        {
            remainingTime = batteryState is { } charging ? ReadSystemChargeCompletionTime(charging) : null;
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

        var batteryRateWatts = includeBatteryPower && batteryState is { } battery ? ReadBatteryRateWatts(battery) : null;
        var summary = BuildBatterySummary(hasBattery, onAcPower, isCharging, percent, remainingTime);
        return new BatteryEstimate(true, onAcPower, isCharging, hasBattery, percent, remainingTime, batteryRateWatts, summary);
    }

    public LenovoBatteryCareStatus GetLenovoBatteryCareStatus()
    {
        if (!IsAdministrator())
        {
            return LenovoBatteryCareStatus.Unavailable("administrator required");
        }

        var assemblyPath = GetLenovoPowerRpcAssemblyPath();
        if (assemblyPath is null)
        {
            return LenovoBatteryCareStatus.Unavailable("Lenovo battery RPC not installed");
        }

        try
        {
            return WithLenovoRpcClient<LenovoBatteryCareStatus>((client, clientType) =>
            {
                var smart = ReadLenovoSmartCharge(client, clientType);
                return new LenovoBatteryCareStatus(smart.Supported, smart.Enabled, smart.LimitActive, smart.Start, smart.Stop);
            }, assemblyPath);
        }
        catch (Exception ex)
        {
            return LenovoBatteryCareStatus.Unavailable(ex.Message);
        }
    }

    public void SetLenovoSmartCharge(bool enabled)
    {
        if (!IsAdministrator())
        {
            throw new InvalidOperationException("Lenovo battery care changes require administrator privileges.");
        }

        WithLenovoRpcClient((client, clientType) => WriteLenovoSmartCharge(client, clientType, enabled));
    }

    private static (bool Supported, bool Enabled, bool LimitActive, int Start, int Stop) ReadLenovoSmartCharge(object client, Type clientType)
    {
        var args = new object?[] { false, false, false, 0, 0, 0, 0 };
        var result = InvokeLenovoMethod(clientType, client, "ClientGetSmartCharge", args);
        return (result == 0 && (bool)args[0]!, (bool)args[1]!, (bool)args[2]!, (int)args[3]!, (int)args[4]!);
    }

    private static int WriteLenovoSmartCharge(object client, Type clientType, bool enabled)
    {
        var before = ReadLenovoSmartCharge(client, clientType);
        if (!before.Supported) throw new InvalidOperationException("Lenovo Smart Charge is unavailable.");
        if (before.Enabled == enabled) return 0;

        // Match Vantage's automatic charge limit; zeroes turn Smart Charge off.
        var result = InvokeLenovoMethod(clientType, client, "ClientSetSmartCharge", [enabled ? 75 : 0, enabled ? 80 : 0]);
        if (result != 0)
            throw new InvalidOperationException($"Lenovo Smart Charge update failed with code {result}.");

        var after = ReadLenovoSmartCharge(client, clientType);
        if (!after.Supported || after.Enabled != enabled)
            throw new InvalidOperationException("Lenovo did not confirm the Smart Charge change. Refresh Battery Care or check Lenovo Vantage.");

        return 0;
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
        var paths = GetDeviceInterfacePaths(LaptopSlateIndicatorInterface);
        return paths.Length switch
        {
            0 => throw new InvalidOperationException("No Windows laptop/slate indicator was found."),
            1 => paths[0],
            _ => throw new InvalidOperationException("More than one Windows laptop/slate indicator was found."),
        };
    }

    internal static string[] GetDeviceInterfacePaths(Guid interfaceClass)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var result = CM_Get_Device_Interface_List_SizeW(out var length, ref interfaceClass, null, PresentDeviceInterfaces);
            if (result != 0)
            {
                throw new InvalidOperationException($"Could not query Windows device interfaces (ConfigMgr 0x{result:X}).");
            }

            var buffer = new char[length];
            result = CM_Get_Device_Interface_ListW(ref interfaceClass, null, buffer, length, PresentDeviceInterfaces);
            if (result == ConfigManagerBufferSmall)
            {
                continue;
            }

            if (result != 0)
            {
                throw new InvalidOperationException($"Could not list Windows device interfaces (ConfigMgr 0x{result:X}).");
            }

            return new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        }

        throw new InvalidOperationException("The Windows device interface list changed. Try again.");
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
        var processes = Process.GetProcesses();
        try
        {
            return processes
                .Where(process => !string.IsNullOrWhiteSpace(process.ProcessName))
                .Select(process => (process.Id, process.ProcessName + ".exe"))
                .ToList();
        }
        finally { foreach (var process in processes) process.Dispose(); }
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

    private PowerSchemeInfo EnsureManagedScheme()
    {
        var schemes = ListSchemes();
        var existing = FindManagedScheme(schemes);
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
            // Preserve the user's Windows idle timeout when replacing a legacy plan.
            var source = Guid.Parse(previous.Guid);
            var destination = Guid.Parse(guid);
            if (TryReadIndex(source, true, SleepSettings, StandbyIdle, out var ac))
                WriteIndex(destination, true, SleepSettings, StandbyIdle, ac, optional: false);
            if (TryReadIndex(source, false, SleepSettings, StandbyIdle, out var dc))
                WriteIndex(destination, false, SleepSettings, StandbyIdle, dc, optional: false);
        }

        RunCommand("powercfg", "/changename", guid, ManagedSchemeName);
        return new PowerSchemeInfo(guid, ManagedSchemeName, false);
    }

    private static PowerSchemeInfo? FindManagedScheme(IReadOnlyList<PowerSchemeInfo> schemes) =>
        schemes.FirstOrDefault(item => item.Name.Equals(ManagedSchemeName, StringComparison.OrdinalIgnoreCase));

    private static Guid PowerModeFor(PowerOverlay overlay) => overlay switch
        {
            PowerOverlay.Performance => PowerModeBestPerformance,
            PowerOverlay.Efficiency => PowerModeBestEfficiency,
            _ => PowerModeBalanced,
        };

    private static bool TrySetUserConfiguredPowerMode(PowerOverlay overlay)
    {
        var desiredMode = PowerModeFor(overlay);
        try
        {
            var acChanged = PowerGetUserConfiguredACPowerMode(out var ac) != 0 || ac != desiredMode;
            var dcChanged = PowerGetUserConfiguredDCPowerMode(out var dc) != 0 || dc != desiredMode;
            var acUpdated = acChanged && PowerSetUserConfiguredACPowerMode(ref desiredMode) == 0;
            var dcUpdated = dcChanged && PowerSetUserConfiguredDCPowerMode(ref desiredMode) == 0;
            return acUpdated || dcUpdated;
        }
        catch (DllNotFoundException)
        {
        }
        catch (EntryPointNotFoundException)
        {
        }
        return false;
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

    private static T WithLenovoRpcClient<T>(Func<object, Type, T> action, string? assemblyPath = null)
    {
        assemblyPath ??= GetLenovoPowerRpcAssemblyPath()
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

    private static TimeSpan? ReadSystemChargeCompletionTime(SystemBatteryState batteryState)
    {
        if (!batteryState.BatteryPresent || !batteryState.Charging || batteryState.Rate <= 0)
        {
            return null;
        }

        if (batteryState.MaxCapacity == 0 || batteryState.RemainingCapacity >= batteryState.MaxCapacity)
        {
            return null;
        }

        var remainingCapacity = batteryState.MaxCapacity - batteryState.RemainingCapacity;
        var hoursToFull = remainingCapacity / (double)batteryState.Rate;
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

    private static double? ReadBatteryRateWatts(SystemBatteryState batteryState)
    {
        if (!batteryState.BatteryPresent || batteryState.Rate is 0 or int.MinValue)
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
        public byte SystemStatusFlag;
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
    private static extern uint PowerReadACValueIndex(IntPtr root, in Guid scheme, in Guid subgroup, in Guid setting, out uint value);

    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern uint PowerReadDCValueIndex(IntPtr root, in Guid scheme, in Guid subgroup, in Guid setting, out uint value);

    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern uint PowerWriteACValueIndex(IntPtr root, in Guid scheme, in Guid subgroup, in Guid setting, uint value);

    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern uint PowerWriteDCValueIndex(IntPtr root, in Guid scheme, in Guid subgroup, in Guid setting, uint value);

    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern uint PowerSetActiveScheme(IntPtr root, in Guid scheme);

    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern uint PowerGetUserConfiguredACPowerMode(out Guid powerModeGuid);

    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern uint PowerGetUserConfiguredDCPowerMode(out Guid powerModeGuid);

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
