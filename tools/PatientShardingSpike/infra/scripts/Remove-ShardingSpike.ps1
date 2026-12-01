<#
.SYNOPSIS
    Deletes the patient-centric sharding spike resource group, and nothing else.

.DESCRIPTION
    Refuses to run unless the resource group carries the tag purpose=patient-sharding-spike, which
    main.bicep sets. Refuses the shared CI resource group by name regardless of tags. Deleting the group
    removes every spike resource (SQL servers and databases, apps, VM, registry, storage, and
    monitoring). Subscription-scope deployment history entries remain and cost nothing.

.EXAMPLE
    ./Remove-ShardingSpike.ps1 -ResourceGroupName rg-patient-sharding-spike
.EXAMPLE
    ./Remove-ShardingSpike.ps1 -ResourceGroupName rg-patient-sharding-spike-dev -Force -Wait
#>
[CmdletBinding()]
param(
    [string] $ResourceGroupName = 'rg-patient-sharding-spike',
    [string] $SubscriptionId,
    [switch] $Force,
    [switch] $Wait
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$protectedGroups = @('msh-fhir-ci')
if ($protectedGroups -contains $ResourceGroupName.ToLowerInvariant()) {
    throw "Refusing to delete protected resource group '$ResourceGroupName'."
}

if ($SubscriptionId) { az account set --subscription $SubscriptionId | Out-Null }
$account = az account show -o json | ConvertFrom-Json

$exists = az group exists --name $ResourceGroupName
if ($exists -ne 'true') {
    Write-Host "Resource group '$ResourceGroupName' does not exist in $($account.name). Nothing to do."
    return
}

$group = az group show --name $ResourceGroupName -o json | ConvertFrom-Json
$purpose = if ($group.tags -and $group.tags.PSObject.Properties['purpose']) { $group.tags.purpose } else { $null }
if ($purpose -ne 'patient-sharding-spike') {
    throw "Resource group '$ResourceGroupName' is not tagged purpose=patient-sharding-spike (found '$purpose'). Refusing to delete."
}

$resources = az resource list --resource-group $ResourceGroupName --query '[].{type:type, name:name}' -o json | ConvertFrom-Json
Write-Host "Subscription: $($account.name) ($($account.id))" -ForegroundColor Cyan
Write-Host "Resource group '$ResourceGroupName' contains $(@($resources).Count) resources:" -ForegroundColor Yellow
$resources | Group-Object type | Sort-Object Name | ForEach-Object { Write-Host ("  {0,3}  {1}" -f $_.Count, $_.Name) }

if (-not $Force) {
    $answer = Read-Host "Type the resource group name to delete it"
    if ($answer -cne $ResourceGroupName) { Write-Host 'Cancelled.'; return }
}

if ($Wait) {
    az group delete --name $ResourceGroupName --yes
}
else {
    az group delete --name $ResourceGroupName --yes --no-wait
}
if ($LASTEXITCODE -ne 0) { throw "az group delete failed (exit $LASTEXITCODE)." }

Write-Host $(if ($Wait) { "Deleted '$ResourceGroupName'." } else { "Deletion of '$ResourceGroupName' started. Check with: az group exists --name $ResourceGroupName" }) -ForegroundColor Green
