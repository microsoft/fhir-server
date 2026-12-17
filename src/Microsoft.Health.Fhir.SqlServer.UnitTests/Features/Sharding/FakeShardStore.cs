// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Health.Fhir.Core.Exceptions;
using Microsoft.Health.Fhir.Core.Features.Operations;
using Microsoft.Health.Fhir.Core.Features.Operations.Import;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.SqlServer.Features.Sharding;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Sharding
{
    /// <summary>
    /// An in-memory <see cref="IShardStore"/> that records its calls in a log shared by all the fake stores of a test.
    /// </summary>
    internal sealed class FakeShardStore : IShardStore
    {
        private readonly List<string> _log;

        public FakeShardStore(short shardId, List<string> log)
        {
            ShardId = shardId;
            _log = log;
        }

        public short ShardId { get; }

        public Func<ResourceWrapper, short?> BucketIdProvider { get; set; }

        public Dictionary<ShardResourceKey, short> Locators { get; } = new();

        /// <summary>
        /// Gets locators written concurrently by another request: invisible to reads, but they win the insert.
        /// </summary>
        public Dictionary<ShardResourceKey, short> ConcurrentLocators { get; } = new();

        public HashSet<CompartmentPointerEntry> Pointers { get; } = new();

        /// <summary>
        /// Gets the locators written within the orphan cleanup grace period. Puts add to it; every other locator is aged.
        /// </summary>
        public HashSet<ShardResourceKey> YoungLocators { get; } = new();

        /// <summary>
        /// Gets the keys of the pointers written within the orphan cleanup grace period. Puts add to it; every other pointer is aged.
        /// </summary>
        public HashSet<(string PatientId, string ResourceType, string ResourceId)> YoungPointers { get; } = new();

        public List<PatientReferenceEntry> PatientReferences { get; } = new();

        /// <summary>
        /// Gets or sets an action that runs after each patient reference read, to simulate a concurrent write.
        /// </summary>
        public Action OnGetPatientReferences { get; set; }

        public Dictionary<string, string> ParameterTexts { get; } = new();

        public List<(string ResourceType, long SurrogateId, Uri SearchParameterUrl, ShardResourceKey Target)> ReferenceTargets { get; } = new();

        public List<(ShardResourceKey Source, ShardResourceKey Target)> ReferencingResources { get; } = new();

        public Dictionary<ShardResourceKey, ResourceWrapper> Resources { get; } = new();

        public List<(ResourceWrapper Wrapper, short? Bucket)> Merged { get; } = new();

        public List<ResourceWrapper> Replicas { get; } = new();

        public List<ResourceKey> HardDeleted { get; } = new();

        public List<ResourceWrapper> BulkUpdated { get; } = new();

        public Exception MergeException { get; set; }

        /// <summary>
        /// Gets the ids of resources whose merges succeed without writing, as deleting a missing resource does.
        /// </summary>
        public HashSet<string> NoOpIds { get; } = new();

        /// <summary>
        /// Gets the ids of resources whose non-transactional merges fail, as a version conflict does.
        /// </summary>
        public HashSet<string> FailIds { get; } = new();

        public Exception ReplicaException { get; set; }

        public Exception ImportException { get; set; }

        public List<(ResourceWrapper Wrapper, short? Bucket)> Imported { get; } = new();

        /// <summary>
        /// Gets or sets an action run after a successful import, for example to change <see cref="PatientReferences"/>.
        /// </summary>
        public Action OnImported { get; set; }

        /// <summary>
        /// Gets or sets an action run at the start of a non-transactional merge, for example to change another shard concurrently.
        /// </summary>
        public Action OnMerging { get; set; }

        /// <summary>
        /// Gets or sets the search handler. Without one, searches return no results.
        /// </summary>
        public Func<SearchOptions, SearchResult> OnSearch { get; set; }

        public List<SearchOptions> Searches { get; } = new();

        /// <summary>
        /// Gets or sets the comparer that stands for the database collation when ranking strings.
        /// </summary>
        public IComparer<string> StringCollation { get; set; } = StringComparer.Create(System.Globalization.CultureInfo.InvariantCulture, System.Globalization.CompareOptions.IgnoreCase | System.Globalization.CompareOptions.IgnoreNonSpace);

        /// <summary>
        /// Gets the string lists ranked by <see cref="RankStringsAsync"/>.
        /// </summary>
        public List<IReadOnlyList<string>> RankedStrings { get; } = new();

        public List<string> UsedResourceTypes { get; } = new();

        /// <summary>
        /// Gets exceptions thrown by the next transactional merges, one per merge.
        /// </summary>
        public Queue<Exception> TransactionMergeExceptions { get; } = new();

        /// <summary>
        /// Gets or sets a value indicating whether transactional merges report a failed operation.
        /// </summary>
        public bool FailTransactionMerge { get; set; }

        /// <summary>
        /// Gets how the merge transactions of transactional merges were completed, in order: "committed", "rolledBack" or "ended".
        /// </summary>
        public List<string> TransactionOutcomes { get; } = new();

        public Task<ShardImportResult> ImportResourcesAsync(IReadOnlyList<ImportResource> resources, ImportMode importMode, bool allowNegativeVersions, bool eventualConsistency, CancellationToken cancellationToken)
        {
            _log.Add($"import:{ShardId}");
            if (ImportException != null)
            {
                throw ImportException;
            }

            foreach (ImportResource resource in resources)
            {
                Imported.Add((resource.ResourceWrapper, BucketIdProvider?.Invoke(resource.ResourceWrapper)));
                Resources[Key(resource.ResourceWrapper)] = resource.ResourceWrapper;
            }

            OnImported?.Invoke();
            return Task.FromResult(new ShardImportResult(Array.Empty<string>(), 1, Array.Empty<OverlongReferenceIdCount>(), resources));
        }

        public Task<MergeOutcome> MergeAsync(IReadOnlyList<ResourceWrapperOperation> resources, MergeOptions mergeOptions, CancellationToken cancellationToken)
        {
            _log.Add($"merge:{ShardId}");
            OnMerging?.Invoke();
            if (MergeException != null)
            {
                throw MergeException;
            }

            var results = new Dictionary<DataStoreOperationIdentifier, DataStoreOperationOutcome>();
            bool failed = false;
            foreach (ResourceWrapperOperation operation in resources)
            {
                if (NoOpIds.Contains(operation.Wrapper.ResourceId))
                {
                    results[operation.GetIdentifier()] = new DataStoreOperationOutcome((UpsertOutcome)null);
                    continue;
                }

                if (FailIds.Contains(operation.Wrapper.ResourceId))
                {
                    results[operation.GetIdentifier()] = new DataStoreOperationOutcome(new PreconditionFailedException("version mismatch"));
                    failed = true;
                    continue;
                }

                Merged.Add((operation.Wrapper, BucketIdProvider?.Invoke(operation.Wrapper)));
                SaveOutcomeType outcomeType = Resources.ContainsKey(Key(operation.Wrapper)) ? SaveOutcomeType.Updated : SaveOutcomeType.Created;
                Resources[Key(operation.Wrapper)] = operation.Wrapper;
                results[operation.GetIdentifier()] = new DataStoreOperationOutcome(new UpsertOutcome(operation.Wrapper, outcomeType));
            }

            if (failed && mergeOptions.IsBundleTransaction)
            {
                // A transaction bundle's merge rolls back as a whole when any entry fails.
                foreach (ResourceWrapperOperation operation in resources)
                {
                    Resources.Remove(Key(operation.Wrapper));
                    Merged.RemoveAll(m => m.Wrapper == operation.Wrapper);
                }
            }

            return Task.FromResult(new MergeOutcome(failed ? MergeOutcomeFinalState.CompletedWithFailures : MergeOutcomeFinalState.Completed, results));
        }

        public async Task<MergeOutcome> MergeInTransactionAsync(IReadOnlyList<ResourceWrapperOperation> resources, MergeOptions mergeOptions, ICrossShardTransaction transaction, CancellationToken cancellationToken)
        {
            await transaction.GetConnectionAsync(ShardId, cancellationToken);
            lock (_log)
            {
                _log.Add($"txMerge:{ShardId}");
            }

            // Like SqlShardStore, the merge's transaction row is completed outside the cross-shard transaction once it ends.
            transaction.OnCommitted(_ => RecordTransactionOutcome("committed"));
            transaction.OnRolledBack(_ => RecordTransactionOutcome("rolledBack"));
            transaction.OnEnded(() => RecordTransactionOutcome("ended"));

            if (TransactionMergeExceptions.TryDequeue(out Exception exception))
            {
                throw exception;
            }

            var results = new Dictionary<DataStoreOperationIdentifier, DataStoreOperationOutcome>();
            foreach (ResourceWrapperOperation operation in resources)
            {
                if (FailTransactionMerge)
                {
                    results[operation.GetIdentifier()] = new DataStoreOperationOutcome(new PreconditionFailedException("version mismatch"));
                    continue;
                }

                lock (_log)
                {
                    Merged.Add((operation.Wrapper, BucketIdProvider?.Invoke(operation.Wrapper)));
                    Resources[Key(operation.Wrapper)] = operation.Wrapper;
                }

                results[operation.GetIdentifier()] = new DataStoreOperationOutcome(new UpsertOutcome(operation.Wrapper, SaveOutcomeType.Created));
            }

            return new MergeOutcome(FailTransactionMerge ? MergeOutcomeFinalState.CompletedWithFailures : MergeOutcomeFinalState.Completed, results);
        }

        public Task MergeReplicaAsync(IReadOnlyList<ResourceWrapper> resources, CancellationToken cancellationToken)
        {
            _log.Add($"replica:{ShardId}");
            if (ReplicaException != null)
            {
                throw ReplicaException;
            }

            foreach (ResourceWrapper resource in resources)
            {
                Replicas.Add(resource);
                Resources[Key(resource)] = resource;
            }

            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<ResourceWrapper>> GetAsync(IReadOnlyList<ResourceKey> keys, CancellationToken cancellationToken)
        {
            lock (_log)
            {
                _log.Add($"get:{ShardId}");
            }

            IReadOnlyList<ResourceWrapper> found = keys
                .Select(k => Resources.GetValueOrDefault(new ShardResourceKey(k.ResourceType, k.Id)))
                .Where(r => r != null)
                .ToList();
            return Task.FromResult(found);
        }

        public Task HardDeleteAsync(ResourceKey key, bool keepCurrentVersion, bool allowPartialSuccess, CancellationToken cancellationToken)
        {
            _log.Add($"hardDelete:{ShardId}");
            HardDeleted.Add(key);
            Resources.Remove(new ShardResourceKey(key.ResourceType, key.Id));
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<string>> BulkUpdateSearchParameterIndicesAsync(IReadOnlyCollection<ResourceWrapper> resources, CancellationToken cancellationToken)
        {
            _log.Add($"bulkUpdate:{ShardId}");
            BulkUpdated.AddRange(resources);
            return Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
        }

        public Task<IReadOnlyList<ResourceLocatorEntry>> PutResourceLocatorsAsync(IReadOnlyList<ResourceLocatorEntry> locators, CancellationToken cancellationToken)
        {
            _log.Add($"putLocators:{ShardId}");
            return Task.FromResult(PutLocators(locators));
        }

        public Task<ResourceLocatorReservation> ReserveResourceLocatorsAsync(IReadOnlyList<ShardResourceKey> keys, IReadOnlyList<ResourceLocatorEntry> placements, CancellationToken cancellationToken)
        {
            if (placements.Count == 0)
            {
                return Task.FromResult(new ResourceLocatorReservation(GetResourceLocatorsAsync(keys, cancellationToken).Result, Array.Empty<ResourceLocatorEntry>()));
            }

            _log.Add($"reserveLocators:{ShardId}");
            List<ResourceLocatorEntry> existing = keys
                .Concat(placements.Select(p => new ShardResourceKey(p.ResourceType, p.ResourceId)))
                .Distinct()
                .Where(Locators.ContainsKey)
                .Select(k => new ResourceLocatorEntry(k.ResourceType, k.ResourceId, Locators[k]))
                .ToList();
            return Task.FromResult(new ResourceLocatorReservation(existing, PutLocators(placements)));
        }

        private IReadOnlyList<ResourceLocatorEntry> PutLocators(IReadOnlyList<ResourceLocatorEntry> locators)
        {
            var effective = new List<ResourceLocatorEntry>();
            foreach (ResourceLocatorEntry locator in locators)
            {
                var key = new ShardResourceKey(locator.ResourceType, locator.ResourceId);
                if (ConcurrentLocators.Remove(key, out short winner))
                {
                    Locators[key] = winner;
                }

                Locators.TryAdd(key, locator.Bucket);
                YoungLocators.Add(key);
                effective.Add(locator with { Bucket = Locators[key] });
            }

            return effective;
        }

        public Task<IReadOnlyList<ResourceLocatorEntry>> GetResourceLocatorsAsync(IReadOnlyList<ShardResourceKey> keys, CancellationToken cancellationToken)
        {
            _log.Add($"getLocators:{ShardId}");
            IReadOnlyList<ResourceLocatorEntry> found = keys
                .Where(Locators.ContainsKey)
                .Select(k => new ResourceLocatorEntry(k.ResourceType, k.ResourceId, Locators[k]))
                .ToList();
            return Task.FromResult(found);
        }

        public Task DeleteResourceLocatorsAsync(IReadOnlyList<ShardResourceKey> keys, CancellationToken cancellationToken)
        {
            _log.Add($"deleteLocators:{ShardId}");
            foreach (ShardResourceKey key in keys)
            {
                Locators.Remove(key);
            }

            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<ResourceLocatorEntry>> ReplaceResourceLocatorsAsync(IReadOnlyList<ResourceLocatorReplacement> replacements, CancellationToken cancellationToken)
        {
            _log.Add($"replaceLocators:{ShardId}");
            var effective = new List<ResourceLocatorEntry>();
            foreach (ResourceLocatorReplacement replacement in replacements)
            {
                var key = new ShardResourceKey(replacement.ResourceType, replacement.ResourceId);
                if (!Locators.TryGetValue(key, out short current) || current == replacement.ExpectedBucket)
                {
                    Locators[key] = replacement.NewBucket;
                }

                effective.Add(new ResourceLocatorEntry(key.ResourceType, key.ResourceId, Locators[key]));
            }

            return Task.FromResult<IReadOnlyList<ResourceLocatorEntry>>(effective);
        }

        public Task PutCompartmentPointersAsync(IReadOnlyList<CompartmentPointerEntry> pointers, CancellationToken cancellationToken)
        {
            _log.Add($"putPointers:{ShardId}");
            Pointers.UnionWith(pointers);
            YoungPointers.UnionWith(pointers.Select(PointerKey));
            return Task.CompletedTask;
        }

        public Task DeleteCompartmentPointersAsync(IReadOnlyList<CompartmentPointerEntry> pointers, CancellationToken cancellationToken)
        {
            _log.Add($"deletePointers:{ShardId}");
            Pointers.ExceptWith(pointers);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<CompartmentPointerEntry>> GetCompartmentPointersAsync(string patientId, string resourceType, CancellationToken cancellationToken)
        {
            IReadOnlyList<CompartmentPointerEntry> found = Pointers
                .Where(p => p.PatientId == patientId && (resourceType == null || p.ResourceType == resourceType))
                .ToList();
            return Task.FromResult(found);
        }

        public Task<IReadOnlyList<ScannedRow<ResourceLocatorEntry>>> ScanResourceLocatorsAsync(ResourceLocatorEntry? after, int count, int minAgeSeconds, CancellationToken cancellationToken)
        {
            _log.Add($"scanLocators:{ShardId}");
            IReadOnlyList<ScannedRow<ResourceLocatorEntry>> found = Locators
                .Select(l => new ResourceLocatorEntry(l.Key.ResourceType, l.Key.ResourceId, l.Value))
                .Where(l => after == null || CompareLocators(l, after.Value) > 0)
                .Order(Comparer<ResourceLocatorEntry>.Create(CompareLocators))
                .Take(count)
                .Select(l => new ScannedRow<ResourceLocatorEntry>(l, !YoungLocators.Contains(new ShardResourceKey(l.ResourceType, l.ResourceId))))
                .ToList();
            return Task.FromResult(found);
        }

        public Task DeleteAgedResourceLocatorsAsync(IReadOnlyList<ShardResourceKey> keys, int minAgeSeconds, CancellationToken cancellationToken)
        {
            _log.Add($"deleteAgedLocators:{ShardId}");
            foreach (ShardResourceKey key in keys.Where(k => !YoungLocators.Contains(k)))
            {
                Locators.Remove(key);
            }

            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<ScannedRow<CompartmentPointerEntry>>> ScanCompartmentPointersAsync(CompartmentPointerEntry? after, int count, int minAgeSeconds, CancellationToken cancellationToken)
        {
            _log.Add($"scanPointers:{ShardId}");
            IReadOnlyList<ScannedRow<CompartmentPointerEntry>> found = Pointers
                .Where(p => after == null || ComparePointers(p, after.Value) > 0)
                .Order(Comparer<CompartmentPointerEntry>.Create(ComparePointers))
                .Take(count)
                .Select(p => new ScannedRow<CompartmentPointerEntry>(p, !YoungPointers.Contains(PointerKey(p))))
                .ToList();
            return Task.FromResult(found);
        }

        public Task<string> GetParameterTextAsync(string id, CancellationToken cancellationToken)
            => Task.FromResult(ParameterTexts.GetValueOrDefault(id));

        public Task SetParameterTextAsync(string id, string text, CancellationToken cancellationToken)
        {
            ParameterTexts[id] = text;
            return Task.CompletedTask;
        }

        public Task DeleteAgedCompartmentPointersAsync(IReadOnlyList<CompartmentPointerEntry> pointers, int minAgeSeconds, CancellationToken cancellationToken)
        {
            _log.Add($"deleteAgedPointers:{ShardId}");
            var keys = pointers.Where(p => !YoungPointers.Contains(PointerKey(p))).Select(PointerKey).ToHashSet();
            Pointers.RemoveWhere(p => keys.Contains(PointerKey(p)));
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<ShardResourceKey>> GetExistingResourceKeysAsync(IReadOnlyList<ShardResourceKey> keys, CancellationToken cancellationToken)
        {
            _log.Add($"getExisting:{ShardId}");
            IReadOnlyList<ShardResourceKey> found = keys.Distinct().Where(Resources.ContainsKey).ToList();
            return Task.FromResult(found);
        }

        public Task<IReadOnlyList<PatientReferenceEntry>> GetPatientReferencesAsync(IReadOnlyList<ShardResourceKey> keys, CancellationToken cancellationToken)
        {
            _log.Add($"getPatientReferences:{ShardId}");
            IReadOnlyList<PatientReferenceEntry> found = PatientReferences.Where(r => keys.Contains(r.Key)).ToList();
            OnGetPatientReferences?.Invoke();
            return Task.FromResult(found);
        }

        public Task<IReadOnlyList<ShardResourceKey>> GetReferenceTargetsAsync(string resourceType, IReadOnlyCollection<long> surrogateIds, IReadOnlyCollection<Uri> searchParameterUrls, CancellationToken cancellationToken)
        {
            lock (_log)
            {
                _log.Add($"getReferenceTargets:{ShardId}:{resourceType}");
            }

            IReadOnlyList<ShardResourceKey> found = ReferenceTargets
                .Where(r => r.ResourceType == resourceType && surrogateIds.Contains(r.SurrogateId) && searchParameterUrls.Contains(r.SearchParameterUrl))
                .Select(r => r.Target)
                .Distinct()
                .ToList();
            return Task.FromResult(found);
        }

        public Task<IReadOnlyList<(long SurrogateId, ShardResourceKey Target)>> GetReferencesAsync(string resourceType, IReadOnlyCollection<long> surrogateIds, IReadOnlyCollection<Uri> searchParameterUrls, CancellationToken cancellationToken)
        {
            lock (_log)
            {
                _log.Add($"getReferences:{ShardId}:{resourceType}");
            }

            IReadOnlyList<(long, ShardResourceKey)> found = ReferenceTargets
                .Where(r => r.ResourceType == resourceType && surrogateIds.Contains(r.SurrogateId) && searchParameterUrls.Contains(r.SearchParameterUrl))
                .Select(r => (r.SurrogateId, r.Target))
                .Distinct()
                .ToList();
            return Task.FromResult(found);
        }

        public Task<IReadOnlyList<ShardResourceKey>> GetReferencingResourcesAsync(string referencedResourceType, IReadOnlyCollection<string> referencedResourceIds, string resourceType, int limit, CancellationToken cancellationToken)
        {
            lock (_log)
            {
                _log.Add($"getReferencing:{ShardId}:{referencedResourceType}:{resourceType ?? "*"}");
            }

            IReadOnlyList<ShardResourceKey> found = ReferencingResources
                .Where(r => r.Target.ResourceType == referencedResourceType
                    && referencedResourceIds.Contains(r.Target.ResourceId)
                    && (resourceType == null || r.Source.ResourceType == resourceType))
                .Select(r => r.Source)
                .Distinct()
                .Take(limit)
                .ToList();
            return Task.FromResult(found);
        }

        public Task<IReadOnlyList<int>> RankStringsAsync(IReadOnlyList<string> values, CancellationToken cancellationToken)
        {
            lock (_log)
            {
                RankedStrings.Add(values);
            }

            var rankOf = new Dictionary<string, int>(StringComparer.Ordinal);
            List<string> sorted = values.Distinct(StringComparer.Ordinal).OrderBy(v => v, StringCollation).ToList();
            int rank = 0;
            for (int i = 0; i < sorted.Count; i++)
            {
                if (i == 0 || StringCollation.Compare(sorted[i - 1], sorted[i]) != 0)
                {
                    rank++;
                }

                rankOf[sorted[i]] = rank;
            }

            IReadOnlyList<int> ranks = values.Select(v => rankOf[v]).ToList();
            return Task.FromResult(ranks);
        }

        public Task<SearchResult> SearchAsync(SearchOptions searchOptions, CancellationToken cancellationToken)
        {
            lock (_log)
            {
                _log.Add($"search:{ShardId}");
                Searches.Add(searchOptions);
            }

            if (OnSearch == null)
            {
                return Task.FromResult(new SearchResult(Array.Empty<SearchResultEntry>(), null, null, Array.Empty<Tuple<string, string>>()));
            }

            return Task.FromResult(OnSearch(searchOptions));
        }

        public Task<IReadOnlyList<string>> GetUsedResourceTypesAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<string>>(UsedResourceTypes);

        public Task<SearchResult> SearchBySurrogateIdRangeAsync(string resourceType, long startId, long endId, CancellationToken cancellationToken)
        {
            lock (_log)
            {
                _log.Add($"searchRange:{ShardId}");
            }

            IReadOnlyList<SearchResultEntry> entries = Resources.Values
                .Where(r => r.ResourceTypeName == resourceType && r.ResourceSurrogateId >= startId && r.ResourceSurrogateId <= endId)
                .Select(r => new SearchResultEntry(r))
                .ToList();
            return Task.FromResult(new SearchResult(entries, null, null, Array.Empty<Tuple<string, string>>()));
        }

        private static ShardResourceKey Key(ResourceWrapper wrapper) => new(wrapper.ResourceTypeName, wrapper.ResourceId);

        private static (string PatientId, string ResourceType, string ResourceId) PointerKey(CompartmentPointerEntry pointer)
            => (pointer.PatientId, pointer.ResourceType, pointer.ResourceId);

        private static int CompareLocators(ResourceLocatorEntry x, ResourceLocatorEntry y)
        {
            int result = string.CompareOrdinal(x.ResourceType, y.ResourceType);
            return result != 0 ? result : string.CompareOrdinal(x.ResourceId, y.ResourceId);
        }

        private static int ComparePointers(CompartmentPointerEntry x, CompartmentPointerEntry y)
        {
            int result = string.CompareOrdinal(x.PatientId, y.PatientId);
            result = result != 0 ? result : string.CompareOrdinal(x.ResourceType, y.ResourceType);
            return result != 0 ? result : string.CompareOrdinal(x.ResourceId, y.ResourceId);
        }

        private Task RecordTransactionOutcome(string outcome)
        {
            lock (TransactionOutcomes)
            {
                TransactionOutcomes.Add(outcome);
            }

            return Task.CompletedTask;
        }
    }
}
