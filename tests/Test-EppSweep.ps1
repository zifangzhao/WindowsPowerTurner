#Requires -Version 7.4
param([string]$AssemblyPath = (Join-Path $PSScriptRoot '..\artifacts\powertuner-publish\WindowsPowerTurner.dll'))

$ErrorActionPreference = 'Stop'
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
$ns = 'AutoResearch.PowerTuner.Services.'
$flags = [Reflection.BindingFlags]'NonPublic, Static'
$calibration = $assembly.GetType($ns + 'PowerCalibrationService', $true)
$sweep = $calibration.GetMethod('EppSweepCandidates', $flags)
$mode = [Enum]::Parse($assembly.GetType($ns + 'CalibrationMode', $true), 'EppSweep')
if (!$calibration.GetMethod('AllowsAc', $flags).Invoke($null, @($mode))) {
    throw 'The EPP sweep must allow AC tests.'
}

$windows = $assembly.GetType($ns + 'WindowsPowerService', $true)
$plan = $windows.GetNestedType('CalibrationPlan', [Reflection.BindingFlags]'NonPublic')
$candidateSettings = $plan.GetMethod('CandidateSettings', $flags)
$catalog = $assembly.GetType($ns + 'PowerProfileCatalog', $true)
$resolve = $catalog.GetMethod('ForMode', $flags)
$tiers = $catalog.GetProperty('DefaultTiers').GetValue($null)
$coreList = [ValueTuple[string,int][]]@(
    [ValueTuple[string,int]]::new('P-core', 0),
    [ValueTuple[string,int]]::new('E-core', 1)
)
$eppSettings = [Guid[]]@(
    '36687f9e-e3a5-4dbf-b1dc-15eb381c6863',
    '36687f9e-e3a5-4dbf-b1dc-15eb381c6864',
    '36687f9e-e3a5-4dbf-b1dc-15eb381c6865'
)
$expectedEpp = @{ high = @(35,45); mid = @(60,60); low = @(80,80) }
function Get-Indexes($Candidate, [bool]$Ac) {
    $indexes = @{}
    foreach ($entry in $candidateSettings.Invoke($null, @($Candidate.PSObject.BaseObject, $Ac))) {
        $indexes.Add($entry.Item1, $entry.Item2)
    }
    $indexes
}

foreach ($key in 'high','mid','low') {
    foreach ($quiet in $true,$false) {
        $preset = $resolve.Invoke($null, @($tiers[$key], $quiet))
        $requested = $expectedEpp[$key][[int]$quiet]
        if ($preset.Epp -ne $requested) { throw "Wrong default EPP for $key (Quiet Fan: $quiet)." }
        $cases = $sweep.Invoke($null, @($key, $quiet, $coreList))
        $levels = @(0,25,45,60,75,90,100,$preset.Epp | Sort-Object -Unique)
        foreach ($group in $cases | Group-Object SweepCore) {
            if ($group.Name -notin $coreList.Item1 -or ($group.Group.Tier.Epp -join ',') -ne ($levels -join ',')) {
                throw 'Each representative core must test the same EPP levels plus the preset value.'
            }
        }
        $control = @($cases | Where-Object { $_.Tier.Epp -eq $preset.Epp })
        if ($control.Count -ne $coreList.Length -or !$control[0].Tier.Equals($preset)) {
            throw 'The control must match the effective preset for each core.'
        }
        foreach ($ac in $true,$false) {
            $stock = Get-Indexes $control[0] $ac
            if (@($eppSettings | Where-Object { $stock[$_] -ne $requested }).Count) {
                throw "Expected EPP $requested for every processor class in $key (Quiet Fan: $quiet, AC: $ac)."
            }
            foreach ($candidate in $cases) {
                if (!$candidate.MeasureCoreCurve -or $candidate.PeripheralSaving) {
                    throw 'The candidate must pin a single worker and leave the current peripheral policy alone.'
                }
                $actual = Get-Indexes $candidate $ac
                if ($actual.Count -ne $stock.Count) { throw 'Candidate indexes differ from the preset.' }
                foreach ($setting in $stock.Keys) {
                    $expected = if ($setting -in $eppSettings) { $candidate.Tier.Epp } else { $stock[$setting] }
                    if ($actual[$setting] -ne $expected) { throw "Unexpected $setting for $($candidate.Id)." }
                }
            }
        }
    }
}
'Verified that EPP sweep candidates retain their preset policies and vary only EPP on AC and battery.'
