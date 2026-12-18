# Running the Project

During development there are multiple ways to test the project. 

## Install the SDK

Install the .NET 11 SDK pinned in `global.json`.

NuGet packages, web archives, integration test archives, and Docker images target `net11.0`, with the existing artifact names and image tags.

## Using Visual Studio

This project is primarily built in Visual Studio and has several files included to make it easier to test from within this environment. After cloning the repo the project can be run by selecting one of the Web projects and using Visual Studio's built in project runner. Once a Web project is selected the settings dropdown should auto populate with options for Default, Cosmos DB, or SQL Server database options.

### Running tests in Test Explorer

Test projects support both Microsoft Testing Platform (MTP), selected by `global.json` for `dotnet test`, and VSTest-based Visual Studio Test Explorer. Keep the `Microsoft.NET.Test.Sdk` and `xunit.runner.visualstudio` references in `Directory.Build.targets` and their versions in `Directory.Packages.props`; MTP support alone does not provide a VSTest test host or adapter.

If discovery aborts with "Could not find testhost", verify these references are present, then build the solution so all test project outputs are updated before rerunning tests in Test Explorer.

## Using Terminal

Build the project before running it from a terminal. The .NET 11 R4 web executable is `.\src\Microsoft.Health.Fhir.R4.Web\bin\Debug\net11.0\Microsoft.Health.Fhir.R4.Web.exe`.
Running this executable will start the project in the terminal. Note that it will use the appsettings options stored in the folder with the executable, which is only updated when the project is built. This file can also be manually edited if desired.

Run unit tests with `dotnet test --project <unit-test.csproj> -f net11.0`.

### Enabling extra logging

When running from Visual Studio additional logging is enabled by default. To enable this logging when running from a terminal change the logging level in appsettings.json as so:
"Logging": {
    "LogLevel": {
        "Default": "Information"
    }
}

### Configuring partitions

Partitions can be configured at startup in `appsettings.json`:

```json
{
  "FhirSqlSettings": {
    "PartitionConfiguration": {
      "Partitions": {
        "partition-a": { "Database": "database-a" },
        "partition-b": { "Database": "database-b" }
      }
    }
  }
}
```

Each key under `Partitions` is a partition ID. Partition IDs are case-sensitive URL segments
containing only ASCII letters, digits, `-`, `_`, `.`, or `~`; `.` and `..` are not valid IDs.
Each partition must have a nonblank `Database`. Invalid settings prevent startup. The partition
manager retains a read-only startup snapshot; changing partitions requires a restart.
Cosmos DB rejects configured partitions.

Requests identify a partition with `/partition/<id>`, for example
`/partition/partition-a/Patient`.

When any partitions are configured, FHIR requests without a recognized prefix return 404,
except for the unprefixed `/health/check` and service-wide authentication endpoints.
An explicit `/partition` prefix with a missing or unknown ID returns 404.

With no configured partitions, existing single-service behavior is unchanged.
Authentication, SMART discovery, and token introspection endpoints remain
service-wide and do not have partition-prefixed route variants.

The service continues to use one connection string. All partition databases must
be in the same elastic pool, with SQL support and permissions for cross-database
three-part names.
