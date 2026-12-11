#Requires -Version 7.4
param(
    [string]$AssemblyPath = (Join-Path $PSScriptRoot '..\artifacts\powertuner-publish\WindowsPowerTurner.dll'),
    [switch]$PolicyOnly
)

$ErrorActionPreference = 'Stop'
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
$flags = [Reflection.BindingFlags]'Static, NonPublic'
$catalog = $assembly.GetType('AutoResearch.PowerTuner.Services.PowerProfileCatalog', $true)
$tiers = $catalog.GetProperty('DefaultTiers').GetValue($null)
$forMode = $catalog.GetMethod('ForMode', $flags)
$calibration = $assembly.GetType('AutoResearch.PowerTuner.Services.PowerCalibrationService', $true)
$presets = $calibration.GetMethod('Candidates', $flags)
foreach ($key in 'high', 'mid', 'low') {
    $normal = $tiers[$key]
    $quietTier = $forMode.Invoke($null, @($normal, $true))
    if ($quietTier.Key -ne $normal.Key -or $quietTier.Label -ne $normal.Label -or
        ![object]::ReferenceEquals($normal, $forMode.Invoke($null, @($normal, $false)))) {
        throw "Quiet Fan must keep preset identity and leave the normal preset unchanged for $key."
    }
    if ($key -eq 'low') {
        if (![object]::ReferenceEquals($normal, $quietTier)) { throw 'Quiet Fan must not modify Power Saving.' }
        continue
    }
    $p, $e = if ($key -eq 'high') { 3700, 3000 } else { 3500, 2800 }
    if ($quietTier.PerformanceCoreMaxFrequencyMhz -ne $p -or $quietTier.MaxFrequencyMhz -ne $e -or
        $quietTier.MaxCpuPercent -ne 100 -or $quietTier.ShortSchedPolicy -ne 4 -or $quietTier.LongSchedPolicy -ne 3) {
        throw "Wrong Quiet Fan CPU policy for $key."
    }
    $current = $presets.Invoke($null, @($true, $true)) | Where-Object { $_.Id -like '*/ current' -and $_.Tier.Key -eq $key }
    if (!$quietTier.Equals($current.Tier)) { throw "Calibration uses the wrong Quiet Fan baseline for $key." }
}
$battery = $presets.Invoke($null, @($false, $true)) | Where-Object Id -eq 'Balanced / battery reference'
if (!$battery.Tier.Equals($forMode.Invoke($null, @($tiers['mid'], $true)))) {
    throw 'Calibration uses the wrong Quiet Fan battery reference.'
}
'Verified Quiet Fan CPU presets and calibration baselines without changing Windows settings.'
if ($PolicyOnly) { return }

if (Get-Process -Name WindowsPowerTurner -ErrorAction SilentlyContinue) {
    throw 'Exit Windows Power Turner before testing.'
}

Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public static class QuietFanPowerModes
{
    [DllImport("powrprof.dll", ExactSpelling = true)]
    public static extern uint PowerGetUserConfiguredACPowerMode(out Guid mode);

    [DllImport("powrprof.dll", ExactSpelling = true)]
    public static extern uint PowerGetUserConfiguredDCPowerMode(out Guid mode);

    [DllImport("powrprof.dll", ExactSpelling = true)]
    public static extern uint PowerSetUserConfiguredACPowerMode(ref Guid mode);

    [DllImport("powrprof.dll", ExactSpelling = true)]
    public static extern uint PowerSetUserConfiguredDCPowerMode(ref Guid mode);
}
'@

function Invoke-PowerCfg([string[]]$Options) {
    $output = & "$env:WINDIR\System32\powercfg.exe" @Options
    if ($LASTEXITCODE -ne 0) { throw "powercfg $($Options -join ' ') failed: $output" }
    $output
}

function ActivePlan {
    if ((Invoke-PowerCfg @('/getactivescheme')) -notmatch '[a-f0-9-]{36}') { throw 'No active power plan found.' }
    $Matches[0]
}

function Read-Modes {
    $ac = $dc = [Guid]::Empty
    if ([QuietFanPowerModes]::PowerGetUserConfiguredACPowerMode([ref]$ac) -ne 0 -or
        [QuietFanPowerModes]::PowerGetUserConfiguredDCPowerMode([ref]$dc) -ne 0) {
        throw 'Could not read the Windows power modes.'
    }
    @($ac, $dc)
}

$serviceType = $assembly.GetType('AutoResearch.PowerTuner.Services.WindowsPowerService', $true)
$service = [Activator]::CreateInstance($serviceType)
$apply = $serviceType.GetMethod('ApplyTierToScheme', [Reflection.BindingFlags]'Instance, NonPublic')
$repair = $serviceType.GetMethod('ReconcilePowerSavingCpuPolicy', [Reflection.BindingFlags]'Instance,NonPublic')
$readIndex = $serviceType.GetMethod('TryReadIndex', [Reflection.BindingFlags]'Static,NonPublic')
$applyPeripheral = $serviceType.GetMethod('ApplyPeripheralPowerToScheme', [Reflection.BindingFlags]'Static,NonPublic')
$all = [Enum]::Parse($assembly.GetType('AutoResearch.PowerTuner.Services.PeripheralDevice', $true), 'All')
$actionType = $assembly.GetType('AutoResearch.PowerTuner.Services.PeripheralPowerAction', $true)
$enableSavings = [Enum]::Parse($actionType, 'Enable')
$restoreSavings = [Enum]::Parse($actionType, 'Restore')
$reportPeripheral = [Action[string]] { Write-Host $_ }
$processorGroup = [Guid]'54533251-82be-4824-96c1-47b60b740d00'
$efficiency = [Guid]'961cc777-2547-4f9d-8174-7d86181b8a7a'
$normalModes = @{
    Performance = [Guid]'ded574b5-45a0-4f42-8737-46345c09c238'
    Balanced = [Guid]::Empty
    Efficiency = $efficiency
}

$originalPlan = ActivePlan
$originalAc, $originalDc = Read-Modes
$peripherals = @(
    @{ Group = '44f3beca-a7c0-460e-9df2-bb8b99e0cba6'; Setting = '3619c3f2-afb2-4afc-b0e9-e7fef372de36'; Ac = 2; Dc = 1; Saving = 0 },
    @{ Group = '501a4d13-42af-4429-9fd1-a8218c268e20'; Setting = 'ee12f906-d277-404b-b6da-e5fa1a576df5'; Ac = 0; Dc = 1; Saving = 2 },
    @{ Group = '19cbb8fa-5279-450e-9fac-8a3d5fedd0c1'; Setting = '12bbebe6-58d6-4636-95bb-3217ef867c1a'; Ac = 1; Dc = 2; Saving = 3 }
)
function Assert-PeripheralSettings([bool]$PowerSaving) {
    foreach ($entry in $peripherals) {
        $path = Join-Path $schemeRoot "$($entry.Group)\$($entry.Setting)"
        $values = Get-ItemProperty -LiteralPath $path
        $ac = if ($PowerSaving) { $entry.Saving } else { $entry.Ac }
        $dc = if ($PowerSaving) { $entry.Saving } else { $entry.Dc }
        if ($values.ACSettingIndex -ne $ac -or $values.DCSettingIndex -ne $dc) {
            throw "Peripheral setting $($entry.Setting) did not match expected AC/DC values $ac/$dc."
        }
    }
}

$plan = [Guid]::NewGuid().ToString()
$null = Invoke-PowerCfg @('/duplicatescheme', 'SCHEME_BALANCED', $plan)
try {
    $schemeRoot = "HKLM:\SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes\$plan"
    $headroom = 'f735a673-2066-4f80-a0c5-ddee0cf1bf5d'
    $parking = @{
        'c7be0679-2817-4d69-9d02-519a537ed0c6' = 1 # CPINCREASEPOL
        $headroom = 95
        '2ddd5a84-5a71-437e-912a-db0b8c788732' = 8 # CPINCREASETIME
        '4009efa7-e72d-4cba-9edf-91084ea8cbc3' = 4 # HETEROINCREASETIME
        'dfd10d17-d5eb-45dd-877a-9a34ddd15c82' = 1 # CPDECREASETIME
        '7f2492b6-60b1-45e5-ae55-773f8cd5caec' = 1 # HETERODECREASETIME
        '4d2b0152-7d5c-498b-88e2-34345392a2c5' = $null # PERFCHECK, never modified
    }
    $baseline = @{}
    function Read-Processor([string]$Setting, [bool]$Ac) {
        $argsForRead = [object[]]@([Guid]$plan, $Ac, $processorGroup, [Guid]$Setting, [uint32]0)
        if ($readIndex.Invoke($null, $argsForRead)) { $argsForRead[4] }
    }
    foreach ($setting in $parking.Keys) {
        $baseline[$setting] = @{ Ac = (Read-Processor $setting $true); Dc = (Read-Processor $setting $false) }
    }
    function Assert-ParkingSettings([string]$TierKey) {
        foreach ($setting in $parking.Keys) {
            foreach ($source in 'Ac', 'Dc') {
                $expected = $baseline[$setting][$source]
                if ($null -ne $expected) {
                    if ($TierKey -eq 'mid' -and $setting -eq $headroom) { $expected = 75 }
                    if ($TierKey -eq 'low' -and $null -ne $parking[$setting]) { $expected = $parking[$setting] }
                }
                $actual = Read-Processor $setting ($source -eq 'Ac')
                if ($actual -ne $expected) { throw "Parking setting $setting ($source): expected $expected, got $actual." }
            }
        }
    }
    foreach ($entry in $peripherals) {
        $null = Invoke-PowerCfg @('/setacvalueindex', $plan, $entry.Group, $entry.Setting, $entry.Ac)
        $null = Invoke-PowerCfg @('/setdcvalueindex', $plan, $entry.Group, $entry.Setting, $entry.Dc)
    }
    foreach ($key in 'high', 'mid', 'low') {
        $tier = $tiers[$key]
        foreach ($quiet in $false, $true, $false) {
            $effective = $forMode.Invoke($null, @($tier, $quiet))
            $expectedIndexes = @{
                'bc5038f7-23e0-4960-96da-33abaf5935ec' = $effective.MaxCpuPercent
                'bc5038f7-23e0-4960-96da-33abaf5935ed' = if ($effective.AllowPerformanceCoreTurbo) { 100 } else { $effective.MaxCpuPercent }
                'be337238-0d82-4146-a960-4f3749d470c7' = $effective.BoostMode
                'ea062031-0e34-4ff1-9b6d-eb1059334029' = $effective.MaxCoresPercent
                'bae08b81-2d5e-4688-ad6a-13243356654b' = $effective.ShortSchedPolicy
                '93b8b6dc-0698-4d1c-9ee4-0644e900c85d' = $effective.LongSchedPolicy
            }
            # Normal High is not reconciled after an OEM power mode change.
            if ($quiet -or $key -ne 'high') {
                $expectedIndexes['75b0ae3f-bce0-45a7-8c89-c9611c25e100'] = $effective.MaxFrequencyMhz
                $expectedIndexes['75b0ae3f-bce0-45a7-8c89-c9611c25e101'] = $effective.PerformanceCoreMaxFrequencyMhz
                $expectedIndexes['36687f9e-e3a5-4dbf-b1dc-15eb381c6863'] = $effective.Epp
            }
            $apply.Invoke($service, @($plan, $tier, $quiet))
            $expected = if ($quiet) { $efficiency } else { $normalModes[$tier.Overlay.ToString()] }
            $ac, $dc = Read-Modes
            if ((ActivePlan) -ne $plan -or $ac -ne $expected -or $dc -ne $expected) {
                throw "Wrong active plan or Windows power mode for $key (Quiet Fan: $quiet)."
            }
            Start-Sleep -Milliseconds 500
            if ($key -eq 'low') {
                Start-Sleep -Milliseconds 2500
                $null = $repair.Invoke($service, @($plan))
            }
            foreach ($setting in $expectedIndexes.GetEnumerator()) {
                $acIndex = Read-Processor $setting.Key $true
                $dcIndex = Read-Processor $setting.Key $false
                if ($acIndex -ne $setting.Value -or $dcIndex -ne $setting.Value) {
                    throw "Processor setting $($setting.Key) differs from preset $key (Quiet Fan: $quiet): expected $($setting.Value), got $acIndex/$dcIndex."
                }
            }
            Assert-PeripheralSettings $false
            Assert-ParkingSettings $key
        }
        "Verified $($tier.Label): CPU preset checks passed; Windows modes switched and restored on AC/DC."
    }

    $null = $applyPeripheral.Invoke($null, @([Guid]$plan, $all, $enableSavings, $reportPeripheral))
    foreach ($key in 'mid', 'low', 'high') {
        $apply.Invoke([Activator]::CreateInstance($serviceType), @($plan, $tiers[$key], $true))
        if ($key -eq 'low') {
            Start-Sleep -Seconds 3
            $null = $repair.Invoke($service, @($plan))
        }
        Assert-PeripheralSettings $true
        Assert-ParkingSettings $key
    }
    $null = $applyPeripheral.Invoke($null, @([Guid]$plan, $all, $restoreSavings, $reportPeripheral))
    Assert-PeripheralSettings $false
    'Verified manual GPU, PCIe and Wi-Fi power settings survive preset switches and can be restored.'
}
finally {
    $null = Invoke-PowerCfg @('/setactive', $originalPlan)
    $acResult = [QuietFanPowerModes]::PowerSetUserConfiguredACPowerMode([ref]$originalAc)
    $dcResult = [QuietFanPowerModes]::PowerSetUserConfiguredDCPowerMode([ref]$originalDc)
    try {
        $null = $applyPeripheral.Invoke($null, @([Guid]$plan, $all, $restoreSavings, $reportPeripheral))
    }
    finally { $null = Invoke-PowerCfg @('/delete', $plan) }
    $ac, $dc = Read-Modes
    if ((ActivePlan) -ne $originalPlan -or $acResult -ne 0 -or $dcResult -ne 0 -or $ac -ne $originalAc -or $dc -ne $originalDc) {
        throw 'Could not restore the original Windows plan and power modes.'
    }
}
