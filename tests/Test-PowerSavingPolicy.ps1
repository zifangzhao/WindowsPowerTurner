#Requires -Version 7.4
param([string]$AssemblyPath = (Join-Path $PSScriptRoot '..\artifacts\powertuner-publish\WindowsPowerTurner.dll'))

$ErrorActionPreference = 'Stop'
if (Get-Process -Name WindowsPowerTurner -ErrorAction SilentlyContinue) {
    throw 'Exit Windows Power Turner before testing.'
}

$assembly = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes((Resolve-Path -LiteralPath $AssemblyPath).Path))
$ns = 'AutoResearch.PowerTuner.Services.'
$serviceType = $assembly.GetType($ns + 'WindowsPowerService', $true)
$service = [Activator]::CreateInstance($serviceType)
$flags = [Reflection.BindingFlags]'Static,NonPublic'
$repair = $serviceType.GetMethod('ReconcilePowerSavingCpuPolicy', [Reflection.BindingFlags]'Instance,NonPublic')
$planType = $serviceType.GetNestedType('CalibrationPlan', 'NonPublic')
$overlayType = $assembly.GetType('AutoResearch.PowerTuner.Models.PowerOverlay', $true)
$efficiency = [Enum]::Parse($overlayType, 'Efficiency')
$performance = [Enum]::Parse($overlayType, 'Performance')
$getScheme = $serviceType.GetMethod('ActiveSchemeGuid', $flags)
$readMode = $planType.GetMethod('ReadMode', $flags)
$original = $getScheme.Invoke($null, $null)
$ac = $readMode.Invoke($null, @($true))
$dc = $readMode.Invoke($null, @($false))
$folder = [IO.Path]::Combine($env:TEMP, "wpt-policy-test-$([Guid]::NewGuid())")
$journal = [IO.Path]::Combine($folder, 'calibration-restore.json')

function Set-Index([string[]]$Arguments) {
    $message = powercfg @Arguments
    if ($LASTEXITCODE -ne 0) { throw "powercfg $($Arguments -join ' ') failed: $message" }
}

function Assert-Repair([string]$Scheme, [bool]$Expected) {
    if ($repair.Invoke($service, @($Scheme)) -ne $Expected) { throw "Expected reconciliation result $Expected for $Scheme." }
}

$plan = [Activator]::CreateInstance($planType, @($folder))
try {
    $scheme = [Guid](Get-Content -Raw -LiteralPath $journal | ConvertFrom-Json).Temporary
    $id = $scheme.ToString('D')
    Assert-Repair $id $false
    Set-Index @('/setactive', $id)
    $plan.SetMode($efficiency, $true)
    $plan.SetMode($performance, $false)
    Assert-Repair $id $false

    $plan.SetMode($efficiency, $false)
    Start-Sleep -Seconds 3
    $write = $serviceType.GetMethod('WriteTierSettings', [Reflection.BindingFlags]'Instance,NonPublic')
    $catalog = $assembly.GetType($ns + 'PowerProfileCatalog', $true)
    $tier = $catalog.GetProperty('DefaultTiers').GetValue($null)['low']
    $write.Invoke($service, @($id, $tier))
    Set-Index @('/setdcvalueindex', $id, 'SUB_PROCESSOR', 'CPINCREASETIME', '2')
    Assert-Repair $id $true

    $processor = [Guid]'54533251-82be-4824-96c1-47b60b740d00'
    foreach ($source in 'AC','DC') {
        $read = $serviceType.GetMethod("PowerRead${source}ValueIndex", $flags)
        $expected = @{
            '36687f9e-e3a5-4dbf-b1dc-15eb381c6863' = 80
            '75b0ae3f-bce0-45a7-8c89-c9611c25e100' = 2500
            '75b0ae3f-bce0-45a7-8c89-c9611c25e101' = 2200
            '2ddd5a84-5a71-437e-912a-db0b8c788732' = 8
        }
        foreach ($policy in $expected.GetEnumerator()) {
            $arguments = [object[]]@([IntPtr]::Zero, $scheme, $processor, [Guid]$policy.Key, [uint32]0)
            if ($read.Invoke($null, $arguments) -ne 0 -or $arguments[4] -ne $policy.Value) {
                throw "$source Power Saving setting $($policy.Key) was not restored."
            }
        }
    }
    Assert-Repair $id $false
    'Inactive and non-saving plans skipped; overwritten DC parking policy restored once.'
} finally {
    $plan.Dispose()
    if ($getScheme.Invoke($null, $null) -ne $original -or $readMode.Invoke($null, @($true)) -ne $ac -or
        $readMode.Invoke($null, @($false)) -ne $dc -or (Test-Path -LiteralPath $journal)) {
        throw 'The original plan and modes were not restored.'
    }
    'Original plan and both power modes restored.'
}
