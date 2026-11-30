<#
.SYNOPSIS
    Starts a local R4 FHIR server (SQL Server data store, $import enabled) against one database.

.DESCRIPTION
    Used by the local end-to-end run of the patient sharding spike: one server per target database
    (shard-NN or baseline), all reading import input from the Azurite storage emulator.
    Security is disabled; never use this configuration outside a developer machine.

.EXAMPLE
    .\Start-LocalFhirServer.ps1 -Database sharding_baseline -Port 5100
#>
param(
    [Parameter(Mandatory)] [string] $Database,
    [int] $Port = 5100,
    [string] $SqlServer = '.\MSSQLSERVER01',
    [int] $MaxRunningTaskCount = 8,
    [string] $StorageConnection = 'UseDevelopmentStorage=true',
    [string] $Dotnet = "$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe"
)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path "$PSScriptRoot\..\..\..").Path
$dll = Join-Path $repo 'src\Microsoft.Health.Fhir.R4.Web\bin\Debug\net11.0\Microsoft.Health.Fhir.R4.Web.dll'
if (-not (Test-Path $dll)) { throw "Build src\Microsoft.Health.Fhir.R4.Web first ($dll not found)." }

$env:ASPNETCORE_URLS = "http://localhost:$Port"
$env:ASPNETCORE_ENVIRONMENT = 'development'
$env:DataStore = 'SqlServer'
$env:SqlServer__ConnectionString = "server=$SqlServer;Initial Catalog=$Database;Integrated Security=true;TrustServerCertificate=true"
$env:SqlServer__Initialize = 'true'
$env:SqlServer__AllowDatabaseCreation = 'true'
$env:SqlServer__SchemaOptions__AutomaticUpdatesEnabled = 'true'
$env:TaskHosting__Enabled = 'true'
$env:TaskHosting__MaxRunningTaskCount = "$MaxRunningTaskCount"
$env:FhirServer__Security__Enabled = 'false'
# The security provider validates Authority even when security is disabled.
$env:FhirServer__Security__Authentication__Authority = 'https://localhost/placeholder'
$env:FhirServer__Operations__Import__Enabled = 'true'
$env:FhirServer__Operations__Import__InitialImportMode = 'true'
$env:FhirServer__Operations__IntegrationDataStore__StorageAccountConnection = $StorageConnection

& $Dotnet $dll
