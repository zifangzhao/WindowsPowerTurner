#Requires -Version 7.4
#Requires -RunAsAdministrator
param([string]$AssemblyPath = (Join-Path $PSScriptRoot '..\artifacts\powertuner-publish\WindowsPowerTurner.dll'))

$ErrorActionPreference = 'Stop'
$description = 'Intel(R) Wi-Fi 6E AX211 160MHz'
$snapshotPath = Join-Path ([Environment]::GetFolderPath('ApplicationData')) 'Windows Power Turner\wifi-transmit-restore.json'
if (Test-Path -LiteralPath $snapshotPath) { throw 'Restore the previous Wi-Fi transmit power in the app before running this test.' }
$original = Get-NetAdapterAdvancedProperty -InterfaceDescription $description -RegistryKeyword 'IbssTxPower'
$previous = [string]$original.RegistryValue[0]
if ($previous -eq '0' -or '0' -notin $original.ValidRegistryValues) { throw 'A distinct Lowest setting is required.' }

$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
$type = $assembly.GetType('AutoResearch.PowerTuner.Services.WindowsPowerService', $true)
$apply = $type.GetMethod('ApplyWifiTransmitPower', [Reflection.BindingFlags]'Static, NonPublic')
$actionType = $assembly.GetType('AutoResearch.PowerTuner.Services.PeripheralPowerAction', $true)
$enableSavings = [Enum]::Parse($actionType, 'Enable')
$restoreSavings = [Enum]::Parse($actionType, 'Restore')
$script:prompts = 0
$decline = [Func[bool]] { $script:prompts++; return $false }
$approve = [Func[bool]] { $script:prompts++; return $true }
function Assert-Transmit([string]$Expected) {
    $value = (Get-NetAdapterAdvancedProperty -InterfaceDescription $description -RegistryKeyword 'IbssTxPower').RegistryValue[0]
    if ($value -ne $Expected) { throw "Expected transmit value $Expected, got $value." }
}

try {
    if ($apply.Invoke($null, @($enableSavings, $decline)) -or $script:prompts -ne 1 -or (Test-Path -LiteralPath $snapshotPath)) {
        throw 'Declining should skip the change without creating a snapshot.'
    }
    Assert-Transmit $previous
    if (!$apply.Invoke($null, @($enableSavings, $approve)) -or $script:prompts -ne 2) { throw 'Expected approval to apply the transmit change.' }
    Assert-Transmit 0
    $saved = Get-Content -Raw -LiteralPath $snapshotPath | ConvertFrom-Json
    if ($saved.Value -ne $previous) { throw 'The original transmit value was not saved.' }
    if (!$apply.Invoke($null, @($enableSavings, $decline)) -or $script:prompts -ne 2) { throw 'An unchanged target should not prompt.' }
    Assert-Transmit 0
    if ((Get-Content -Raw -LiteralPath $snapshotPath | ConvertFrom-Json).Value -ne $previous) {
        throw 'Reapplying Lowest replaced the saved transmit value.'
    }
    if ($apply.Invoke($null, @($restoreSavings, $decline)) -or $script:prompts -ne 3 -or !(Test-Path -LiteralPath $snapshotPath)) {
        throw 'Declining restoration should keep the Low setting and its snapshot.'
    }
    Assert-Transmit 0
    if (!$apply.Invoke($null, @($restoreSavings, $approve)) -or $script:prompts -ne 4) { throw 'Expected approval to restore transmit power.' }
    Assert-Transmit $previous
    if (Test-Path -LiteralPath $snapshotPath) { throw 'The restored transmit value is still marked as pending.' }
    'Verified decline, approval, prompt-free reapply, and deferred restoration for AX211 transmit power.'
}
finally {
    if ((Get-NetAdapterAdvancedProperty -InterfaceDescription $description -RegistryKeyword 'IbssTxPower').RegistryValue[0] -ne $previous) {
        Set-NetAdapterAdvancedProperty -InterfaceDescription $description -RegistryKeyword 'IbssTxPower' -RegistryValue $previous -Confirm:$false
    }
    Assert-Transmit $previous
}
