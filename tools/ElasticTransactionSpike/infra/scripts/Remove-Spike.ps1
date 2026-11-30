<#
.SYNOPSIS
    Tears down the elastic transaction spike. Deletes only spike resources.

.DESCRIPTION
    Standalone mode: deletes the spike resource group, and only if it carries the tag
    purpose=elastic-transaction-spike. Refuses protected shared groups (msh-fhir-ci) by name.

    AddOn mode: deletes only the spike databases (spike-hs-*, spike-gp-*) that carry the tag
    purpose=elastic-transaction-spike. The dev environment itself (servers, shards, VM) stays;
    tear that down with tools/PatientShardingSpike/infra/scripts/Remove-ShardingSpike.ps1.

.EXAMPLE
    ./Remove-Spike.ps1                  # uses .spike/outputs.json
    ./Remove-Spike.ps1 -ResourceGroupName rg-elastic-transaction-spike -Mode Standalone
#>
[CmdletBinding()]
param(
    [ValidateSet('AddOn', 'Standalone')]
    [string] $Mode,
    [string] $ResourceGroupName,
    [string] $SubscriptionId,
    [switch] $NoWait,
    [switch] $Force
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'SpikeCommon.ps1')

$state = if (Test-Path (Get-OutputsPath)) { Read-SpikeOutputs } else { $null }
if (-not $Mode) { $Mode = if ($state) { $state.mode } else { throw 'Pass -Mode (no .spike/outputs.json).' } }
if (-not $ResourceGroupName) { $ResourceGroupName = if ($state) { $state.resourceGroup } else { throw 'Pass -ResourceGroupName.' } }
if (-not $SubscriptionId) { $SubscriptionId = if ($state) { $state.subscriptionId } else { $SandboxSubscriptionId } }

Assert-NotProtected $ResourceGroupName
Set-SpikeSubscription $SubscriptionId

if ($Mode -eq 'Standalone') {
    $purpose = Get-GroupPurpose $ResourceGroupName
    if ($null -eq $purpose) { Write-Host "Resource group '$ResourceGroupName' does not exist. Nothing to do."; return }
    if ($purpose -ne $SpikeTagValue) {
        throw "Resource group '$ResourceGroupName' is tagged purpose='$purpose', not '$SpikeTagValue'. Refusing to delete."
    }
    Confirm-Spike "Deletes resource group '$ResourceGroupName' and everything in it." -Force:$Force
    $wait = if ($NoWait) { @('--no-wait') } else { @() }
    az group delete --name $ResourceGroupName --yes @wait
    if ($LASTEXITCODE -ne 0) { throw 'az group delete failed.' }
}
else {
    $databases = az resource list --resource-group $ResourceGroupName --resource-type 'Microsoft.Sql/servers/databases' `
        --query "[?tags.purpose=='$SpikeTagValue'].id" -o json | ConvertFrom-Json
    $databases = @($databases | Where-Object { $_ -match '/databases/spike-(hs|gp)-[a-z]$' })
    if ($databases.Count -eq 0) { Write-Host 'No spike databases found. Nothing to do.'; return }
    Confirm-Spike "Deletes these spike databases only:`n  $($databases -join "`n  ")" -Force:$Force
    az resource delete --ids @databases
    if ($LASTEXITCODE -ne 0) { throw 'az resource delete failed.' }

    if ($state -and $state.vm) {
        ssh -o BatchMode=yes -o StrictHostKeyChecking=accept-new "$($state.vm.user)@$($state.vm.ip)" 'rm -rf ~/etx-spike' 2>$null
    }
}

if ($state -and $state.resourceGroup -eq $ResourceGroupName) { Remove-Item (Get-OutputsPath) -Force }
Write-Host 'Spike resources removed.' -ForegroundColor Green
