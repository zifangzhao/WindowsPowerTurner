using System.IO;
using System.Text.Json;
using AutoResearch.PowerTuner.Models;

namespace AutoResearch.PowerTuner.Services;

internal enum PeripheralDevice { Gpu, Nvme, Usb, Wifi, WifiTransmit, Brightness, All }
internal enum PeripheralPowerAction { Enable, Disable, Restore }
internal sealed record PeripheralStatus(string Text, bool HasBackup = false, string? Detail = null);

public sealed partial class WindowsPowerService
{
    private const string WifiTransmitSnapshot = "wifi-transmit-restore.json";
    private const string BrightnessSnapshot = "brightness-restore.json";
    private static readonly Guid DiskSettings = new("0012ee47-9041-4b5d-9b77-535fba8b1442");
    private static readonly Guid UsbSettings = new("2a737441-1930-4402-8d77-b2bebba308a3");
    private static readonly PeripheralPolicy[] PeripheralPolicies =
    [
        new(PeripheralDevice.Gpu, new("44f3beca-a7c0-460e-9df2-bb8b99e0cba6"), new("3619c3f2-afb2-4afc-b0e9-e7fef372de36"), 0),
        new(PeripheralDevice.Nvme, DiskSettings, new("d639518a-e56d-4345-8af2-b9f32fb26109"), 100),
        new(PeripheralDevice.Nvme, DiskSettings, new("fc95af4d-40e7-4b6d-835a-56d131dbc80e"), 100, 200),
        new(PeripheralDevice.Nvme, DiskSettings, new("d3d55efd-c1ff-424e-9dc3-441be7833010"), 1000),
        new(PeripheralDevice.Nvme, DiskSettings, new("dbc9e238-6de9-49e3-92cd-8c2b4946b472"), 200),
        new(PeripheralDevice.Nvme, new("501a4d13-42af-4429-9fd1-a8218c268e20"), new("ee12f906-d277-404b-b6da-e5fa1a576df5"), 2),
        new(PeripheralDevice.Usb, UsbSettings, new("48e6b7a6-50f5-4782-a5d4-53bb8f07e226"), 1),
        new(PeripheralDevice.Usb, UsbSettings, new("d4e98f31-5ffe-4ce1-be31-1b38b384c009"), 3),
        new(PeripheralDevice.Wifi, new("19cbb8fa-5279-450e-9fac-8a3d5fedd0c1"), new("12bbebe6-58d6-4636-95bb-3217ef867c1a"), 3),
    ];

    // NVMe targets follow the Windows Power Saver defaults; PCIe is a separate, shared link policy.
    private sealed record PeripheralPolicy(PeripheralDevice Device, Guid Group, Guid Setting, uint Ac, uint? Dc = null)
    {
        public uint Target(bool ac) => ac ? Ac : Dc ?? Ac;
    }

    private sealed record PowerIndexes(uint Ac, uint Dc);

    internal static string PeripheralLabel(PeripheralDevice device) => device switch
    {
        PeripheralDevice.Gpu => "Intel GPU",
        PeripheralDevice.Nvme => "NVMe / PCIe",
        PeripheralDevice.Usb => "USB",
        PeripheralDevice.Wifi => "Wi-Fi power policy",
        PeripheralDevice.Brightness => "Brightness",
        _ => throw new ArgumentOutOfRangeException(nameof(device)),
    };

    internal (string Plan, Dictionary<PeripheralDevice, PeripheralStatus> Devices) ReadPeripheralPowerPlan(PowerSchemeInfo? appliedPlan)
    {
        try
        {
            var managed = appliedPlan ?? FindManagedScheme(ListSchemes());
            if (managed != null)
            {
                var plan = managed.Active ? "Turner plan active. Status covers AC and battery settings."
                    : "Turner plan inactive. Select a Turner preset to use its settings.";
                return (plan, ReadPeripheralPlanStatus(Guid.Parse(managed.Guid)));
            }
            return ("Select a Turner preset to create the app power plan.", PlanDevices(new("No app plan")));
        }
        catch (Exception ex)
        {
            return ("Turner power plan unavailable.", PlanDevices(new("Unavailable", Detail: ErrorSummary(ex))));
        }

        static Dictionary<PeripheralDevice, PeripheralStatus> PlanDevices(PeripheralStatus status) => PeripheralPolicies
            .Select(policy => policy.Device).Distinct().ToDictionary(device => device, _ => status);
    }

    internal static PeripheralStatus ReadPeripheralDeviceStatus(PeripheralDevice device)
    {
        var (snapshot, script) = device switch
        {
            PeripheralDevice.Brightness => (BrightnessSnapshot, DisplayBrightnessCommand),
            PeripheralDevice.WifiTransmit => (WifiTransmitSnapshot, WifiTransmitPowerCommand),
            _ => throw new ArgumentOutOfRangeException(nameof(device)),
        };
        var path = PeripheralSnapshotPath(snapshot);
        var saved = File.Exists(path);
        try { return new(RunPeripheralCommand(path, null, script), saved); }
        catch (Exception ex) { return new("Unavailable", saved, ErrorSummary(ex)); }
    }

    private static string ErrorSummary(Exception error) => error.Message.Split('\n', 2)[0].Trim();

    internal static Dictionary<PeripheralDevice, PeripheralStatus> ReadPeripheralPlanStatus(Guid scheme)
    {
        var saved = ReadPeripheralSnapshot(PlanSnapshotPath(scheme));
        var states = new Dictionary<PeripheralDevice, PeripheralStatus>();
        foreach (var group in PeripheralPolicies.GroupBy(policy => policy.Device))
        {
            var supported = 0;
            var acMatches = 0;
            var dcMatches = 0;
            foreach (var policy in group)
            {
                if (!TryReadIndex(scheme, true, policy.Group, policy.Setting, out var ac) ||
                    !TryReadIndex(scheme, false, policy.Group, policy.Setting, out var dc)) continue;
                supported++;
                if (ac == policy.Ac) acMatches++;
                if (dc == policy.Target(false)) dcMatches++;
            }
            var status = supported == 0 ? "Not supported" : acMatches == supported && dcMatches == supported ? "Enabled"
                : acMatches + dcMatches == 0 ? "Disabled" : "Mixed";
            states[group.Key] = new(status, group.Any(policy => saved.ContainsKey(policy.Setting)),
                supported == 0 ? null : $"Savings match {acMatches}/{supported} settings on AC and {dcMatches}/{supported} on battery.");
        }
        return states;
    }

    internal void SetPeripheralPower(PeripheralDevice device, PeripheralPowerAction action, Func<bool> confirmWifiRestart, Action<string> report)
    {
        var saving = action == PeripheralPowerAction.Enable;
        if (device is not (PeripheralDevice.Brightness or PeripheralDevice.WifiTransmit))
        {
            PowerSchemeInfo? managed = null;
            try { managed = saving ? EnsureManagedScheme() : FindManagedScheme(ListSchemes()); }
            catch (Exception ex) { report($"Power plan: {ex.Message}"); }

            if (managed is not null)
            {
                var scheme = Guid.Parse(managed.Guid);
                try
                {
                    var changed = ApplyPeripheralPowerToScheme(scheme, device, action, report);
                    if (ActiveSchemeGuid() == scheme)
                    {
                        if (changed) CheckPowerResult(PowerSetActiveScheme(IntPtr.Zero, scheme));
                    }
                    else if (saving) report("Select an app profile to use the saved plan settings.");
                }
                catch (Exception ex) { report($"Could not activate saved power settings: {ex.Message}"); }
            }
            else if (!saving) report("No Turner power plan to update.");
        }

        if (device is PeripheralDevice.Brightness or PeripheralDevice.All)
        {
            try
            {
                var path = PeripheralSnapshotPath(BrightnessSnapshot);
                report(saving || File.Exists(path) ? RunPeripheralCommand(path, action, DisplayBrightnessCommand)
                    : "Brightness: no saved value.");
            }
            catch (Exception ex) { report($"Brightness: {ex.Message}"); }
        }

        if (device is PeripheralDevice.WifiTransmit or PeripheralDevice.All)
        {
            try
            {
                var hadSnapshot = File.Exists(PeripheralSnapshotPath(WifiTransmitSnapshot));
                var applied = ApplyWifiTransmitPower(action, confirmWifiRestart);
                report(!applied ? "Wi-Fi transmit power left unchanged." : saving ? "Wi-Fi transmit power: Lowest."
                    : !hadSnapshot ? "Wi-Fi transmit power: no saved value."
                    : action == PeripheralPowerAction.Restore ? "Wi-Fi transmit power restored." : "Wi-Fi transmit savings disabled.");
            }
            catch (Exception ex) { report($"Wi-Fi transmit power: {ex.Message}"); }
        }
    }

    internal static bool ApplyPeripheralPowerToScheme(Guid scheme, PeripheralDevice device, PeripheralPowerAction action, Action<string> report)
    {
        var path = PlanSnapshotPath(scheme);
        var saved = ReadPeripheralSnapshot(path);
        var saving = action == PeripheralPowerAction.Enable;
        var changed = false;

        foreach (var group in PeripheralPolicies.Where(policy => device == PeripheralDevice.All || policy.Device == device)
                     .GroupBy(policy => policy.Device))
        {
            var succeeded = 0;
            var unavailable = 0;
            var failed = 0;
            foreach (var policy in group)
            {
                try
                {
                    var target = saving ? new PowerIndexes(policy.Ac, policy.Target(false))
                        : saved.GetValueOrDefault(policy.Setting);
                    if (target is null) continue;
                    if (!TryReadIndex(scheme, true, policy.Group, policy.Setting, out var ac) ||
                        !TryReadIndex(scheme, false, policy.Group, policy.Setting, out var dc))
                    {
                        unavailable++;
                        continue;
                    }

                    var current = new PowerIndexes(ac, dc);
                    if (current != target)
                    {
                        if (saving && saved.TryAdd(policy.Setting, current))
                        {
                            try { SaveSnapshot(); }
                            catch { saved.Remove(policy.Setting); throw; }
                        }
                        if (ac != target.Ac)
                        {
                            WriteIndex(scheme, true, policy.Group, policy.Setting, target.Ac, optional: false);
                            changed = true;
                        }
                        if (dc != target.Dc)
                        {
                            WriteIndex(scheme, false, policy.Group, policy.Setting, target.Dc, optional: false);
                            changed = true;
                        }
                    }
                    if (action == PeripheralPowerAction.Restore && saved.Remove(policy.Setting))
                    {
                        try { SaveSnapshot(); }
                        catch { saved.Add(policy.Setting, target); throw; }
                    }
                    succeeded++;
                }
                catch (Exception ex)
                {
                    failed++;
                    report($"{PeripheralLabel(group.Key)}: {ex.Message}");
                }
            }
            var outcome = succeeded > 0 ? saving ? "savings enabled" : action == PeripheralPowerAction.Restore ? "restored" : "savings disabled"
                : failed > 0 ? "not applied" : unavailable > 0 ? "not supported" : "no saved values";
            var partial = succeeded > 0 && unavailable + failed > 0 ? " where supported" : "";
            report($"{PeripheralLabel(group.Key)}: {outcome}{partial}.");
        }
        return changed;

        void SaveSnapshot()
        {
            if (saved.Count == 0) File.Delete(path);
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(saved));
                File.Move(path + ".tmp", path, overwrite: true);
            }
        }
    }

    private static string PeripheralSnapshotPath(string name) => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Windows Power Turner", name);

    private static string PlanSnapshotPath(Guid scheme) => PeripheralSnapshotPath($"peripheral-restore-{scheme:D}.json");

    private static Dictionary<Guid, PowerIndexes> ReadPeripheralSnapshot(string path) => File.Exists(path)
        ? JsonSerializer.Deserialize<Dictionary<Guid, PowerIndexes>>(File.ReadAllText(path))
          ?? throw new InvalidDataException("Could not read the saved peripheral power settings.")
        : [];

    private static string RunPeripheralCommand(string path, PeripheralPowerAction? action, string script, string arguments = "")
    {
        var powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var escapedPath = path.Replace("'", "''", StringComparison.Ordinal);
        var command = $"$path = '{escapedPath}'; $action = '{action?.ToString() ?? "Read"}'; {arguments}\n{script}";
        return RunCommand(powershell, "-NoProfile", "-NonInteractive", "-Command", command);
    }

    private const string DisplayBrightnessCommand = """
        $ErrorActionPreference = 'Stop'
        $powerSaving = $action -eq 'Enable'
        $saved = if ($action -ne 'Read' -and [IO.File]::Exists($path)) { Get-Content -LiteralPath $path -Raw | ConvertFrom-Json }
        if ($action -in 'Disable', 'Restore' -and !$saved) { return }
        $panels = @(Get-CimInstance -Namespace root/wmi -ClassName WmiMonitorBrightness | Where-Object Active)
        if ($saved) { $panels = @($panels | Where-Object InstanceName -eq $saved.Panel) }
        if ($panels.Count -ne 1) { throw 'A supported active internal display is required.' }
        $panel = $panels[0]
        $current = [byte]$panel.CurrentBrightness
        if ($action -eq 'Read') { return "$current%" }
        $methods = @(Get-CimInstance -Namespace root/wmi -ClassName WmiMonitorBrightnessMethods |
            Where-Object InstanceName -eq $panel.InstanceName)
        if ($methods.Count -ne 1) { throw 'Windows cannot set brightness on this display.' }

        $target = $current
        if ($powerSaving -and $current -gt 40) {
            $levels = @($panel.Level | Where-Object { $_ -gt 0 -and $_ -le 40 } | Sort-Object -Descending)
            if (!$levels.Count) { throw 'The display does not offer a usable brightness level at or below 40%.' }
            $target = [byte]$levels[0]
        } elseif (!$powerSaving) {
            if ($saved.Value -notin $panel.Level) { throw 'The saved brightness is not supported by this display.' }
            $target = [byte]$saved.Value
        }

        if ($current -ne $target) {
            if (!$saved) {
                [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path)) | Out-Null
                [IO.File]::WriteAllText($path + '.tmp', (@{ Panel = $panel.InstanceName; Value = $current } | ConvertTo-Json -Compress))
                [IO.File]::Move($path + '.tmp', $path)
            }
            $result = Invoke-CimMethod -InputObject $methods[0] -MethodName WmiSetBrightness -Arguments @{
                Timeout = [uint32]0; Brightness = $target
            }
            if ($result.ReturnValue -ne 0) { throw 'Windows could not change the display brightness.' }
        }
        if ($action -eq 'Restore') { [IO.File]::Delete($path) }
        if ($action -eq 'Restore') { "Brightness restored to $target%." }
        elseif ($action -eq 'Disable') { "Brightness savings disabled ($target%)." }
        else { "Brightness: $target%." }
        """;

    private const string WifiTransmitPowerCommand = """
        $ErrorActionPreference = 'Stop'
        $powerSaving = $action -eq 'Enable'
        $description = 'Intel(R) Wi-Fi 6E AX211 160MHz'
        $adapters = @(Get-NetAdapter -Physical | Where-Object InterfaceDescription -eq $description)
        if ($adapters.Count -ne 1) { throw 'This control requires one supported Intel AX211 Wi-Fi adapter.' }
        $adapter = $adapters[0]
        $properties = @(Get-NetAdapterAdvancedProperty -InterfaceDescription $description |
            Where-Object RegistryKeyword -eq 'IbssTxPower')
        if ($properties.Count -ne 1) { throw 'The Wi-Fi driver does not expose the transmit power setting.' }
        $property = $properties[0]
        if ($powerSaving -and '0' -notin $property.ValidRegistryValues) { throw 'The Wi-Fi driver does not expose the Lowest transmit power setting.' }

        $current = [string]$property.RegistryValue[0]
        if ($action -eq 'Read') {
            if ($current -eq '0') { return 'Lowest' }
            if ($property.DisplayValue) { return [string]$property.DisplayValue }
            return 'Not Lowest'
        }
        $saved = if ([IO.File]::Exists($path)) { Get-Content -LiteralPath $path -Raw | ConvertFrom-Json }
        if ($saved) {
            if ($saved.Adapter -ne [string]$adapter.InterfaceGuid -or
                [string]$saved.Value -notin $property.ValidRegistryValues) {
                throw 'Saved Wi-Fi transmit power does not match the installed adapter.'
            }
        }
        if ($powerSaving -and $current -notin $property.ValidRegistryValues) { throw 'The current transmit power setting is not recognized.' }
        if (!$powerSaving -and !$saved) { return }

        $target = if ($powerSaving) { '0' } else { [string]$saved.Value }
        if ($current -ne $target) {
            if (!$approved -and $adapter.Status -ne 'Disabled') {
                'confirmation-required'
                return
            }
            if (!$saved) {
                $saved = @{ Adapter = [string]$adapter.InterfaceGuid; Value = $current }
                [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path)) | Out-Null
                [IO.File]::WriteAllText($path + '.tmp', ($saved | ConvertTo-Json -Compress))
                [IO.File]::Move($path + '.tmp', $path)
            }

            $change = @{
                InputObject = $property
                RegistryValue = $target
                NoRestart = $adapter.Status -eq 'Disabled'
                Confirm = $false
            }
            Set-NetAdapterAdvancedProperty @change | Out-Null
            $updated = Get-NetAdapterAdvancedProperty -InterfaceDescription $description -RegistryKeyword 'IbssTxPower'
            if ($updated.RegistryValue[0] -ne $target) { throw 'Wi-Fi transmit power did not apply.' }
        }
        if ($action -eq 'Restore') { [IO.File]::Delete($path) }
        """;

    internal static bool ApplyWifiTransmitPower(PeripheralPowerAction action, Func<bool>? confirmRestart)
    {
        var path = PeripheralSnapshotPath(WifiTransmitSnapshot);
        if (action != PeripheralPowerAction.Enable && !File.Exists(path)) return true;
        if (RunPeripheralCommand(path, action, WifiTransmitPowerCommand, "$approved = $false;") != "confirmation-required") return true;
        if (confirmRestart?.Invoke() != true) return false;
        RunPeripheralCommand(path, action, WifiTransmitPowerCommand, "$approved = $true;");
        return true;
    }
}
