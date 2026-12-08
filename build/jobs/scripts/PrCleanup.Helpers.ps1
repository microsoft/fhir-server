function Get-PrCleanupBuild {
    param([Parameter(Mandatory = $true)][string] $BuildId)

    $uri = "$($env:SYSTEM_COLLECTIONURI)$($env:SYSTEM_TEAMPROJECTID)/_apis/build/builds/$($BuildId)?api-version=7.1"
    try {
        return Invoke-RestMethod -Uri $uri -Headers @{ Authorization = "Bearer $env:SYSTEM_ACCESSTOKEN" } -ErrorAction Stop
    }
    catch {
        if ($_.Exception.Response.StatusCode -and [int]$_.Exception.Response.StatusCode -eq 404) {
            Write-Warning "Build $BuildId is no longer available; its resources will not be deleted."
            return $null
        }

        throw
    }
}

function Remove-PrCleanupResourceGroup {
    param(
        [Parameter(Mandatory = $true)][string] $ResourceGroupName,
        [Parameter(Mandatory = $true)][string] $ResourceGroupId
    )

    $resourcePrefix = "$($ResourceGroupId.TrimEnd('/'))/providers/"
    $nsps = @(Get-AzNetworkSecurityPerimeter -ResourceGroupName $ResourceGroupName -ErrorAction Stop)
    $associationsByNsp = @{}
    foreach ($nsp in $nsps) {
        $associations = @(Get-AzNetworkSecurityPerimeterAssociation -ResourceGroupName $ResourceGroupName -SecurityPerimeterName $nsp.Name -ErrorAction Stop)
        foreach ($association in $associations) {
            if (-not ([string]$association.PrivateLinkResourceId).StartsWith($resourcePrefix, [StringComparison]::OrdinalIgnoreCase)) {
                throw "Association $($association.Name) points outside $ResourceGroupName."
            }
        }
        $associationsByNsp[$nsp.Name] = $associations
    }

    foreach ($nsp in $nsps) {
        foreach ($association in $associationsByNsp[$nsp.Name]) {
            Invoke-WithRetry -OperationName "Delete association $($association.Name)" -MaxRetries 3 -InitialDelaySeconds 30 -ScriptBlock {
                Remove-AzNetworkSecurityPerimeterAssociation -ResourceGroupName $ResourceGroupName -SecurityPerimeterName $nsp.Name -Name $association.Name -Confirm:$false -ErrorAction Stop
            }
        }

        Invoke-WithRetry -OperationName "Delete perimeter $($nsp.Name)" -MaxRetries 3 -InitialDelaySeconds 30 -ScriptBlock {
            Remove-AzNetworkSecurityPerimeter -ResourceGroupName $ResourceGroupName -Name $nsp.Name -Confirm:$false -ErrorAction Stop
        }
    }

    Invoke-WithRetry -OperationName "Delete $ResourceGroupName" -MaxRetries 3 -InitialDelaySeconds 30 -ScriptBlock {
        Remove-AzResourceGroup -Name $ResourceGroupName -Force -ErrorAction Stop
    }
}
