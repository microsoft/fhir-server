<#
.SYNOPSIS
    Deploys the patient-centric sharding spike environment (infrastructure, image, apps).

.DESCRIPTION
    1. Runs the read-only pre-flight checks (scripts/Test-Prerequisites.ps1).
    2. Deploys the infrastructure without the Container Apps (deployApps=false): resource group,
       identities, VNet, SQL servers and databases, communication links, ACR, storage, Container Apps
       environment, Log Analytics, and the load client VM.
    3. Builds the FHIR server image into the new ACR (scripts/Build-FhirImage.ps1).
    4. Redeploys with deployApps=true to create the sharded and baseline FHIR apps on that image.

    Steps 2 and 4 are idempotent subscription-scope deployments of main.bicep. Re-run with
    -SkipInfrastructure -SkipImageBuild -ImageTag <tag> to roll the apps to another image.

    This script creates billable resources (roughly USD 1,000 per day at the default 10-shard size).
    It prompts for confirmation unless -Force is given. -ParameterFile is required, a parameter file
    with more than 40 SQL vCores also requires -ConfirmFullSize, and -SkipInfrastructure refuses to
    run unless the target resource group already exists.

.EXAMPLE
    ./Deploy-ShardingSpike.ps1 -ParameterFile ../main.bicepparam -ConfirmFullSize -SubscriptionId 11a09cd2-9add-4367-9951-bbe32d977d66
.EXAMPLE
    ./Deploy-ShardingSpike.ps1 -ParameterFile ../dev.bicepparam -ShardServerCount 2
#>
[CmdletBinding()]
param(
    [string] $SubscriptionId,
    [Parameter(Mandatory)]
    [string] $ParameterFile,
    [string] $Location = 'westus2',

    [string] $ResourceGroupName,
    [ValidateRange(1, 8)]
    [int] $ShardServerCount,

    [string] $SshPublicKeyPath,
    [string] $AllowedSourceIp,
    # Extra SSH sources (IPs, CIDRs, or service tags) for when SSH egress differs from HTTPS egress.
    [string[]] $SshAllowedSources,

    [string] $ImageTag,
    [ValidateSet('Remote', 'Local')]
    [string] $ImageSource = 'Remote',
    [string] $RepoBranch = 'feature/patient-centric-sharding',

    [switch] $SkipPreflight,
    [switch] $SkipInfrastructure,
    [switch] $SkipImageBuild,
    [switch] $InfrastructureOnly,
    # Skip the server communication links (for redeploys once they exist).
    [switch] $SkipCommunicationLinks,
    # Required when the parameter file deploys more than 40 SQL vCores (the full-size environment).
    [switch] $ConfirmFullSize,
    [switch] $Force
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$infraDir = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$templateFile = Join-Path $infraDir 'main.bicep'
$ParameterFile = (Resolve-Path $ParameterFile).Path

if ($SubscriptionId) { az account set --subscription $SubscriptionId | Out-Null }
$account = az account show -o json | ConvertFrom-Json
Write-Host "Subscription: $($account.name) ($($account.id))" -ForegroundColor Cyan

# ── Operator-specific inputs (consumed by the .bicepparam files via readEnvironmentVariable) ──
if (-not $SshPublicKeyPath) {
    $SshPublicKeyPath = @('~/.ssh/id_ed25519.pub', '~/.ssh/id_rsa.pub') |
        ForEach-Object { [Environment]::ExpandEnvironmentVariables($_).Replace('~', $HOME) } |
        Where-Object { Test-Path $_ } | Select-Object -First 1
}
if (-not $SshPublicKeyPath -or -not (Test-Path $SshPublicKeyPath)) {
    throw 'No SSH public key found. Create one with ssh-keygen -t ed25519, or pass -SshPublicKeyPath.'
}
if (-not $AllowedSourceIp) {
    $AllowedSourceIp = (Invoke-RestMethod -Uri 'https://api.ipify.org' -TimeoutSec 15).Trim()
}
if ($AllowedSourceIp -notmatch '^\d{1,3}(\.\d{1,3}){3}(/(2[4-9]|3[0-2]))?$') {
    throw "AllowedSourceIp '$AllowedSourceIp' must be an IPv4 address or a CIDR range from /24 to /32."
}
# Storage network rules reject /31 and /32 prefixes; a single address must be given without one.
$AllowedSourceIp = $AllowedSourceIp -replace '/32$', ''
if ($AllowedSourceIp -match '/31$') { throw 'Use a /30 or wider range, or a single IP, for AllowedSourceIp.' }

$env:SPIKE_SSH_PUBLIC_KEY = (Get-Content $SshPublicKeyPath -Raw).Trim()
$env:SPIKE_ALLOWED_SOURCE_IP = $AllowedSourceIp
$env:SPIKE_SSH_EXTRA_SOURCES = (@($SshAllowedSources) | Where-Object { $_ }) -join ','
$env:SPIKE_OPERATOR_PRINCIPAL_ID = az ad signed-in-user show --query id -o tsv
$env:SPIKE_REPO_BRANCH = $RepoBranch
if ($ResourceGroupName) { $env:SPIKE_RESOURCE_GROUP = $ResourceGroupName } else { Remove-Item Env:SPIKE_RESOURCE_GROUP -ErrorAction SilentlyContinue }
if ($ShardServerCount) { $env:SPIKE_SHARD_SERVER_COUNT = "$ShardServerCount" } else { Remove-Item Env:SPIKE_SHARD_SERVER_COUNT -ErrorAction SilentlyContinue }
$env:SPIKE_DEPLOY_LINKS = $(if ($SkipCommunicationLinks) { 'false' } else { 'true' })

function Invoke-Deployment([string] $Name, [bool] $DeployApps, [string] $Tag) {
    $env:SPIKE_DEPLOY_APPS = $DeployApps.ToString().ToLowerInvariant()
    $env:SPIKE_IMAGE_TAG = $(if ($Tag) { $Tag } else { 'latest' })
    Write-Host "`nDeploying $Name (deployApps=$DeployApps, imageTag=$($env:SPIKE_IMAGE_TAG))..." -ForegroundColor Cyan
    $json = az deployment sub create `
        --name $Name `
        --location $Location `
        --template-file $templateFile `
        --parameters $ParameterFile `
        --query properties.outputs -o json
    if ($LASTEXITCODE -ne 0) { throw "Deployment $Name failed. See: az deployment sub show --name $Name" }
    $outputs = $json | ConvertFrom-Json
    $flat = [ordered]@{}
    foreach ($prop in $outputs.PSObject.Properties) { $flat[$prop.Name] = $prop.Value.value }
    return [pscustomobject]$flat
}

# ── Pre-flight ──────────────────────────────────────────────────────
if (-not $SkipPreflight) {
    & (Join-Path $PSScriptRoot 'Test-Prerequisites.ps1') -ParameterFile $ParameterFile
    if ($LASTEXITCODE -ne 0) { throw 'Pre-flight failed. Fix the FAIL items (or pass -SkipPreflight).' }
}

# ── Confirmation ────────────────────────────────────────────────────
$paramsJson = Join-Path ([IO.Path]::GetTempPath()) "spike-deploy-$([guid]::NewGuid()).json"
az bicep build-params --file $ParameterFile --outfile $paramsJson 2>$null | Out-Null
$p = (Get-Content $paramsJson -Raw | ConvertFrom-Json).parameters
Remove-Item $paramsJson -ErrorAction SilentlyContinue
$summary = "Resource group $($p.resourceGroupName.value) in ${Location}: $($p.shardCount.value) x HS $($p.shardVCores.value) vCore shards on $($p.shardServerCount.value) server(s), " +
    "catalog $($p.catalogVCores.value) vCores, baseline $(if ($p.deployBaseline.value) { "$($p.baselineVCores.value) vCores" } else { 'none' }), " +
    "$($p.appReplicas.value) replicas x $($p.appCpu.value) vCPU per app, load client $($p.loadClientVmSize.value). SSH allowed from $AllowedSourceIp."
Write-Host "`n$summary" -ForegroundColor Yellow

$sqlVCores = [int]$p.shardCount.value * [int]$p.shardVCores.value + [int]$p.catalogVCores.value +
    $(if ($p.deployBaseline.value) { [int]$p.baselineVCores.value } else { 0 })
if ($sqlVCores -gt 40 -and -not $ConfirmFullSize) {
    throw "$ParameterFile deploys $sqlVCores SQL vCores. Pass -ConfirmFullSize to deploy a full-size environment."
}
if ($SkipInfrastructure) {
    $rgState = az group show --name $p.resourceGroupName.value --query properties.provisioningState -o tsv 2>$null
    if ($rgState -ne 'Succeeded') {
        throw "-SkipInfrastructure was given but resource group $($p.resourceGroupName.value) is not provisioned (state: $(if ($rgState) { $rgState } else { 'not found' })). Check -ParameterFile and -ResourceGroupName."
    }
}

if (-not $Force) {
    $answer = Read-Host 'This creates billable Azure resources. Type DEPLOY to continue'
    if ($answer -cne 'DEPLOY') { Write-Host 'Cancelled.'; return }
}

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'

# ── Infrastructure ──────────────────────────────────────────────────
if (-not $SkipInfrastructure) {
    $outputs = Invoke-Deployment -Name "shardspike-infra-$stamp" -DeployApps $false -Tag $ImageTag
}
else {
    $outputs = $null
}

if ($InfrastructureOnly) {
    $outputs | Format-List
    return
}

# ── Image ───────────────────────────────────────────────────────────
if (-not $SkipImageBuild) {
    if (-not $outputs) { throw '-SkipInfrastructure requires -SkipImageBuild (the registry name comes from the infrastructure outputs).' }
    $buildArgs = @{
        RegistryName = $outputs.acrName
        Source       = $ImageSource
        Branch       = $RepoBranch
    }
    if ($ImageTag) { $buildArgs.Tag = $ImageTag }
    $ImageTag = & (Join-Path $PSScriptRoot 'Build-FhirImage.ps1') @buildArgs | Select-Object -Last 1
}
if (-not $ImageTag) { throw 'Pass -ImageTag when using -SkipImageBuild.' }

# ── Apps ────────────────────────────────────────────────────────────
$outputs = Invoke-Deployment -Name "shardspike-apps-$stamp" -DeployApps $true -Tag $ImageTag

Write-Host "`nDeployment complete." -ForegroundColor Green
$outputs | Format-List
$adminUser = if ($p.PSObject.Properties['loadClientAdminUsername']) { $p.loadClientAdminUsername.value } else { 'azureuser' }
if ($outputs.loadClientPublicIp) {
    Write-Host "SSH to the load client:  ssh $adminUser@$($outputs.loadClientPublicIp)" -ForegroundColor Cyan
}
