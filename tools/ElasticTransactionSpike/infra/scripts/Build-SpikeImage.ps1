<#
.SYNOPSIS
    Publishes the elastic transaction spike and the SchemaManager console, and optionally builds the
    runner image with ACR Tasks (no local Docker needed).

.DESCRIPTION
    Creates tools/ElasticTransactionSpike/.spike/bundle with:
        app/            portable `dotnet publish` of the spike
        schemamanager/  portable `dotnet publish` of tools/DataStore/...SchemaManager.Console
        Dockerfile      copied from tools/ElasticTransactionSpike/Dockerfile
    and a tarball, .spike/bundle.tgz, that Invoke-Spike.ps1 copies to the load-client VM.

    With -AcrName, also runs `az acr build` on the bundle. That creates or updates an image in the
    registry, so run it only after the deployment is approved.

.EXAMPLE
    ./Build-SpikeImage.ps1                       # publish only (local, no Azure calls)
    ./Build-SpikeImage.ps1 -AcrName acretxspikeabc123 -ImageTag v1
#>
[CmdletBinding()]
param(
    [string] $AcrName,
    [string] $ImageTag = 'latest',
    [string] $Configuration = 'Release',
    [string] $Framework = 'net11.0',
    [string] $DotNet,
    [switch] $SkipPublish
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'SpikeCommon.ps1')

$spikeRoot = Get-SpikeRoot
$repoRoot = Get-RepoRoot
$bundle = Join-Path (Get-SpikeStateDir) 'bundle'

if (-not $SkipPublish) {
    $dotnetExe = Resolve-DotNet $DotNet
    $dotnetDir = Split-Path $dotnetExe -Parent

    # The SchemaManager build runs a code generator through `dotnet` on PATH, which must be the same
    # .NET 11 installation; prepend it and set DOTNET_ROOT for the child processes.
    $env:PATH = "$dotnetDir$([IO.Path]::PathSeparator)$env:PATH"
    $env:DOTNET_ROOT = $dotnetDir

    if (Test-Path $bundle) { Remove-Item $bundle -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $bundle | Out-Null

    # A repo-local intermediate path keeps the SqlServer project from reusing a shared obj folder.
    $intermediate = "obj\$Configuration\$Framework\"

    Write-Host "Publishing the spike ($Configuration)..."
    & $dotnetExe publish (Join-Path $spikeRoot 'ElasticTransactionSpike.csproj') -c $Configuration -f $Framework `
        -o (Join-Path $bundle 'app') -p:UseAppHost=false -nologo -v q
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish of the spike failed.' }

    Write-Host "Publishing the SchemaManager console ($Configuration, several minutes)..."
    $schemaManagerProject = Join-Path $repoRoot 'tools\DataStore\Microsoft.Health.Fhir.SchemaManager.Console\Microsoft.Health.Fhir.SchemaManager.Console.csproj'
    & $dotnetExe publish $schemaManagerProject -c $Configuration -f $Framework -o (Join-Path $bundle 'schemamanager') `
        -p:UseAppHost=false "-p:IntermediateOutputPath=$intermediate" -nologo -v q
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish of the SchemaManager console failed.' }

    Copy-Item (Join-Path $spikeRoot 'Dockerfile') (Join-Path $bundle 'Dockerfile')

    $tarball = Join-Path (Get-SpikeStateDir) 'bundle.tgz'
    if (Test-Path $tarball) { Remove-Item $tarball -Force }
    tar -czf $tarball -C $bundle app schemamanager
    if ($LASTEXITCODE -ne 0) { throw 'tar failed.' }
    Write-Host "Bundle: $bundle"
    Write-Host "Tarball: $tarball"
}

if ($AcrName) {
    if (-not (Test-Path (Join-Path $bundle 'Dockerfile'))) { throw "No bundle at $bundle. Run without -SkipPublish first." }
    Write-Host "Building $AcrName.azurecr.io/$($SpikeImageRepository):$ImageTag with ACR Tasks..."
    az acr build --registry $AcrName --image "$($SpikeImageRepository):$ImageTag" --file (Join-Path $bundle 'Dockerfile') $bundle
    if ($LASTEXITCODE -ne 0) { throw 'az acr build failed.' }
}
