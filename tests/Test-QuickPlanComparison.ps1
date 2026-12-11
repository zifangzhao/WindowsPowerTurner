#Requires -Version 7.4
param(
    [string]$AssemblyPath = (Join-Path $PSScriptRoot '../artifacts/quick-plan-comparison/build/WindowsPowerTurner.dll'),
    [switch]$Layout
)

$ErrorActionPreference = 'Stop'
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
$ns = 'AutoResearch.PowerTuner.'
$service = $assembly.GetType($ns + 'Services.PowerCalibrationService', $true)
$flags = [Reflection.BindingFlags]'Static,NonPublic'
$instance = [Reflection.BindingFlags]'Instance,Public,NonPublic'
$settings = [Activator]::CreateInstance($assembly.GetType($ns + 'Models.AppSettings', $true))
$schemeType = $assembly.GetType($ns + 'Models.PowerSchemeInfo', $true)
$catalog = $assembly.GetType($ns + 'Services.PowerProfileCatalog', $true)
$mode = $catalog.GetMethod('WindowsMode', $flags)

function New-Scheme([string]$guid, [string]$name) {
    [Activator]::CreateInstance($schemeType, @($guid, $name, $false))
}

$stock = New-Scheme '381b4222-f694-41f0-9685-ff5bb260df2e' 'Balanced (localized name)'
$legacySaver = New-Scheme 'a1841308-3541-4fab-bc81-f71556f20b4a' 'Power Saver'
$legacyHigh = New-Scheme '8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c' 'High Performance'
$custom = New-Scheme '7a438046-ebe2-440f-99a7-d946bf720a5d' 'Presentation'
$plansMethod = $service.GetMethod('QuickPlans', $flags)
$schemesWithLegacy = [Array]::CreateInstance($schemeType, 4)
$schemesWithLegacy.SetValue($stock, 0)
$schemesWithLegacy.SetValue($legacySaver, 1)
$schemesWithLegacy.SetValue($legacyHigh, 2)
$schemesWithLegacy.SetValue($custom, 3)
$schemesWithoutLegacy = [Array]::CreateInstance($schemeType, 1)
$schemesWithoutLegacy.SetValue($stock, 0)
$draft = $catalog.GetMethod('Resolve', $flags).Invoke($null, @('high', $true, $null))
$edit = $draft.GetType().GetMethod('<Clone>$').Invoke($draft, $null)
$edit.GetType().GetProperty('Epp').SetValue($edit, 77)
$settings.CpuPlans['high:quiet'] = $edit
$plans = $plansMethod.Invoke($null, @($schemesWithLegacy, $settings.CpuPlans))
$modernOnly = $plansMethod.Invoke($null, @($schemesWithoutLegacy, $settings.CpuPlans))
if ($plans.Length -ne 11 -or $modernOnly.Length -ne 9 -or ($plans.Label | Sort-Object -Unique).Count -ne 11) {
    throw 'Expected three Windows modes, six Turner presets, and only the two installed legacy plans.'
}
if (($plans[0..2].Mode -join ',') -ne 'Efficiency,Balanced,Performance' -or
    @($plans[0..4] | Where-Object Preset).Count -ne 0 -or $null -ne $plans[3].Mode -or $null -ne $plans[4].Mode) {
    throw 'Windows defaults must use no Turner policy; legacy plans must use their native mode.'
}
if ($plans[8].Preset.Tier.Epp -ne 77 -or $plans[5].Preset.Tier.Epp -eq 77) {
    throw 'A saved Quiet Fan edit was not isolated to the quiet plan.'
}
foreach ($p in $plans[5..10]) {
    if ($p.Mode -ne $mode.Invoke($null, @($p.Preset.Tier, $p.QuietFan))) { throw "Wrong mode for $($p.Label)." }
}

$trialType = $service.GetNestedType('QuickTrial', 'NonPublic')
$reportType = $service.GetNestedType('QuickComparisonReport', 'NonPublic')
$resultType = $service.GetNestedType('QuickComparisonResult', 'NonPublic')
$loadType = $service.GetNestedType('LoadResult', 'NonPublic')
$idleType = $service.GetNestedType('IdleResult', 'NonPublic')
$groupType = $service.GetNestedType('CoreGroup', 'NonPublic')
$emptyGroups = [Array]::CreateInstance($groupType, 0)
$trials = [Activator]::CreateInstance([Collections.Generic.List``1].MakeGenericType($trialType))
function Add-Trial($plan, [int]$round, [double]$watts, [double]$speed, [int]$seconds, $stop, $warning,
        $idleWarning = $null, $singleWarning = $null, $multiWarning = $null) {
    $load = [Activator]::CreateInstance($loadType, [object[]]@(
        $speed, ($speed - .5), 1.0, 1.0, $watts, ($watts - .5), $watts, $null,
        45.0, 59.0, $seconds, $stop, $emptyGroups, [double[]]@($speed), [Nullable[double][]]@($watts)
    ))
    $trial = [Activator]::CreateInstance($trialType, @($plan, $round, $load, $warning))
    $idleWork = if ($round -eq 2) { 4.2 } else { 0.8 }
    $idle = [Activator]::CreateInstance($idleType, [object[]]@(
        (1.6 + $round * .2), (4.3 + $round * .2), $null, $idleWork, $emptyGroups, 43.0, 0.2, $false
    ))
    $singleRate = if ($round -eq 2) { 1.5 } else { 1.0 }
    $singleW = if ($round -eq 2) { 5.0 } else { 2.0 }
    $single = [Activator]::CreateInstance($loadType, [object[]]@(
        $singleRate, $singleRate, 9.0, ($singleRate / $singleW), $singleW, $singleW, $singleW, $null,
        43.0, 46.0, 20, $null, $emptyGroups, [double[]]@($singleRate), [Nullable[double][]]@($singleW)
    ))
    $multi = [Activator]::CreateInstance($loadType, [object[]]@(
        (2 * $singleRate), (2 * $singleRate), 0.15, (2 * $singleRate / (1.5 * $singleW)),
        (1.5 * $singleW), (1.5 * $singleW), (1.5 * $singleW), $null,
        43.0, 49.0, 20, $null, $emptyGroups, [double[]]@(2 * $singleRate), [Nullable[double][]]@(1.5 * $singleW)
    ))
    $trialType.GetProperty('Idle').SetValue($trial, $idle)
    $trialType.GetProperty('Single').SetValue($trial, $single)
    $trialType.GetProperty('Multi').SetValue($trial, $multi)
    $trialType.GetProperty('IdleWarning').SetValue($trial, $idleWarning)
    $trialType.GetProperty('SingleWarning').SetValue($trial, $singleWarning)
    $trialType.GetProperty('MultiWarning').SetValue($trial, $multiWarning)
    $trials.Add($trial)
}
Add-Trial $plans[0] 1 4 2 20 $null $null
Add-Trial $plans[0] 2 6 4 20 $null $null
Add-Trial $plans[1] 1 8 5 20 $null $null
Add-Trial $plans[1] 2 200 100 8 'Thermal stop.' $null
Add-Trial $plans[2] 1 10 7 20 $null 'Settings changed.' 'Policy changed during idle.' 'Policy changed during single-thread load.'
Add-Trial $plans[2] 2 10 7 19 $null $null $null $null 'Settings changed in multithread.'
foreach ($p in $plans[3..10]) {
    Add-Trial $p 1 6 3 20 $null $null
    $warning = if ($p.Label -eq $plans[3].Label) { 'Thermal stop in multithread.' } else { $null }
    Add-Trial $p 2 6 3 20 $null $null $null $null $warning
}
$report = [Activator]::CreateInstance($reportType, @([DateTimeOffset]::Now, 'AC', 12, 20, 2, $trials))
$report.Completed = $true
$reportType.GetProperty('IdleSeconds').SetValue($report, 15)
$reportType.GetProperty('SingleSeconds').SetValue($report, 20)
$reportType.GetProperty('MultiSeconds').SetValue($report, 20)
$reportType.GetProperty('MultiWorkers').SetValue($report, 3)
$points = $service.GetMethod('SummarizeQuickComparison', $flags).Invoke($null, @($report))
if ($points[0].Valid -ne 2 -or $points[0].First.Watts -ne 5 -or $points[0].Tail.Throughput -ne 2.5 -or
    $points[1].Valid -ne 1 -or $points[1].First.Watts -ne 8 -or $points[1].Notes -ne 'Thermal stop.' -or
    $points[2].Valid -ne 0 -or $null -ne $points[2].Tail -or $points[2].Notes -ne 'Settings changed.') {
    throw 'A stopped, invalid or incomplete run skewed the plot averages.'
}
if ($points[0].IdleValid -ne 2 -or $points[0].IdleBusyRuns -ne 1 -or [math]::Abs($points[0].IdleWatts - 1.9) -gt .00001 -or
    $points[0].SingleValid -ne 2 -or [math]::Abs($points[0].Single.GiBPerJoule - (2.5 / 7)) -gt .00001 -or
    $points[1].SingleValid -ne 2 -or $points[2].SingleValid -ne 1 -or $points[2].IdleValid -ne 1) {
    throw 'Idle power, combined work/energy, or independent workload validation is wrong.'
}
if ($points[0].MultiValid -ne 2 -or [math]::Abs($points[0].Multi.GiBPerJoule - (5 / 10.5)) -gt .00001 -or
    [math]::Abs($points[0].Tail.GiBPerJoule - 1) -gt .00001 -or $points[2].MultiValid -ne 1 -or
    $points[3].SingleValid -ne 2 -or $points[3].MultiValid -ne 1 -or $points[3].MultiNotes -notlike '*Thermal stop*') {
    throw 'Multithread and all-core efficiency must use the same final-window work and joules, without mixing incomplete repeats.'
}
$workersMethod = $service.GetMethod('QuickMultiWorkers', $flags)
if ($workersMethod.Invoke($null, @(1)) -ne 0 -or $workersMethod.Invoke($null, @(2)) -ne 2 -or
    $workersMethod.Invoke($null, @(3)) -ne 3 -or $workersMethod.Invoke($null, @(12)) -ne 3) {
    throw 'Moderate multithread load should use no more than three available logical CPUs.'
}
$daily = $service.GetMethod('DailyStrategyPlans', $flags).Invoke($null, [object[]]@(,$plans))
$control = $daily | Where-Object Label -eq 'Turner Balanced'
$quiet = $daily | Where-Object {$_.Preset -and $_.QuietFan}
$modeOnly = @($daily | Where-Object Label -like 'Turner Balanced with Windows*')
if ($daily.Count -ne 6 -or $control.Mode -ne 'Efficiency' -or $quiet.Mode -ne 'Efficiency' -or $modeOnly.Count -ne 2 -or
    ($modeOnly.Mode -join ',') -ne 'Balanced,Performance' -or
    @($modeOnly | Where-Object {!$_.Preset.Equals($control.Preset) -or $_.Template -ne $control.Template}).Count) {
    throw 'Focused mode-only cases must use the exact same requested CPU settings and plan template as saved Balanced.'
}
$tuning = $service.GetMethod('BalancedTuningPlans', $flags).Invoke($null, [object[]]@(,$plans))
if ($tuning.Count -ne 5 -or ![object]::ReferenceEquals($tuning[1], $control) -or
    ![object]::ReferenceEquals($tuning[2], $quiet) -or ![object]::ReferenceEquals($tuning[0], $plans[0])) {
    throw 'Balanced CPU tuning must keep stock efficiency, saved Balanced and Quiet Fan as references.'
}
$powerService = $assembly.GetType($ns + 'Services.WindowsPowerService', $true)
$candidateIndexes = $powerService.GetNestedType('CalibrationPlan', 'NonPublic').GetMethod('CandidateSettings', $flags)
$maxStateIndexes = $powerService.GetField('ProcessorMaxState', $flags).GetValue($null)
foreach ($ac in $true,$false) {
    $controlValues = @{}
    foreach ($entry in $candidateIndexes.Invoke($null, @($control.Preset, $ac))) { $controlValues[$entry.Item1] = $entry.Item2 }
    foreach ($i in 3..4) {
        $variant = $tuning[$i]
        $expectedP = if ($i -eq 3) { $controlValues[$maxStateIndexes[1]] } else { 96 }
        if ($variant.Mode -ne $control.Mode -or $variant.Template -ne $control.Template -or $variant.QuietFan -or
            $variant.Preset.Tier.MaxCpuPercent -ne 96 -or $variant.Preset.PerformanceClassMaxPercent -ne $expectedP) {
            throw 'Wrong maximum state or Windows mode for a Balanced CPU tuning variant.'
        }
        $entries = @($candidateIndexes.Invoke($null, @($variant.Preset, $ac)))
        if ($entries.Count -ne $controlValues.Count) { throw 'Tuning added or removed a CPU index.' }
        foreach ($entry in $entries) {
            $expected = if ($entry.Item1 -eq $maxStateIndexes[1]) { $expectedP }
                elseif ($entry.Item1 -in $maxStateIndexes) { 96 }
                else { $controlValues[$entry.Item1] }
            if ($entry.Item2 -ne $expected) { throw "Unexpected change to CPU index $($entry.Item1)." }
        }
    }
}

$order = $service.GetMethod('QuickTrialOrder', $flags)
$labels = $daily.Label -join ','
foreach ($round in 1..3) {
    $pass = @($order.Invoke($null, [object[]]@($daily, $round)))
    if ($pass.Count -ne 6 -or (@($pass.Label | Sort-Object) -join ',') -ne (@($daily.Label | Sort-Object) -join ',')) {
        throw 'Every strategy pass must contain each setting exactly once.'
    }
    if ($round -gt 1 -and ($pass.Label -join ',') -eq $labels) { throw 'Later passes did not vary the ordering.' }
}

$dailyTrials = [Activator]::CreateInstance([Collections.Generic.List``1].MakeGenericType($trialType))
$interactive = $service.GetNestedType('InteractiveResult', 'NonPublic')
$validLoad = $trials[0].Single
function Add-DailyTrial($plan, [int]$round, [double]$j, [double]$p95, $battery, [double]$busy, $burstWarning = $null) {
    $trial = $trialType.GetConstructors()[0].Invoke([object[]]@($plan.PSObject.BaseObject, $round, $null, $null))
    $batteryReading = if ($null -ne $battery) { [double]$battery } else { $null }
    $trialType.GetProperty('Idle').SetValue($trial, $idleType.GetConstructors()[0].Invoke(
        [object[]]@(2.0,$batteryReading,$null,$busy,$emptyGroups,43.0,0.2,$false)))
    $burst = $interactive.GetConstructors()[0].Invoke([object[]]@(10.0,$p95,$j,4.0,$null,$null,47.0))
    $interactive.GetProperty('MeterSeconds').SetValue($burst, 20.02)
    $interactive.GetProperty('StartZoneCelsius').SetValue($burst, 44.0)
    $trialType.GetProperty('Burst').SetValue($trial, $burst)
    $trialType.GetProperty('Single').SetValue($trial, $validLoad)
    $trialType.GetProperty('BurstWarning').SetValue($trial, $burstWarning)
    $dailyTrials.Add($trial)
}
foreach ($round in 1..3) {
    Add-DailyTrial $control $round 1000 20 5.0 0.8
    Add-DailyTrial $modeOnly[0] $round 800 21 5.0 0.7
    Add-DailyTrial $modeOnly[1] $round 600 23 4.4 0.7
    Add-DailyTrial $daily[0] $round 600 19 5.5 0.7
    Add-DailyTrial $daily[1] $round 500 17 $null 0.7
    $burstWarning = if ($round -eq 2) { 'Settings changed during this burst.' } else { $null }
    Add-DailyTrial $quiet $round 400 17 4.0 3.1 $burstWarning
}
$dailyReport = $reportType.GetConstructors()[0].Invoke(
    [object[]]@([DateTimeOffset]::Now, 'Battery',12,0,3,$dailyTrials))
$dailyReport.Completed = $true
$reportType.GetProperty('StrategyTest').SetValue($dailyReport, $true)
$reportType.GetProperty('IdleSeconds').SetValue($dailyReport, 45)
$reportType.GetProperty('SingleSeconds').SetValue($dailyReport, 20)
$reportType.GetProperty('BurstTasks').SetValue($dailyReport, 24)
$reportType.GetProperty('BurstMiB').SetValue($dailyReport, 32)
$decide = $service.GetMethod('DecideDailyStrategy', $flags)
$winner = $decide.Invoke($null, @($dailyReport))
if ($winner.Candidate.Label -ne $modeOnly[0].Label -or $winner.Summary -notlike '*20%*') {
    throw 'A slower, higher-idle, missing or noisy setting beat the one stable improvement.'
}
$dailySeries = $service.GetMethod('SummarizeQuickComparison', $flags).Invoke($null, @($dailyReport))
$quietSeries = $dailySeries | Where-Object {$_.Plan.Label -eq $quiet.Label}
if ($quietSeries.BurstValid -ne 2 -or $quietSeries.BurstNotes -notlike '*Settings changed*') {
    throw 'Failed burst samples must not be scored.'
}
$dailyReport.Completed = $false
if ($decide.Invoke($null, @($dailyReport)).Candidate) { throw 'An interrupted report picked a winner.' }
$dailyReport.Completed = $true
$winnerMeasurement = @($dailyTrials | Where-Object {$_.Plan.Label -eq $modeOnly[0].Label})[0]
$interactive.GetProperty('MeterSeconds').SetValue($winnerMeasurement.Burst, 20.30)
if ($decide.Invoke($null, @($dailyReport)).Candidate) { throw 'Unequal energy windows must not produce a candidate.' }
$interactive.GetProperty('MeterSeconds').SetValue($winnerMeasurement.Burst, 20.02)
$interactive.GetProperty('StartZoneCelsius').SetValue($winnerMeasurement.Burst, 50.0)
if ($decide.Invoke($null, @($dailyReport)).Candidate) { throw 'A thermally unmatched pair must not produce a candidate.' }
$interactive.GetProperty('StartZoneCelsius').SetValue($winnerMeasurement.Burst, 44.0)
$dailyReport.Decision = $winner

$tuningTrials = [Activator]::CreateInstance([Collections.Generic.List``1].MakeGenericType($trialType))
$dailyTrials = $tuningTrials
function Set-Multithread($trial, [double]$speed, [double]$watts, [double]$start = 43.0) {
    $multi = $loadType.GetConstructors()[0].Invoke([object[]]@(
        $speed,$speed,($speed / $watts),($speed / $watts),$watts,$watts,$watts,$null,
        $start,60.0,20,$null,$emptyGroups,[double[]]@($speed),[Nullable[double][]]@($watts)))
    $trialType.GetProperty('Multi').SetValue($trial, $multi)
}
foreach ($round in 1..3) {
    Add-DailyTrial $control $round 1000 20 5.0 0.8
    Set-Multithread $dailyTrials[$dailyTrials.Count - 1] 6.0 24.0
    Add-DailyTrial $tuning[3] $round 1000 21 5.0 0.7
    Set-Multithread $dailyTrials[$dailyTrials.Count - 1] 5.8 18.0
    Add-DailyTrial $tuning[4] $round 800 19 5.0 0.7
    Set-Multithread $dailyTrials[$dailyTrials.Count - 1] 5.6 12.0
    Add-DailyTrial $tuning[0] $round 600 19 5.0 0.7
    Set-Multithread $dailyTrials[$dailyTrials.Count - 1] 6.2 12.0
}
$tuningReport = $reportType.GetConstructors()[0].Invoke([object[]]@([DateTimeOffset]::Now, 'Battery',12,0,3,$dailyTrials))
$tuningReport.Completed = $true
$reportType.GetProperty('StrategyTest').SetValue($tuningReport, $true)
$reportType.GetProperty('BalancedTuning').SetValue($tuningReport, $true)
$candidate = $decide.Invoke($null, @($tuningReport))
if ($candidate.Candidate.Label -ne $tuning[3].Label -or $candidate.Summary -notlike '*29%*') {
    throw 'CPU tuning picked a reference or a candidate that lost too much multithread performance.'
}
$trial = $dailyTrials[5]
$trialType.GetProperty('MultiWarning').SetValue($trial, 'Settings changed in multithread.')
if ($decide.Invoke($null, @($tuningReport)).Candidate) { throw 'CPU tuning accepted a missing multithread pass.' }
$trialType.GetProperty('MultiWarning').SetValue($trial, $null)
Set-Multithread $trial 5.8 18.0 49.0
if ($decide.Invoke($null, @($tuningReport)).Candidate) { throw 'CPU tuning accepted a thermally unmatched pass.' }
Set-Multithread $trial 5.8 23.0
if ($decide.Invoke($null, @($tuningReport)).Candidate) { throw 'CPU tuning accepted a pass with no material efficiency gain.' }
'Verified plan isolation, pass ordering, independent workloads, and guarded daily-use and CPU tuning decisions.'

$parking = $service.GetMethod('ParkingBudgetPlans', $flags).Invoke($null, [object[]]@(,$plans))
$earlier = $service.GetMethod('EarlierHeadroom', $flags)
if ($parking.Length -ne 4 -or !$parking[0].Equals($quiet) -or !$parking[2].Equals($plans[0]) -or
    $earlier.Invoke($null, @(75)) -ne 60 -or $earlier.Invoke($null, @(50)) -ne 35 -or $earlier.Invoke($null, @(9)) -ne 0) {
    throw 'Parking budget controls or the relative headroom adjustment changed.'
}
foreach ($i in 0,2) {
    $a, $b = $parking[$i], $parking[($i + 1)]
    if ($a.EarlierUnpark -or !$b.EarlierUnpark -or $a.QuietFan -ne $b.QuietFan -or $a.Mode -ne $b.Mode -or
        $a.Template -ne $b.Template -or ![object]::ReferenceEquals($a.Preset,$b.Preset)) {
        throw 'A parking variant switched the plan, overlay, or CPU preset.'
    }
}
$dailyTrials = [Activator]::CreateInstance([Collections.Generic.List``1].MakeGenericType($trialType))
$setupType = $service.GetNestedType('ParkingSetup', 'NonPublic')
function Set-Parking($trial, [int]$original, [int]$tested, [string]$indexes) {
    $setup = $setupType.GetConstructors()[0].Invoke([object[]]@($original,$tested,$indexes))
    $trialType.GetProperty('Parking').SetValue($trial, $setup)
}
foreach ($round in 1..3) {
    foreach ($i in 0..3) {
        $plan = $parking[$i]
        $watts = if ($plan.QuietFan) { 8.2 } else { 15.9 }
        $speed = if ($plan.QuietFan) { 3.0 } else { 5.9 }
        $headroom = if ($plan.QuietFan) { 75 } else { 50 }
        Add-DailyTrial $plan $round 1000 20 5.0 .7
        $trial = $dailyTrials[$dailyTrials.Count - 1]
        if ($plan.EarlierUnpark) {
            Set-Parking $trial $headroom ($headroom - 15) 'same CPU settings'
            Set-Multithread $trial ($speed * 1.08) ($watts - .05)
        } else {
            Set-Parking $trial $headroom $headroom 'same CPU settings'
            Set-Multithread $trial $speed $watts
        }
    }
}
$budgetReport = $reportType.GetConstructors()[0].Invoke([object[]]@([DateTimeOffset]::Now, 'AC',12,0,3,$dailyTrials))
$budgetReport.Completed = $true
foreach ($field in 'StrategyTest','ParkingBudgetTest') { $reportType.GetProperty($field).SetValue($budgetReport, $true) }
$reportType.GetProperty('MultiWorkers').SetValue($budgetReport, 3)
$reportType.GetProperty('MultiSeconds').SetValue($budgetReport, 20)
function Assert-Budget([string]$quietText, [string]$stockText) {
    $decision = $decide.Invoke($null, @($budgetReport))
    $lines = $decision.Summary -split '\r?\n'
    if ($decision.Candidate -or $lines.Count -ne 2 -or $lines[0] -notlike "8 W*: $quietText*" -or
        $lines[1] -notlike "16 W*: $stockText*") { throw "Unexpected parking budget decision: $decision" }
}
Assert-Budget 'retest CPHEADROOM 75% -> 60%' 'retest CPHEADROOM 50% -> 35%'
$q = $dailyTrials[5]
Set-Multithread $q 3.5 8.25
Assert-Budget 'keep current parking; pass 2 used' 'retest'
Set-Multithread $q 3.0 8.2
Assert-Budget 'keep current parking' 'retest'
Set-Multithread $q 2.98 7.4
Assert-Budget 'keep current parking' 'retest'
Set-Multithread $q 3.3 8.0 52.0
Assert-Budget 'inconclusive' 'retest'
Set-Multithread $q 3.3 8.0
$trialType.GetProperty('MultiWarning').SetValue($q, 'Thermal stop.')
Assert-Budget 'inconclusive' 'retest'
$trialType.GetProperty('MultiWarning').SetValue($q, $null)
Set-Parking $q 75 60 'OEM changed another setting'
Assert-Budget 'inconclusive' 'retest'
Set-Parking $q 75 60 'same CPU settings'
Set-Multithread $dailyTrials[6] 5.9 18.3
Assert-Budget 'retest' 'inconclusive; control used'
Set-Multithread $dailyTrials[6] 5.9 15.9
$budgetReport.Completed = $false
if ($decide.Invoke($null, @($budgetReport)).Summary -notlike 'Inconclusive:*') { throw 'Canceled budget test was ranked.' }
$budgetReport.Completed = $true
'Verified paired 8 W / 16 W decisions, throughput and power limits, and isolation of thermal and policy failures.'

if (!$Layout) { return }
if ([Threading.Thread]::CurrentThread.GetApartmentState() -ne 'STA') { throw 'Run with pwsh -Sta for WPF checks.' }
$app = [Activator]::CreateInstance($assembly.GetType($ns + 'App', $true))
$app.InitializeComponent()
$dialog = [Activator]::CreateInstance($assembly.GetType($ns + 'CalibrationWindow', $true), $instance, $null,
    @([IO.Path]::GetTempPath(), $false, $settings.CpuPlans, $true), $null)
$picker = $dialog.FindName('BenchmarkTestPicker')
if ($dialog.Title -ne 'Benchmark' -or $dialog.FindName('StartButton').Content -ne 'Start Benchmark' -or
    $dialog.FindName('BatteryPhaseCheckBox').Visibility -ne 'Collapsed' -or
    $dialog.FindName('CoreSweepButton').Visibility -ne 'Visible' -or $dialog.FindName('BenchmarkOptions').Visibility -ne 'Visible' -or
    $picker.SelectedItem.Tag -ne 'DailyStrategy' -or ($picker.Items.Tag -join ',') -ne 'DailyStrategy,BalancedTuning,ParkingBudget,AllPresets' -or
    $dialog.FindName('AllCoreCheckBox').IsChecked) {
    throw 'The standalone Benchmark dialog did not initialize.'
}
$dialog.Close()
$reportPath = [string](Join-Path ([IO.Path]::GetTempPath()) 'comparison.json')
$result = $resultType.GetConstructors()[0].Invoke([object[]]@($reportPath, $report))
$window = [Activator]::CreateInstance($assembly.GetType($ns + 'QuickComparisonWindow', $true), $instance, $null, @($result), $null)
$window.Measure([Windows.Size]::new(680, 540))
$window.Arrange([Windows.Rect]::new(0, 0, 680, 540))
$plot = $window.FindName('Plot')
$plot.Measure([Windows.Size]::new(600, 260))
$plot.Arrange([Windows.Rect]::new(0, 0, 600, 260))
$switch = $window.FindName('ViewPicker')
$window.GetType().GetMethod('RenderPlot', $instance).Invoke($window, $null)
if ($switch.SelectedIndex -ne 0 -or $window.FindName('Summary').ItemsSource.Count -ne 11 -or
    @($plot.Children | Where-Object ToolTip).Count -ne 10 -or $window.FindName('Summary').ItemsSource[0].Tail -notlike '*GiB/J') {
    throw 'Single-thread efficiency must be the default view, with an energy efficiency value.'
}
$switch.SelectedIndex = 1
if (@($plot.Children | Where-Object ToolTip).Count -ne 10 -or !$window.FindName('Summary').ItemsSource[0].First.EndsWith(' *')) {
    throw 'Idle plot must flag a background-active pair and exclude incomplete pairs.'
}
$switch.SelectedIndex = 2
if ($switch.SelectedItem.Content -notlike 'Multithread*' -or @($plot.Children | Where-Object ToolTip).Count -ne 9 -or
    $window.FindName('Summary').ItemsSource[0].Tail -notlike '*GiB/J') {
    throw 'Multithread view must show its own final-window efficiency and valid repeats.'
}
$switch.SelectedIndex = 3
if ($switch.SelectedItem.Content -notlike 'Single vs.*' -or @($plot.Children | Where-Object ToolTip).Count -ne 9 -or
    $window.FindName('Summary').ItemsSource[3].Valid -ne '2/1 of 2' -or
    $window.FindName('Summary').ItemsSource[0].First -notlike '*GiB/J') {
    throw 'Combined efficiency view must require complete repeats under both loads.'
}
$switch.SelectedIndex = 4
if (@($plot.Children | Where-Object ToolTip).Count -ne 18 -or
    $window.FindName('Warnings').Text -notlike '*Thermal stop*' -or
    $window.FindName('Summary').ItemsSource[0].Extra -notlike '*GiB/J') {
    throw 'The result did not display valid points, summary rows and thermal warnings together.'
}
$window.Close()
$strategyResult = $resultType.GetConstructors()[0].Invoke([object[]]@($reportPath, $dailyReport))
$strategyWindow = [Activator]::CreateInstance($assembly.GetType($ns + 'QuickComparisonWindow', $true), $instance, $null, @($strategyResult), $null)
$strategyWindow.Measure([Windows.Size]::new(680,540))
$strategyWindow.Arrange([Windows.Rect]::new(0,0,680,540))
$strategyPlot = $strategyWindow.FindName('Plot')
$strategyPlot.Measure([Windows.Size]::new(600,260))
$strategyPlot.Arrange([Windows.Rect]::new(0,0,600,260))
$strategyWindow.GetType().GetMethod('RenderPlot', $instance).Invoke($strategyWindow, $null)
if ($strategyWindow.FindName('ViewPicker').SelectedItem.Content -notlike 'Short-task*' -or
    $strategyWindow.FindName('DecisionText').Text -notlike '*Candidate to retest*' -or
    @($strategyPlot.Children | Where-Object ToolTip).Count -ne 5) {
    throw 'The focused result must open on the burst plot and omit settings without three valid repeats.'
}
$strategyWindow.Close()
$budgetResult = $resultType.GetConstructors()[0].Invoke([object[]]@($reportPath,$budgetReport))
$budgetWindow = [Activator]::CreateInstance($assembly.GetType($ns + 'QuickComparisonWindow', $true), $instance, $null, @($budgetResult), $null)
if ($budgetWindow.FindName('ViewPicker').SelectedItem.Content -notlike 'Multithread*' -or
    $budgetWindow.FindName('Summary').ItemsSource.Count -ne 4 -or $budgetWindow.FindName('DecisionText').Text -notlike '*16 W*') {
    throw 'Budget results must show the three-worker view, both target decisions, and four measured cases.'
}
$budgetWindow.Close()
'Verified the Benchmark dialog, single- and multithread comparison, and burst, idle, and all-core views at minimum window size.'
