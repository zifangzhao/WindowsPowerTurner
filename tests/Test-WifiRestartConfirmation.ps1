#Requires -Version 7.4
param([string]$AssemblyPath = (Join-Path $PSScriptRoot '..\src\AutoResearch.PowerTuner\bin\Release\net8.0-windows\WindowsPowerTurner.dll'))

$ErrorActionPreference = 'Stop'
$assembly = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes((Resolve-Path -LiteralPath $AssemblyPath).Path))
$type = $assembly.GetType('AutoResearch.PowerTuner.Services.WindowsPowerService', $true)
$scriptBlock = [scriptblock]::Create($type.GetField('WifiTransmitPowerCommand', 'NonPublic,Static').GetRawConstantValue())
$description = 'Intel(R) Wi-Fi 6E AX211 160MHz'
$adapter = [pscustomobject]@{ InterfaceDescription = $description; InterfaceGuid = [guid]::NewGuid(); Status = 'Up' }
$script:value = '4'
$script:writes = 0
$script:lastNoRestart = $false

function Get-NetAdapter { param([switch]$Physical) $adapter }
function Get-NetAdapterAdvancedProperty {
    param($InterfaceDescription, $RegistryKeyword)
    [pscustomobject]@{ RegistryKeyword = 'IbssTxPower'; RegistryValue = @($script:value); ValidRegistryValues = '0','4'; DisplayValue = 'Highest' }
}
function Set-NetAdapterAdvancedProperty {
    [CmdletBinding(SupportsShouldProcess)]
    param($InputObject, $RegistryValue, [switch]$NoRestart)
    if ($InputObject.RegistryKeyword -ne 'IbssTxPower') { throw 'Wrong test property.' }
    $script:value = $RegistryValue
    $script:writes++
    $script:lastNoRestart = $NoRestart.IsPresent
}

$folder = Join-Path ([IO.Path]::GetTempPath()) ("wpt-wifi-confirm-" + [guid]::NewGuid())
$path = Join-Path $folder 'wifi-transmit-restore.json'
try {
    $action = 'Read'
    if ((& $scriptBlock) -ne 'Highest' -or $script:writes -ne 0 -or (Test-Path -LiteralPath $path)) {
        throw 'Transmit power readback changed a setting or saved a backup.'
    }
    $action = 'Enable'
    $approved = $false
    if ((& $scriptBlock) -ne 'confirmation-required' -or $script:writes -ne 0 -or (Test-Path -LiteralPath $path)) {
        throw 'An unapproved enabled-adapter change must not write anything.'
    }
    $approved = $true
    & $scriptBlock
    if ($script:value -ne '0' -or $script:writes -ne 1 -or $script:lastNoRestart -or !(Test-Path -LiteralPath $path)) {
        throw 'Approval did not apply Lowest and save the original value.'
    }
    $approved = $false
    if ((& $scriptBlock) -or $script:writes -ne 1) { throw 'Reapplying the same setting must not prompt or write.' }

    $action = 'Read'
    if ((& $scriptBlock) -ne 'Lowest' -or $script:writes -ne 1) { throw 'Expected Lowest with no write.' }
    $action = 'Disable'
    if ((& $scriptBlock) -ne 'confirmation-required' -or $script:value -ne '0' -or $script:writes -ne 1 -or !(Test-Path -LiteralPath $path)) {
        throw 'An unapproved disable must not write or discard the snapshot.'
    }
    $approved = $true
    & $scriptBlock
    if ($script:value -ne '4' -or $script:writes -ne 2 -or !(Test-Path -LiteralPath $path)) { throw 'Disable must keep the backup.' }
    $action = 'Restore'
    $approved = $false
    if ((& $scriptBlock) -or $script:writes -ne 2 -or (Test-Path -LiteralPath $path)) {
        throw 'Restoring an already-matching value must only clear the backup.'
    }

    $adapter.Status = 'Disabled'
    $action = 'Enable'
    if ((& $scriptBlock) -or $script:value -ne '0' -or $script:writes -ne 3 -or !$script:lastNoRestart) {
        throw 'A disabled adapter must be updated with NoRestart and never prompt.'
    }
    $action = 'Restore'
    if ((& $scriptBlock) -or $script:value -ne '4' -or $script:writes -ne 4 -or !$script:lastNoRestart -or (Test-Path -LiteralPath $path)) {
        throw 'A disabled adapter must be restored without restarting.'
    }
    'Wi-Fi confirmation, restore retry, and NoRestart checks passed with a simulated adapter.'
}
finally {
    foreach ($file in $path, ($path + '.tmp')) {
        if (Test-Path -LiteralPath $file) { Remove-Item -LiteralPath $file }
    }
    if (Test-Path -LiteralPath $folder) { [IO.Directory]::Delete($folder) }
}
