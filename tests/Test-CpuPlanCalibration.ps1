#Requires -Version 7.4
param([string]$AssemblyPath = (Join-Path $PSScriptRoot '..\artifacts\powertuner-publish\WindowsPowerTurner.dll'),
      [switch]$EditorLayout, [switch]$InactiveRecovery)

$ErrorActionPreference = 'Stop'
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
$ns = 'AutoResearch.PowerTuner.Services.'
$flags = [Reflection.BindingFlags]'Static,NonPublic'
$catalog = $assembly.GetType($ns + 'PowerProfileCatalog', $true)
$resolve = $catalog.GetMethod('Resolve', $flags)
$valid = $catalog.GetMethod('IsValid', $flags)
$tiers = $catalog.GetProperty('DefaultTiers').GetValue($null)
$settingsType = $assembly.GetType('AutoResearch.PowerTuner.Models.AppSettings', $true)
$service = $assembly.GetType($ns + 'PowerCalibrationService', $true)
$windows = $assembly.GetType($ns + 'WindowsPowerService', $true)
$tierSettings = $windows.GetMethod('TierSettings', $flags)
$settings = [Activator]::CreateInstance($settingsType)
$normal = $resolve.Invoke($null, @('high', $false, $null))
$quiet = $resolve.Invoke($null, @('high', $true, $null))
$low = $resolve.Invoke($null, @('low', $false, $null))
$mid = $resolve.Invoke($null, @('mid', $false, $null))
$windowsMode = $catalog.GetMethod('WindowsMode', $flags)
$balancedMode = [Enum]::Parse($low.Overlay.GetType(), 'Balanced')
$bindingInstance = [Reflection.BindingFlags]'Instance,Public,NonPublic'
function Clone-Tier($Tier, [hashtable]$Changes) {
    $type = $Tier.GetType()
    $clone = $type.GetMethod('<Clone>$').Invoke($Tier, $null)
    foreach ($entry in $Changes.GetEnumerator()) { $type.GetProperty($entry.Key).SetValue($clone, $entry.Value) }
    $clone
}

$settings.CpuPlans['high'] = Clone-Tier $normal @{ Epp = 52 }
$settings.CpuPlans['high:quiet'] = Clone-Tier $quiet @{ MaxFrequencyMhz = 2400; PerformanceCoreMaxFrequencyMhz = 0;
    SeparatePerformanceCoreFrequency = $true; PerformanceCoreEpp = 47; MaxCpuPercent = 99; AllowPerformanceCoreTurbo = $false }
$settings.CpuPlans['mid'] = Clone-Tier $mid @{ MaxFrequencyMhz = 2900; PerformanceCoreMaxFrequencyMhz = 3700; MinCpuPercent = 0; Overlay = $normal.Overlay }
$settings.CpuPlans['low'] = Clone-Tier $low @{ MaxFrequencyMhz = 2400; ParkingHeadroomPercent = 91; UnparkDelay = 10; Epp = 82 }
$settings.CpuPlans['low'] = Clone-Tier $settings.CpuPlans['low'] @{ Overlay = $balancedMode }
$settings.LastAppliedCpuPlan = $low
$jsonOptions = [Text.Json.JsonSerializerOptions]::new()
$json = [Text.Json.JsonSerializer]::Serialize($settings, $settingsType, $jsonOptions)
$saved = [Text.Json.JsonSerializer]::Deserialize($json, $settingsType, $jsonOptions)
$normalActual = $resolve.Invoke($null, @('high', $false, $saved.CpuPlans))
$quietActual = $resolve.Invoke($null, @('high', $true, $saved.CpuPlans))
$lowActual = $resolve.Invoke($null, @('low', $true, $saved.CpuPlans))
$midActual = $resolve.Invoke($null, @('mid', $false, $saved.CpuPlans))
if ($normalActual.Epp -ne 52 -or $quietActual.PerformanceCoreEpp -ne 47 -or $lowActual.ParkingHeadroomPercent -ne 91 -or
    $lowActual.MaxFrequencyMhz -ne 2400 -or $midActual.MaxFrequencyMhz -ne 2900 -or $midActual.PerformanceCoreMaxFrequencyMhz -ne 3700 -or
    $midActual.MinCpuPercent -ne 0 -or $mid.MaxFrequencyMhz -ne 3000 -or $mid.PerformanceCoreMaxFrequencyMhz -ne 3500 -or
    $saved.LastAppliedCpuPlan.ParkingHeadroomPercent -ne $null -or
    !$lowActual.Equals($resolve.Invoke($null, @('low', $false, $saved.CpuPlans)))) { throw 'Plan settings or fan-state isolation failed.' }
if ($windowsMode.Invoke($null, @($lowActual, $false)) -ne $balancedMode -or
    $windowsMode.Invoke($null, @($lowActual, $true)) -ne $low.Overlay) { throw 'Power Saving Windows mode selection conflicts with Quiet Fan.' }
if ($mid.Overlay.ToString() -ne 'Efficiency' -or $midActual.Overlay -ne $mid.Overlay -or
    $windowsMode.Invoke($null, @($midActual, $false)) -ne $mid.Overlay -or
    $windowsMode.Invoke($null, @($midActual, $true)) -ne $mid.Overlay -or $normal.Overlay.ToString() -ne 'Performance') {
    throw 'Balanced must request efficiency even for a saved legacy overlay; High must still request performance.'
}
if ($valid.Invoke($null, @((Clone-Tier $low @{ MinCpuPercent = 100; MaxCpuPercent = 99 })))) {
    throw 'A minimum state above the maximum was accepted.'
}

foreach ($ac in $true, $false) {
    $freqIndexes = $windows.GetField('ProcessorMaxFrequency', $flags).GetValue($null)
    $midIndexes = $tierSettings.Invoke($null, @($mid, $ac))
    $caps = @($midIndexes | Where-Object { $_.Item1 -in $freqIndexes } | ForEach-Object Item2)
    if (($caps -join ',') -ne '3000,3500,3000') { throw 'Balanced defaults must request 3.0 GHz E and 3.5 GHz P on AC and battery.' }
    $legacyMidIndexes = $tierSettings.Invoke($null, @((Clone-Tier $mid @{ Overlay = $normal.Overlay }), $ac))
    if (($midIndexes -join ',') -ne ($legacyMidIndexes -join ',')) {
        throw 'Changing the Balanced overlay must not change its CPU settings or active cooling policy.'
    }
    $indexEfficiency = $tierSettings.Invoke($null, @((Clone-Tier $lowActual @{ Overlay = $low.Overlay }), $ac))
    $indexBalanced = $tierSettings.Invoke($null, @($lowActual, $ac))
    if (($indexEfficiency -join ',') -ne ($indexBalanced -join ',')) { throw 'Windows Balanced must not change the Power Saving CPU indexes.' }
    $indexes = @{}
    foreach ($value in $tierSettings.Invoke($null, @($quietActual, $ac))) { $indexes[$value.Item1.ToString()] = $value.Item2 }
    if ($indexes['75b0ae3f-bce0-45a7-8c89-c9611c25e100'] -ne 2400 -or $indexes['75b0ae3f-bce0-45a7-8c89-c9611c25e101'] -ne 0 -or
        $indexes['36687f9e-e3a5-4dbf-b1dc-15eb381c6864'] -ne 47 -or $indexes['bc5038f7-23e0-4960-96da-33abaf5935ed'] -ne 99) {
        throw 'Saved P-index cap, EPP, or maximum state did not reach AC/DC policy generation.'
    }
}

$cores = [ValueTuple[string,int][]]@([ValueTuple[string,int]]::new('P-core',0),
    [ValueTuple[string,int]]::new('E-core',1), [ValueTuple[string,int]]::new('LP E-core',10))
$matrix = $service.GetMethod('FrequencyEppMatrix', $flags).Invoke($null, [object[]]@(,$cores))
if ($matrix.Count -ne 85 -or @($matrix | Group-Object Id).Count -ne 85) { throw 'Wrong frequency/EPP matrix.' }
foreach ($group in $matrix | Group-Object SweepCore) {
    foreach ($cap in $group.Group | Group-Object { $_.Tier.MaxFrequencyMhz }) {
        if (($cap.Group.Tier.Epp | Sort-Object) -join ',' -ne '0,35,60,90,100') { throw 'A frequency did not cross all EPP levels.' }
        foreach ($trial in $cap.Group) {
            if ($trial.Tier.Overlay.ToString() -ne 'Performance' -or $trial.Tier.MaxCoresPercent -ne 100 -or
                $trial.Tier.MaxCpuPercent -ne 100 -or $trial.Tier.BoostMode -ne 1 -or !$trial.MeasureCoreCurve) {
                throw 'The matrix did not use the permissive High Performance settings.'
            }
        }
    }
}

$clockType = $assembly.GetType($ns + 'CalibrationClock+Window', $true)
$loadType = $assembly.GetType($ns + 'PowerCalibrationService+LoadResult', $true)
$pointType = $assembly.GetType($ns + 'PowerCalibrationService+CorePoint', $true)
$groupType = $assembly.GetType($ns + 'PowerCalibrationService+CoreGroup', $true)
$problem = $service.GetMethod('CurvePointProblem', $flags)
function Make-Point([double]$Mhz, [double]$Busy, [string]$Core = 'E-core') {
    $load = [Activator]::CreateInstance($loadType, [object[]]@(1.0, 1.0, 0.5, 0.5, 2.0, 2.0, 2.0, $null,
        40.0, 41.0, 12, $null, [Array]::CreateInstance($groupType, 0), [double[]]@(1.0), [Nullable[double][]]@(2.0)))
    $loadType.GetProperty('ObservedClock').SetValue($load, [Activator]::CreateInstance($clockType, @($Mhz,$Busy)))
    [Activator]::CreateInstance($pointType, [object[]]@($Core, 1, $load, [long[]]@(1), $null, $false))
}
if ($problem.Invoke($null, @((Make-Point 2450 99), 2400)) -ne $null -or
    !$problem.Invoke($null, @((Make-Point 2900 99), 2400)) -or !$problem.Invoke($null, @((Make-Point 2400 70), 2400))) {
    throw 'Observed clock or busy-time validation failed.'
}

$candidateType = $assembly.GetType($ns + 'PowerCalibrationService+Candidate', $true)
$trialType = $assembly.GetType($ns + 'PowerCalibrationService+Trial', $true)
$recommend = $service.GetMethod('Recommend', $flags)
$candidate = $matrix[0]
$array = [Array]::CreateInstance($candidateType, 1)
$array.SetValue($candidate, 0)
$trials = [Activator]::CreateInstance([System.Collections.Generic.List``1].MakeGenericType($trialType))
$noData = $recommend.Invoke($null, @($normal, $array, $trials, $true))
if ($noData.Recommended -ne $null -or $noData.Reason -notlike 'Keep current*') { throw 'Incomplete runs must not recommend a new plan.' }

$pointListType = [System.Collections.Generic.List``1].MakeGenericType($pointType)
foreach ($round in 1, 2) {
    foreach ($overlay in $low.Overlay, $balancedMode, $normal.Overlay) {
        $trial = [Activator]::CreateInstance($trialType, @($candidate, $overlay, $round))
        $trialType.GetProperty('Stage').SetValue($trial, 'Windows mode check')
        $curve = [Activator]::CreateInstance($pointListType)
        $curve.Add((Make-Point $(if ($overlay -eq $low.Overlay) { 1200.0 } else { 2050.0 }) 99 'LP E-core'))
        $trialType.GetProperty('Curve').SetValue($trial, $curve)
        $trials.Add($trial)
    }
}
$finding = $service.GetMethod('ReadLowPowerClockFinding', $flags).Invoke($null, [object[]]@(,$trials))
if ($finding -notlike '*Windows Balanced and Best Performance increased the clock in both repeats*') { throw 'Expected LP E-core mode separation.' }
$trials[0].Warning = 'Policy changed.'
if ($null -ne $service.GetMethod('ReadLowPowerClockFinding', $flags).Invoke($null, [object[]]@(,$trials))) {
    throw 'A missing LP E-core repeat must not be counted.'
}
'Verified preset persistence, AC/DC indexes, the frequency/EPP matrix, LP E-core mode comparison and incomplete-run handling.'

$sweep = $service.GetMethod('ClockSweepCandidates', $flags).Invoke($null, [object[]]@(,$cores))
if ($sweep.Count -ne 21 -or @($sweep | Where-Object {$_.Tier.Epp -ne 0 -or !$_.MeasureCoreCurve}).Count) {
    throw 'The quick sweep must exercise the three core classes with one fixed EPP.'
}
$sweepReport = @'
{
  "Started": "2026-12-10T12:00:00-08:00", "Mode": "FullClockSweep", "Ac": true, "QuietFan": false,
  "BatteryPercent": 90, "WindowSeconds": 20, "Processor": "test", "Topology": [], "LowPowerLogicalCpus": [],
  "Completed": true, "Trials": []
}
'@
$reportType = $service.GetNestedType('Report', 'NonPublic')
$testReport = [Text.Json.JsonSerializer]::Deserialize([string]$sweepReport, $reportType, [Text.Json.JsonSerializerOptions]::new())
function Add-SweepPoint($candidate, [int]$round, [double]$clock, [double]$busy, [double]$speed, [double]$watts) {
    $load = [Activator]::CreateInstance($loadType, [object[]]@($speed,$speed,($speed / $watts),($speed / $watts),
        $watts,$watts,$watts,$null,41.0,45.0,12,$null,[Array]::CreateInstance($groupType,0),[double[]]@($speed),[Nullable[double][]]@($watts)))
    $loadType.GetProperty('ObservedClock').SetValue($load, [Activator]::CreateInstance($clockType, @([double]$clock, [double]$busy)))
    $list = [Activator]::CreateInstance($pointListType)
    $list.Add([Activator]::CreateInstance($pointType, @([string]$candidate.SweepCore, 1, $load, [long[]]@(1), $null, $false)))
    $trial = $trialType.GetConstructors()[0].Invoke([object[]]@($candidate.PSObject.BaseObject, $candidate.Tier.Overlay, $round))
    $trialType.GetProperty('Curve').SetValue($trial, $list)
    $testReport.Trials.Add($trial)
}
foreach ($class in 'P-core','E-core','LP E-core') {
    $cap = $sweep | Where-Object {$_.SweepCore -eq $class -and $_.Tier.MaxFrequencyMhz -eq 0}
    Add-SweepPoint $cap 1 1560 99 1.0 2.0
    Add-SweepPoint $cap 2 1610 99 1.05 2.1
}
Add-SweepPoint $sweep[0] 1 2000 99 1.4 6.0
Add-SweepPoint $sweep[0] 2 2000 99 1.4 6.0
Add-SweepPoint $sweep[1] 1 1150 99 .8 2.0
Add-SweepPoint $sweep[1] 2 1120 79 .8 2.0
Add-SweepPoint $sweep[2] 1 900 99 .7 2.0
Add-SweepPoint $sweep[2] 2 1300 99 .8 2.0
$summaryCore = $service.GetMethod('SummarizeCoreBenchmark', $flags).Invoke($null, @('test.json', $testReport.PSObject.BaseObject))
if ($summaryCore.Requested -ne 6 -or $summaryCore.Compared -ne 3 -or $summaryCore.Curve.Length -ne 6 -or
    ($summaryCore.Curve.Core | Sort-Object -Unique).Count -ne 3) {
    throw 'Core result must exclude cap overshoot, inadequate busy time and inconsistent clock repeats.'
}

if ($InactiveRecovery) {
    $planType = $windows.GetNestedType('CalibrationPlan', $bindingInstance)
    $active = $windows.GetMethod('ActiveSchemeGuid', $flags)
    $original = $active.Invoke($null, $null)
    $folder = Join-Path ([IO.Path]::GetTempPath()) ('wpt-cpu-recovery-' + [Guid]::NewGuid())
    $journal = Join-Path $folder 'calibration-restore.json'
    $folderArg = $folder.PSObject.BaseObject
    $temporary = $planType.GetConstructor([Type[]]@([string], [bool], [bool])).Invoke([object[]]@($folderArg, $false, $true))
    try {
        $snapshot = Get-Content -LiteralPath $journal -Raw | ConvertFrom-Json
        if ([Guid]$snapshot.Original -ne $original -or $active.Invoke($null, $null) -ne $original -or
            @($snapshot.ProcessorSettings | Where-Object Ac).Count -eq 0 -or @($snapshot.ProcessorSettings | Where-Object { !$_.Ac }).Count -eq 0) {
            throw 'The recovery journal did not capture both CPU policies without activating the temporary plan.'
        }
        if (!$planType.GetMethod('Recover').Invoke($null, @($folderArg))) { throw 'Expected to recover an inactive calibration plan.' }
        if ((Test-Path -LiteralPath $journal) -or $active.Invoke($null, $null) -ne $original) {
            throw 'Recovery did not complete without switching away from the original plan.'
        }
    }
    finally {
        if (Test-Path -LiteralPath $journal) { $temporary.Dispose() }
        if ([IO.Directory]::Exists($folder)) { [IO.Directory]::Delete($folder) }
    }
    'Verified original CPU-index journaling and recovery using an inactive temporary plan.'
}

if (!$EditorLayout) { return }
if ([Threading.Thread]::CurrentThread.GetApartmentState() -ne 'STA') { throw 'Run with pwsh -Sta for WPF layout checks.' }
$appType = $assembly.GetType('AutoResearch.PowerTuner.App', $true)
$app = [Activator]::CreateInstance($appType)
$app.InitializeComponent()
$editorType = $assembly.GetType('AutoResearch.PowerTuner.CpuPlanWindow', $true)
$editor = [Activator]::CreateInstance($editorType, $bindingInstance, $null,
    @([IO.Path]::GetTempPath(), $false, $saved.CpuPlans), $null)
$editor.Measure([Windows.Size]::new(780, 530))
$editor.Arrange([Windows.Rect]::new(0, 0, 780, 530))
$grid = $editor.FindName('PlanGrid')
if ($grid.ColumnDefinitions.Count -ne 4 -or $grid.RowDefinitions.Count -lt 17 -or $editor.FindName('QuietView').IsChecked) {
    throw 'Editor did not construct the side-by-side plan columns.'
}
$view = $editor.FindName('CoreCurves')
$view.GetType().GetMethod('ShowSamples', $bindingInstance).Invoke($view, @($summaryCore.Curve, 'Synthetic samples'))
$plot = $view.FindName('Plot')
$plot.Measure([Windows.Size]::new(580, 235))
$plot.Arrange([Windows.Rect]::new(0, 0, 580, 235))
$metric = $view.FindName('MetricPicker')
foreach ($i in 0..3) {
    $metric.SelectedIndex = $i
    $view.GetType().GetMethod('Render', ($bindingInstance -bor [Reflection.BindingFlags]::DeclaredOnly)).Invoke($view, $null)
    if (@($plot.Children | Where-Object ToolTip).Count -ne 6 -or $view.FindName('Legend').Children.Count -ne 3) {
        throw 'The core plot did not overlay all measured P, E, and LP E samples.'
    }
}
$editor.Close()
'Verified minimum-size plan editor and all four overlaid core views without activating a power plan.'
