// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Health.Fhir.Core.Features.Operations.Import;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.SqlServer.Features.Schema.Model;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;

namespace Microsoft.Health.Fhir.SqlServer.Features.Sharding
{
    /// <summary>
    /// An <see cref="IShardStore"/> over one database's <see cref="SqlServerFhirDataStore"/> and sharding procedures.
    /// </summary>
    internal sealed class SqlShardStore : IShardStore
    {
        private const int MaxTimeoutRetries = 3;

        // The references of a page of resources. The seek on the clustered index (one per surrogate id) is pinned: compiled for
        // some JSON lengths, the optimizer chose a scan of the whole type's partition of IXU_ReferenceResourceId_..., which took
        // over a minute on a large shard.
        private const string ReferencesBySurrogateIdFromSql = @"
FROM OPENJSON(@SurrogateIds) WITH (value bigint '$') s
     JOIN dbo.ReferenceSearchParam r WITH (FORCESEEK(IXC_ReferenceSearchParam(ResourceTypeId, ResourceSurrogateId)))
       ON r.ResourceTypeId = @ResourceTypeId AND r.ResourceSurrogateId = s.value
WHERE r.SearchParamId IN (SELECT value FROM OPENJSON(@SearchParamIds) WITH (value smallint '$'))
  AND r.ReferenceResourceTypeId IS NOT NULL";

        private const string ReferenceTargetsSql = "SELECT DISTINCT r.ReferenceResourceTypeId, r.ReferenceResourceId" + ReferencesBySurrogateIdFromSql;

        private const string ReferencesSql = "SELECT DISTINCT r.ResourceSurrogateId, r.ReferenceResourceTypeId, r.ReferenceResourceId" + ReferencesBySurrogateIdFromSql;

        private readonly SqlServerFhirDataStore _dataStore;
        private readonly ISqlRetryService _sqlRetryService;
        private readonly ISqlServerFhirModel _model;
        private readonly Func<ISearchService> _searchService;
        private readonly ILogger _logger;

        internal SqlShardStore(short shardId, SqlServerFhirDataStore dataStore, ISqlRetryService sqlRetryService, ISqlServerFhirModel model, Func<ISearchService> searchService, ILogger logger)
        {
            ShardId = shardId;
            _dataStore = EnsureArg.IsNotNull(dataStore, nameof(dataStore));
            _sqlRetryService = EnsureArg.IsNotNull(sqlRetryService, nameof(sqlRetryService));
            _model = EnsureArg.IsNotNull(model, nameof(model));
            _searchService = EnsureArg.IsNotNull(searchService, nameof(searchService));
            _logger = EnsureArg.IsNotNull(logger, nameof(logger));
        }

        public short ShardId { get; }

        public Func<ResourceWrapper, short?> BucketIdProvider
        {
            set => _dataStore.BucketIdProvider = value;
        }

        internal SqlServerFhirDataStore DataStore => _dataStore;

        /// <summary>
        /// Gets or sets the pause before a routing-row command that hit an execution timeout is rerun.
        /// </summary>
        internal TimeSpan TimeoutRetryDelay { get; set; } = TimeSpan.FromSeconds(5);

        public Task<MergeOutcome> MergeAsync(IReadOnlyList<ResourceWrapperOperation> resources, MergeOptions mergeOptions, CancellationToken cancellationToken)
            => _dataStore.MergeAsync(resources, mergeOptions, cancellationToken);

        public Task<MergeOutcome> MergeInTransactionAsync(IReadOnlyList<ResourceWrapperOperation> resources, MergeOptions mergeOptions, ICrossShardTransaction transaction, CancellationToken cancellationToken)
        {
            EnsureArg.IsNotNull(transaction, nameof(transaction));
            return _dataStore.MergeInTransactionAsync(
                resources,
                mergeOptions,
                ct => transaction.GetConnectionAsync(ShardId, ct),
                (transactionId, stopHeartbeat) => CompleteAfter(transaction, transactionId, stopHeartbeat),
                cancellationToken);
        }

        /// <summary>
        /// Completes the merge's dbo.Transactions row outside the cross-shard transaction, once that transaction ends (ADR 2611
        /// section 5 step 3), and keeps its heartbeat running until then. If the outcome is in doubt, neither runs; the shard's
        /// transaction watchdog times the row out and rolls it forward from whatever committed.
        /// </summary>
        private void CompleteAfter(ICrossShardTransaction transaction, long transactionId, Action stopHeartbeat)
        {
            transaction.OnCommitted(ct => _dataStore.StoreClient.MergeResourcesCommitTransactionAsync(transactionId, null, ct));
            transaction.OnRolledBack(ct => _dataStore.StoreClient.MergeResourcesCommitTransactionAsync(transactionId, "The cross-shard transaction rolled back.", ct));
            transaction.OnEnded(stopHeartbeat);
        }

        public Task MergeReplicaAsync(IReadOnlyList<ResourceWrapper> resources, CancellationToken cancellationToken)
            => _dataStore.MergeReplicaAsync(resources, cancellationToken);

        public async Task<ShardImportResult> ImportResourcesAsync(IReadOnlyList<ImportResource> resources, ImportMode importMode, bool allowNegativeVersions, bool eventualConsistency, CancellationToken cancellationToken)
        {
            var result = await _dataStore.ImportResourcesAsync(resources, importMode, allowNegativeVersions, eventualConsistency, cancellationToken);
            return new ShardImportResult(result.Errors, result.DatabaseMilliseconds, result.OverlongReferenceIds, result.Loaded);
        }

        public Task<IReadOnlyList<ResourceWrapper>> GetAsync(IReadOnlyList<ResourceKey> keys, CancellationToken cancellationToken)
            => _dataStore.GetAsync(keys, cancellationToken);

        public Task HardDeleteAsync(ResourceKey key, bool keepCurrentVersion, bool allowPartialSuccess, CancellationToken cancellationToken)
            => _dataStore.HardDeleteAsync(key, keepCurrentVersion, allowPartialSuccess, cancellationToken);

        public Task<IReadOnlyList<string>> BulkUpdateSearchParameterIndicesAsync(IReadOnlyCollection<ResourceWrapper> resources, CancellationToken cancellationToken)
            => _dataStore.BulkUpdateSearchParameterIndicesAsync(resources, cancellationToken);

        public async Task<IReadOnlyList<ResourceLocatorEntry>> PutResourceLocatorsAsync(IReadOnlyList<ResourceLocatorEntry> locators, CancellationToken cancellationToken)
        {
            if (locators.Count == 0)
            {
                return Array.Empty<ResourceLocatorEntry>();
            }

            using var cmd = new SqlCommand("dbo.PutResourceLocators") { CommandType = CommandType.StoredProcedure };
            new ResourceLocatorListTableValuedParameterDefinition("@Locators").AddParameter(
                cmd.Parameters,
                locators.DistinctBy(l => (l.ResourceType, l.ResourceId)).Select(l => new ResourceLocatorListRow(_model.GetResourceTypeId(l.ResourceType), l.ResourceId, l.Bucket)));

            // Insert-if-absent returning the effective rows: a rerun after a committed attempt returns the same placement.
            return await RetryTimeoutsAsync("PutResourceLocators", () => cmd.ExecuteReaderAsync(_sqlRetryService, ReadLocator, _logger, cancellationToken), cancellationToken);
        }

        public async Task<IReadOnlyList<ResourceLocatorEntry>> GetResourceLocatorsAsync(IReadOnlyList<ShardResourceKey> keys, CancellationToken cancellationToken)
        {
            if (keys.Count == 0)
            {
                return Array.Empty<ResourceLocatorEntry>();
            }

            using var cmd = new SqlCommand("dbo.GetResourceLocators") { CommandType = CommandType.StoredProcedure };
            AddResourceKeys(cmd, keys);
            return await RetryTimeoutsAsync("GetResourceLocators", () => cmd.ExecuteReaderAsync(_sqlRetryService, ReadLocator, _logger, cancellationToken), cancellationToken);
        }

        public async Task<ResourceLocatorReservation> ReserveResourceLocatorsAsync(IReadOnlyList<ShardResourceKey> keys, IReadOnlyList<ResourceLocatorEntry> placements, CancellationToken cancellationToken)
        {
            if (placements.Count == 0)
            {
                IReadOnlyList<ResourceLocatorEntry> found = await GetResourceLocatorsAsync(keys, cancellationToken);
                return new ResourceLocatorReservation(found, Array.Empty<ResourceLocatorEntry>());
            }

            // One round trip: the locators that existed before this batch, then the effective locators of the placements. A rerun
            // after a lost response reports the reserved locators as existing, which only makes the write skip its first-write paths.
            using var cmd = new SqlCommand("EXEC dbo.GetResourceLocators @ResourceKeys = @ResourceKeys\r\nEXEC dbo.PutResourceLocators @Locators = @Locators");
            AddResourceKeys(cmd, keys.Concat(placements.Select(p => new ShardResourceKey(p.ResourceType, p.ResourceId))).ToList());
            new ResourceLocatorListTableValuedParameterDefinition("@Locators").AddParameter(
                cmd.Parameters,
                placements.DistinctBy(l => (l.ResourceType, l.ResourceId)).Select(l => new ResourceLocatorListRow(_model.GetResourceTypeId(l.ResourceType), l.ResourceId, l.Bucket)));

            ResourceLocatorReservation result = default;
            await RetryTimeoutsAsync(
                "ReserveResourceLocators",
                () => _sqlRetryService.ExecuteSql(
                    cmd,
                    async (sql, ct) =>
                    {
                        var existing = new List<ResourceLocatorEntry>();
                        var effective = new List<ResourceLocatorEntry>();
                        using SqlDataReader reader = await sql.ExecuteReaderAsync(ct);
                        while (await reader.ReadAsync(ct))
                        {
                            existing.Add(ReadLocator(reader));
                        }

                        await reader.NextResultAsync(ct);
                        while (await reader.ReadAsync(ct))
                        {
                            effective.Add(ReadLocator(reader));
                        }

                        result = new ResourceLocatorReservation(existing, effective);
                    },
                    _logger,
                    null,
                    cancellationToken,
                    isReadOnly: false),
                cancellationToken);

            return result;
        }

        public async Task DeleteResourceLocatorsAsync(IReadOnlyList<ShardResourceKey> keys, CancellationToken cancellationToken)
        {
            if (keys.Count == 0)
            {
                return;
            }

            using var cmd = new SqlCommand("dbo.DeleteResourceLocators") { CommandType = CommandType.StoredProcedure };
            AddResourceKeys(cmd, keys);
            await RetryTimeoutsAsync("DeleteResourceLocators", () => cmd.ExecuteNonQueryAsync(_sqlRetryService, _logger, cancellationToken), cancellationToken);
        }

        public async Task<IReadOnlyList<ResourceLocatorEntry>> ReplaceResourceLocatorsAsync(IReadOnlyList<ResourceLocatorReplacement> replacements, CancellationToken cancellationToken)
        {
            if (replacements.Count == 0)
            {
                return Array.Empty<ResourceLocatorEntry>();
            }

            // The batch is idempotent, so the retry service can rerun it. ResourceId takes the table's case-sensitive collation.
            using var cmd = new SqlCommand(
                @"SET XACT_ABORT ON
DECLARE @R TABLE (ResourceTypeId smallint NOT NULL, ResourceId varchar(128) COLLATE Latin1_General_100_CS_AS NOT NULL, ExpectedBucket smallint NOT NULL, NewBucket smallint NOT NULL, PRIMARY KEY (ResourceTypeId, ResourceId))
INSERT INTO @R SELECT ResourceTypeId, ResourceId, ExpectedBucket, NewBucket
FROM OPENJSON(@Replacements) WITH (ResourceTypeId smallint '$.t', ResourceId varchar(128) '$.i', ExpectedBucket smallint '$.e', NewBucket smallint '$.n')
BEGIN TRANSACTION
UPDATE L SET Bucket = R.NewBucket, LastWriteDate = getUTCdate()
FROM dbo.ResourceLocator L
JOIN @R R ON R.ResourceTypeId = L.ResourceTypeId AND R.ResourceId = L.ResourceId AND R.ExpectedBucket = L.Bucket
INSERT INTO dbo.ResourceLocator (ResourceTypeId, ResourceId, Bucket)
SELECT ResourceTypeId, ResourceId, NewBucket
FROM @R R
WHERE NOT EXISTS (SELECT * FROM dbo.ResourceLocator L WITH (UPDLOCK, HOLDLOCK) WHERE L.ResourceTypeId = R.ResourceTypeId AND L.ResourceId = R.ResourceId)
COMMIT TRANSACTION
SELECT L.ResourceTypeId, L.ResourceId, L.Bucket
FROM dbo.ResourceLocator L
JOIN @R R ON R.ResourceTypeId = L.ResourceTypeId AND R.ResourceId = L.ResourceId");
            cmd.Parameters.AddWithValue(
                "@Replacements",
                JsonSerializer.Serialize(replacements
                    .DistinctBy(r => (r.ResourceType, r.ResourceId))
                    .Select(r => new { t = _model.GetResourceTypeId(r.ResourceType), i = r.ResourceId, e = r.ExpectedBucket, n = r.NewBucket })));
            return await RetryTimeoutsAsync("ReplaceResourceLocators", () => cmd.ExecuteReaderAsync(_sqlRetryService, ReadLocator, _logger, cancellationToken), cancellationToken);
        }

        public async Task PutCompartmentPointersAsync(IReadOnlyList<CompartmentPointerEntry> pointers, CancellationToken cancellationToken)
        {
            if (pointers.Count == 0)
            {
                return;
            }

            // Insert-if-absent, so a rerun after a committed attempt changes nothing.
            using var cmd = new SqlCommand("dbo.PutCompartmentPointers") { CommandType = CommandType.StoredProcedure };
            AddPointers(cmd, pointers);
            await RetryTimeoutsAsync("PutCompartmentPointers", () => cmd.ExecuteNonQueryAsync(_sqlRetryService, _logger, cancellationToken), cancellationToken);
        }

        public async Task DeleteCompartmentPointersAsync(IReadOnlyList<CompartmentPointerEntry> pointers, CancellationToken cancellationToken)
        {
            if (pointers.Count == 0)
            {
                return;
            }

            using var cmd = new SqlCommand("dbo.DeleteCompartmentPointers") { CommandType = CommandType.StoredProcedure };
            AddPointers(cmd, pointers);
            await RetryTimeoutsAsync("DeleteCompartmentPointers", () => cmd.ExecuteNonQueryAsync(_sqlRetryService, _logger, cancellationToken), cancellationToken);
        }

        public async Task<IReadOnlyList<CompartmentPointerEntry>> GetCompartmentPointersAsync(string patientId, string resourceType, CancellationToken cancellationToken)
        {
            EnsureArg.IsNotNullOrEmpty(patientId, nameof(patientId));

            using var cmd = new SqlCommand("dbo.GetCompartmentPointers") { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("@PatientId", patientId);
            cmd.Parameters.AddWithValue("@ResourceTypeId", resourceType == null ? DBNull.Value : _model.GetResourceTypeId(resourceType));
            return await cmd.ExecuteReaderAsync(
                _sqlRetryService,
                reader => new CompartmentPointerEntry(reader.GetString(0), _model.GetResourceTypeName(reader.GetInt16(1)), reader.GetString(2), reader.GetInt16(3)),
                _logger,
                cancellationToken,
                isReadOnly: true);
        }

        public async Task<IReadOnlyList<ScannedRow<ResourceLocatorEntry>>> ScanResourceLocatorsAsync(ResourceLocatorEntry? after, int count, int minAgeSeconds, CancellationToken cancellationToken)
        {
            // Each branch seeks the clustered key past the cursor; an OR of the two would scan. Age is not filtered, so the work
            // of a page is bounded by its row count, not by how many young rows lie between aged ones.
            using var cmd = new SqlCommand(
                @"DECLARE @Cutoff datetime = dateadd(second, -@MinAgeSec, getUTCdate())
SELECT TOP (@Count) ResourceTypeId, ResourceId, Bucket, CASE WHEN LastWriteDate < @Cutoff THEN 1 ELSE 0 END
FROM (SELECT TOP (@Count) ResourceTypeId, ResourceId, Bucket, LastWriteDate FROM dbo.ResourceLocator WHERE ResourceTypeId = @TypeId AND ResourceId > @Id ORDER BY ResourceTypeId, ResourceId
      UNION ALL
      SELECT TOP (@Count) ResourceTypeId, ResourceId, Bucket, LastWriteDate FROM dbo.ResourceLocator WHERE ResourceTypeId > @TypeId ORDER BY ResourceTypeId, ResourceId
     ) A
ORDER BY ResourceTypeId, ResourceId");
            cmd.Parameters.AddWithValue("@Count", count);
            cmd.Parameters.AddWithValue("@MinAgeSec", minAgeSeconds);
            cmd.Parameters.Add("@TypeId", SqlDbType.SmallInt).Value = after == null ? (short)-1 : _model.GetResourceTypeId(after.Value.ResourceType);
            cmd.Parameters.Add("@Id", SqlDbType.VarChar, 128).Value = after?.ResourceId ?? string.Empty;
            return await cmd.ExecuteReaderAsync(
                _sqlRetryService,
                reader => new ScannedRow<ResourceLocatorEntry>(ReadLocator(reader), reader.GetInt32(3) == 1),
                _logger,
                cancellationToken,
                isReadOnly: true);
        }

        public async Task DeleteAgedResourceLocatorsAsync(IReadOnlyList<ShardResourceKey> keys, int minAgeSeconds, CancellationToken cancellationToken)
        {
            if (keys.Count == 0)
            {
                return;
            }

            using var cmd = new SqlCommand("dbo.DeleteResourceLocators") { CommandType = CommandType.StoredProcedure };
            AddResourceKeys(cmd, keys);
            cmd.Parameters.AddWithValue("@GracePeriodSec", minAgeSeconds);
            await cmd.ExecuteNonQueryAsync(_sqlRetryService, _logger, cancellationToken);
        }

        public async Task<IReadOnlyList<ScannedRow<CompartmentPointerEntry>>> ScanCompartmentPointersAsync(CompartmentPointerEntry? after, int count, int minAgeSeconds, CancellationToken cancellationToken)
        {
            using var cmd = new SqlCommand(
                @"DECLARE @Cutoff datetime = dateadd(second, -@MinAgeSec, getUTCdate())
SELECT TOP (@Count) PatientId, ResourceTypeId, ResourceId, HomeBucket, CASE WHEN LastWriteDate < @Cutoff THEN 1 ELSE 0 END
FROM (SELECT TOP (@Count) PatientId, ResourceTypeId, ResourceId, HomeBucket, LastWriteDate FROM dbo.CompartmentPointer WHERE PatientId = @PatientId AND ResourceTypeId = @TypeId AND ResourceId > @Id ORDER BY PatientId, ResourceTypeId, ResourceId
      UNION ALL
      SELECT TOP (@Count) PatientId, ResourceTypeId, ResourceId, HomeBucket, LastWriteDate FROM dbo.CompartmentPointer WHERE PatientId = @PatientId AND ResourceTypeId > @TypeId ORDER BY PatientId, ResourceTypeId, ResourceId
      UNION ALL
      SELECT TOP (@Count) PatientId, ResourceTypeId, ResourceId, HomeBucket, LastWriteDate FROM dbo.CompartmentPointer WHERE PatientId > @PatientId ORDER BY PatientId, ResourceTypeId, ResourceId
     ) A
ORDER BY PatientId, ResourceTypeId, ResourceId");
            cmd.Parameters.AddWithValue("@Count", count);
            cmd.Parameters.AddWithValue("@MinAgeSec", minAgeSeconds);
            cmd.Parameters.Add("@PatientId", SqlDbType.VarChar, 128).Value = after?.PatientId ?? string.Empty;
            cmd.Parameters.Add("@TypeId", SqlDbType.SmallInt).Value = after == null ? (short)-1 : _model.GetResourceTypeId(after.Value.ResourceType);
            cmd.Parameters.Add("@Id", SqlDbType.VarChar, 128).Value = after?.ResourceId ?? string.Empty;
            return await cmd.ExecuteReaderAsync(
                _sqlRetryService,
                reader => new ScannedRow<CompartmentPointerEntry>(
                    new CompartmentPointerEntry(reader.GetString(0), _model.GetResourceTypeName(reader.GetInt16(1)), reader.GetString(2), reader.GetInt16(3)),
                    reader.GetInt32(4) == 1),
                _logger,
                cancellationToken,
                isReadOnly: true);
        }

        public async Task DeleteAgedCompartmentPointersAsync(IReadOnlyList<CompartmentPointerEntry> pointers, int minAgeSeconds, CancellationToken cancellationToken)
        {
            if (pointers.Count == 0)
            {
                return;
            }

            using var cmd = new SqlCommand("dbo.DeleteCompartmentPointers") { CommandType = CommandType.StoredProcedure };
            AddPointers(cmd, pointers);
            cmd.Parameters.AddWithValue("@GracePeriodSec", minAgeSeconds);
            await cmd.ExecuteNonQueryAsync(_sqlRetryService, _logger, cancellationToken);
        }

        public async Task<string> GetParameterTextAsync(string id, CancellationToken cancellationToken)
        {
            EnsureArg.IsNotNullOrEmpty(id, nameof(id));

            using var cmd = new SqlCommand("SELECT Char FROM dbo.Parameters WHERE Id = @Id");
            cmd.Parameters.Add("@Id", SqlDbType.VarChar, 100).Value = id;
            IReadOnlyList<string> values = await cmd.ExecuteReaderAsync(_sqlRetryService, reader => reader.IsDBNull(0) ? null : reader.GetString(0), _logger, cancellationToken);
            return values.Count == 0 ? null : values[0];
        }

        public async Task SetParameterTextAsync(string id, string text, CancellationToken cancellationToken)
        {
            EnsureArg.IsNotNullOrEmpty(id, nameof(id));

            using var cmd = new SqlCommand(
                @"UPDATE dbo.Parameters SET Char = @Text, UpdatedDate = getUTCdate() WHERE Id = @Id
IF @@rowcount = 0 INSERT INTO dbo.Parameters (Id, Char, UpdatedDate) SELECT @Id, @Text, getUTCdate()");
            cmd.Parameters.Add("@Id", SqlDbType.VarChar, 100).Value = id;
            cmd.Parameters.Add("@Text", SqlDbType.VarChar, 4000).Value = (object)text ?? DBNull.Value;
            await cmd.ExecuteNonQueryAsync(_sqlRetryService, _logger, cancellationToken);
        }

        public async Task<IReadOnlyList<ShardResourceKey>> GetExistingResourceKeysAsync(IReadOnlyList<ShardResourceKey> keys, CancellationToken cancellationToken)
        {
            if (keys.Count == 0)
            {
                return Array.Empty<ShardResourceKey>();
            }

            using var cmd = new SqlCommand(
                @"SELECT K.ResourceTypeId, K.ResourceId
FROM @ResourceKeys K
WHERE EXISTS (SELECT * FROM dbo.Resource R WHERE R.ResourceTypeId = K.ResourceTypeId AND R.ResourceId = K.ResourceId)");
            AddResourceKeys(cmd, keys);
            return await cmd.ExecuteReaderAsync(
                _sqlRetryService,
                reader => new ShardResourceKey(_model.GetResourceTypeName(reader.GetInt16(0)), reader.GetString(1)),
                _logger,
                cancellationToken,
                isReadOnly: true);
        }

        public async Task<IReadOnlyList<PatientReferenceEntry>> GetPatientReferencesAsync(IReadOnlyList<ShardResourceKey> keys, CancellationToken cancellationToken)
        {
            if (keys.Count == 0)
            {
                return Array.Empty<PatientReferenceEntry>();
            }

            using var cmd = new SqlCommand("dbo.GetPatientReferences") { CommandType = CommandType.StoredProcedure };
            AddResourceKeys(cmd, keys);
            cmd.Parameters.AddWithValue("@PatientResourceTypeId", _model.GetResourceTypeId(KnownResourceTypes.Patient));
            return await RetryTimeoutsAsync(
                "GetPatientReferences",
                () => cmd.ExecuteReaderAsync(
                    _sqlRetryService,
                    reader => new PatientReferenceEntry(new ShardResourceKey(_model.GetResourceTypeName(reader.GetInt16(0)), reader.GetString(1)), reader.GetString(3)),
                    _logger,
                    cancellationToken),
                cancellationToken);
        }

        public async Task<IReadOnlyList<ShardResourceKey>> GetReferenceTargetsAsync(string resourceType, IReadOnlyCollection<long> surrogateIds, IReadOnlyCollection<Uri> searchParameterUrls, CancellationToken cancellationToken)
        {
            if (surrogateIds.Count == 0 || searchParameterUrls.Count == 0)
            {
                return Array.Empty<ShardResourceKey>();
            }

            using var cmd = new SqlCommand(ReferenceTargetsSql);
            AddReferenceLookupParameters(cmd, resourceType, surrogateIds, searchParameterUrls);
            return await cmd.ExecuteReaderAsync(
                _sqlRetryService,
                reader => new ShardResourceKey(_model.GetResourceTypeName(reader.GetInt16(0)), reader.GetString(1)),
                _logger,
                cancellationToken,
                isReadOnly: true);
        }

        public async Task<IReadOnlyList<(long SurrogateId, ShardResourceKey Target)>> GetReferencesAsync(string resourceType, IReadOnlyCollection<long> surrogateIds, IReadOnlyCollection<Uri> searchParameterUrls, CancellationToken cancellationToken)
        {
            if (surrogateIds.Count == 0 || searchParameterUrls.Count == 0)
            {
                return Array.Empty<(long, ShardResourceKey)>();
            }

            using var cmd = new SqlCommand(ReferencesSql);
            AddReferenceLookupParameters(cmd, resourceType, surrogateIds, searchParameterUrls);
            return await cmd.ExecuteReaderAsync(
                _sqlRetryService,
                reader => (reader.GetInt64(0), new ShardResourceKey(_model.GetResourceTypeName(reader.GetInt16(1)), reader.GetString(2))),
                _logger,
                cancellationToken,
                isReadOnly: true);
        }

        private void AddReferenceLookupParameters(SqlCommand cmd, string resourceType, IReadOnlyCollection<long> surrogateIds, IReadOnlyCollection<Uri> searchParameterUrls)
        {
            // Fixed parameter types, so every page size shares one plan.
            cmd.Parameters.Add("@ResourceTypeId", SqlDbType.SmallInt).Value = _model.GetResourceTypeId(resourceType);
            cmd.Parameters.Add("@SurrogateIds", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(surrogateIds.Distinct());
            cmd.Parameters.Add("@SearchParamIds", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(searchParameterUrls.Select(u => _model.GetSearchParamId(u)).Distinct());
        }

        public async Task<IReadOnlyList<ShardResourceKey>> GetReferencingResourcesAsync(string referencedResourceType, IReadOnlyCollection<string> referencedResourceIds, string resourceType, int limit, CancellationToken cancellationToken)
        {
            if (referencedResourceIds.Count == 0 || limit <= 0)
            {
                return Array.Empty<ShardResourceKey>();
            }

            // Seeks IXU_ReferenceResourceId_ReferenceResourceTypeId_SearchParamId_BaseUri_ResourceSurrogateId_ResourceTypeId by referenced id.
            // Like the single-database wildcard revinclude, it matches any reference parameter and does not filter on BaseUri.
            using var cmd = new SqlCommand(
                @"SELECT DISTINCT TOP (@Limit) R.ResourceTypeId, R.ResourceId
FROM dbo.ReferenceSearchParam RSP
JOIN dbo.Resource R ON R.ResourceTypeId = RSP.ResourceTypeId AND R.ResourceSurrogateId = RSP.ResourceSurrogateId
WHERE RSP.ReferenceResourceTypeId = @ReferenceResourceTypeId
  AND RSP.ReferenceResourceId IN (SELECT value FROM OPENJSON(@ReferenceResourceIds)   WITH (value varchar(128) '$'))
  AND (@ResourceTypeId IS NULL OR RSP.ResourceTypeId = @ResourceTypeId)
  AND R.IsHistory = 0
  AND R.IsDeleted = 0
OPTION (RECOMPILE)");
            cmd.Parameters.AddWithValue("@Limit", limit);
            cmd.Parameters.AddWithValue("@ReferenceResourceTypeId", _model.GetResourceTypeId(referencedResourceType));
            cmd.Parameters.AddWithValue("@ReferenceResourceIds", JsonSerializer.Serialize(referencedResourceIds.Distinct(StringComparer.Ordinal)));
            cmd.Parameters.AddWithValue("@ResourceTypeId", resourceType == null ? DBNull.Value : _model.GetResourceTypeId(resourceType));
            return await cmd.ExecuteReaderAsync(
                _sqlRetryService,
                reader => new ShardResourceKey(_model.GetResourceTypeName(reader.GetInt16(0)), reader.GetString(1)),
                _logger,
                cancellationToken,
                isReadOnly: true);
        }

        public async Task<IReadOnlyList<int>> RankStringsAsync(IReadOnlyList<string> values, CancellationToken cancellationToken)
        {
            if (values.Count == 0)
            {
                return Array.Empty<int>();
            }

            // The collation is the one of StringSearchParam.Text, the column a string sort orders by.
            using var cmd = new SqlCommand(
                @"SELECT CONVERT(int, [key]), CONVERT(int, DENSE_RANK() OVER (ORDER BY value COLLATE Latin1_General_100_CI_AI_SC))
FROM OPENJSON(@Values)");
            cmd.Parameters.Add("@Values", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(values);
            IReadOnlyList<(int Index, int Rank)> rows = await cmd.ExecuteReaderAsync(
                _sqlRetryService,
                reader => (reader.GetInt32(0), reader.GetInt32(1)),
                _logger,
                cancellationToken,
                isReadOnly: true);

            var ranks = new int[values.Count];
            foreach ((int index, int rank) in rows)
            {
                ranks[index] = rank;
            }

            return ranks;
        }

        public Task<SearchResult> SearchAsync(SearchOptions searchOptions, CancellationToken cancellationToken)
            => _searchService().SearchAsync(searchOptions, cancellationToken);

        public Task<IReadOnlyList<string>> GetUsedResourceTypesAsync(CancellationToken cancellationToken)
            => _searchService().GetUsedResourceTypes(cancellationToken);

        public Task<SearchResult> SearchBySurrogateIdRangeAsync(string resourceType, long startId, long endId, CancellationToken cancellationToken)
            => _searchService().SearchBySurrogateIdRange(resourceType, startId, endId, cancellationToken);

        private ResourceLocatorEntry ReadLocator(SqlDataReader reader)
            => new(_model.GetResourceTypeName(reader.GetInt16(0)), reader.GetString(1), reader.GetInt16(2));

        private async Task RetryTimeoutsAsync(string operation, Func<Task> action, CancellationToken cancellationToken)
        {
            await RetryTimeoutsAsync(
                operation,
                async () =>
                {
                    await action();
                    return true;
                },
                cancellationToken);
        }

        /// <summary>
        /// Reruns an idempotent routing-row command that hit an execution timeout. <see cref="SqlRetryService"/> does not treat
        /// execution timeouts as transient, so without this a network blip fails a whole $import job, where the unsharded merge rides
        /// through on its own timeout retries. As there, a command enlisted in an ambient transaction is not rerun: the transaction
        /// is already doomed.
        /// </summary>
        private async Task<T> RetryTimeoutsAsync<T>(string operation, Func<Task<T>> action, CancellationToken cancellationToken)
        {
            DateTime start = DateTime.UtcNow;
            int retries = 0;
            while (true)
            {
                try
                {
                    T result = await action();
                    if (retries > 0)
                    {
                        await _sqlRetryService.TryLogEvent($"Shard.{operation}", "Warn", $"Shard={ShardId} SuccessOnTimeoutRetry retries={retries}", start, CancellationToken.None);
                    }

                    return result;
                }
                catch (Exception e) when (retries < MaxTimeoutRetries
                    && e.IsExecutionTimeout()
                    && System.Transactions.Transaction.Current == null
                    && !cancellationToken.IsCancellationRequested)
                {
                    retries++;
                    _logger.LogWarning(e, "Shard {ShardId}: {Operation} timed out, retry {Retry} of {MaxRetries}.", ShardId, operation, retries, MaxTimeoutRetries);
                    await _sqlRetryService.TryLogEvent($"Shard.{operation}", "Warn", $"Shard={ShardId} timeout retry={retries} error={e.Message}", start, CancellationToken.None);
                    await Task.Delay(TimeoutRetryDelay, cancellationToken);
                }
            }
        }

        private void AddResourceKeys(SqlCommand cmd, IReadOnlyList<ShardResourceKey> keys)
        {
            new ResourceKeyListTableValuedParameterDefinition("@ResourceKeys").AddParameter(
                cmd.Parameters,
                keys.Distinct().Select(k => new ResourceKeyListRow(_model.GetResourceTypeId(k.ResourceType), k.ResourceId, null)));
        }

        private void AddPointers(SqlCommand cmd, IReadOnlyList<CompartmentPointerEntry> pointers)
        {
            new CompartmentPointerListTableValuedParameterDefinition("@Pointers").AddParameter(
                cmd.Parameters,
                pointers.Distinct().Select(p => new CompartmentPointerListRow(p.PatientId, _model.GetResourceTypeId(p.ResourceType), p.ResourceId, p.HomeBucket)));
        }
    }
}
