<#
.SYNOPSIS
    Generates a Synthea seed population and normalizes it for the partitioner.

.DESCRIPTION
    Downloads a portable JDK and the Synthea release jar (if missing), generates -Patients patients as
    FHIR R4 bulk NDJSON, then runs `normalize-synthea` so that conditional references are resolved,
    Medications are de-duplicated, Provenance is dropped and there is one file per resource type.

    The seed is scaled to the target size by `partition --copies`, so the seed only needs to be large
    enough to give realistic variety (a few thousand to tens of thousands of patients).

.EXAMPLE
    .\New-SeedData.ps1 -WorkDir D:\spike -Patients 10000
#>
param(
    [Parameter(Mandatory)] [string] $WorkDir,
    [int] $Patients = 10000,
    [int] $Seed = 12345,
    [string] $JavaHeap = '16g',
    [string] $Dotnet = "$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe"
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$tool = (Resolve-Path "$PSScriptRoot\..\bin\Release\net11.0\Fhir.PatientShardingSpike.dll" -ErrorAction SilentlyContinue)
if (-not $tool) { throw 'Build the tool first: dotnet build tools\PatientShardingSpike -c Release' }

$synth = Join-Path $WorkDir 'synth'
New-Item -ItemType Directory -Force $synth | Out-Null
Push-Location $synth
try {
    if (-not (Test-Path jdk)) {
        Invoke-WebRequest -Uri 'https://aka.ms/download-jdk/microsoft-jdk-17-windows-x64.zip' -OutFile jdk.zip
        Expand-Archive jdk.zip -DestinationPath jdk -Force
    }

    if (-not (Test-Path synthea.jar)) {
        Invoke-WebRequest -Uri 'https://github.com/synthetichealth/synthea/releases/download/master-branch-latest/synthea-with-dependencies.jar' -OutFile synthea.jar
    }

    $java = Get-ChildItem jdk -Recurse -Filter java.exe | Select-Object -First 1 -ExpandProperty FullName
    & $java "-Xmx$JavaHeap" '-Dfile.encoding=UTF-8' -jar synthea.jar -s $Seed -cs $Seed -p $Patients `
        --exporter.fhir.bulk_data=true --exporter.fhir.export=true --exporter.baseDirectory=./out `
        --exporter.csv.export=false --exporter.ccda.export=false --exporter.text.export=false `
        --generate.only_alive_patients=false
    if ($LASTEXITCODE -ne 0) { throw "Synthea failed ($LASTEXITCODE)." }
}
finally {
    Pop-Location
}

& $Dotnet $tool normalize-synthea --input (Join-Path $synth 'out\fhir') --output (Join-Path $WorkDir 'seed')
if ($LASTEXITCODE -ne 0) { throw "normalize-synthea failed ($LASTEXITCODE)." }
