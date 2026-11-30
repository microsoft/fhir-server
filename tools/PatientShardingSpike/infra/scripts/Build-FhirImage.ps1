<#
.SYNOPSIS
    Builds the FHIR server image with build/docker/Dockerfile and pushes it to the spike registry.

.DESCRIPTION
    Uses ACR Tasks (az acr build), so Docker is not needed locally.

    -Source Remote (default) builds the given branch of the GitHub repository, exactly as pushed.
    -Source Local uploads the local working tree. Use this for unpushed changes. It needs a normal
    clone: in a git worktree, .git is a file, and SourceLink cannot read repository metadata.

    The image is tagged <tag> and latest in repository <fhirversion>_fhir-server.

.EXAMPLE
    ./Build-FhirImage.ps1 -RegistryName acrshardspikeabc123
.EXAMPLE
    ./Build-FhirImage.ps1 -RegistryName acrshardspikeabc123 -Source Local -Tag dev1
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $RegistryName,

    [ValidateSet('R4', 'R4B', 'R5', 'Stu3')]
    [string] $FhirVersion = 'R4',

    [ValidateSet('Remote', 'Local')]
    [string] $Source = 'Remote',

    [string] $RepoUrl = 'https://github.com/microsoft/fhir-server.git',
    [string] $Branch = 'feature/patient-centric-sharding',

    [string] $Tag,

    [string] $AssemblyVersion = '1.0.0'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..\..\..')).Path
$repository = "$($FhirVersion.ToLowerInvariant())_fhir-server"

if (-not $Tag) {
    if ($Source -eq 'Remote') {
        $sha = (git ls-remote $RepoUrl "refs/heads/$Branch" 2>$null) -split '\s+' | Select-Object -First 1
        if (-not $sha) { throw "Branch '$Branch' not found at $RepoUrl." }
    }
    else {
        $sha = git -C $repoRoot rev-parse HEAD
    }
    $Tag = $sha.Substring(0, 12)
}

$context = if ($Source -eq 'Remote') { "$RepoUrl#$Branch" } else { $repoRoot }
Write-Host "Building $RegistryName.azurecr.io/${repository}:$Tag from $context" -ForegroundColor Cyan

az acr build `
    --registry $RegistryName `
    --image "${repository}:$Tag" `
    --image "${repository}:latest" `
    --file build/docker/Dockerfile `
    --build-arg "FHIR_VERSION=$FhirVersion" `
    --build-arg "ASSEMBLY_VER=$AssemblyVersion" `
    --platform linux/amd64 `
    --timeout 7200 `
    $context | Out-Host

if ($LASTEXITCODE -ne 0) { throw "az acr build failed (exit $LASTEXITCODE)." }

Write-Host "Pushed $RegistryName.azurecr.io/${repository}:$Tag" -ForegroundColor Green
$Tag
