<#
.SYNOPSIS
    Loads the ungrouped dataset into the sharded server and the unsharded baseline, verifies placement, then applies _postload.

.DESCRIPTION
    The default load path. The same shuffled NDJSON goes to both servers, in parallel:
      1. $import --target mixed-          every resource, all types interleaved, children before their Patients
      2. $import --target late-patients-  the Patients that were held back
    The sharded server places every resource itself (bucket, ResourceLocator, CompartmentPointer, replicas of the reference
    types) and assigns dictionary ids from the catalog. Do not import into the shards through separate single-database
    servers: their dictionary ids diverge from the catalog's.

    3. verify    (when -Routing is set) compares per-shard counts, Resource.BucketId and the exact ResourceLocator /
                 CompartmentPointer rows with `partition --routing-only` output, and the baseline's per-type counts.
    4. postload  applies the enricher's subject-changing updates, Patient deletes and transaction bundles over REST to both
                 servers. Run it after verify, because it changes what verify expects.
    5. report --after-postload  regenerates the harness samples in <Enriched>/_report-postload without the deleted Patients
                 and with the updated subjects. -Shards and -ServerBaseUrl must match the values given to enrich
                 (leave -ServerBaseUrl unset for differential runs).

    The harness can then compare query results between the sharded server and the baseline.

.EXAMPLE
    .\Import-Ungrouped.ps1 -Data https://acct.blob.core.windows.net/sharding/ungrouped -Enriched D:\spike\enriched `
        -ShardedServer https://fhir-sharded.example.net -BaselineServer https://fhir-baseline.example.net `
        -ShardedAudience https://fhir-sharded.example.net -BaselineAudience https://fhir-baseline.example.net `
        -Routing https://acct.blob.core.windows.net/sharding/routing `
        -ShardConnectionTemplate 'Server=tcp:sql-shard{0:D2}.database.windows.net;Database=fhir;Authentication=Active Directory Default' `
        -BaselineConnection 'Server=tcp:sql-baseline.database.windows.net;Database=fhir;Authentication=Active Directory Default'
#>
param(
    [Parameter(Mandatory)] [string] $Data,
    [Parameter(Mandatory)] [string] $Enriched,
    [Parameter(Mandatory)] [string] $ShardedServer,
    [string] $BaselineServer,
    [string] $ShardedAudience,
    [string] $BaselineAudience,
    [string] $Mode = 'InitialLoad',
    [string] $Routing,
    [string] $ShardConnectionTemplate,
    [string] $BaselineConnection,
    [switch] $SkipImport,
    [switch] $SkipPostload,
    [int] $Shards = 10,
    [string] $ServerBaseUrl,
    [string] $Dotnet = "$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe"
)

$ErrorActionPreference = 'Stop'
$tool = (Resolve-Path "$PSScriptRoot\..\bin\Release\net11.0\Fhir.PatientShardingSpike.dll" -ErrorAction SilentlyContinue)
if (-not $tool) { throw 'Build the tool first: dotnet build tools\PatientShardingSpike -c Release' }
$tool = $tool.Path

$servers = @([pscustomobject]@{ Name = 'sharded'; Url = $ShardedServer; Audience = $ShardedAudience })
if ($BaselineServer) {
    $servers += [pscustomobject]@{ Name = 'baseline'; Url = $BaselineServer; Audience = $BaselineAudience }
}

if (-not $SkipImport) {
    # Requires PowerShell 7 (ForEach-Object -Parallel).
    $results = $servers | ForEach-Object -ThrottleLimit $servers.Count -Parallel {
        $s = $_
        $auth = if ($s.Audience) { @('--audience', $s.Audience) } else { @() }
        foreach ($target in 'mixed-', 'late-patients-') {
            $start = Get-Date
            $output = & $using:Dotnet $using:tool import --server $s.Url --data $using:Data --target $target --mode $using:Mode @auth 2>&1
            [pscustomobject]@{
                Server = $s.Name
                Target = $target
                ExitCode = $LASTEXITCODE
                Minutes = [Math]::Round(((Get-Date) - $start).TotalMinutes, 1)
                Last = ($output | Select-Object -Last 3) -join ' | '
            }
            if ($LASTEXITCODE -ne 0) { break }
        }
    }

    $results | Format-Table -AutoSize -Wrap
    if ($results | Where-Object ExitCode -ne 0) { throw 'One or more imports failed.' }
}

if ($Routing -and ($ShardConnectionTemplate -or $BaselineConnection)) {
    $verifyArgs = @('verify', '--data', $Routing)
    if ($ShardConnectionTemplate) { $verifyArgs += @('--shard-connection', $ShardConnectionTemplate) }
    if ($BaselineConnection) { $verifyArgs += @('--baseline-connection', $BaselineConnection) }
    & $Dotnet $tool @verifyArgs
    if ($LASTEXITCODE -ne 0) { Write-Warning "verify reported differences ($LASTEXITCODE)." }
}

if (-not $SkipPostload) {
    foreach ($s in $servers) {
        $auth = if ($s.Audience) { @('--audience', $s.Audience) } else { @() }
        & $Dotnet $tool postload --server $s.Url --data $Enriched @auth
        if ($LASTEXITCODE -ne 0) { Write-Warning "postload against $($s.Name) had failed requests ($LASTEXITCODE)." }
    }

    # The pre-postload samples still name deleted Patients and old subjects; regenerate them for the harness.
    $reportArgs = @('report', '--input', $Enriched, '--shards', $Shards, '--after-postload')
    if ($ServerBaseUrl) { $reportArgs += @('--server-base-url', $ServerBaseUrl) }
    & $Dotnet $tool @reportArgs
    if ($LASTEXITCODE -ne 0) { throw "report --after-postload failed ($LASTEXITCODE)." }
}
