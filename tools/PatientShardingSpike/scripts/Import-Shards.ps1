<#
.SYNOPSIS
    Runs $import for every shard (in parallel) and optionally the baseline, then backfills the routing tables.

.DESCRIPTION
    Each shard is loaded through its own single-database FHIR server: -ServerTemplate is formatted with the shard
    number ({0}), e.g. https://fhir-shard{0:D2}.contoso.net. Shard i imports shard-NN/ plus shared/; the baseline
    server imports every shard folder plus shared/ (the same data as the sum of the shards, with shared types once).

    After all shard imports succeed, `backfill` loads ResourceLocator / CompartmentPointer into each shard database
    (-ShardConnectionTemplate, {0} = shard number) and ShardMap / ShardMapVersion into the catalog.

    Requires PowerShell 7 (ForEach-Object -Parallel).

.EXAMPLE
    .\Import-Shards.ps1 -Data https://acct.blob.core.windows.net/sharding/run1 -Shards 10 `
        -ServerTemplate 'https://fhir-shard{0:D2}.azurewebsites.net' -Audience 'https://fhir-shard00.azurewebsites.net' `
        -BaselineServer 'https://fhir-baseline.azurewebsites.net' `
        -ShardConnectionTemplate 'Server=tcp:sql-shard{0:D2}.database.windows.net;Database=fhir;Authentication=Active Directory Default' `
        -CatalogConnection 'Server=tcp:sql-catalog.database.windows.net;Database=catalog;Authentication=Active Directory Default'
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
