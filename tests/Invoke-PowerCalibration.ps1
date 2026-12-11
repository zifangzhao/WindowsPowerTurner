#Requires -Version 7.4
param(
    [string]$AssemblyPath = (Join-Path $PSScriptRoot '..\src\AutoResearch.PowerTuner\bin\Release\net8.0-windows\WindowsPowerTurner.dll'),
    [string]$OutputFolder = (Join-Path $PSScriptRoot '..\artifacts\power-calibration'),
    [ValidateRange(1, 3)][int]$Rounds = 2,
    [ValidateRange(20, 180)][int]$IdleSeconds = 30,
    [ValidateRange(30, 90)][int]$LoadSeconds = 60,
    [ValidateRange(0, 3600)][int]$CancelAfterSeconds = 0,
    [string]$CandidateFilter,
    [switch]$QuietFan,
    [switch]$IdleOnly,
    [switch]$PackagePower,
    [switch]$LowPowerBackground,
    [switch]$CoreEfficiency,
    [switch]$FullClockSweep,
    [switch]$EppSweep,
    [switch]$GuidedPreset,
    [ValidateSet('high','mid','low')][string]$EppPreset = 'mid',
    [switch]$ParkingHeadroom,
    [switch]$CorePlacement,
    [switch]$RecoverOnly
)

$ErrorActionPreference = 'Stop'
if (Get-Process -Name WindowsPowerTurner -ErrorAction SilentlyContinue) {
    throw 'Exit Windows Power Turner first, or run calibration from inside the app.'
}
$assembly = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes((Resolve-Path -LiteralPath $AssemblyPath).Path))
$type = $assembly.GetType('AutoResearch.PowerTuner.Services.PowerCalibrationService', $true)
$modeType = $assembly.GetType('AutoResearch.PowerTuner.Services.CalibrationMode', $true)
$power = $assembly.GetType('AutoResearch.PowerTuner.Services.WindowsPowerService', $true)
$state = [IO.Path]::Combine($env:APPDATA, 'Windows Power Turner')
$null = $type.GetMethod('Recover').Invoke($null, @($state))
if ($RecoverOnly) { return }

function Get-PowerState {
    $scheme = (powercfg /getactivescheme | Out-String).Trim()
    if ($LASTEXITCODE -ne 0) { throw 'The active power scheme is unavailable.' }
    $modes = foreach ($source in 'AC', 'DC') {
        $method = $power.GetMethod("PowerGetUserConfigured${source}PowerMode", [Reflection.BindingFlags]'NonPublic, Static')
        $mode = [object[]]@([Guid]::Empty)
        if ($method.Invoke($null, $mode) -ne 0) { throw "The $source power mode is unavailable." }
        $mode[0]
    }
    "$scheme | AC/DC modes: $($modes -join ' / ')"
}

$before = Get-PowerState
$cancel = [Threading.CancellationTokenSource]::new()
try {
    if (@($IdleOnly, $PackagePower, $LowPowerBackground, $CoreEfficiency, $FullClockSweep, $ParkingHeadroom, $CorePlacement, $EppSweep, $GuidedPreset).Where({ $_.IsPresent }).Count -gt 1) { throw 'Choose only one calibration test.' }
    $mode = [Enum]::Parse($modeType, $(if ($GuidedPreset) { 'GuidedPreset' } elseif ($EppSweep) { 'EppSweep' } elseif ($CorePlacement) { 'CorePlacement' } elseif ($ParkingHeadroom) { 'ParkingHeadroom' } elseif ($FullClockSweep) { 'FullClockSweep' } elseif ($CoreEfficiency) { 'CoreEfficiency' } elseif ($LowPowerBackground) { 'LowPowerBackground' } elseif ($PackagePower) { 'PackagePower' } elseif ($IdleOnly) { 'BatteryIdle' } else { 'Full' }))
    if ($CancelAfterSeconds) { $cancel.CancelAfter([TimeSpan]::FromSeconds($CancelAfterSeconds)) }
    $output = [IO.Path]::GetFullPath($OutputFolder)
    $progress = [Action[string]] { param($message) [Console]::WriteLine("{0:HH:mm:ss} {1}", [DateTimeOffset]::Now, $message) }
    $arguments = [object[]]@($state, $output, $QuietFan.IsPresent, $Rounds, $IdleSeconds, $LoadSeconds,
        $mode, $progress, $cancel.Token, $CandidateFilter, $EppPreset)
    for ($i = 0; $i -lt $arguments.Length; $i++) {
        if ($null -ne $arguments[$i]) { $arguments[$i] = $arguments[$i].PSObject.BaseObject }
    }
    $type.GetMethod('Run').Invoke($null, $arguments)
} catch {
    $cause = $_.Exception.GetBaseException()
    if ($CancelAfterSeconds -and $cause -is [OperationCanceledException]) {
        'Cancellation observed.'
    } else { throw }
} finally {
    $cancel.Dispose()
    $after = Get-PowerState
    if ($after -ne $before -or (Test-Path -LiteralPath (Join-Path $state 'calibration-restore.json'))) {
        throw 'Calibration did not restore the original plan and power modes or clear its recovery journal.'
    }
    "Verified restoration: $after"
}
