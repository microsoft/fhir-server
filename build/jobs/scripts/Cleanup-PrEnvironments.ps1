param(
    [Parameter(Mandatory = $true)][string] $ResourceGroupRoot,
    [Parameter(Mandatory = $true)][string] $Location
)

$ErrorActionPreference = 'Stop'

if ($ResourceGroupRoot -ne 'msh-fhir-pr' -or $env:SYSTEM_DEFINITIONID -notmatch '^\d+$' -or
    [string]::IsNullOrWhiteSpace($env:SYSTEM_ACCESSTOKEN)) {
    throw 'Cleanup requires the PR resource group prefix and an Azure DevOps pipeline identity.'
}

$deleteRecent = "$env:DeleteRecent".Trim().TrimStart('$')
if ($deleteRecent -and $deleteRecent -notin @('true', 'false')) {
    throw "DeleteRecent must be true or false."
}

$excludeList = @("$env:Exclude" -split ',' | ForEach-Object { $_.Trim().Trim('"') } | Where-Object { $_ })
$now = [DateTimeOffset]::UtcNow
$sqlCutoff = if ($deleteRecent -eq 'true') { $now } else { $now.AddDays(-1) }
$groupCutoff = if ($deleteRecent -eq 'true') { $now } else { $now.AddDays(-7) }

. "$PSScriptRoot/PrCleanup.Helpers.ps1"
. "$PSScriptRoot/../../../release/scripts/PowerShell/Invoke-WithRetry.ps1"

$headers = @{ Authorization = "Bearer $env:SYSTEM_ACCESSTOKEN" }
$definitionUri = "$($env:SYSTEM_COLLECTIONURI)$($env:SYSTEM_TEAMPROJECTID)/_apis/build/definitions/$($env:SYSTEM_DEFINITIONID)?api-version=7.1"
$definition = Invoke-RestMethod -Uri $definitionUri -Headers $headers -ErrorAction Stop
$endpointId = [guid]::Empty
if ($definition.repository.id -ne 'microsoft/fhir-server' -or
    -not [guid]::TryParse([string]$definition.repository.properties.connectedServiceId, [ref]$endpointId) -or
    $endpointId -eq [guid]::Empty) {
    throw 'Cleanup cannot identify the GitHub service connection for microsoft/fhir-server.'
}

$pattern = '^{0}-(\d+)-(\d+)$' -f [regex]::Escape($ResourceGroupRoot)
$groups = @(Get-AzResourceGroup -Name "$ResourceGroupRoot-*" -Location $Location -ErrorAction Stop)
$failedGroups = @()

foreach ($group in $groups) {
    $name = $group.ResourceGroupName
    if ($name -in $excludeList -or $name -notmatch $pattern) {
        Write-Host "Skipping excluded or non-PR group: $name"
        continue
    }

    $prNumber = $Matches[1]
    $buildId = $Matches[2]
    try {
        $build = Get-PrCleanupBuild -BuildId $buildId
        if ($null -eq $build -or "$($build.id)" -ne $buildId -or $build.status -ne 'completed' -or
            $build.definition.name -ne 'PR Build & Deploy' -or $build.repository.id -ne 'microsoft/fhir-server' -or
            $build.sourceBranch -cne "refs/pull/$prNumber/merge") {
            Write-Host "Skipping ${name}: its build is unavailable, still running, or does not match the PR."
            continue
        }

        $buildFinishTime = $build.finishTime
        if ($null -eq $buildFinishTime) {
            throw "Build $buildId has no valid completion time."
        }
        $finishTime = [DateTimeOffset]$buildFinishTime
        if ($finishTime -ge $sqlCutoff) {
            Write-Host "Skipping ${name}: its build finished recently."
            continue
        }

        $deployments = @(Get-AzResourceGroupDeployment -ResourceGroupName $name -ErrorAction Stop)
        $latestDeployment = $null
        foreach ($deployment in $deployments) {
            if ($null -eq $deployment.Timestamp) {
                throw "A deployment in $name has no timestamp."
            }

            $timestamp = [DateTimeOffset]$deployment.Timestamp
            if ($null -eq $latestDeployment -or $timestamp -gt $latestDeployment) {
                $latestDeployment = $timestamp
            }
        }
        if ($null -ne $latestDeployment -and $latestDeployment -ge $sqlCutoff) {
            Write-Host "Skipping ${name}: it has a recent deployment."
            continue
        }

        $pullUri = "$($env:SYSTEM_COLLECTIONURI)$($env:SYSTEM_TEAMPROJECTID)/_apis/sourceProviders/github/pullrequests/$($prNumber)?repositoryId=microsoft%2Ffhir-server&serviceEndpointId=$endpointId&api-version=7.1"
        $pull = Invoke-RestMethod -Uri $pullUri -Headers $headers -ErrorAction Stop
        if ("$($pull.id)" -ne $prNumber -or $pull.currentState -notin @('closed', 'merged')) {
            Write-Host "Skipping ${name}: PR $prNumber is not closed."
            continue
        }

        $confirmedBuild = Get-PrCleanupBuild -BuildId $buildId
        if ($null -eq $confirmedBuild -or "$($confirmedBuild.id)" -ne $buildId -or
            $confirmedBuild.status -ne 'completed' -or $confirmedBuild.finishTime -ne $buildFinishTime) {
            Write-Host "Skipping ${name}: its build changed while cleanup was checking it."
            continue
        }

        if ($finishTime -lt $groupCutoff -and $null -ne $latestDeployment -and $latestDeployment -lt $groupCutoff) {
            Write-Host "Deleting old PR resource group: $name"
            Remove-PrCleanupResourceGroup -ResourceGroupName $name -ResourceGroupId $group.ResourceId
            continue
        }

        if ($build.buildNumber -notmatch '^[a-z0-9]+$') {
            throw "Build $buildId has an invalid SQL server name prefix."
        }

        $serverName = "f$($build.buildNumber)-$buildId".ToLowerInvariant()
        $serverNames = @($serverName, "${serverName}inttest")
        $servers = @(Get-AzResource -ResourceGroupName $name -ResourceType 'Microsoft.Sql/servers' -ErrorAction Stop)
        foreach ($server in $servers) {
            if ($server.Name -notin $serverNames) {
                continue
            }

            Write-Host "Deleting abandoned PR SQL server: $($server.Name) in $name"
            Invoke-WithRetry -OperationName "Delete $($server.Name)" -MaxRetries 3 -InitialDelaySeconds 30 -ScriptBlock {
                Remove-AzResource -ResourceId $server.ResourceId -Force -ErrorAction Stop
            }
        }
    }
    catch {
        $failedGroups += $name
        Write-Warning "Failed to clean up $name : $($_.Exception.Message)"
    }
}

if ($failedGroups.Count -gt 0) {
    throw "Failed to clean up resource groups: $($failedGroups -join ', ')"
}
