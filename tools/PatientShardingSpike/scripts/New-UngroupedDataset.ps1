<#
.SYNOPSIS
    Builds the default, customer-shaped (ungrouped) dataset: enrich -> report -> shuffle, plus routing rows for verify.

.DESCRIPTION
    1. enrich    adds cross-patient structure (stress) or that plus resources without a clear patient (messy) to the seed.
    2. report    writes _report/placement-report.json and _report/cross-patient-samples.json for the load harness.
    3. shuffle   scales copies [0..Copies-1] in batches of -BatchSize into mixed-c{a}-{b}-NNNN.ndjson, with every type
                 interleaved at random and Patients held back in late-patients-c{a}-{b}-NNNN.ndjson. Nothing is grouped
                 by patient or shard; the sharded server's $import must place every resource itself.
    4. partition --routing-only (when -Routing is set) writes the expected ResourceLocator / CompartmentPointer rows and
                 per-shard counts for `verify`, without writing any NDJSON.

    -ServerBaseUrl (optional) adds messy Observations whose subject is an absolute URL under that base, treated as local.
    Leave it unset when the same data is also loaded into the unsharded baseline, where such references are external and
    the differential would no longer compare like with like. Locations are a local folder or https://account.blob.core.windows.net/container[/prefix]
    (DefaultAzureCredential; the VM identity needs Storage Blob Data Contributor).

.EXAMPLE
    .\New-UngroupedDataset.ps1 -Seed D:\spike\seed -Enriched D:\spike\enriched -Profile messy -Shards 10 -Copies 1154 -BatchSize 50 `
        -Output https://acct.blob.core.windows.net/sharding/ungrouped -Routing https://acct.blob.core.windows.net/sharding/routing
#>
param(
    [Parameter(Mandatory)] [string] $Seed,
    [Parameter(Mandatory)] [string] $Enriched,
    [Parameter(Mandatory)] [string] $Output,
    [string] $Routing,
    [string] $Profile = 'messy',
    [int] $Shards = 10,
    [Parameter(Mandatory)] [int] $Copies,
    [int] $BatchSize = 50,
    [int] $Files = 16,
    [string] $ServerBaseUrl,
    [switch] $SkipEnrich,
    [string] $Dotnet = "$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe"
)

$ErrorActionPreference = 'Stop'
$tool = (Resolve-Path "$PSScriptRoot\..\bin\Release\net11.0\Fhir.PatientShardingSpike.dll" -ErrorAction SilentlyContinue)
if (-not $tool) { throw 'Build the tool first: dotnet build tools\PatientShardingSpike -c Release' }
$baseUrl = if ($ServerBaseUrl) { @('--server-base-url', $ServerBaseUrl) } else { @() }

function Invoke-Tool {
    & $Dotnet $tool @args
    if ($LASTEXITCODE -ne 0) { throw "$($args[0]) failed ($LASTEXITCODE)." }
}

if (-not $SkipEnrich) {
    Invoke-Tool enrich --input $Seed --output $Enriched --profile $Profile --shards $Shards --copies $Copies @baseUrl
    Invoke-Tool report --input $Enriched --shards $Shards @baseUrl
}

for ($first = 0; $first -lt $Copies; $first += $BatchSize) {
    $last = [Math]::Min($first + $BatchSize, $Copies) - 1

    # shuffle does not resume: if a batch fails part-way, delete its *-c<first>-<last>-* files and re-run from that batch
    # with -SkipEnrich. partition skips a range whose _manifests entry already exists.
    Write-Host "Shuffling copies $first-$last ..."
    Invoke-Tool shuffle --input $Enriched --output $Output --copies "$first-$last" --files $Files --patients-last
    if ($Routing) {
        Invoke-Tool partition --input $Enriched --output $Routing --shards $Shards --copies "$first-$last" --routing-only @baseUrl
    }
}
