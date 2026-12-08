$ErrorActionPreference = 'Stop'
$scripts = Join-Path $PSScriptRoot '..'

function Reset-Fixture {
    $global:groups = @()
    $global:builds = @{}
    $global:pulls = @{}
    $global:deployments = @{}
    $global:servers = @{}
    $global:perimeters = @{}
    $global:associations = @{}
    $global:deletedGroups = @()
    $global:deletedServers = @()
    $global:operations = @()
    $global:failedServer = $null
    $global:failedBuild = $null
    $global:missingBuild = $null
    $global:reactivatedBuild = $null
    $global:updatedFinishBuild = $null
    $global:failedPull = $null
    $global:failedAssociation = $null
    $global:buildCalls = @{}
    $global:endpointId = '00000000-0000-0000-0000-000000000001'
    $env:SYSTEM_COLLECTIONURI = 'https://dev.azure.com/test/'
    $env:SYSTEM_TEAMPROJECTID = 'project'
    $env:SYSTEM_ACCESSTOKEN = 'test-token'
    $env:SYSTEM_DEFINITIONID = '100'
    $env:BUILD_SOURCEBRANCH = 'refs/pull/10/merge'
    $env:BUILD_BUILDID = '204'
    $env:DeleteRecent = '$false'
    $env:Exclude = ''
}

function Add-Run {
    param(
        [string] $Pr,
        [string] $Id,
        [string] $Status = 'completed',
        [string] $PullState = 'closed',
        [double] $AgeDays = 2,
        [double[]] $DeploymentAges = @(2)
    )

    $name = "msh-fhir-pr-$Pr-$Id"
    $number = "123pr${Pr}1"
    $global:groups += [pscustomobject]@{
        ResourceGroupName = $name
        ResourceId = "/subscriptions/test/resourceGroups/$name"
    }
    $global:builds[$Id] = [pscustomobject]@{
        id = $Id
        status = $Status
        buildNumber = $number
        finishTime = [DateTime]::UtcNow.AddDays(-$AgeDays)
        sourceBranch = "refs/pull/$Pr/merge"
        definition = [pscustomobject]@{ id = 9; name = 'PR Build & Deploy' }
        repository = [pscustomobject]@{ id = 'Microsoft/fhir-server' }
    }
    $global:pulls[$Pr] = [pscustomobject]@{ id = $Pr; currentState = $PullState }
    $global:deployments[$name] = @($DeploymentAges | ForEach-Object {
        [pscustomobject]@{ Timestamp = [DateTimeOffset]::UtcNow.AddDays(-$_) }
    })
    $serverName = "f$number-$Id"
    $global:servers[$name] = @(
        [pscustomobject]@{ Name = $serverName; ResourceId = "$name/$serverName" }
        [pscustomobject]@{ Name = "${serverName}inttest"; ResourceId = "$name/${serverName}inttest" }
        [pscustomobject]@{ Name = 'unrelated'; ResourceId = "$name/unrelated" }
    )
}

function Get-AzResourceGroup {
    [CmdletBinding()]
    param([string] $Name, [string] $Location)
    return $global:groups
}

function Get-AzResourceGroupDeployment {
    [CmdletBinding()]
    param([string] $ResourceGroupName)
    return $global:deployments[$ResourceGroupName]
}

function Get-AzResource {
    [CmdletBinding()]
    param([string] $ResourceGroupName, [string] $ResourceType)
    if ($ResourceType -ne 'Microsoft.Sql/servers') {
        throw "Unexpected resource type: $ResourceType"
    }
    return $global:servers[$ResourceGroupName]
}

function Remove-AzResource {
    [CmdletBinding()]
    param([string] $ResourceId, [switch] $Force)
    if ($ResourceId -eq $global:failedServer) {
        throw 'Simulated SQL server deletion failure'
    }
    $global:deletedServers += $ResourceId
}

function Remove-AzResourceGroup {
    [CmdletBinding()]
    param([string] $Name, [switch] $Force)
    $global:deletedGroups += $Name
    $global:operations += "group:$Name"
}

function Get-AzNetworkSecurityPerimeter {
    [CmdletBinding()]
    param([string] $ResourceGroupName)
    if ($global:perimeters.ContainsKey($ResourceGroupName)) {
        return $global:perimeters[$ResourceGroupName]
    }
}

function Get-AzNetworkSecurityPerimeterAssociation {
    [CmdletBinding()]
    param([string] $ResourceGroupName, [string] $SecurityPerimeterName)
    $key = "$ResourceGroupName/$SecurityPerimeterName"
    if ($global:associations.ContainsKey($key)) {
        return $global:associations[$key]
    }
}

function Remove-AzNetworkSecurityPerimeterAssociation {
    [CmdletBinding(SupportsShouldProcess)]
    param([string] $ResourceGroupName, [string] $SecurityPerimeterName, [string] $Name)
    if ($Name -eq $global:failedAssociation) {
        throw 'Simulated association deletion failure'
    }
    $global:operations += "association:$ResourceGroupName/$SecurityPerimeterName/$Name"
}

function Remove-AzNetworkSecurityPerimeter {
    [CmdletBinding(SupportsShouldProcess)]
    param([string] $ResourceGroupName, [string] $Name)
    $global:operations += "perimeter:$ResourceGroupName/$Name"
}

function Start-Sleep {
    param([int] $Seconds)
}

function Invoke-RestMethod {
    [CmdletBinding()]
    param([string] $Uri, [hashtable] $Headers)

    if ($Headers.Authorization -ne 'Bearer test-token') {
        throw 'Azure DevOps token was not supplied.'
    }

    if ($Uri -match '/_apis/build/definitions/100\?') {
        return [pscustomobject]@{
            repository = [pscustomobject]@{
                id = 'microsoft/fhir-server'
                properties = [pscustomobject]@{ connectedServiceId = $global:endpointId }
            }
        }
    }

    if ($Uri -match '/_apis/build/builds/(\d+)\?') {
        $id = $Matches[1]
        if ($id -eq $global:failedBuild) {
            throw 'Simulated build API failure'
        }
        if ($id -eq $global:missingBuild) {
            $response = [System.Net.Http.HttpResponseMessage]::new([System.Net.HttpStatusCode]::NotFound)
            throw [Microsoft.PowerShell.Commands.HttpResponseException]::new('Build not found', $response)
        }
        if (-not $global:buildCalls.ContainsKey($id)) {
            $global:buildCalls[$id] = 0
        }
        $global:buildCalls[$id]++
        if ($id -eq $global:reactivatedBuild -and $global:buildCalls[$id] -eq 2) {
            return [pscustomobject]@{ id = $id; status = 'inProgress' }
        }
        if ($id -eq $global:updatedFinishBuild -and $global:buildCalls[$id] -eq 2) {
            return [pscustomobject]@{ id = $id; status = 'completed'; finishTime = $global:builds[$id].finishTime.AddTicks(1) }
        }
        return $global:builds[$id]
    }

    if ($Uri -match '/_apis/sourceProviders/github/pullrequests/(\d+)\?repositoryId=microsoft%2Ffhir-server&serviceEndpointId=00000000-0000-0000-0000-000000000001&') {
        if ($Matches[1] -eq $global:failedPull) {
            throw 'Simulated pull request API failure'
        }
        return $global:pulls[$Matches[1]]
    }

    throw "Unexpected URI: $Uri"
}

function Assert-Items {
    param([object[]] $Actual, [object[]] $Expected, [string] $Message)

    $actualText = (@($Actual | Sort-Object) -join ',')
    $expectedText = (@($Expected | Sort-Object) -join ',')
    if ($actualText -cne $expectedText) {
        throw "$Message. Expected: [$expectedText]. Actual: [$actualText]."
    }
}

Reset-Fixture
Add-Run -Pr 10 -Id 101
Add-Run -Pr 11 -Id 102 -AgeDays 9 -DeploymentAges @(9, 0.1)
Add-Run -Pr 12 -Id 103 -AgeDays 9 -DeploymentAges @(9)
Add-Run -Pr 13 -Id 104 -Status 'inProgress' -AgeDays 9 -DeploymentAges @(9)
Add-Run -Pr 14 -Id 105 -PullState 'open' -AgeDays 9 -DeploymentAges @(9)
Add-Run -Pr 15 -Id 106 -AgeDays 9 -DeploymentAges @(9)
$global:builds['106'].sourceBranch = 'refs/pull/999/merge'
Add-Run -Pr 16 -Id 107 -AgeDays 9 -DeploymentAges @(9)
$env:Exclude = 'msh-fhir-pr-16-107'
Add-Run -Pr 17 -Id 108 -DeploymentAges @()
Add-Run -Pr 18 -Id 109 -AgeDays 0.1 -DeploymentAges @(2)
Add-Run -Pr 21 -Id 113 -PullState 'merged'
Add-Run -Pr 22 -Id 114
Add-Run -Pr 23 -Id 115 -AgeDays 1.1 -DeploymentAges @(1.1)
$global:pulls['22'].id = '23'
$global:perimeters['msh-fhir-pr-12-103'] = @([pscustomobject]@{ Name = 'nsp' })
$global:associations['msh-fhir-pr-12-103/nsp'] = @([pscustomobject]@{
    Name = 'sql'
    PrivateLinkResourceId = '/subscriptions/test/resourceGroups/msh-fhir-pr-12-103/providers/Microsoft.Sql/servers/sql'
})
$global:groups += [pscustomobject]@{ ResourceGroupName = 'msh-fhir-pr-hotfix-110' }
$global:groups += [pscustomobject]@{ ResourceGroupName = 'msh-fhir-ci-19-111' }
$global:groups += [pscustomobject]@{ ResourceGroupName = 'msh-fhir-pr-20-112' }

& "$scripts/Cleanup-PrEnvironments.ps1" -ResourceGroupRoot 'msh-fhir-pr' -Location 'westus2'
Assert-Items $global:deletedGroups @('msh-fhir-pr-12-103') 'Only the old closed PR group should be removed'
Assert-Items $global:deletedServers @(
    'msh-fhir-pr-10-101/f123pr101-101'
    'msh-fhir-pr-10-101/f123pr101-101inttest'
    'msh-fhir-pr-17-108/f123pr171-108'
    'msh-fhir-pr-17-108/f123pr171-108inttest'
    'msh-fhir-pr-21-113/f123pr211-113'
    'msh-fhir-pr-21-113/f123pr211-113inttest'
    'msh-fhir-pr-23-115/f123pr231-115'
    'msh-fhir-pr-23-115/f123pr231-115inttest'
) 'Only the abandoned build-owned SQL servers should be removed'
if (($global:operations -join ',') -cne 'association:msh-fhir-pr-12-103/nsp/sql,perimeter:msh-fhir-pr-12-103/nsp,group:msh-fhir-pr-12-103') {
    throw 'Scheduled cleanup must remove associations and perimeters before deleting the group.'
}

Reset-Fixture
$env:DeleteRecent = '$true'
Add-Run -Pr 10 -Id 201 -AgeDays 0.1 -DeploymentAges @(0.1)
Add-Run -Pr 11 -Id 202 -Status 'inProgress' -AgeDays 9 -DeploymentAges @(9)
Add-Run -Pr 12 -Id 203 -PullState 'open' -AgeDays 9 -DeploymentAges @(9)
& "$scripts/Cleanup-PrEnvironments.ps1" -ResourceGroupRoot 'msh-fhir-pr' -Location 'westus2'
Assert-Items $global:deletedGroups @('msh-fhir-pr-10-201') 'DeleteRecent must not bypass PR or build checks'
Assert-Items $global:deletedServers @() 'DeleteRecent should remove the eligible group instead of individual servers'
Assert-Items $global:operations @('group:msh-fhir-pr-10-201') 'Groups without perimeters should be removed directly'

Reset-Fixture
$env:SYSTEM_DEFINITIONID = '9'
Add-Run -Pr 10 -Id 201
Add-Run -Pr 10 -Id 202 -Status 'inProgress'
Add-Run -Pr 10 -Id 203
$global:builds['203'].sourceBranch = 'refs/pull/999/merge'
Add-Run -Pr 10 -Id 204
Add-Run -Pr 100 -Id 205
$global:perimeters['msh-fhir-pr-10-201'] = @([pscustomobject]@{ Name = 'nsp' })
$global:associations['msh-fhir-pr-10-201/nsp'] = @([pscustomobject]@{
    Name = 'sql'
    PrivateLinkResourceId = '/subscriptions/test/resourceGroups/msh-fhir-pr-10-201/providers/Microsoft.Sql/servers/sql'
})
& "$scripts/Cleanup-OldPrResourceGroups.ps1" -ResourceGroupRoot 'msh-fhir-pr' -PrName '10' -CurrentResourceGroupName 'msh-fhir-pr-10-204'
Assert-Items $global:deletedGroups @('msh-fhir-pr-10-201') 'Same-PR cleanup must protect active and other PR builds'
if (($global:operations -join ',') -cne 'association:msh-fhir-pr-10-201/nsp/sql,perimeter:msh-fhir-pr-10-201/nsp,group:msh-fhir-pr-10-201') {
    throw 'Same-PR cleanup must remove associations and perimeters before deleting the group.'
}

Reset-Fixture
Add-Run -Pr 10 -Id 101
Add-Run -Pr 11 -Id 102
$global:failedServer = 'msh-fhir-pr-10-101/f123pr101-101'
$failed = $false
try {
    & "$scripts/Cleanup-PrEnvironments.ps1" -ResourceGroupRoot 'msh-fhir-pr' -Location 'westus2'
}
catch {
    $failed = $true
}
if (-not $failed) {
    throw 'SQL server deletion failure must fail the cleanup job.'
}
Assert-Items $global:deletedServers @(
    'msh-fhir-pr-11-102/f123pr111-102'
    'msh-fhir-pr-11-102/f123pr111-102inttest'
) 'A failed deletion must not prevent cleanup of another eligible group'

Reset-Fixture
$env:SYSTEM_DEFINITIONID = '9'
Add-Run -Pr 10 -Id 201
$global:failedBuild = '201'
$failed = $false
try {
    & "$scripts/Cleanup-OldPrResourceGroups.ps1" -ResourceGroupRoot 'msh-fhir-pr' -PrName '10' -CurrentResourceGroupName 'msh-fhir-pr-10-204'
}
catch {
    $failed = $true
}
if (-not $failed) {
    throw 'Build API failure must fail the cleanup job.'
}
Assert-Items $global:deletedGroups @() 'Build API failure must not delete a group'

Reset-Fixture
Add-Run -Pr 10 -Id 101
$global:missingBuild = '101'
& "$scripts/Cleanup-PrEnvironments.ps1" -ResourceGroupRoot 'msh-fhir-pr' -Location 'westus2'
Assert-Items $global:deletedGroups @() 'A retained-out build must not result in group deletion'
Assert-Items $global:deletedServers @() 'A retained-out build must not result in SQL server deletion'

Reset-Fixture
Add-Run -Pr 10 -Id 101
$global:reactivatedBuild = '101'
& "$scripts/Cleanup-PrEnvironments.ps1" -ResourceGroupRoot 'msh-fhir-pr' -Location 'westus2'
Assert-Items $global:deletedServers @() 'Scheduled cleanup must not delete servers from a restarted build'

Reset-Fixture
$env:SYSTEM_DEFINITIONID = '9'
Add-Run -Pr 10 -Id 201
$global:reactivatedBuild = '201'
& "$scripts/Cleanup-OldPrResourceGroups.ps1" -ResourceGroupRoot 'msh-fhir-pr' -PrName '10' -CurrentResourceGroupName 'msh-fhir-pr-10-204'
Assert-Items $global:deletedGroups @() 'Same-PR cleanup must not delete a restarted build'

Reset-Fixture
$env:SYSTEM_DEFINITIONID = '9'
Add-Run -Pr 10 -Id 201
$global:updatedFinishBuild = '201'
& "$scripts/Cleanup-OldPrResourceGroups.ps1" -ResourceGroupRoot 'msh-fhir-pr' -PrName '10' -CurrentResourceGroupName 'msh-fhir-pr-10-204'
Assert-Items $global:deletedGroups @() 'A changed build completion timestamp must prevent deletion'

Reset-Fixture
Add-Run -Pr 10 -Id 101
$global:failedPull = '10'
$failed = $false
try {
    & "$scripts/Cleanup-PrEnvironments.ps1" -ResourceGroupRoot 'msh-fhir-pr' -Location 'westus2'
}
catch {
    $failed = $true
}
if (-not $failed) {
    throw 'Pull request API failure must fail the cleanup job.'
}
Assert-Items $global:deletedServers @() 'Pull request API failure must not delete SQL servers'
Assert-Items $global:deletedGroups @() 'Pull request API failure must not delete resource groups'

Reset-Fixture
$global:endpointId = '00000000-0000-0000-0000-000000000000'
$failed = $false
try {
    & "$scripts/Cleanup-PrEnvironments.ps1" -ResourceGroupRoot 'msh-fhir-pr' -Location 'westus2'
}
catch {
    $failed = $true
}
if (-not $failed) {
    throw 'A missing GitHub service connection must fail the cleanup job.'
}

Reset-Fixture
$env:SYSTEM_DEFINITIONID = '9'
Add-Run -Pr 10 -Id 201
$global:perimeters['msh-fhir-pr-10-201'] = @([pscustomobject]@{ Name = 'nsp' })
$global:associations['msh-fhir-pr-10-201/nsp'] = @([pscustomobject]@{
    Name = 'sql'
    PrivateLinkResourceId = '/subscriptions/test/resourceGroups/msh-fhir-pr-10-201/providers/Microsoft.Sql/servers/sql'
})
$global:failedAssociation = 'sql'
$failed = $false
try {
    & "$scripts/Cleanup-OldPrResourceGroups.ps1" -ResourceGroupRoot 'msh-fhir-pr' -PrName '10' -CurrentResourceGroupName 'msh-fhir-pr-10-204'
}
catch {
    $failed = $true
}
if (-not $failed) {
    throw 'Association deletion failure must fail the cleanup job.'
}
Assert-Items $global:deletedGroups @() 'A group must not be deleted after association cleanup fails'
Assert-Items $global:operations @() 'A perimeter must not be deleted after association cleanup fails'

Reset-Fixture
$env:SYSTEM_DEFINITIONID = '9'
Add-Run -Pr 10 -Id 201
$global:perimeters['msh-fhir-pr-10-201'] = @([pscustomobject]@{ Name = 'nsp' })
$global:associations['msh-fhir-pr-10-201/nsp'] = @(
    [pscustomobject]@{
        Name = 'owned'
        PrivateLinkResourceId = '/subscriptions/test/resourceGroups/msh-fhir-pr-10-201/providers/Microsoft.Sql/servers/sql'
    }
    [pscustomobject]@{
        Name = 'external'
        PrivateLinkResourceId = '/subscriptions/test/resourceGroups/msh-fhir-ci/providers/Microsoft.Sql/servers/sql'
    }
)
$failed = $false
try {
    & "$scripts/Cleanup-OldPrResourceGroups.ps1" -ResourceGroupRoot 'msh-fhir-pr' -PrName '10' -CurrentResourceGroupName 'msh-fhir-pr-10-204'
}
catch {
    $failed = $true
}
if (-not $failed) {
    throw 'An association to a resource outside the PR group must fail the cleanup job.'
}
Assert-Items $global:operations @() 'Cleanup must not remove any association before verifying all targets'

Write-Host 'PR cleanup safety tests passed.'
