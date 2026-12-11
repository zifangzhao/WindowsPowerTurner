#Requires -Version 7.4
param([string]$AssemblyPath = (Join-Path $PSScriptRoot '..\src\AutoResearch.PowerTuner\bin\Release\net8.0-windows\WindowsPowerTurner.dll'))

$ErrorActionPreference = 'Stop'
$assembly = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes((Resolve-Path -LiteralPath $AssemblyPath).Path))
$service = $assembly.GetType('AutoResearch.PowerTuner.Services.PowerCalibrationService', $true)
$windows = $assembly.GetType('AutoResearch.PowerTuner.Services.WindowsPowerService', $true)
$plan = $windows.GetNestedType('CalibrationPlan', [Reflection.BindingFlags]'NonPublic')
$flags = [Reflection.BindingFlags]'NonPublic, Static'
$candidates = $service.GetMethod('HeadroomCandidates', $flags)
$placementCandidates = $service.GetMethod('CorePlacementCandidates', $flags)
$settings = $plan.GetMethod('CandidateSettings', $flags)
$presetSettings = $windows.GetMethod('TierSettings', $flags)
$catalog = $assembly.GetType('AutoResearch.PowerTuner.Services.PowerProfileCatalog', $true)
$tiers = $catalog.GetProperty('DefaultTiers').GetValue($null)
$headroom = [Guid]'f735a673-2066-4f80-a0c5-ddee0cf1bf5d'
$interval = [Guid]'4d2b0152-7d5c-498b-88e2-34345392a2c5'
$shortPolicy = [Guid]'bae08b81-2d5e-4688-ad6a-13243356654b'
$longPolicy = [Guid]'93b8b6dc-0698-4d1c-9ee4-0644e900c85d'
$stockDc = $plan.GetMethod('ReadBatteryHeadroom').Invoke($null, $null)
$stockAcArgs = [object[]]@([Guid]'381b4222-f694-41f0-9685-ff5bb260df2e', $true,
    [Guid]'54533251-82be-4824-96c1-47b60b740d00', $headroom, [uint32]0)
if (!$windows.GetMethod('TryReadIndex', $flags).Invoke($null, $stockAcArgs)) {
    throw 'Cannot read the Windows Balanced AC headroom.'
}
$stockAc = $stockAcArgs[4]
$scheduling = @{ low = @(3, 3); mid = @(4, 3); high = @(2, 3) }
$minStates = $windows.GetField('ProcessorMinState', $flags).GetValue($null)
$maxStates = @(
    [Guid]'bc5038f7-23e0-4960-96da-33abaf5935ec'
    [Guid]'bc5038f7-23e0-4960-96da-33abaf5935ed'
    [Guid]'bc5038f7-23e0-4960-96da-33abaf5935ee'
)
$maxUnparked = @(
    [Guid]'ea062031-0e34-4ff1-9b6d-eb1059334028'
    [Guid]'ea062031-0e34-4ff1-9b6d-eb1059334029'
)
$frequencyCaps = @(
    [Guid]'75b0ae3f-bce0-45a7-8c89-c9611c25e100'
    [Guid]'75b0ae3f-bce0-45a7-8c89-c9611c25e101'
    [Guid]'75b0ae3f-bce0-45a7-8c89-c9611c25e102'
)
$parkingIncrease = [Guid]'2ddd5a84-5a71-437e-912a-db0b8c788732'
$heteroIncrease = [Guid]'4009efa7-e72d-4cba-9edf-91084ea8cbc3'

foreach ($key in 'low','mid','high') {
    $tier = $tiers[$key]
    $dc = @($presetSettings.Invoke($null, @($tier, $false)))
    $ac = @($presetSettings.Invoke($null, @($tier, $true)))
    $dcHeadroom = @($dc.Where({ $_.Item1 -eq $headroom }))
    $acHeadroom = @($ac.Where({ $_.Item1 -eq $headroom }))
    $expectedDc = switch ($key) { low { 95 } mid { 75 } default { $stockDc } }
    $expectedAc = switch ($key) { low { 95 } mid { 75 } default { $stockAc } }
    if ($dcHeadroom.Count -ne 1 -or $dcHeadroom[0].Item2 -ne $expectedDc -or
        $acHeadroom.Count -ne 1 -or $acHeadroom[0].Item2 -ne $expectedAc -or
        @(($ac + $dc).Where({ $_.Item1 -eq $interval })).Count) {
        throw "Wrong battery headroom, AC headroom, or parking check interval for $key."
    }
    foreach ($supply in @($ac, $dc)) {
        $minimum = if ($key -eq 'low') { 0 } else { 5 }
        foreach ($id in $minStates) {
            if (@($supply.Where({ $_.Item1 -eq $id -and $_.Item2 -eq $minimum })).Count -ne 1) {
                throw "Wrong minimum processor state for ${key}: expected $minimum%."
            }
        }
        for ($class = 0; $class -lt $maxStates.Count; $class++) {
            $cap = @($supply.Where({ $_.Item1 -eq $maxStates[$class] }))
            if ($cap.Count -ne 1 -or $cap[0].Item2 -ne 100) {
                throw "Wrong max processor state for $key, class $class."
            }
        }
        $pct = if ($key -eq 'low') { 25 } else { 100 }
        foreach ($id in $maxUnparked) {
            if (@($supply.Where({ $_.Item1 -eq $id -and $_.Item2 -eq $pct })).Count -ne 1) {
                throw "Wrong max unparked percentage for $key."
            }
        }
        if ($key -eq 'low') {
            $expectedCaps = @(2500, 2200, 2500)
            for ($class = 0; $class -lt $frequencyCaps.Count; $class++) {
                $cap = @($supply.Where({ $_.Item1 -eq $frequencyCaps[$class] }))
                if ($cap.Count -ne 1 -or $cap[0].Item2 -ne $expectedCaps[$class]) {
                    throw "Wrong Power Saving boost ceiling for class $class."
                }
            }
            foreach ($entry in @(@($parkingIncrease, 8), @($heteroIncrease, 4))) {
                $delay = @($supply.Where({ $_.Item1 -eq $entry[0] }))
                if ($delay.Count -and $delay[0].Item2 -ne $entry[1]) { throw 'Wrong Power Saving unpark delay.' }
            }
        }
        $short, $long = $scheduling[$key]
        if (@($supply.Where({ $_.Item1 -eq $shortPolicy -and $_.Item2 -eq $short })).Count -ne 1 -or
            @($supply.Where({ $_.Item1 -eq $longPolicy -and $_.Item2 -eq $long })).Count -ne 1) {
            throw "Wrong short- or long-thread scheduling policy for $key."
        }
    }
}

$baseline, $variant = $candidates.Invoke($null, $null)
if ($baseline.ParkingHeadroomPercent -ne 95 -or $variant.ParkingHeadroomPercent -ne 90 -or
    ![object]::ReferenceEquals($baseline.Tier, $variant.Tier)) {
    throw 'Expected a 95% vs. 90% comparison with the same Power Saving CPU policy.'
}

function Get-Indexes($Candidate) {
    if ($Candidate.Tier.Key -ne 'low' -or $Candidate.Tier.Overlay.ToString() -ne 'Efficiency' -or $Candidate.PeripheralSaving) {
        throw 'The comparison must leave peripherals fixed and retain Lenovo efficiency mode.'
    }
    $indexes = @{}
    foreach ($item in $settings.Invoke($null, @($Candidate, $false))) {
        if ($item.Item1 -in $shortPolicy,$longPolicy -and $item.Item3) { throw 'Scheduling readback must be required.' }
        $indexes.Add($item.Item1, $item.Item2)
    }
    $indexes
}
$a = Get-Indexes $baseline
$b = Get-Indexes $variant
if ($a[$headroom] -ne 95 -or $b[$headroom] -ne 90 -or !$a.ContainsKey($interval) -or
    $a.Count -ne $b.Count -or @($a.Keys.Where({ $_ -ne $headroom -and $a[$_] -ne $b[$_] })).Count) {
    throw 'The temporary battery plans differ by more than CPHEADROOM.'
}
if ($a.ContainsKey([Guid]'c7be0679-2817-4d69-9d02-519a537ed0c6') -and
    $a[[Guid]'c7be0679-2817-4d69-9d02-519a537ed0c6'] -ne 1) {
    throw 'Power Saving must still request one core at a time.'
}

$current, $preferred, $automatic = $placementCandidates.Invoke($null, $null)
$currentIndexes = Get-Indexes $current
if ($currentIndexes[$shortPolicy] -ne 3 -or $currentIndexes[$longPolicy] -ne 3 -or
    $a.Count -ne $currentIndexes.Count -or @($a.Keys.Where({ $a[$_] -ne $currentIndexes[$_] })).Count) {
    throw 'The current E-core comparison case must match the 95% baseline with scheduling 3/3.'
}
foreach ($case in @(@($preferred, 4), @($automatic, 5))) {
    $indexes = Get-Indexes $case[0]
    if ($indexes[$shortPolicy] -ne $case[1] -or $indexes.Count -ne $a.Count -or
        @($a.Keys.Where({ $_ -ne $shortPolicy -and $a[$_] -ne $indexes[$_] })).Count) {
        throw 'The E-core comparison must vary only the short-thread scheduling policy.'
    }
}
'Verified AC/DC max states, scheduling, boost ceilings and core parking: Balanced 75% headroom, Power Saving 95% and 25% max unparked.'
