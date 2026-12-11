#Requires -Version 7.4
param([string]$AssemblyPath = (Join-Path $PSScriptRoot '..\artifacts\powertuner-publish\WindowsPowerTurner.dll'))

$ErrorActionPreference = 'Stop'
$assembly = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes((Resolve-Path -LiteralPath $AssemblyPath).Path))
$type = $assembly.GetType('AutoResearch.PowerTuner.Models.LenovoBatteryCareStatus', $true)
$constructor = $type.GetConstructors()[0]

$active = $constructor.Invoke([object[]]@($true, $true, $true, 75, 80, $null))
if ($active.SmartChargeText -ne 'Smart Charge: limit active (75-80%)') {
    throw "Wrong status for active Smart Charge: $($active.SmartChargeText)"
}

$waiting = $constructor.Invoke([object[]]@($true, $true, $false, 75, 80, $null))
if ($waiting.SmartChargeText -ne 'Smart Charge: on (limit inactive)') {
    throw "Wrong status for the inactive Smart Charge limit: $($waiting.SmartChargeText)"
}

$off = $constructor.Invoke([object[]]@($true, $false, $false, $null, $null, $null))
if ($off.SmartChargeText -ne 'Smart Charge: off') {
    throw "Wrong status for disabled Smart Charge: $($off.SmartChargeText)"
}

$unavailable = $constructor.Invoke([object[]]@($false, $false, $false, $null, $null, 'service unavailable'))
if ($unavailable.IsAvailable -or $unavailable.SmartChargeText -ne 'Smart Charge: unavailable (service unavailable)') {
    throw 'A failed Lenovo status read must not be shown as Smart Charge off.'
}
Add-Type -TypeDefinition @'
public sealed class SimulatedLenovoSmartCharge
{
    public bool Enabled;
    public bool IgnoreWrite;
    public int Writes;
    public int LastStart;
    public int LastStop;

    public int ClientGetSmartCharge(out bool capable, out bool enabled, out bool active,
        out int start, out int stop, out int startTimer, out int stopTimer)
    {
        capable = true;
        enabled = active = Enabled;
        start = 75;
        stop = 80;
        startTimer = stopTimer = 0;
        return 0;
    }

    public int ClientSetSmartCharge(int start, int stop)
    {
        Writes++;
        LastStart = start;
        LastStop = stop;
        if (!IgnoreWrite) Enabled = start == 75 && stop == 80;
        return 0;
    }
}
'@

$service = $assembly.GetType('AutoResearch.PowerTuner.Services.WindowsPowerService', $true)
$write = $service.GetMethod('WriteLenovoSmartCharge', [Reflection.BindingFlags]'NonPublic, Static')
$client = [SimulatedLenovoSmartCharge]::new()
$clientType = $client.GetType()
$null = $write.Invoke($null, @($client, $clientType, $true))
if (!$client.Enabled -or $client.LastStart -ne 75 -or $client.LastStop -ne 80) {
    throw 'Enabling Smart Charge must send 75 and 80.'
}
$null = $write.Invoke($null, @($client, $clientType, $false))
$null = $write.Invoke($null, @($client, $clientType, $false))
if ($client.Enabled -or $client.LastStart -ne 0 -or $client.LastStop -ne 0 -or $client.Writes -ne 2) {
    throw 'Disabling must send 0 and 0 and skip redundant writes.'
}
$client.IgnoreWrite = $true
$failure = try { $null = $write.Invoke($null, @($client, $clientType, $true)) }
    catch { $_.Exception.GetBaseException().Message }
if ($failure -notlike 'Lenovo did not confirm*') { throw 'A successful write without readback must not report success.' }

'Verified Smart Charge status, on/off arguments, and write readback.'
