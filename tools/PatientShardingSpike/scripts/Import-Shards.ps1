<#
.SYNOPSIS
    Optional pre-partitioned path: runs $import for every shard-NN/ folder (in parallel) and optionally the baseline, then
    (local experiments only) backfills the routing tables.

.DESCRIPTION
    The default flow is ungrouped (New-UngroupedDataset.ps1 and Import-Ungrouped.ps1). Use this script to measure
    pre-partitioning as a separate optimization: each shard-NN/ import job then touches only one shard.

    With the sharded server, pass its URL as -ServerTemplate without a {0} placeholder, so every shard folder goes through
    the same sharded server (which assigns dictionary ids from the catalog and writes the routing rows itself), and omit
    -ShardConnectionTemplate.

    For local experiments, -ServerTemplate can instead be formatted with the shard number ({0}), for example
    http://localhost:511{0}, to load each shard through its own single-database server. That path assigns dictionary ids
    per shard, which diverge from the catalog, so the result is only good for checking placement and counts.
    `backfill` then loads ResourceLocator / CompartmentPointer into each shard database (-ShardConnectionTemplate,
    {0} = shard number) and ShardMap / ShardMapVersion into the catalog.

    Shard i imports shard-NN/ plus shared/; the baseline server imports every shard folder plus shared/ (the same data as
    the sum of the shards, with shared types once).

    Requires PowerShell 7 (ForEach-Object -Parallel).

.EXAMPLE
    .\Import-Shards.ps1 -Data https://acct.blob.core.windows.net/sharding/run1 -Shards 10 `
        -ServerTemplate 'https://fhir-sharded.example.net' -Audience 'https://fhir-sharded.example.net' `
        -BaselineServer 'https://fhir-baseline.example.net'

.EXAMPLE
    .\Import-Shards.ps1 -Data azurite://sharding/c0 -Shards 2 -ServerTemplate 'http://localhost:511{0}' `
        -ShardConnectionTemplate 'server=.;Initial Catalog=sharding_shard{0:D2};Integrated Security=true;TrustServerCertificate=true' `
        -CatalogConnection 'server=.;Initial Catalog=sharding_catalog;Integrated Security=true;TrustServerCertificate=true'
#>
param(
    [Parameter(Mandatory)] [string] $Data,
    [Parameter(Mandatory)] [int] $Shards,
    [Parameter(Mandatory)] [string] $ServerTemplate,
    [string] $BaselineServer,
    [string] $Audience,
    [string] $Mode = 'InitialLoad',
    [string] $ShardConnectionTemplate,
    [string] $CatalogConnection,
    [switch] $SkipImport,
    [string] $Dotnet = "$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe"
)

$ErrorActionPreference = 'Stop'
$tool = (Resolve-Path "$PSScriptRoot\..\bin\Release\net11.0\Fhir.PatientShardingSpike.dll" -ErrorAction SilentlyContinue)
if (-not $tool) { throw 'Build the tool first: dotnet build tools\PatientShardingSpike -c Release' }
$tool = $tool.Path

if (-not $SkipImport) {
    $targets = @(0..($Shards - 1) | ForEach-Object {
        [pscustomobject]@{ Target = ('shard-{0:D2}' -f $_); Server = ($ServerTemplate -f $_) }
    })
    if ($BaselineServer) {
        $targets += [pscustomobject]@{ Target = 'baseline'; Server = $BaselineServer }
    }

    $results = $targets | ForEach-Object -ThrottleLimit $targets.Count -Parallel {
        $t = $_
        $extra = if ($using:Audience) { @('--audience', $using:Audience) } else { @() }
        $start = Get-Date
        $output = & $using:Dotnet $using:tool import --server $t.Server --data $using:Data --target $t.Target --mode $using:Mode @extra 2>&1
        [pscustomobject]@{
            Target = $t.Target
            ExitCode = $LASTEXITCODE
            Minutes = [Math]::Round(((Get-Date) - $start).TotalMinutes, 1)
            Last = ($output | Select-Object -Last 3) -join ' | '
        }
    }

    $results | Sort-Object Target | Format-Table -AutoSize -Wrap
    if ($results | Where-Object ExitCode -ne 0) { throw 'One or more imports failed.' }
}

if ($ShardConnectionTemplate) {
    $catalog = if ($CatalogConnection) { @('--catalog-connection', $CatalogConnection) } else { @() }
    & $Dotnet $tool backfill --data $Data --shards $Shards --shard-connection $ShardConnectionTemplate @catalog --truncate
    if ($LASTEXITCODE -ne 0) { throw "backfill failed ($LASTEXITCODE)." }
}
