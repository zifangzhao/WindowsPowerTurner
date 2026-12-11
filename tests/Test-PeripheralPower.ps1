#Requires -Version 7.4
param([string]$AssemblyPath = (Join-Path $PSScriptRoot '..\artifacts\powertuner-publish\WindowsPowerTurner.dll'),
      [switch]$InactivePlan)

$ErrorActionPreference = 'Stop'
$assembly = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes((Resolve-Path -LiteralPath $AssemblyPath).Path))
$service = $assembly.GetType('AutoResearch.PowerTuner.Services.WindowsPowerService', $true)
$flags = [Reflection.BindingFlags]'NonPublic, Static'
$setBrightness = [scriptblock]::Create($service.GetField('DisplayBrightnessCommand', $flags).GetRawConstantValue())
$panel = [pscustomobject]@{ Active = $true; InstanceName = 'internal'; CurrentBrightness = [byte]75; Level = [byte[]]@(0, 20, 40, 60, 75, 100) }
$script:writes = 0
$script:failBrightness = $false

function Get-CimInstance {
    param($Namespace, $ClassName)
    if ($Namespace -ne 'root/wmi') { throw 'Wrong brightness namespace.' }
    if ($ClassName -in 'WmiMonitorBrightness', 'WmiMonitorBrightnessMethods') { $panel }
}

function Invoke-CimMethod {
    param($InputObject, $MethodName, $Arguments)
    if ($InputObject -ne $panel -or $MethodName -ne 'WmiSetBrightness' -or $Arguments.Brightness -isnot [byte]) {
        throw 'Incorrect brightness method request.'
    }
    $script:writes++
    if ($script:failBrightness) { return [pscustomobject]@{ ReturnValue = 1 } }
    $panel.CurrentBrightness = $Arguments.Brightness
    [pscustomobject]@{ ReturnValue = 0 }
}

$folder = Join-Path ([IO.Path]::GetTempPath()) ('wpt-brightness-' + [Guid]::NewGuid())
$path = Join-Path $folder 'brightness-restore.json'
try {
    $action = 'Read'
    if ((& $setBrightness) -ne '75%' -or $script:writes -ne 0 -or (Test-Path -LiteralPath $path)) {
        throw 'Brightness readback changed the device or created a backup.'
    }
    $action = 'Enable'
    if ((& $setBrightness) -ne 'Brightness: 40%.' -or $panel.CurrentBrightness -ne 40) { throw 'Display did not dim.' }
    $null = & $setBrightness
    if ($script:writes -ne 1 -or (Get-Content -LiteralPath $path -Raw | ConvertFrom-Json).Value -ne 75) {
        throw 'Reapplying brightness did not preserve the original level.'
    }
    $action = 'Disable'
    if ((& $setBrightness) -ne 'Brightness savings disabled (75%).' -or $panel.CurrentBrightness -ne 75 -or
        !(Test-Path -LiteralPath $path)) {
        throw 'Disable must return to the previous brightness without discarding the backup.'
    }
    $action = 'Enable'
    $null = & $setBrightness
    if ($panel.CurrentBrightness -ne 40 -or (Get-Content -LiteralPath $path -Raw | ConvertFrom-Json).Value -ne 75) {
        throw 'Enable after Disable must keep the first backup.'
    }
    $action = 'Restore'
    $script:failBrightness = $true
    try { $null = & $setBrightness; throw 'Expected a brightness error.' }
    catch { if ($_.Exception.Message -ne 'Windows could not change the display brightness.') { throw } }
    if (!(Test-Path -LiteralPath $path)) { throw 'Failed restoration must keep its snapshot.' }
    $script:failBrightness = $false
    if ((& $setBrightness) -ne 'Brightness restored to 75%.' -or $panel.CurrentBrightness -ne 75 -or (Test-Path -LiteralPath $path)) {
        throw 'Brightness restore did not finish.'
    }
    $action = 'Enable'
    $panel.CurrentBrightness = [byte]20
    $null = & $setBrightness
    if ($panel.CurrentBrightness -ne 20 -or $script:writes -ne 5 -or (Test-Path -LiteralPath $path)) {
        throw 'Savings must never brighten the display or save an unnecessary snapshot.'
    }
}
finally {
    foreach ($file in $path, ($path + '.tmp')) { [IO.File]::Delete($file) }
    if ([IO.Directory]::Exists($folder)) { [IO.Directory]::Delete($folder) }
}
'Verified readback, dimming without brightening, disabling, and retryable restoration with a simulated display.'
if (!$InactivePlan) { return }

function Invoke-PlanCommand([string[]]$Options) {
    $result = & powercfg @Options
    if ($LASTEXITCODE -ne 0) { throw "powercfg $($Options -join ' ') failed: $result" }
    $result
}

$apply = $service.GetMethod('ApplyPeripheralPowerToScheme', $flags)
$readStatus = $service.GetMethod('ReadPeripheralPlanStatus', $flags)
$read = $service.GetMethod('TryReadIndex', $flags)
$deviceType = $assembly.GetType('AutoResearch.PowerTuner.Services.PeripheralDevice', $true)
$actionType = $assembly.GetType('AutoResearch.PowerTuner.Services.PeripheralPowerAction', $true)
$report = [Action[string]] { Write-Host $_ }
$plan = [Guid]::NewGuid()
$snapshot = Join-Path $env:APPDATA "Windows Power Turner/peripheral-restore-$plan.json"
$ac = $dc = $false
$policies = @(
    @{ Device = 'Gpu'; Group = '44f3beca-a7c0-460e-9df2-bb8b99e0cba6'; Key = '3619c3f2-afb2-4afc-b0e9-e7fef372de36'; Before = @(2, 1); Saving = @(0, 0) },
    @{ Device = 'Nvme'; Group = '0012ee47-9041-4b5d-9b77-535fba8b1442'; Key = 'd639518a-e56d-4345-8af2-b9f32fb26109'; Before = @(200, 120); Saving = @(100, 100) },
    @{ Device = 'Nvme'; Group = '0012ee47-9041-4b5d-9b77-535fba8b1442'; Key = 'fc95af4d-40e7-4b6d-835a-56d131dbc80e'; Before = @(15, 50); Saving = @(100, 200) },
    @{ Device = 'Nvme'; Group = '0012ee47-9041-4b5d-9b77-535fba8b1442'; Key = 'd3d55efd-c1ff-424e-9dc3-441be7833010'; Before = @(2000, 1100); Saving = @(1000, 1000) },
    @{ Device = 'Nvme'; Group = '0012ee47-9041-4b5d-9b77-535fba8b1442'; Key = 'dbc9e238-6de9-49e3-92cd-8c2b4946b472'; Before = @(100, 100); Saving = @(200, 200) },
    @{ Device = 'Nvme'; Group = '501a4d13-42af-4429-9fd1-a8218c268e20'; Key = 'ee12f906-d277-404b-b6da-e5fa1a576df5'; Before = @(0, 1); Saving = @(2, 2) },
    @{ Device = 'Usb'; Group = '2a737441-1930-4402-8d77-b2bebba308a3'; Key = '48e6b7a6-50f5-4782-a5d4-53bb8f07e226'; Before = @(0, 1); Saving = @(1, 1) },
    @{ Device = 'Usb'; Group = '2a737441-1930-4402-8d77-b2bebba308a3'; Key = 'd4e98f31-5ffe-4ce1-be31-1b38b384c009'; Before = @(2, 0); Saving = @(3, 3) },
    @{ Device = 'Wifi'; Group = '19cbb8fa-5279-450e-9fac-8a3d5fedd0c1'; Key = '12bbebe6-58d6-4636-95bb-3217ef867c1a'; Before = @(1, 2); Saving = @(3, 3) }
)

function Set-Policy([string]$Device, [string]$Action) {
    $null = $apply.Invoke($null, @($plan, [Enum]::Parse($deviceType, $Device), [Enum]::Parse($actionType, $Action), $report))
}

function Assert-Status([string]$Device, [string]$Text, [bool]$HasBackup) {
    $states = $readStatus.Invoke($null, @($plan))
    $status = $states[[Enum]::Parse($deviceType, $Device)]
    if ($status.Text -ne $Text -or $status.HasBackup -ne $HasBackup) {
        throw "Unexpected ${Device} status: $status. Expected $Text (backup $HasBackup)."
    }
}

function Assert-Policies([string[]]$Saving) {
    foreach ($policy in $policies) {
        $expected = if ($policy.Device -in $Saving) { $policy.Saving } else { $policy.Before }
        foreach ($index in 0, 1) {
            $arguments = [object[]]@($plan, ($index -eq 0), [Guid]$policy.Group, [Guid]$policy.Key, [uint32]0)
            if (!$read.Invoke($null, $arguments) -or $arguments[4] -ne $expected[$index]) {
                throw "Unexpected $($policy.Device) policy $($policy.Key) at source $index."
            }
        }
    }
}

$original = Invoke-PlanCommand @('/getactivescheme')
$null = Invoke-PlanCommand @('/duplicatescheme', 'SCHEME_BALANCED', $plan)
try {
    foreach ($policy in $policies) {
        $null = Invoke-PlanCommand @('/setacvalueindex', $plan, $policy.Group, $policy.Key, $policy.Before[0])
        $null = Invoke-PlanCommand @('/setdcvalueindex', $plan, $policy.Group, $policy.Key, $policy.Before[1])
    }
    Assert-Status 'Gpu' 'Disabled' $false
    Assert-Status 'Usb' 'Mixed' $false
    Set-Policy 'Wifi' 'Enable'
    Assert-Policies @('Wifi')
    Assert-Status 'Wifi' 'Enabled' $true
    Set-Policy 'All' 'Enable'
    Assert-Policies @('Gpu', 'Nvme', 'Usb', 'Wifi')
    Set-Policy 'Nvme' 'Disable'
    Assert-Policies @('Gpu', 'Usb', 'Wifi')
    Assert-Status 'Nvme' 'Disabled' $true
    Set-Policy 'All' 'Disable'
    Assert-Policies @()
    Assert-Status 'Wifi' 'Disabled' $true
    Set-Policy 'All' 'Enable'
    Assert-Policies @('Gpu', 'Nvme', 'Usb', 'Wifi')
    Set-Policy 'All' 'Restore'
    Assert-Policies @()
    Assert-Status 'Wifi' 'Disabled' $false
    if (Test-Path -LiteralPath $snapshot) { throw 'The restore snapshot still exists.' }
}
finally {
    $null = Invoke-PlanCommand @('/delete', $plan)
    foreach ($file in $snapshot, ($snapshot + '.tmp')) { [IO.File]::Delete($file) }
    if ((Invoke-PlanCommand @('/getactivescheme')) -ne $original) { throw 'The active plan changed.' }
}
'Verified all nine AC/DC policy values, status, and distinct disable and restore actions on an inactive plan.'
