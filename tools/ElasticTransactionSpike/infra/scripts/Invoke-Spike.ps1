<#
.SYNOPSIS
    Runs the elastic transaction spike scenarios against the deployed databases and collects results.

.DESCRIPTION
    Reads .spike/outputs.json (written by Deploy-Spike.ps1) and runs the scenario matrix:

      pair                 targets                      workloads
      hs-same-server       spike-hs-a + spike-hs-b      simple, merge
      hs-cross-server      spike-hs-a + spike-hs-c      simple, merge   (needs the communication link)
      gp-same-server       spike-gp-a + spike-gp-b      simple          (General Purpose comparison)

    For each pair and workload: probe, then bench and faults only if the probe proves promotion
    (otherwise the pair is recorded as "not promoted" and skipped). The merge workload first applies
    the FHIR schema with SchemaManager. Finally, a soak on hs-same-server.

    Runner:
      Vm  (AddOn mode)      copies the published bundle to the dev environment's load-client VM over
                            SSH and runs each step there with its managed identity.
      Aci (Standalone mode) runs each step in a short-lived Azure Container Instance with the spike
                            identity, then deletes the instance.

    Logs and RESULT json land in .spike/results/<timestamp>/. summary.json lists every step.

    Read-only against Azure resources other than the spike databases (it writes spike tables and FHIR
    test resources into them) and, for Aci, the container instances it creates and deletes.

.EXAMPLE
    ./Invoke-Spike.ps1                         # everything
    ./Invoke-Spike.ps1 -Steps probe            # promotion verdicts only (minutes)
    ./Invoke-Spike.ps1 -Quick                  # smaller iteration counts
#>
[CmdletBinding()]
param(
    [ValidateSet('Vm', 'Aci')]
    [string] $Runner,

    [ValidateSet('probe', 'bench', 'faults', 'merge', 'soak')]
    [string[]] $Steps = @('probe', 'bench', 'faults', 'merge', 'soak'),

    [switch] $Quick,
    [int] $SoakSeconds = 600,
    [string] $SshKeyPath,
    [switch] $SkipPublish
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'SpikeCommon.ps1')

$state = Read-SpikeOutputs
Assert-NotProtected $state.resourceGroup
Set-SpikeSubscription $state.subscriptionId
if (-not $Runner) { $Runner = if ($state.mode -eq 'AddOn') { 'Vm' } else { 'Aci' } }

$runId = Get-Date -Format 'yyyyMMdd-HHmmss'
$resultsDir = Join-Path (Get-SpikeStateDir) "results\$runId"
New-Item -ItemType Directory -Force -Path $resultsDir | Out-Null
$summary = [System.Collections.Generic.List[object]]::new()

$iterations = if ($Quick) { 50 } else { 200 }
$concurrency = if ($Quick) { '1,8' } else { '1,8,32' }
$faultRepeats = if ($Quick) { 1 } else { 3 }
$appDll = 'Microsoft.Health.Internal.Fhir.ElasticTransactionSpike.dll'
$schemaManagerDll = 'Microsoft.Health.Fhir.SchemaManager.Console.dll'

# ---------------------------------------------------------------- runners
$ssh = @('-o', 'StrictHostKeyChecking=accept-new', '-o', 'ServerAliveInterval=30', '-o', 'BatchMode=yes')
if ($SshKeyPath) { $ssh += @('-i', $SshKeyPath) }

function Initialize-Runner {
    if ($Runner -eq 'Vm') {
        if (-not $state.vm) { throw 'outputs.json has no load-client VM. Use -Runner Aci or redeploy in AddOn mode.' }
        if (-not $SkipPublish) { & (Join-Path $PSScriptRoot 'Build-SpikeImage.ps1') }
        $tarball = Join-Path (Get-SpikeStateDir) 'bundle.tgz'
        $remote = "$($state.vm.user)@$($state.vm.ip)"
        ssh @ssh $remote 'test -f /var/lib/sharding-spike/ready || { echo "cloud-init has not finished (see /var/log/sharding-spike-setup.log)"; exit 1; }; rm -rf ~/etx-spike && mkdir -p ~/etx-spike'
        if ($LASTEXITCODE -ne 0) { throw "Load-client VM $remote is not ready." }
        scp @ssh $tarball "${remote}:etx-spike/bundle.tgz"
        if ($LASTEXITCODE -ne 0) { throw 'scp of the bundle failed.' }
        ssh @ssh $remote 'cd ~/etx-spike && tar -xzf bundle.tgz && dotnet --list-runtimes | grep -q "Microsoft.NETCore.App 11\." || { echo ".NET 11 runtime missing on the VM"; exit 1; }'
        if ($LASTEXITCODE -ne 0) { throw 'Bundle extraction or runtime check failed on the VM.' }
    }
    elseif (-not $state.acrLoginServer) {
        throw 'outputs.json has no registry. The Aci runner needs a Standalone deployment.'
    }
}

function Invoke-Step([string] $Name, [string[]] $Arguments) {
    $log = Join-Path $resultsDir "$Name.log"
    Write-Host "==> $Name : $($Arguments -join ' ')" -ForegroundColor Cyan
    $started = Get-Date

    if ($Runner -eq 'Vm') {
        $remote = "$($state.vm.user)@$($state.vm.ip)"
        $quoted = ($Arguments | ForEach-Object { "'" + ($_ -replace "'", "'\''") + "'" }) -join ' '
        $command = "export AZURE_CLIENT_ID='$($state.identityClientId)'; cd ~/etx-spike && dotnet app/$appDll $quoted"
        ssh @ssh $remote $command 2>&1 | Tee-Object -FilePath $log | Out-Host
        $exitCode = $LASTEXITCODE
    }
    else {
        $container = ("etx-$runId-$Name" -replace '[^a-z0-9-]', '-').ToLowerInvariant()
        if ($container.Length -gt 63) { $container = $container.Substring(0, 63).TrimEnd('-') }
        $image = "$($state.acrLoginServer)/$($SpikeImageRepository):$($state.imageTag)"
        $commandLine = "dotnet /app/$appDll " + ($Arguments -join ' ')
        az container create --resource-group $state.resourceGroup --name $container --location $state.location `
            --image $image --os-type Linux --cpu 2 --memory 4 --restart-policy Never `
            --assign-identity $state.identityId --acr-identity $state.identityId --registry-login-server $state.acrLoginServer `
            --environment-variables "AZURE_CLIENT_ID=$($state.identityClientId)" `
            --command-line $commandLine -o none
        if ($LASTEXITCODE -ne 0) { throw "az container create $container failed." }
        do {
            Start-Sleep -Seconds 15
            $current = az container show --resource-group $state.resourceGroup --name $container `
                --query 'containers[0].instanceView.currentState' -o json | ConvertFrom-Json
        } while (-not $current -or $current.state -ne 'Terminated')
        $exitCode = [int]$current.exitCode
        az container logs --resource-group $state.resourceGroup --name $container 2>&1 | Tee-Object -FilePath $log | Out-Host
        az container delete --resource-group $state.resourceGroup --name $container --yes -o none
    }

    $resultLine = Select-String -Path $log -Pattern '^RESULT ' | Select-Object -Last 1
    $result = if ($resultLine) { $resultLine.Line.Substring(7) | ConvertFrom-Json } else { $null }
    if ($result) { $resultLine.Line.Substring(7) | Set-Content -Path (Join-Path $resultsDir "$Name.json") -Encoding utf8 }
    $entry = [pscustomobject]@{
        step     = $Name
        exitCode = $exitCode
        passed   = [bool]($result -and $result.passed)
        promoted = if ($result -and $result.probe) { [bool]$result.probe.promoted } else { $null }
        error    = if ($result) { $result.error } else { 'no RESULT line' }
        minutes  = [math]::Round(((Get-Date) - $started).TotalMinutes, 1)
    }
    $summary.Add($entry)
    $entry
}

# ---------------------------------------------------------------- matrix
$hs = @($state.hyperscaleDatabases)
$gp = @($state.generalPurposeDatabases)
$pairs = [ordered]@{ 'hs-same-server' = @($hs[0], $hs[1]) }
if ($hs.Count -ge 3) { $pairs['hs-cross-server'] = @($hs[0], $hs[2]) }
if ($gp.Count -ge 2) { $pairs['gp-same-server'] = @($gp[0], $gp[1]) }

function Get-Common([string] $Label, [string[]] $Targets, [string] $Workload) {
    @('--targets', ($Targets -join ','), '--workload', $Workload, '--label', $Label)
}

Initialize-Runner

$workloads = @('simple')
if ($Steps -contains 'merge') {
    $workloads += 'merge'
    $schemaTargets = @($pairs['hs-same-server'] + $(if ($pairs.Contains('hs-cross-server')) { $pairs['hs-cross-server'] } else { @() })) | Select-Object -Unique
    $schemaManager = if ($Runner -eq 'Vm') { "schemamanager/$schemaManagerDll" } else { "/app/schemamanager/$schemaManagerDll" }
    Invoke-Step 'init-schema' @('init-schema', '--targets', ($schemaTargets -join ','), '--schema-manager', $schemaManager) | Out-Null
}

foreach ($workload in $workloads) {
    foreach ($pairName in $pairs.Keys) {
        if ($workload -eq 'merge' -and $pairName -like 'gp-*') { continue }
        $label = "$workload-$pairName"
        $common = Get-Common $label $pairs[$pairName] $workload

        $probe = Invoke-Step "$label-probe" (@('probe') + $common)
        if (-not $probe.promoted) {
            Write-Warning "$label : transaction was NOT promoted (error: $($probe.error)). Skipping bench and faults for this pair."
            continue
        }
        if ($Steps -contains 'bench') {
            $benchIterations = if ($workload -eq 'merge') { [math]::Max(20, [int]($iterations / 2)) } else { $iterations }
            Invoke-Step "$label-bench" (@('bench') + $common + @('--iterations', "$benchIterations", '--concurrency', $concurrency)) | Out-Null
        }
        if ($Steps -contains 'faults') {
            Invoke-Step "$label-faults" (@('faults') + $common + @('--fault-repeats', "$faultRepeats")) | Out-Null
        }
    }
}

if ($Steps -contains 'soak') {
    $soakPromoted = $summary | Where-Object { $_.step -eq 'simple-hs-same-server-probe' -and $_.promoted }
    if ($soakPromoted) {
        $common = Get-Common 'simple-hs-same-server' $pairs['hs-same-server'] 'simple'
        Invoke-Step 'simple-hs-same-server-soak' (@('soak') + $common + @('--duration-seconds', "$SoakSeconds", '--concurrency', '16')) | Out-Null
    }
}

if ($Runner -eq 'Vm') {
    Write-Host 'Results are local; the VM copy is in ~/etx-spike.'
}

$summary | ConvertTo-Json -Depth 4 | Set-Content -Path (Join-Path $resultsDir 'summary.json') -Encoding utf8
$summary | Format-Table step, passed, promoted, exitCode, minutes, error -AutoSize | Out-Host
Write-Host "Results: $resultsDir"
if ($summary | Where-Object { -not $_.passed }) { exit 1 }
