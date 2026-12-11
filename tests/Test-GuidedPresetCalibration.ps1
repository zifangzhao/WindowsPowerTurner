#Requires -Version 7.4
param([string]$AssemblyPath = (Join-Path $PSScriptRoot '..\artifacts\powertuner-publish\WindowsPowerTurner.dll'))

$ErrorActionPreference = 'Stop'
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
$ns = 'AutoResearch.PowerTuner.Services.'
$flags = [Reflection.BindingFlags]'NonPublic, Static'
$service = $assembly.GetType($ns + 'PowerCalibrationService', $true)
$windows = $assembly.GetType($ns + 'WindowsPowerService', $true)
$plan = $windows.GetNestedType('CalibrationPlan', [Reflection.BindingFlags]'NonPublic')
$catalog = $assembly.GetType($ns + 'PowerProfileCatalog', $true)
$tiers = $catalog.GetProperty('DefaultTiers').GetValue($null)
$resolve = $catalog.GetMethod('ForMode', $flags)
$groups = $service.GetMethod('GuidedPresets', $flags)
$settings = $plan.GetMethod('CandidateSettings', $flags)
$combine = $service.GetMethod('CombineGuidedChanges', $flags)
$mode = [Enum]::Parse($assembly.GetType($ns + 'CalibrationMode', $true), 'GuidedPreset')
if (!$service.GetMethod('AllowsAc', $flags).Invoke($null, @($mode))) { throw 'Guided mode must allow AC.' }

function Indexes($Case, [bool]$Ac) {
    $value = @{}
    foreach ($item in $settings.Invoke($null, @($Case.PSObject.BaseObject, $Ac))) {
        $value.Add($item.Item1, $item.Item2)
    }
    $value
}

foreach ($ac in $true,$false) {
    $cases = $groups.Invoke($null, @($ac))
    if ($cases.Count -ne 5) { throw 'Expected both Quiet states for High and Balanced, and one Power Saving case.' }
    foreach ($key in 'high','mid','low') {
        $byKey = @($cases | Where-Object { $_.Control.Tier.Key -eq $key })
        $expected = if ($key -eq 'low') { 'True' } else { 'False,True' }
        if (($byKey.Quiet -join ',') -ne $expected) { throw "Wrong fan coverage for $key." }
    }
    foreach ($group in $cases) {
        $control,$epp,$clock,$parking = $group.Candidates
        if (!$control.Tier.Equals($resolve.Invoke($null, @($tiers[$control.Tier.Key], $group.Quiet)))) {
            throw "The guided baseline changed $($control.Id)."
        }
        $base = Indexes $control $ac
        $eppIndexes = Indexes $epp $ac
        $clockIndexes = Indexes $clock $ac
        $parkingIndexes = Indexes $parking $ac
        $combined = $combine.Invoke($null, @($control, $epp, $parking))
        $merged = Indexes $combined $ac
        $eppChanges = @($base.Keys | Where-Object { $base[$_] -ne $eppIndexes[$_] })
        $clockChanges = @($base.Keys | Where-Object { $base[$_] -ne $clockIndexes[$_] })
        $parkingChanges = @($base.Keys | Where-Object { $base[$_] -ne $parkingIndexes[$_] })
        if ($eppChanges.Count -ne 3 -or @($eppChanges | Where-Object { $_ -notlike '36687f9e-*' }).Count -or
            $clockChanges.Count -eq 0 -or @($clockChanges | Where-Object { $_ -notlike '75b0ae3f-*' }).Count -or
            ($parkingChanges -join ',') -ne 'f735a673-2066-4f80-a0c5-ddee0cf1bf5d' -or
            ($base.Count -ne $eppIndexes.Count -or $base.Count -ne $clockIndexes.Count -or $base.Count -ne $parkingIndexes.Count)) {
            throw "Screening must change only its own knob for $($control.Id)."
        }
        foreach ($setting in $base.Keys) {
            $expected = if ($setting -in $eppChanges) { $eppIndexes[$setting] } else { $parkingIndexes[$setting] }
            if ($merged[$setting] -ne $expected) { throw "Wrong combined value for $setting." }
        }
    }
}

$metric = $assembly.GetType($ns + 'PowerCalibrationService+GuidedMetrics', $true)
$gain = $service.GetMethod('GuidedGain', $flags)
function Metrics([double]$First = 10, [double]$Tail = 20, [double]$Efficiency = 2, [double]$Energy = 6,
    [double]$Burst = 100, [double]$Latency = 10, [Nullable[double]]$Watts = 5, [double]$Zone = 50) {
    [Activator]::CreateInstance($metric, [object[]]@($First,$Tail,$Efficiency,$Energy,$Burst,$Latency,$Watts,$Zone))
}
function Gain([string]$Tier, [object[]]$Old, [object[]]$New) {
    $a = [Array]::CreateInstance($metric, $Old.Count)
    $b = [Array]::CreateInstance($metric, $New.Count)
    for ($i = 0; $i -lt $Old.Count; $i++) { $a[$i] = $Old[$i].PSObject.BaseObject }
    for ($i = 0; $i -lt $New.Count; $i++) { $b[$i] = $New[$i].PSObject.BaseObject }
    $gain.Invoke($null, @($Tier, $a, $b))
}
$baseline = @((Metrics),(Metrics))
$faster = Metrics -First 11
if ((Gain high $baseline @($faster,$faster)) -lt 1.05) { throw 'Repeatable High burst gains should pass.' }
if ((Gain high $baseline @($faster,(Metrics -Tail 22))) -ge 1.05) { throw 'High must improve the same metric in both repeats.' }
if ($null -ne (Gain high $baseline @($faster,(Metrics -First 11 -Tail 16)))) { throw 'High must not trade away sustained performance.' }
if ($null -ne (Gain high $baseline @($faster,(Metrics -First 11 -Zone 56)))) { throw 'Do not rank different starting temperatures.' }
$better = Metrics -Efficiency 2.2 -Energy 5.5
if ((Gain mid $baseline @($better,$better)) -lt 1.05) { throw 'Repeatable Balanced efficiency gains should pass.' }
if ($null -ne (Gain mid $baseline @($better,(Metrics -Efficiency 2.2 -Latency 20)))) { throw 'Balanced must not trade away response.' }
$idle = Metrics -Watts 4.5
if ((Gain low $baseline @($idle,$idle)) -lt 1.05) { throw 'Repeatable idle power savings should pass.' }
if ($null -ne (Gain low $baseline @($idle,(Metrics -Watts $null)))) { throw 'Power Saving needs real idle measurements.' }
if ((Gain low @((Metrics -Watts 5),(Metrics -Watts 6)) @((Metrics -Watts 4.5),(Metrics -Watts 5.4))) -ge 1.05) {
    throw 'Overlapping idle power ranges must not be treated as a win.'
}
'Verified guided baselines, one-knob screening, combined settings, and conservative repeat scoring.'
