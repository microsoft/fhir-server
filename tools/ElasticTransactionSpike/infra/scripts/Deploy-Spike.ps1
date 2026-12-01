<#
.SYNOPSIS
    Deploys the elastic transaction spike databases (and, in standalone mode, the servers, identity,
    and registry). CREATES BILLABLE AZURE RESOURCES: run only after approval, with PIM active.

.DESCRIPTION
    AddOn mode (recommended): adds spike-only databases to an existing patient-sharding dev environment
    (tools/PatientShardingSpike/infra, dev.bicepparam, two shard servers with a communication link).
    The resource group must carry the tag purpose=patient-sharding-spike. Spike runs go through the
    environment's load-client VM, which already has the Entra admin identity and VNet access.

    Standalone mode: creates its own resource group (tag purpose=elastic-transaction-spike) with a
    user-assigned identity, two Entra-only servers, a communication link, the databases, and a
    registry, then builds the runner image with ACR Tasks. Spike runs go through Azure Container
    Instances.

    Writes tools/ElasticTransactionSpike/.spike/outputs.json for Invoke-Spike.ps1.

.EXAMPLE
    ./Deploy-Spike.ps1 -Mode AddOn -ResourceGroupName rg-patient-sharding-spike-dev
    ./Deploy-Spike.ps1 -Mode Standalone -ResourceGroupName rg-elastic-transaction-spike
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('AddOn', 'Standalone')]
    [string] $Mode,

    [Parameter(Mandatory)]
    [string] $ResourceGroupName,

    [string] $SubscriptionId = '11a09cd2-9add-4367-9951-bbe32d977d66',
    [string] $Location = 'westus2',
    [switch] $NoGeneralPurpose,
    [switch] $NoSecondServer,
    [string] $AllowedSourceIp = '',
    [string] $ImageTag = 'latest',
    [switch] $SkipImageBuild,
    [switch] $Force
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'SpikeCommon.ps1')

Assert-NotProtected $ResourceGroupName
Set-SpikeSubscription $SubscriptionId

$template = Join-Path (Get-SpikeRoot) 'infra\spike.bicep'
$parameters = @{
    deployGeneralPurpose = @{ value = -not $NoGeneralPurpose.IsPresent }
}
$vm = $null
$devIdentity = $null

if ($Mode -eq 'AddOn') {
    $purpose = Get-GroupPurpose $ResourceGroupName
    if ($null -eq $purpose) { throw "Resource group '$ResourceGroupName' not found. Deploy the dev environment first." }
    if ($purpose -ne $DevEnvironmentTagValue) {
        throw "Resource group '$ResourceGroupName' is tagged purpose='$purpose', not '$DevEnvironmentTagValue'. Refusing."
    }

    $servers = @(az sql server list --resource-group $ResourceGroupName --query '[].name' -o json | ConvertFrom-Json |
        Where-Object { $_ -match '-shard(\d+)-' } |
        Sort-Object { [int]([regex]::Match($_, '-shard(\d+)-').Groups[1].Value) })
    if ($servers.Count -eq 0) { throw "No shard servers (*-shard<N>-*) in '$ResourceGroupName'." }
    if ($servers.Count -lt 2) {
        Write-Warning 'Only one shard server: the cross-server scenario is skipped. Deploy the dev environment with SPIKE_SHARD_SERVER_COUNT=2 to include it.'
    }
    $existing = @($servers | Select-Object -First ($(if ($NoSecondServer) { 1 } else { 2 })))
    $parameters.existingServerNames = @{ value = $existing }

    $devIdentity = az identity list --resource-group $ResourceGroupName --query "[?ends_with(name, '-fhir')] | [0].{id:id, clientId:clientId}" -o json | ConvertFrom-Json
    if (-not $devIdentity) { throw "No *-fhir user-assigned identity in '$ResourceGroupName'." }

    $vmInfo = az vm list --resource-group $ResourceGroupName --show-details --query '[0].{name:name, ip:publicIps, user:osProfile.adminUsername}' -o json | ConvertFrom-Json
    if (-not $vmInfo -or -not $vmInfo.ip) { throw "No load-client VM with a public IP in '$ResourceGroupName'." }
    $vm = [ordered]@{ name = $vmInfo.name; ip = $vmInfo.ip; user = $vmInfo.user }

    $cost = if ($NoGeneralPurpose) { 'about USD 1.1/hour' } else { 'about USD 2.1/hour' }
    Confirm-Spike "Adds spike databases to $($existing -join ', ') in '$ResourceGroupName' ($cost on top of the dev environment)." -Force:$Force
}
else {
    $purpose = Get-GroupPurpose $ResourceGroupName
    if ($null -ne $purpose -and $purpose -ne $SpikeTagValue) {
        throw "Resource group '$ResourceGroupName' exists and is tagged purpose='$purpose', not '$SpikeTagValue'. Refusing."
    }
    $parameters.createSecondServer = @{ value = -not $NoSecondServer.IsPresent }
    $parameters.allowedSourceIp = @{ value = $AllowedSourceIp }

    $cost = if ($NoGeneralPurpose) { 'about USD 1.3/hour' } else { 'about USD 2.3/hour' }
    Confirm-Spike "Creates resource group '$ResourceGroupName' in $Location with SQL servers, databases, an identity, and a registry ($cost)." -Force:$Force

    if ($null -eq $purpose) {
        az group create --name $ResourceGroupName --location $Location --tags "purpose=$SpikeTagValue" -o none
        if ($LASTEXITCODE -ne 0) { throw 'az group create failed.' }
    }
}

$parameterFile = Join-Path (Get-SpikeStateDir) 'spike.parameters.json'
@{
    '$schema' = 'https://schema.management.azure.com/schemas/2019-04-01/deploymentParameters.json#'
    contentVersion = '1.0.0.0'
    parameters = $parameters
} | ConvertTo-Json -Depth 10 | Set-Content -Path $parameterFile -Encoding utf8

Write-Host "Deploying spike.bicep to '$ResourceGroupName' (Hyperscale databases take 5-15 minutes)..."
$outputsJson = az deployment group create --resource-group $ResourceGroupName --name 'elastic-transaction-spike' `
    --template-file $template --parameters "@$parameterFile" --query 'properties.outputs' -o json
if ($LASTEXITCODE -ne 0) { throw "Deployment failed. See: az deployment group show -g $ResourceGroupName -n elastic-transaction-spike" }
$out = $outputsJson | ConvertFrom-Json

$identityId = if ($Mode -eq 'AddOn') { $devIdentity.id } else { $out.identityId.value }
$identityClientId = if ($Mode -eq 'AddOn') { $devIdentity.clientId } else { $out.identityClientId.value }

$state = [ordered]@{
    mode                    = $Mode
    subscriptionId          = $SubscriptionId
    resourceGroup           = $ResourceGroupName
    location                = $Location
    primaryServerFqdn       = $out.primaryServerFqdn.value
    secondaryServerFqdn     = $out.secondaryServerFqdn.value
    hyperscaleDatabases     = @($out.hyperscaleDatabases.value)
    generalPurposeDatabases = @($out.generalPurposeDatabases.value)
    identityId              = $identityId
    identityClientId        = $identityClientId
    acrName                 = $out.acrName.value
    acrLoginServer          = $out.acrLoginServer.value
    imageTag                = $ImageTag
    vm                      = $vm
}
$state | ConvertTo-Json -Depth 5 | Set-Content -Path (Get-OutputsPath) -Encoding utf8
Write-Host "Outputs: $(Get-OutputsPath)"

if ($Mode -eq 'Standalone' -and -not $SkipImageBuild) {
    & (Join-Path $PSScriptRoot 'Build-SpikeImage.ps1') -AcrName $state.acrName -ImageTag $ImageTag
}

Write-Host 'Done. Next: ./Invoke-Spike.ps1' -ForegroundColor Green
