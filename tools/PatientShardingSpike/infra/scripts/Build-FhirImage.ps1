<#
.SYNOPSIS
    Builds the FHIR server image with build/docker/Dockerfile and pushes it to the spike registry.

.DESCRIPTION
    Uses ACR Tasks (az acr build), so Docker is not needed locally.

    -Source Remote (default) shallow-fetches the given branch or full commit SHA of the GitHub
    repository, exactly as pushed, and uploads it. -Source Local uploads the local working tree. Use
    this for unpushed changes. It needs a normal clone: in a git worktree, .git is a file, and
    SourceLink cannot read repository metadata.

    ACR Tasks cannot parse 'FROM --platform=$BUILDPLATFORM', so the build uses a generated copy of
    build/docker/Dockerfile without that flag (build/docker/Dockerfile.acr, removed afterwards).

    The image is tagged <tag> and latest (unless -NoLatestTag) in repository <fhirversion>_fhir-server.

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

    [string] $AssemblyVersion = '1.0.0',

    # Push only <tag> and leave latest unchanged, e.g. while running apps still use latest.
    [switch] $NoLatestTag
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

# ACR Tasks' dependency scanner cannot parse 'FROM --platform=$BUILDPLATFORM' (even with the arg
# supplied), so the build runs from a copy whose Dockerfile drops that flag. Build and target are
# both linux/amd64, so the flag is a no-op here; TARGETARCH is passed explicitly.
$pushed = $false
$workDir = Join-Path ([IO.Path]::GetTempPath()) "fhir-acr-build-$([guid]::NewGuid().ToString('N').Substring(0, 8))"
try {
    if ($Source -eq 'Remote') {
        # Shallow fetch works for both branch names and full commit SHAs.
        git init --quiet $workDir
        git -C $workDir fetch --quiet --depth 1 $RepoUrl $Branch
        if ($LASTEXITCODE -ne 0) { throw "git fetch of '$Branch' from $RepoUrl failed." }
        git -C $workDir checkout --quiet FETCH_HEAD
        $label = "$RepoUrl#$Branch ($(git -C $workDir rev-parse --short=12 HEAD))"
        $context = $workDir
    }
    else {
        $label = $repoRoot
        $context = $repoRoot
    }

    $dockerfile = Join-Path $context 'build/docker/Dockerfile'
    $patched = (Get-Content -Raw $dockerfile) -replace 'FROM --platform=\$BUILDPLATFORM ', 'FROM '
    $patchedPath = Join-Path $context 'build/docker/Dockerfile.acr'
    Set-Content -Path $patchedPath -Value $patched -NoNewline

    Write-Host "Building $RegistryName.azurecr.io/${repository}:$Tag from $label" -ForegroundColor Cyan

    # az resolves --file against the current directory, so build from inside the context.
    Push-Location $context; $pushed = $true

    $imageArgs = @('--image', "${repository}:$Tag")
    if (-not $NoLatestTag) { $imageArgs += @('--image', "${repository}:latest") }

    az acr build `
        --registry $RegistryName `
        @imageArgs `
        --file build/docker/Dockerfile.acr `
        --build-arg "FHIR_VERSION=$FhirVersion" `
        --build-arg "ASSEMBLY_VER=$AssemblyVersion" `
        --build-arg 'TARGETARCH=amd64' `
        --platform linux/amd64 `
        --timeout 7200 `
        . | Out-Host
}
finally {
    if ($pushed) { Pop-Location }
    if ($Source -eq 'Local') { Remove-Item (Join-Path $repoRoot 'build/docker/Dockerfile.acr') -ErrorAction SilentlyContinue }
    else { Remove-Item -Recurse -Force $workDir -ErrorAction SilentlyContinue }
}
if ($LASTEXITCODE -ne 0) { throw "az acr build failed (exit $LASTEXITCODE)." }

Write-Host "Pushed $RegistryName.azurecr.io/${repository}:$Tag" -ForegroundColor Green
$Tag
