#Requires -Version 7.4
param([string]$AssemblyPath = (Join-Path $PSScriptRoot '..\src\AutoResearch.PowerTuner\bin\Release\net8.0-windows\WindowsPowerTurner.dll'))

$ErrorActionPreference = 'Stop'
$assembly = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes((Resolve-Path -LiteralPath $AssemblyPath).Path))
$service = $assembly.GetType('AutoResearch.PowerTuner.Services.PowerCalibrationService', $true)
$flags = [Reflection.BindingFlags]'NonPublic,Static'
$record = [Reflection.BindingFlags]'NonPublic'
$idleType = $service.GetNestedType('IdleResult', $record)
$cores = [Array]::CreateInstance($service.GetNestedType('CoreGroup', $record), 0)
$jobType = $service.GetNestedType('BackgroundJobs', $record)
$resultType = $service.GetNestedType('BackgroundResult', $record)
$trialType = $service.GetNestedType('Trial', $record)
$trialListType = [System.Collections.Generic.List[object]].GetGenericTypeDefinition().MakeGenericType($trialType)
$summarize = $service.GetMethod('SummarizeBackground', $flags)
$candidate = $service.GetMethod('BackgroundCandidates', $flags).Invoke($null, $null)[3]

function New-Trial([int]$Round, [double]$Watts, [int]$OnTime = 60, [int]$LowPowerSamples = 432) {
    $trial = [Activator]::CreateInstance($trialType, @($candidate, $candidate.Tier.Overlay, $Round))
    $window = [Activator]::CreateInstance($idleType, @($Watts, $null, $null, $null, $cores, 45.0, $null, $false))
    $jobs = [Activator]::CreateInstance($jobType, @(60, 60, $OnTime, 250.0, 20.0, $LowPowerSamples, 480))
    $trial.Background = [Activator]::CreateInstance($resultType, @($window, $jobs))
    $trial
}

function Assert-Target($Trials, [string]$Expected) {
    $line = $summarize.Invoke($null, @($Trials, 2))[0]
    if (!$line.Contains($Expected)) { throw "Expected '$Expected' in: $line" }
}

$trials = [Activator]::CreateInstance($trialListType)
$trials.Add((New-Trial 1 1.90))
$trials.Add((New-Trial 2 1.99))
Assert-Target $trials 'target met for this workload'
$trials[1] = New-Trial 2 2.00
Assert-Target $trials 'target not met in every repeat'
$trials[1] = New-Trial 2 1.95 -OnTime 59
Assert-Target $trials 'target not met in every repeat'
$trials[1] = New-Trial 2 1.95 -LowPowerSamples 431
Assert-Target $trials 'target not met in every repeat'
$trials[1].Warning = 'Invalid trial'
Assert-Target $trials 'not enough valid repeats'
'LP E-core target checks passed.'
