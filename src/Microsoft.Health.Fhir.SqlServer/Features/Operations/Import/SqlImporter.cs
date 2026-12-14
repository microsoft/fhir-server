// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using EnsureThat;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Features.Operations;
using Microsoft.Health.Fhir.Core.Features.Operations.Import;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.SqlServer.Features.Storage;

namespace Microsoft.Health.Fhir.SqlServer.Features.Operations.Import
{
    internal class SqlImporter : IImporter
    {
        private readonly SqlServerFhirDataStore _store;
        private readonly SqlServerFhirModel _model;
        private readonly ImportJobConfiguration _importTaskConfiguration;
        private readonly ILogger<SqlImporter> _logger;

        public SqlImporter(
            SqlServerFhirDataStore store,
            SqlServerFhirModel model,
            IOptions<OperationsConfiguration> operationsConfig,
            ILogger<SqlImporter> logger)
        {
            _store = EnsureArg.IsNotNull(store, nameof(store));
            _model = EnsureArg.IsNotNull(model, nameof(model));
            _importTaskConfiguration = EnsureArg.IsNotNull(operationsConfig, nameof(operationsConfig)).Value.Import;
            _logger = EnsureArg.IsNotNull(logger, nameof(logger));
        }

        public async Task<ImportProcessingProgress> Import(Channel<ImportResource> inputChannel, IImportErrorStore importErrorStore, ImportMode importMode, bool allowNegativeVersions, bool eventualConsistency, int shardId, CancellationToken cancellationToken)
        {
            try
            {
                _logger.LogInformation("Starting import to SQL data store...");

                await _model.EnsureInitialized();
                cancellationToken.ThrowIfCancellationRequested();
                byte numberOfShards = _store.GetNumberOfShards();

                long succeededCount = 0;
                long processedBytes = 0;
                long? databaseMilliseconds = 0;
                long currentIndex = -1;
                var errors = new List<string>();
                var overlongReferenceIds = new List<OverlongReferenceIdCount>();
                var resourceBatch = new List<ImportResource>();
                await foreach (ImportResource resource in inputChannel.Reader.ReadAllAsync(cancellationToken))
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    currentIndex = resource.Index;

                    resourceBatch.Add(resource);
                    if (resourceBatch.Count < _importTaskConfiguration.TransactionSize)
                    {
                        continue;
                    }

                    var resultInt = await ImportResourcesInBuffer(resourceBatch, errors, overlongReferenceIds, importMode, allowNegativeVersions, eventualConsistency, numberOfShards, shardId, cancellationToken);
                    succeededCount += resultInt.LoadedCount;
                    processedBytes += resultInt.ProcessedBytes;
                    databaseMilliseconds += resultInt.DatabaseMilliseconds;
                }

                var result = await ImportResourcesInBuffer(resourceBatch, errors, overlongReferenceIds, importMode, allowNegativeVersions, eventualConsistency, numberOfShards, shardId, cancellationToken);
                succeededCount += result.LoadedCount;
                processedBytes += result.ProcessedBytes;
                databaseMilliseconds += result.DatabaseMilliseconds;

                ImportProcessingProgress progress = await UploadImportErrorsAsync(importErrorStore, succeededCount, errors.Count, errors.ToArray(), currentIndex, processedBytes, databaseMilliseconds, cancellationToken);
                OverlongReferenceIdCount.Merge(progress.OverlongReferenceIds, overlongReferenceIds);
                return progress;
            }
            finally
            {
                _logger.LogInformation("Import to SQL data store completed.");
            }
        }

        private async Task<(long LoadedCount, long ProcessedBytes, long? DatabaseMilliseconds)> ImportResourcesInBuffer(List<ImportResource> resources, List<string> errors, List<OverlongReferenceIdCount> overlongReferenceIds, ImportMode importMode, bool allowNegativeVersions, bool eventualConsistency, byte numberOfShards, int shardId, CancellationToken cancellationToken)
        {
            if (shardId == 0)
            {
                errors.AddRange(resources.Where(r => !string.IsNullOrEmpty(r.ImportError)).Select(r => r.ImportError));
            }

            var shardResources = resources
                .Where(r => string.IsNullOrEmpty(r.ImportError))
                .Where(r => SqlStoreClient.GetShardletId(r.ResourceWrapper.ResourceId) % numberOfShards == shardId)
                .ToList();

            long loadedCount = 0;
            long? databaseMilliseconds = 0;
            if (shardResources.Count > 0)
            {
                var importResult = await _store.ForShard(shardId).ImportResourcesAsync(shardResources, importMode, allowNegativeVersions, eventualConsistency, cancellationToken);
                errors.AddRange(importResult.Errors);
                OverlongReferenceIdCount.Merge(overlongReferenceIds, importResult.OverlongReferenceIds);
                loadedCount = shardResources.Count - importResult.Errors.Count;
                databaseMilliseconds = importResult.DatabaseMilliseconds;
            }

            var totalBytes = shardId == 0 ? resources.Sum(_ => (long)_.Length) : 0;
            resources.Clear();
            return (loadedCount, totalBytes, databaseMilliseconds);
        }

        private async Task<ImportProcessingProgress> UploadImportErrorsAsync(IImportErrorStore importErrorStore, long succeededCount, long failedCount, string[] importErrors, long lastIndex, long processedBytes, long? databaseMilliseconds, CancellationToken cancellationToken)
        {
            try
            {
                await importErrorStore.UploadErrorsAsync(importErrors, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to upload error logs.");
                throw;
            }

            var progress = new ImportProcessingProgress();
            progress.SucceededResources = succeededCount;
            progress.FailedResources = failedCount;
            progress.ProcessedBytes = processedBytes;
            progress.CurrentIndex = lastIndex + 1;
            progress.DatabaseMilliseconds = databaseMilliseconds;

            return progress;
        }
    }
}
