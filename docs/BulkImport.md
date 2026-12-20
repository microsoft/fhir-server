# Bulk import

The Bulk import feature enables importing FHIR data in the NDJSON format to the FHIR server. 

There are two modes of $import supported today-

1. Initial mode is intended to load FHIR resources into an empty FHIR server. Initial mode only supports CREATE operations and, when enabled, blocks API writes to the FHIR server.
1. Incremental mode is optimized to load data into FHIR server periodically and doesn't block writes via API. It also allows you to load lastUpdated, or both lastUpdated and versionId, from resource Meta (if present in resource JSON). There are no performance differences between incremental and initial modes.  

By default, this feature is disabled. To enable and use Bulk import, refer to the guidelines in this document.

## Architecture

To achieve high throughput, bulk import runs on distributed computing infrastructure. It splits input files in data units and processes these units in parallel and independent of each other.

## Prerequisites

* NDJSON FHIR data to be imported.
* You may have multiple NDJSON files in single import.

### Current limitations

* In initial mode, resources with conditional references will be logged as errors. In incremental mode, resources with conditional references will be loaded but references will not be resolved.
* If multiple input resource records share the same resource ID, they are deduplicated. This logic choses one record for load, while the rest are logged as errors. In initial mode deduplication is performed on resource ID. In incremental mode, if lastUpdated is not provided, deduplication is the same as in the initial mode. If lastUpdated is provided, then resource records are deduplicated on a combination of resource ID and lastUpdated. The choice of record for load is not deterministic, as it is dependent on the processing order of records, and this order is not guaranteed by distributed parallel import design.

## How to use $import

Below are the high-level steps to use $import. The sections that follow in this document describe these steps in more detail.

1. [Deploy a new FHIR server](#deploy-a-fhir-server) if it's not already deployed. Ensure that **Enable Import** is set to **True** during the installation.
1. [Check and set up the configuration](#check-and-set-up-configuration) settings of the FHIR server. If your FHIR server is newly deployed, you can skip this step.
1. [Set initial import mode or incremental import mode](#change-initial-import-mode-on-the-fhir-server) on the FHIR server. 
1. Upload your NDJSON files to a container in the storage location associated with your FHIR server. For more information, see [Get started Azure Storage Explorer](https://docs.microsoft.com/azure/vs-azure-tools-storage-manage-with-storage-explorer?tabs=windows) or [az_copy](https://docs.microsoft.com/azure/storage/common/storage-ref-azcopy) to upload your data.
1. Ensure that the storage available in Azure SQL database is at least 3 times that of the sum of your NDJSON files.
1. Make the [$import API](#call-import) call.
1. Periodically [check the status](#check-import-status) of the import.
1. If using initial import mode, [Unset initial import mode](#change-initial-import-mode-on-the-fhir-server) on the FHIR server. This step removes the suspension of the write operations on the FHIR server.

### Deploy a FHIR server

See the [QuickstartDeployPortal](https://github.com/microsoft/fhir-server/blob/main/docs/QuickstartDeployPortal.md) guide for information about how to deploy a new FHIR server. Use the following guidelines for parameter values while installing the server.

- **Number of instances**: `>=2`
- **Solution type**: `FhirServerSqlServer`
- **SQL Admin Password**: Set a strong password.
- **SQL Schema Automatic Updates Enabled**: Auto
- **Enable Import**: True
    ![arm-template-portal](./images/bulk-import/arm-template-portal.png)

### Check and set up configuration

Ensure the following settings are set correctly in your FHIR server:

- **FhirServer__Operations__Import__Enabled**: True
- **TaskHosting__Enabled**: True
- **FhirServer__Operations__Import__MaxRunningProcessingTaskCount**: Not set as default or have value >0. We suggest it has a value >= instance count for performance.
- **FhirServer__Operations__IntegrationDataStore__StorageAccountUri**: The URL of the Azure Storage Account used as adata source. For example: https://<accountName>.blob.core.windows.net/.<br>
                        **OR**
- **FhirServer__Operations__IntegrationDataStore__StorageAccountConnection**: The connection string of the Azure Storage Account that's used as a data source.
- 
---
**NOTE**

There are two ways by which one can set the source storage account to import from. One way would be to use the connection string for the storage account and update the `FhirServer__Operations__IntegrationDataStore__StorageAccountConnection` setting. The FHIR server will use the connection string to connect to the storage account and import data. For import URL validation, connection-string endpoint overrides such as `BlobEndpoint` are not supported. The expected blob endpoint is derived from `AccountName`, `DefaultEndpointsProtocol`, and `EndpointSuffix`.

The other option would be to use the `FhirServer__Operations__IntegrationDataStore__StorageAccountUri` setting with the URI of the storage account. For this option, we assume that the FHIR server has permissions to contribute data to the corresponding storage account. One way to achieve this (assuming you are running the FHIR server code in the App Service with Managed Identity enabled) would be to give the App Service `Storage Blob Data Contributor` permissions for the storage account of your choice.

---

| :zap:! If you're doing custom deployments neither as a Linux app service or a custom Linux container, any nested JSON key structure in the app setting name like TaskHosting__Enabled needs to be configured in App Service as TaskHosting:Enabled for the key name. In other words, any __(double underscore) should be replaced by :(colon). |
|-----------------------------------------|

You can choose to use initial import mode or incremental import mode.

### Change initial import mode on the FHIR server

Set the Initial Import mode value to `True` for initial import mode. Initial import mode suspends the write operations (PUT and POST) on the FHIR server, and it must be reverted to `False` to resume the write operations.

```
FhirServer__Operations__Import__InitialImportMode: True
```
### Change incremental import mode on the FHIR server

Set the Initial Import mode value to `False` for incremental import mode. In incremental import mode, concurrent API writes can be performed during data ingestion into the FHIR service. 
```
FhirServer__Operations__Import__InitialImportMode: False
```

After the FHIR server app is ready, browse to the Azure portal and click **Configuration**. If it's needed, create the `FhirServer:Operations:Import:InitialImportMode` setting by selecting **New application setting**. Set the value to `True` or `False` as needed.

Select **OK**, then select **Save**. When you're prompted, select **Continue** to restart the app and to allow the changes to take effect.

![set-initial-import-mode](./images/bulk-import/set-initial-import-mode.png)

### Rewrite input blobs without importing

For generating copies, `$import` also supports a rewrite-only request. Set `rewriteContainerName` to the destination container and provide one `resourceIdSuffix` integer parameter per copy, for example `0`, `1`, and `2`. Each input blob produces one processing job, which reads the entire blob once and writes each copy to `<rewriteContainerName>/<number>/<original-blob-path>`. The `processingUnitBytesToRead` parameter is ignored in rewrite-only mode. A hyphen followed by the number is appended to the root resource ID and to relative and same-server absolute references: `Patient/abc` becomes `Patient/abc-1` in folder `1`. External absolute references are unchanged. No FHIR resources are loaded into SQL during this operation.

The configured integration storage account is used for both input and output, and its identity needs read and write permissions. Rewrite requires exactly one SQL shard. Destination blob names must not collide with other inputs or outputs; existing destination blobs are overwritten. Each blob is published by a block-list commit only after its complete copy is staged. A processing job succeeds only after every copy has been committed; wait for the entire import job to report success before using its output. Retryable storage failures are retried with backoff until success or cancellation. A restart may rewrite copies already committed. Invalid JSON, missing resource IDs, and permanent storage errors fail the job. Source blobs must not change during the job; the rewrite worker does not check the ETag when reading. Blank lines are omitted. Suffix numbers must be nonnegative and distinct. Ensure resulting IDs respect the server's ID-length policy.

Rewrite stages blocks at approximately 8 MiB per suffix per active job; memory usage increases with the number of suffixes and concurrent jobs. Blob SDK retries handle individual block writes and commits; transient failures that remain after SDK retries restart the whole job with jittered exponential backoff. For high-throughput runs, start with fewer workers and monitor throughput and throttling before increasing concurrency. Blob write diagnostic logs can help identify concentrated throttling, but may incur additional costs and expose blob paths.

Example parameters (alongside the normal `inputFormat` and `input` parameters):

```json
{ "name": "rewriteContainerName", "valueString": "big-data" },
{ "name": "resourceIdSuffix", "valueInteger": 0 },
{ "name": "resourceIdSuffix", "valueInteger": 1 },
{ "name": "resourceIdSuffix", "valueInteger": 2 }
```

### Call $import

Make the REST call with ```POST``` method to ```<<FHIR service base URL>>/$import``` with the following required header fields, and [Parameters](http://hl7.org/fhir/parameters.html) resource in the body as described below.

As `$import` is an async operation, a **callback** link will be returned in the `Content-location` header of the response together with ```202-Accepted``` status code.

#### Header

```http
Prefer:respond-async
Content-Type:application/fhir+json
```

#### Body

| Parameter Name      | Description | Card. |  Accepted values |
| ----------- | ----------- | ----------- | ----------- |
| inputFormat      | String representing the name of the data source format. Currently only FHIR NDJSON files are supported. | 1..1 | ```application/fhir+ndjson``` |
| mode      | Import mode. | 0..1 | For initial import use ```InitialLoad``` mode value. For incremental import mode use ```IncrementalLoad``` mode value. If no mode value is provided, IncrementalLoad mode value is considered by default. |
| allowNegativeVersions | Allows FHIR server assigning negative versions for resource records with explicit lastUpdated value and no version specified when input does not fit in contiguous space of positive versions existing in the store. | 0..1 | To enable this feature pass true. By default it is false. |
| eventualConsistency | Allows FHIR server to create resource and its search parameters in multiple SQL transactions. This can substantially increase ingestion throughput, but might cause delays before resource will become fully searchable. | 0..1 | To enable this feature pass true. By default it is false, so resource and its search parameters are created in single SQL transaction (strong consistency). |
| processingUnitBytesToRead | Allows FHIR server to adjust number of bytes read in each processing unit. Default value is 10 MiB. This value might not be optimal for very large resources (>10 MiB). | 0..1 | For large resources (>10 MiB) provide value in bytes that is greater or equal to resource size. |
| input   | Details of the input files. | 1..* | A JSON array with 3 parts described in the table below. |

| Input part name   | Description | Card. |  Accepted values |
| ----------- | ----------- | ----------- | ----------- |
| type   |  Resource type of input file   | 0..1 |  Not required. In case when all resources in a file are of the same type, a value for [FHIR resource type](https://www.hl7.org/fhir/resourcelist.html) can be provided. |
| URL   |  Azure storage url of input file   | 1..1 | URL value of the input file that can't be modified. The URL must point to the storage account configured by `FhirServer__Operations__IntegrationDataStore__StorageAccountUri` or the standard blob endpoint derived from `FhirServer__Operations__IntegrationDataStore__StorageAccountConnection`. Custom `BlobEndpoint` connection-string overrides are not supported for import URL validation. |
| etag   |  Etag of the input file on Azure storage used to verify the file content has not changed. | 0..1 |  Etag value of the input file that can't be modified. |

**Sample request:**

```json
{
    "resourceType": "Parameters",
    "parameter": [
        {
            "name": "inputFormat",
            "valueString": "application/fhir+ndjson"
        },
        {
            "name": "mode",
            "valueString": "IncrementalLoad"
        },
        {
            "name": "allowNegativeVersions",
            "valueBoolean": true
        },
        {
            "name": "eventualConsistency",
            "valueBoolean": true
        },
        {
            "name": "processingUnitBytesToRead",
            "valueInteger": 100000000
        },
        {
            "name": "input",
            "part": [
                {
                    "name": "url",
                    "valueUri": "https://example.blob.core.windows.net/resources/abc.ndjson"
                }
            ]
        },
        {
            "name": "input",
            "part": [
                {
                    "name": "url",
                    "valueUri": "https://example.blob.core.windows.net/resources/xyz.ndjson"
                },
                {
                    "name": "etag",
                    "valueUri": "0x8D92A7342657F4F"
                }
            ]
        },
        {
            "name": "input",
            "part": [
                {
                    "name": "type",
                    "valueString": "CarePlan"
                },
                {
                    "name": "url",
                    "valueUri": "https://example.blob.core.windows.net/resources/CarePlan.ndjson"
                }
            ]
        }
    ]
}
```

### Check import status

Make the REST call with the ```GET``` method to the **callback** link returned in the previous step. You can interpret the response using the following table:

| Response code      | Reponse body |Description |
| ----------- | -----------  |-----------  |
| 202 Accepted | |The operation is still running.|
| 200 OK |The response body does not contain any error.url entry|All resources were imported successfully.|
| 200 OK |The response body contains some error.url entry|Error occurred while importing some of the resources. See the files located at error.url for the details. Rest of the resources were imported successfully.|
| Other||A fatal error occurred and the operation has stopped. Successfully imported resources have not been rolled back. For more information, see the [Troubleshooting](#troubleshooting) section.|

Below are some of the important fields in the response body:
| Field | Description |
| ----------- | ----------- |
|transactionTime|Start time of the bulk import operation.|
|output.count|Count of resources that were successfully imported|
|error.count|Count of resources that were not imported due to some error|
|error.url|URL of the file containing details of the error. Each error.url is unique to an input URL. |

**Sample response:**

```json
{
    "transactionTime": "2021-07-16T06:46:52.3873388+00:00",
    "request": "https://importperf.azurewebsites.net/$Import",
    "output": [
        {
            "type": "null",
            "count": 10000,
            "inputUrl": "https://example.blob.core.windows.net/resources/abc.ndjson"
        },
        {
            "type": "null",
            "count": 100,
            "inputUrl": "https://example.blob.core.windows.net/resources/xyz.ndjson"
        },
        {
            "type": "CarePlan",
            "count": 199949,
            "inputUrl": "https://example.blob.core.windows.net/resources/CarePlan.ndjson"
        }
    ],
    "error": [
        { 
        "type": "OperationOutcome",
        "count": 51,
        "inputUrl": "https://example.blob.core.windows.net/resources/CarePlan.ndjson",
        "url": "https://example.blob.core.windows.net/fhirlogs/CarePlan06b88c6933a34c7c83cb18b7dd6ae3d8.ndjson"
        }
    ]
}
```

## Troubleshooting

Below are some errors you may encounter:

### 200 OK, but error URL in response

**Behavior:** Import operation succeeds and returns ```200 OK```. However, `error.url` are present in the response body. Files present at the `error.url` location contains JSON fragments like in the example below:

```json
{
    "resourceType": "OperationOutcome",
    "issue": [
        {
            "severity": "error",
            "details": {
                "text": "Given conditional reference '{0}' does not resolve to a resource."
            },
                "diagnostics": "Failed to process resource at line: {0} with stream start offset: {1}"
        }
    ]
}
```

**Cause:** NDJSON files contain resources with conditional references, which is currently not supported by $import.

**Solution:** Replace the conditional references to normal references in the NDJSON files.

### 400 Bad Request

**Behavior:** Import operation failed and ```400 Bad Request``` is returned. Response body has this content:

```json
{
    "resourceType": "OperationOutcome",
    "id": "13876ec9-3170-4525-87ec-9e165052d70d",
    "issue": [
        {
            "severity": "error",
            "code": "processing",
            "diagnostics": "import operation failed for reason: No such host is known. (example.blob.core.windows.net:443)"
        }
    ]
}
```

**Solution:** Verify the link to Azure storage for correctness. Check the network and firewall settings to make sure that the FHIR server is able to access the storage. If your service is in a VNet, ensure that the storage is in the same VNet or in a VNet that has peering with the FHIR service VNet.

### 403 Forbidden

**Behavior:** Import operation failed and ```403 Forbidden``` is returned. The response body has the following content:

```json
{
    "resourceType": "OperationOutcome",
    "id": "bd545acc-af5d-42d5-82c3-280459125033",
    "issue": [
        {
            "severity": "error",
            "code": "processing",
            "diagnostics": "import operation failed for reason: Server failed to authenticate the request. Make sure the value of Authorization header is formed correctly including the signature."
        }
    ]
}
```

**Cause:** We use managed identity for source storage auth. This error may be caused by a missing or wrong role assignment.

**Solution:** Assign _Storage Blob Data Contributor_ role to the FHIR server following [the RBAC guide.](https://docs.microsoft.com/en-us/azure/role-based-access-control/role-assignments-portal?tabs=current)

### 500 Internal Server Error

**Behavior:** Import operation failed and ```500 Internal Server Error``` is returned. Response body has this content:

```json
{
    "resourceType": "OperationOutcome",
    "id": "0d0f007d-9e8e-444e-89ed-7458377d7889",
    "issue": [
        {
            "severity": "error",
            "code": "processing",
            "diagnostics": "import operation failed for reason: The database '****' has reached its size quota. Partition or delete data, drop indexes, or consult the documentation for possible resolutions."
        }
    ]
}
```

**Cause:** SQL server disk is exhausted

**Solution:** Ensure that the storage available on your Azure SQL is at least 3 times that of the sum of your NDJSON files.

## Best practices and tips for increasing throughput

1. Deploy the FHIR server, SQL Server database, and the storage account in the same region to avoid data movement across regions.
1. The optimal NDJSON file size for import is >=50MB (or >=20K resources, no upper limit). Consider combining smaller files together.
1. For optimal performance total size of files in single import should be large (>=100GB or >=100M resources, no upper limit). 
1. Though multiple parallel imports are supported, best performance can be achieved for single import with the same payload as in multiple parallel imports.
1. There is no limit on number of files in single import (tested with 50K files). Small number of files (up to single file) is preferred. 
1. If you find that LOG IO percentage or CPU percentage are very high during the import, upgrade your database tier.
1. Scale out to increase parallelism:
    1. Increase the number of machines in the app service plan.
    2. Ensure the number of tasks each machine is allowed to run is 2 per each v-core on the machine. You can check number of tasks running with TaskHosting__MaxRunningTaskCount setting.
    3. Save changes to the configuration and restart the app.
1. Besides scaling out, you can also scale up each machine. For more information, see [Scale up an app](https://docs.microsoft.com/en-us/azure/app-service/manage-scale-up) to achieve this. In general, the P3V2 machine is enough for most of the scenarios.
