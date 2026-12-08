param(
    [Parameter(Mandatory = $true)][string] $ResourceGroupRoot,
    [Parameter(Mandatory = $true)][string] $PrName,
    [Parameter(Mandatory = $true)][string] $CurrentResourceGroupName
)

$ErrorActionPreference = 'Stop'

if ($ResourceGroupRoot -ne 'msh-fhir-pr' -or $PrName -notmatch '\A[a-z0-9]+(?:-[a-z0-9]+)*\z' -or
    $env:BUILD_BUILDID -notmatch '^\d+$' -or $env:SYSTEM_DEFINITIONID -notmatch '^\d+$' -or
    [string]::IsNullOrWhiteSpace($env:BUILD_SOURCEBRANCH) -or [string]::IsNullOrWhiteSpace($env:SYSTEM_ACCESSTOKEN) -or
    $CurrentResourceGroupName -ne "$ResourceGroupRoot-$PrName-$env:BUILD_BUILDID") {
    throw 'Cleanup requires the current PR build and its exact resource group.'
}

. "$PSScriptRoot/PrCleanup.Helpers.ps1"
. "$PSScriptRoot/../../../release/scripts/PowerShell/Invoke-WithRetry.ps1"

$pattern = '^{0}-{1}-(\d+)$' -f [regex]::Escape($ResourceGroupRoot), [regex]::Escape($PrName)
$groups = @(Get-AzResourceGroup -Name "$ResourceGroupRoot-$PrName-*" -ErrorAction Stop)
$failedGroups = @()

foreach ($group in $groups) {
    $name = $group.ResourceGroupName
    if ($name -eq $CurrentResourceGroupName -or $name -notmatch $pattern) {
        continue
    }

    $buildId = $Matches[1]
    try {
        $build = Get-PrCleanupBuild -BuildId $buildId
        if ($null -eq $build -or "$($build.id)" -ne $buildId -or $build.status -ne 'completed' -or
            "$($build.definition.id)" -ne $env:SYSTEM_DEFINITIONID -or $build.sourceBranch -cne $env:BUILD_SOURCEBRANCH) {
            Write-Host "Skipping ${name}: its build is not a completed run of this PR or branch."
            continue
        }

        $buildFinishTime = $build.finishTime
        $confirmedBuild = Get-PrCleanupBuild -BuildId $buildId
        if ($null -eq $confirmedBuild -or "$($confirmedBuild.id)" -ne $buildId -or
            $confirmedBuild.status -ne 'completed' -or $confirmedBuild.finishTime -ne $buildFinishTime) {
            Write-Host "Skipping ${name}: its build changed while cleanup was checking it."
            continue
        }

        Remove-PrCleanupResourceGroup -ResourceGroupName $name -ResourceGroupId $group.ResourceId
    }
    catch {
        $failedGroups += $name
        Write-Warning "Failed to clean up $name : $($_.Exception.Message)"
    }
}

if ($failedGroups.Count -gt 0) {
    throw "Failed to clean up resource groups: $($failedGroups -join ', ')"
}
