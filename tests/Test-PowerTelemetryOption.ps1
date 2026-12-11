#Requires -Version 7.4
param([string]$AssemblyPath = (Join-Path $PSScriptRoot '..\artifacts\powertuner-publish\WindowsPowerTurner.dll'))

$ErrorActionPreference = 'Stop'
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
$settingsType = $assembly.GetType('AutoResearch.PowerTuner.Models.AppSettings', $true)
$options = [Text.Json.JsonSerializerOptions]::new()
$settings = [Text.Json.JsonSerializer]::Deserialize('{"LastTierKey":"low","SleepRestoreAcMinutes":30}', $settingsType, $options)
if (!$settings.PowerTelemetryEnabled -or $settings.LastTierKey -ne 'low') {
    throw 'Upgrading old settings must preserve the preset and leave telemetry on by default.'
}

$settings.PowerTelemetryEnabled = $false
$settings.LastTierKey = 'high'
$settings.QuietFan = $true
$json = [Text.Json.JsonSerializer]::Serialize($settings, $settingsType, $options)
$saved = [Text.Json.JsonSerializer]::Deserialize($json, $settingsType, $options)
if ($saved.PowerTelemetryEnabled -or $saved.LastTierKey -ne 'high' -or !$saved.QuietFan -or $json -match 'SleepRestore') {
    throw 'Telemetry opt-out must persist independently of the preset and Quiet Fan, without the old sleep controls.'
}

$serviceType = $assembly.GetType('AutoResearch.PowerTuner.Services.WindowsPowerService', $true)
$service = [Activator]::CreateInstance($serviceType)
$estimate = $service.GetBatteryEstimate($false)
if (!$estimate.IsAvailable -or $null -ne $estimate.BatteryRateWatts) {
    throw 'Turning telemetry off must suppress battery watts without disabling the battery estimate.'
}

'Verified telemetry defaults, opt-out persistence, battery status and removal of legacy sleep controls.'
