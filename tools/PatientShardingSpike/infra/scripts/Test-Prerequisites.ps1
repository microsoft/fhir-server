<#
.SYNOPSIS
    Read-only pre-flight checks for the patient-centric sharding spike environment.

.DESCRIPTION
    Checks sign-in, subscription, resource providers, SQL vCore / server quota, VM core quota and
    SKU restrictions, Hyperscale SKU availability, Container Apps environment quota, the caller's
    role assignments, the storage NSP-tag deny policy, and that the Bicep compiles. With -WhatIf it
    also runs `az deployment sub what-if`, which is read-only.

    Nothing is created, modified, or deleted.

.EXAMPLE
    ./Test-Prerequisites.ps1 -SubscriptionId 11a09cd2-9add-4367-9951-bbe32d977d66
.EXAMPLE
    ./Test-Prerequisites.ps1 -ParameterFile ../dev.bicepparam -WhatIf
#>
[CmdletBinding()]
param(
    [string] $SubscriptionId,
    [string] $ParameterFile = (Join-Path $PSScriptRoot '..\main.bicepparam'),
    [switch] $WhatIf
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$infraDir = Resolve-Path (Join-Path $PSScriptRoot '..')
$templateFile = Join-Path $infraDir 'main.bicep'
$results = [System.Collections.Generic.List[object]]::new()

function Add-Result([string] $Check, [ValidateSet('PASS', 'WARN', 'FAIL')] [string] $Status, [string] $Detail) {
    $results.Add([pscustomobject]@{ Check = $Check; Status = $Status; Detail = $Detail })
    $color = @{ PASS = 'Green'; WARN = 'Yellow'; FAIL = 'Red' }[$Status]
    Write-Host ("[{0}] {1}: {2}" -f $Status, $Check, $Detail) -ForegroundColor $color
}

function Invoke-AzJson([string[]] $Arguments) {
    $output = & az @Arguments -o json 2>$null
    if ($LASTEXITCODE -ne 0) { throw "az $($Arguments -join ' ') failed (exit $LASTEXITCODE)." }
    if ([string]::IsNullOrWhiteSpace(($output -join ''))) { return $null }
    return ($output -join "`n") | ConvertFrom-Json
}

# ── Sign-in and subscription ──────────────────────────────────────
if ($SubscriptionId) {
    az account set --subscription $SubscriptionId | Out-Null
}
$account = Invoke-AzJson @('account', 'show')
if (-not $account) { throw 'Not signed in. Run: az login' }
Add-Result 'Subscription' 'PASS' "$($account.name) ($($account.id)) as $($account.user.name)"

# ── Effective parameters ──────────────────────────────────────────
$paramsJson = Join-Path ([IO.Path]::GetTempPath()) "spike-preflight-$([guid]::NewGuid()).json"
try {
    az bicep build-params --file $ParameterFile --outfile $paramsJson 2>$null | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "az bicep build-params failed for $ParameterFile" }
    $p = (Get-Content $paramsJson -Raw | ConvertFrom-Json).parameters
}
finally {
    Remove-Item $paramsJson -ErrorAction SilentlyContinue
}
Add-Result 'Parameter file' 'PASS' (Resolve-Path $ParameterFile)

$location = $p.location.value
$shardCount = [int] $p.shardCount.value
$shardServerCount = [int] $p.shardServerCount.value
$shardVCores = [int] $p.shardVCores.value
$catalogVCores = [int] $p.catalogVCores.value
$deployBaseline = [bool] $p.deployBaseline.value
$baselineVCores = [int] $p.baselineVCores.value
$hardware = $p.hyperscaleHardware.value
$vmSize = $p.loadClientVmSize.value
$appReplicas = [int] $p.appReplicas.value
$appCpu = [double] $p.appCpu.value

$requiredSqlVCores = ($shardCount * $shardVCores) + $catalogVCores + ($(if ($deployBaseline) { $baselineVCores } else { 0 }))
$requiredSqlServers = $shardServerCount + ($(if ($deployBaseline) { 1 } else { 0 }))
Write-Host "Location $location; $shardCount shards x $shardVCores vCores on $shardServerCount server(s); catalog $catalogVCores; baseline $(if ($deployBaseline) { $baselineVCores } else { 'none' }); SQL vCores needed: $requiredSqlVCores"

# ── Resource providers ────────────────────────────────────────────
$providers = 'Microsoft.Sql', 'Microsoft.App', 'Microsoft.ContainerRegistry', 'Microsoft.Network', 'Microsoft.Compute',
    'Microsoft.Storage', 'Microsoft.OperationalInsights', 'Microsoft.Insights', 'Microsoft.ManagedIdentity'
$unregistered = foreach ($ns in $providers) {
    $state = az provider show --namespace $ns --query registrationState -o tsv 2>$null
    if ($state -ne 'Registered') { "$ns=$state" }
}
if ($unregistered) {
    Add-Result 'Resource providers' 'FAIL' "Not registered: $($unregistered -join ', '). Run: az provider register --namespace <ns>"
}
else {
    Add-Result 'Resource providers' 'PASS' 'All required providers registered'
}

# ── SQL quota ─────────────────────────────────────────────────────
$sqlUsages = Invoke-AzJson @('sql', 'list-usages', '-l', $location)
$vcoreUsage = $sqlUsages | Where-Object name -eq 'RegionalVCoreQuotaForSQLDBAndDW'
$serverUsage = $sqlUsages | Where-Object name -eq 'ServerQuota'
if ($vcoreUsage) {
    $free = [int]($vcoreUsage.limit - $vcoreUsage.currentValue)
    $status = if ($free -ge $requiredSqlVCores) { 'PASS' } else { 'FAIL' }
    Add-Result 'SQL regional vCore quota' $status "need $requiredSqlVCores, free $free ($($vcoreUsage.currentValue)/$($vcoreUsage.limit) used)"
}
else {
    Add-Result 'SQL regional vCore quota' 'WARN' 'RegionalVCoreQuotaForSQLDBAndDW not reported'
}
if ($serverUsage) {
    $free = [int]($serverUsage.limit - $serverUsage.currentValue)
    $status = if ($free -ge $requiredSqlServers) { 'PASS' } else { 'FAIL' }
    Add-Result 'SQL server quota' $status "need $requiredSqlServers, free $free"
}

# ── Hyperscale SKU availability ───────────────────────────────────
$neededObjectives = @("HS_${hardware}_$shardVCores", "HS_${hardware}_$catalogVCores")
if ($deployBaseline) { $neededObjectives += "HS_${hardware}_$baselineVCores" }
$editions = Invoke-AzJson @('sql', 'db', 'list-editions', '-l', $location, '--edition', 'Hyperscale', '--available')
$available = @($editions | ForEach-Object { $_.supportedServiceLevelObjectives } | ForEach-Object { $_.name })
$missing = $neededObjectives | Sort-Object -Unique | Where-Object { $_ -notin $available }
if ($missing) {
    Add-Result 'Hyperscale SKUs' 'FAIL' "Not available in ${location}: $($missing -join ', ')"
}
else {
    Add-Result 'Hyperscale SKUs' 'PASS' (($neededObjectives | Sort-Object -Unique) -join ', ')
}

# ── VM quota and SKU restrictions ─────────────────────────────────
if ($p.deployLoadClient.value) {
    $sku = Invoke-AzJson @('vm', 'list-skus', '-l', $location, '--size', $vmSize, '--resource-type', 'virtualMachines') |
        Where-Object name -eq $vmSize | Select-Object -First 1
    if (-not $sku) {
        Add-Result 'Load client VM SKU' 'FAIL' "$vmSize not offered in $location"
    }
    else {
        $vmCores = [int]($sku.capabilities | Where-Object name -eq 'vCPUs').value
        $locationRestricted = $sku.restrictions | Where-Object { $_.type -eq 'Location' }
        $zoneRestricted = $sku.restrictions | Where-Object { $_.type -eq 'Zone' }
        if ($locationRestricted) {
            Add-Result 'Load client VM SKU' 'FAIL' "$vmSize restricted for this subscription in $location ($($locationRestricted.reasonCode))"
        }
        elseif ($zoneRestricted) {
            Add-Result 'Load client VM SKU' 'PASS' "$vmSize available non-zonal (zonal restricted: $($zoneRestricted.restrictionInfo.zones -join ','); the template deploys non-zonal)"
        }
        else {
            Add-Result 'Load client VM SKU' 'PASS' "$vmSize available"
        }

        $family = $sku.family
        $vmUsage = Invoke-AzJson @('vm', 'list-usage', '-l', $location)
        foreach ($quotaName in @('cores', $family)) {
            $u = $vmUsage | Where-Object { $_.name.value -eq $quotaName }
            if (-not $u) { continue }
            $free = [int]$u.limit - [int]$u.currentValue
            $status = if ($free -ge $vmCores) { 'PASS' } else { 'FAIL' }
            Add-Result "VM quota ($($u.localName))" $status "need $vmCores, free $free"
        }
    }
}

# ── Container Apps ────────────────────────────────────────────────
try {
    $acaUsages = (Invoke-AzJson @('containerapp', 'list-usages', '-l', $location)).value
    $envCount = $acaUsages | Where-Object { $_.name.value -eq 'ManagedEnvironmentCount' }
    if ($envCount) {
        $status = if ($envCount.limit - $envCount.currentValue -ge 1) { 'PASS' } else { 'FAIL' }
        Add-Result 'Container Apps environments' $status "$($envCount.currentValue)/$($envCount.limit) used"
    }
}
catch {
    Add-Result 'Container Apps environments' 'WARN' "Could not query usage: $($_.Exception.Message)"
}
$appCount = if ($deployBaseline) { 2 } else { 1 }
$coresNeeded = $appReplicas * $appCpu * $appCount
$status = if ($coresNeeded * 2 -le 100) { 'PASS' } else { 'WARN' }
Add-Result 'Container Apps environment cores' $status ("{0} vCPU steady state ({1} app(s) x {2} replicas x {3}); a revision rollout briefly needs up to 2x. Per-environment consumption core limit is usually 100; request more if needed." -f $coresNeeded, $appCount, $appReplicas, $appCpu)

# ── Caller roles ──────────────────────────────────────────────────
try {
    $me = az ad signed-in-user show --query id -o tsv 2>$null
    $scope = "/subscriptions/$($account.id)"
    $assignments = Invoke-AzJson @('role', 'assignment', 'list', '--assignee', $me, '--all', '--include-inherited', '--include-groups')
    $roles = @($assignments | Where-Object { $scope.StartsWith($_.scope, [StringComparison]::OrdinalIgnoreCase) -or $_.scope -eq '/' } |
        ForEach-Object roleDefinitionName | Sort-Object -Unique)
    $canWrite = $roles -contains 'Owner' -or $roles -contains 'Contributor'
    $canAssign = $roles -contains 'Owner' -or $roles -contains 'User Access Administrator' -or $roles -contains 'Role Based Access Control Administrator'
    $status = if ($canWrite -and $canAssign) { 'PASS' } else { 'FAIL' }
    Add-Result 'Caller roles (subscription scope)' $status ("active: {0}. Need Owner, or Contributor + Role Based Access Control Administrator (activate via PIM)." -f ($(if ($roles) { $roles -join ', ' } else { 'none' })))
}
catch {
    Add-Result 'Caller roles (subscription scope)' 'WARN' "Could not list role assignments: $($_.Exception.Message)"
}

# ── Policy: storage accounts must carry nsp-managed=true ──────────
try {
    $denyAssignments = Invoke-AzJson @('policy', 'assignment', 'list', '--disable-scope-strict-match', '--query', "[?contains(displayName, 'NSP') || contains(displayName, 'nsp')].displayName")
    if ($denyAssignments) {
        Add-Result 'NSP storage policy' 'PASS' "Present ($($denyAssignments -join '; ')); the template tags the account nsp-managed=true and associates it with an NSP"
    }
    else {
        Add-Result 'NSP storage policy' 'PASS' 'No NSP policy assignment found; the template is compliant either way'
    }
}
catch {
    Add-Result 'NSP storage policy' 'WARN' "Could not list policy assignments: $($_.Exception.Message)"
}

# ── Bicep compile ─────────────────────────────────────────────────
$buildOutput = az bicep build --file $templateFile --stdout 2>&1 | Where-Object { $_ -is [System.Management.Automation.ErrorRecord] } |
    ForEach-Object { "$_" } | Where-Object { $_ -notmatch 'new Bicep release' }
if ($LASTEXITCODE -ne 0) {
    Add-Result 'Bicep build' 'FAIL' ($buildOutput -join ' ')
}
elseif ($buildOutput) {
    Add-Result 'Bicep build' 'WARN' ($buildOutput -join ' ')
}
else {
    Add-Result 'Bicep build' 'PASS' 'main.bicep compiles without warnings'
}

# ── Optional what-if (read-only) ──────────────────────────────────
if ($WhatIf) {
    Write-Host "`nRunning what-if (read-only)..." -ForegroundColor Cyan
    az deployment sub what-if --location $location --template-file $templateFile --parameters $ParameterFile
    if ($LASTEXITCODE -ne 0) { Add-Result 'What-if' 'FAIL' 'az deployment sub what-if failed' }
    else { Add-Result 'What-if' 'PASS' 'Completed' }
}

Write-Host ''
$results | Format-Table -AutoSize -Wrap
if ($results.Status -contains 'FAIL') {
    Write-Host 'Pre-flight FAILED.' -ForegroundColor Red
    exit 1
}
Write-Host 'Pre-flight passed.' -ForegroundColor Green
exit 0
