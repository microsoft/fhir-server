<#
.SYNOPSIS
    Optional pre-partitioned path: scales a seed to the target size and writes per-shard NDJSON, in resumable batches.

.DESCRIPTION
    The default flow is ungrouped (New-UngroupedDataset.ps1). Use this script to measure pre-partitioning as a separate
    optimization, together with Import-Shards.ps1.

    Runs `partition` for copy ranges [0..BatchSize-1], [BatchSize..2*BatchSize-1], ... up to -Copies.
    Each batch writes files tagged with its copy range and a manifest under _manifests/, so a batch whose
    manifest already exists is skipped when the script is re-run.

    Output can be a local folder or https://account.blob.core.windows.net/container[/prefix]
    (DefaultAzureCredential; the VM identity needs Storage Blob Data Contributor).

.EXAMPLE
    .\Invoke-ScaledPartition.ps1 -Seed D:\spike\seed -Output https://acct.blob.core.windows.net/sharding/run1 -Shards 10 -Copies 130 -BatchSize 10
#>
param(
    [Parameter(Mandatory)] [string] $Seed,
    [Parameter(Mandatory)] [string] $Output,
    [int] $Shards = 10,
    [Parameter(Mandatory)] [int] $Copies,
    [int] $BatchSize = 10,
    [int] $MaxFileMb = 1024,
    [int] $Parallelism = [Environment]::ProcessorCount,
    [string] $Dotnet = "$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe"
)

$ErrorActionPreference = 'Stop'
$tool = (Resolve-Path "$PSScriptRoot\..\bin\Release\net11.0\Fhir.PatientShardingSpike.dll" -ErrorAction SilentlyContinue)
if (-not $tool) { throw 'Build the tool first: dotnet build tools\PatientShardingSpike -c Release' }

for ($first = 0; $first -lt $Copies; $first += $BatchSize) {
    $last = [Math]::Min($first + $BatchSize, $Copies) - 1

    # partition skips a range whose manifest already exists, so a re-run resumes after the last complete batch.
    # A batch that failed part-way must have its c<first>-<last> files deleted before re-running.
    Write-Host "Partitioning copies $first-$last ..."
    & $Dotnet $tool partition --input $Seed --output $Output --shards $Shards --copies "$first-$last" `
        --max-file-mb $MaxFileMb --parallelism $Parallelism
    if ($LASTEXITCODE -ne 0) { throw "partition failed for copies $first-$last ($LASTEXITCODE)." }
}
