# Shared helpers for the elastic transaction spike scripts. Dot-source this file.

$SpikeImageRepository = 'elastic-transaction-spike'
$SpikeTagValue = 'elastic-transaction-spike'
$DevEnvironmentTagValue = 'patient-sharding-spike'
$SandboxSubscriptionId = '11a09cd2-9add-4367-9951-bbe32d977d66'

# Resource groups that these scripts must never deploy into or delete.
$ProtectedResourceGroups = @('msh-fhir-ci')

function Get-SpikeRoot { (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path }

function Get-RepoRoot { (Resolve-Path (Join-Path $PSScriptRoot '..\..\..\..')).Path }

function Get-SpikeStateDir {
    $dir = Join-Path (Get-SpikeRoot) '.spike'
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
    $dir
}

function Get-OutputsPath { Join-Path (Get-SpikeStateDir) 'outputs.json' }

function Read-SpikeOutputs {
    $path = Get-OutputsPath
    if (-not (Test-Path $path)) { throw "No $path. Run Deploy-Spike.ps1 first." }
    Get-Content $path -Raw | ConvertFrom-Json
}

function Resolve-DotNet([string] $Preferred) {
    if ($Preferred) { return (Resolve-Path $Preferred).Path }
    $local = if ($env:LOCALAPPDATA) { Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe' } else { $null }
    if ($local -and (Test-Path $local)) { return $local }
    $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if (-not $cmd) { throw 'dotnet not found. Pass -DotNet <path to dotnet>.' }
    $cmd.Source
}

function Assert-NotProtected([string] $ResourceGroupName) {
    if ($ProtectedResourceGroups -contains $ResourceGroupName.ToLowerInvariant()) {
        throw "Refusing to use resource group '$ResourceGroupName': it is a protected shared group."
    }
}

function Get-GroupPurpose([string] $ResourceGroupName) {
    $json = az group show --name $ResourceGroupName 2>$null
    if ($LASTEXITCODE -ne 0 -or -not $json) { return $null }
    $group = $json | ConvertFrom-Json
    if ($group.tags -and $group.tags.PSObject.Properties['purpose']) { return $group.tags.purpose }
    ''
}

function Set-SpikeSubscription([string] $SubscriptionId) {
    az account set --subscription $SubscriptionId
    if ($LASTEXITCODE -ne 0) { throw "az account set --subscription $SubscriptionId failed. Run az login first." }
}

function Confirm-Spike([string] $Message, [switch] $Force) {
    if ($Force) { return }
    Write-Host $Message -ForegroundColor Yellow
    $answer = Read-Host "Type YES to continue"
    if ($answer -ne 'YES') { throw 'Cancelled.' }
}
