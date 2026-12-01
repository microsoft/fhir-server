// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Health.Fhir.Core.Features.Operations;
using Microsoft.Health.Fhir.Core.Features.Operations.Import;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Search;

namespace Microsoft.Health.Fhir.SqlServer.Features.Sharding
{
    /// <summary>
    /// Data access to one database (a shard or the catalog) for the sharded data store.
    /// </summary>
    internal interface IShardStore
    {
        /// <summary>
        /// Gets the shard id, or <see cref="ShardStoreProvider.CatalogShardId"/> for the catalog.
        /// </summary>
        short ShardId { get; }

        /// <summary>
        /// Sets the function that returns the bucket of each resource written by <see cref="MergeAsync"/>.
        /// </summary>
        Func<ResourceWrapper, short?> BucketIdProvider { set; }

        /// <summary>
        /// Merges resources, as <see cref="IFhirDataStore.MergeAsync(IReadOnlyList{ResourceWrapperOperation}, MergeOptions, CancellationToken)"/> does.
        /// </summary>
        Task<MergeOutcome> MergeAsync(IReadOnlyList<ResourceWrapperOperation> resources, MergeOptions mergeOptions, CancellationToken cancellationToken);

        /// <summary>
        /// Merges resources inside a cross-shard transaction, on this database's enlisted connection. Nothing is retried.
        /// </summary>
        Task<MergeOutcome> MergeInTransactionAsync(IReadOnlyList<ResourceWrapperOperation> resources, MergeOptions mergeOptions, ICrossShardTransaction transaction, CancellationToken cancellationToken);

        /// <summary>
        /// Writes copies of resources committed in another database, keeping their versions.
        /// </summary>
        Task MergeReplicaAsync(IReadOnlyList<ResourceWrapper> resources, CancellationToken cancellationToken);

        /// <summary>
        /// Imports resources, as the single-database <c>$import</c> does. Each resource's bucket comes from <see cref="BucketIdProvider"/>.
        /// </summary>
        Task<ShardImportResult> ImportResourcesAsync(IReadOnlyList<ImportResource> resources, ImportMode importMode, bool allowNegativeVersions, bool eventualConsistency, CancellationToken cancellationToken);

        /// <summary>
        /// Reads resources.
        /// </summary>
        Task<IReadOnlyList<ResourceWrapper>> GetAsync(IReadOnlyList<ResourceKey> keys, CancellationToken cancellationToken);

        /// <summary>
        /// Hard deletes a resource.
        /// </summary>
        Task HardDeleteAsync(ResourceKey key, bool keepCurrentVersion, bool allowPartialSuccess, CancellationToken cancellationToken);

        /// <summary>
        /// Updates the search indices of resources.
        /// </summary>
        Task<IReadOnlyList<string>> BulkUpdateSearchParameterIndicesAsync(IReadOnlyCollection<ResourceWrapper> resources, CancellationToken cancellationToken);

        /// <summary>
        /// Inserts locators that don't exist yet. Returns the effective locators of the input keys.
        /// </summary>
        Task<IReadOnlyList<ResourceLocatorEntry>> PutResourceLocatorsAsync(IReadOnlyList<ResourceLocatorEntry> locators, CancellationToken cancellationToken);

        /// <summary>
        /// Reads the locators of resources. Keys without a locator are omitted.
        /// </summary>
        Task<IReadOnlyList<ResourceLocatorEntry>> GetResourceLocatorsAsync(IReadOnlyList<ShardResourceKey> keys, CancellationToken cancellationToken);

        /// <summary>
        /// Reads the locators of <paramref name="keys"/> and the placements' keys, then inserts the placements that don't exist yet,
        /// in one round trip.
        /// </summary>
        /// <param name="keys">Keys to read without reserving, such as resources being deleted.</param>
        /// <param name="placements">The locators to insert if absent.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The locators that existed before the call, and the effective locators of the placements.</returns>
        Task<ResourceLocatorReservation> ReserveResourceLocatorsAsync(IReadOnlyList<ShardResourceKey> keys, IReadOnlyList<ResourceLocatorEntry> placements, CancellationToken cancellationToken);

        /// <summary>
        /// Deletes the locators of resources.
        /// </summary>
        Task DeleteResourceLocatorsAsync(IReadOnlyList<ShardResourceKey> keys, CancellationToken cancellationToken);

        /// <summary>
        /// Moves locators that still point to their expected bucket to a new bucket, and inserts the missing ones. A locator that
        /// another writer has already changed is left alone. Returns the effective locators of the input keys.
        /// </summary>
        Task<IReadOnlyList<ResourceLocatorEntry>> ReplaceResourceLocatorsAsync(IReadOnlyList<ResourceLocatorReplacement> replacements, CancellationToken cancellationToken);

        /// <summary>
        /// Inserts compartment pointers that don't exist yet.
        /// </summary>
        Task PutCompartmentPointersAsync(IReadOnlyList<CompartmentPointerEntry> pointers, CancellationToken cancellationToken);

        /// <summary>
        /// Deletes compartment pointers.
        /// </summary>
        Task DeleteCompartmentPointersAsync(IReadOnlyList<CompartmentPointerEntry> pointers, CancellationToken cancellationToken);

        /// <summary>
        /// Reads the compartment pointers of a patient.
        /// </summary>
        /// <param name="patientId">The patient id.</param>
        /// <param name="resourceType">The resource type to return, or <c>null</c> for all types.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The pointers.</returns>
        Task<IReadOnlyList<CompartmentPointerEntry>> GetCompartmentPointersAsync(string patientId, string resourceType, CancellationToken cancellationToken);

        /// <summary>
        /// Reads the next locators in key order, flagging those that no put has refreshed for at least <paramref name="minAgeSeconds"/>.
        /// </summary>
        /// <param name="after">The last locator of the previous page, or <c>null</c> to start from the first.</param>
        /// <param name="count">The maximum number of locators to read.</param>
        /// <param name="minAgeSeconds">The minimum age of an aged locator.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The locators. Fewer than <paramref name="count"/> means the end of the table was reached.</returns>
        Task<IReadOnlyList<ScannedRow<ResourceLocatorEntry>>> ScanResourceLocatorsAsync(ResourceLocatorEntry? after, int count, int minAgeSeconds, CancellationToken cancellationToken);

        /// <summary>
        /// Deletes the locators of resources that no put has refreshed for at least <paramref name="minAgeSeconds"/>.
        /// </summary>
        Task DeleteAgedResourceLocatorsAsync(IReadOnlyList<ShardResourceKey> keys, int minAgeSeconds, CancellationToken cancellationToken);

        /// <summary>
        /// Reads the next compartment pointers in key order, flagging those that no put has refreshed for at least <paramref name="minAgeSeconds"/>.
        /// </summary>
        /// <param name="after">The last pointer of the previous page, or <c>null</c> to start from the first.</param>
        /// <param name="count">The maximum number of pointers to read.</param>
        /// <param name="minAgeSeconds">The minimum age of an aged pointer.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The pointers. Fewer than <paramref name="count"/> means the end of the table was reached.</returns>
        Task<IReadOnlyList<ScannedRow<CompartmentPointerEntry>>> ScanCompartmentPointersAsync(CompartmentPointerEntry? after, int count, int minAgeSeconds, CancellationToken cancellationToken);

        /// <summary>
        /// Deletes compartment pointers that no put has refreshed for at least <paramref name="minAgeSeconds"/>.
        /// </summary>
        Task DeleteAgedCompartmentPointersAsync(IReadOnlyList<CompartmentPointerEntry> pointers, int minAgeSeconds, CancellationToken cancellationToken);

        /// <summary>
        /// Reads a text parameter of this database from <c>dbo.Parameters</c>.
        /// </summary>
        /// <param name="id">The parameter id.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The text, or <c>null</c> when the parameter or its text is missing.</returns>
        Task<string> GetParameterTextAsync(string id, CancellationToken cancellationToken);

        /// <summary>
        /// Creates or updates a text parameter of this database in <c>dbo.Parameters</c>.
        /// </summary>
        /// <param name="id">The parameter id.</param>
        /// <param name="text">The text.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task.</returns>
        Task SetParameterTextAsync(string id, string text, CancellationToken cancellationToken);

        /// <summary>
        /// Returns the keys that have at least one version, current or history, deleted or not, in this database.
        /// </summary>
        Task<IReadOnlyList<ShardResourceKey>> GetExistingResourceKeysAsync(IReadOnlyList<ShardResourceKey> keys, CancellationToken cancellationToken);

        /// <summary>
        /// Reads the Patient references (local or external) of the current versions of resources.
        /// </summary>
        Task<IReadOnlyList<PatientReferenceEntry>> GetPatientReferencesAsync(IReadOnlyList<ShardResourceKey> keys, CancellationToken cancellationToken);

        /// <summary>
        /// Reads the typed reference values that resources of one type hold in reference search parameters.
        /// </summary>
        /// <param name="resourceType">The type of the referencing resources.</param>
        /// <param name="surrogateIds">The surrogate ids of the current versions of the referencing resources in this database.</param>
        /// <param name="searchParameterUrls">The reference search parameters.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The distinct referenced resources, whether or not they exist.</returns>
        Task<IReadOnlyList<ShardResourceKey>> GetReferenceTargetsAsync(string resourceType, IReadOnlyCollection<long> surrogateIds, IReadOnlyCollection<Uri> searchParameterUrls, CancellationToken cancellationToken);

        /// <summary>
        /// Reads the typed reference values that resources of one type hold in reference search parameters, by referencing resource.
        /// </summary>
        /// <param name="resourceType">The type of the referencing resources.</param>
        /// <param name="surrogateIds">The surrogate ids of the current versions of the referencing resources in this database.</param>
        /// <param name="searchParameterUrls">The reference search parameters.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The distinct pairs of referencing surrogate id and referenced resource, whether or not it exists.</returns>
        Task<IReadOnlyList<(long SurrogateId, ShardResourceKey Target)>> GetReferencesAsync(string resourceType, IReadOnlyCollection<long> surrogateIds, IReadOnlyCollection<Uri> searchParameterUrls, CancellationToken cancellationToken);

        /// <summary>
        /// Reads the current, undeleted resources in this database that reference the given resources through any reference search parameter.
        /// </summary>
        /// <param name="referencedResourceType">The type of the referenced resources.</param>
        /// <param name="referencedResourceIds">The ids of the referenced resources.</param>
        /// <param name="resourceType">The type of the referencing resources, or <c>null</c> for all types.</param>
        /// <param name="limit">The maximum number of resources to return.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The distinct referencing resources.</returns>
        Task<IReadOnlyList<ShardResourceKey>> GetReferencingResourcesAsync(string referencedResourceType, IReadOnlyCollection<string> referencedResourceIds, string resourceType, int limit, CancellationToken cancellationToken);

        /// <summary>
        /// Ranks strings by the collation of the string search parameter table, which every shard shares.
        /// </summary>
        /// <param name="values">The strings.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The dense rank of each string, in input order. Strings the collation considers equal have the same rank.</returns>
        Task<IReadOnlyList<int>> RankStringsAsync(IReadOnlyList<string> values, CancellationToken cancellationToken);

        /// <summary>
        /// Searches this database, as the single-database <see cref="ISearchService.SearchAsync(SearchOptions, CancellationToken)"/> does.
        /// </summary>
        Task<SearchResult> SearchAsync(SearchOptions searchOptions, CancellationToken cancellationToken);

        /// <summary>
        /// Gets the resource types that have resources in this database.
        /// </summary>
        Task<IReadOnlyList<string>> GetUsedResourceTypesAsync(CancellationToken cancellationToken);

        /// <summary>
        /// Reads the resources of a type in a surrogate id range of this database.
        /// </summary>
        Task<SearchResult> SearchBySurrogateIdRangeAsync(string resourceType, long startId, long endId, CancellationToken cancellationToken);
    }

    /// <summary>
    /// A resource identity without a version.
    /// </summary>
    /// <param name="ResourceType">The resource type.</param>
    /// <param name="ResourceId">The resource id.</param>
    internal readonly record struct ShardResourceKey(string ResourceType, string ResourceId);

    /// <summary>
    /// A <c>dbo.ResourceLocator</c> row: the home bucket of a resource whose placement depends on its content.
    /// </summary>
    /// <param name="ResourceType">The resource type.</param>
    /// <param name="ResourceId">The resource id.</param>
    /// <param name="Bucket">The home bucket.</param>
    internal readonly record struct ResourceLocatorEntry(string ResourceType, string ResourceId, short Bucket);

    /// <summary>
    /// A compare-and-swap change of a resource locator.
    /// </summary>
    /// <param name="ResourceType">The resource type.</param>
    /// <param name="ResourceId">The resource id.</param>
    /// <param name="ExpectedBucket">The bucket the locator must still hold to be changed.</param>
    /// <param name="NewBucket">The new home bucket.</param>
    internal readonly record struct ResourceLocatorReplacement(string ResourceType, string ResourceId, short ExpectedBucket, short NewBucket);

    /// <summary>
    /// The result of reserving resource locators.
    /// </summary>
    /// <param name="Existing">The locators of the keys that existed before the reservation.</param>
    /// <param name="Effective">The locators of the reserved keys after it: the placement, or the locator another writer won with.</param>
    internal readonly record struct ResourceLocatorReservation(IReadOnlyList<ResourceLocatorEntry> Existing, IReadOnlyList<ResourceLocatorEntry> Effective);

    /// <summary>
    /// A <c>dbo.CompartmentPointer</c> row: a resource in a secondary patient's compartment whose home bucket differs from the patient's.
    /// </summary>
    /// <param name="PatientId">The secondary patient.</param>
    /// <param name="ResourceType">The resource type.</param>
    /// <param name="ResourceId">The resource id.</param>
    /// <param name="HomeBucket">The resource's home bucket.</param>
    internal readonly record struct CompartmentPointerEntry(string PatientId, string ResourceType, string ResourceId, short HomeBucket);

    /// <summary>
    /// A Patient reference held by the current version of a resource.
    /// </summary>
    /// <param name="Key">The referencing resource.</param>
    /// <param name="PatientId">The referenced Patient id.</param>
    internal readonly record struct PatientReferenceEntry(ShardResourceKey Key, string PatientId);

    /// <summary>
    /// A routing row read by the orphan sweep.
    /// </summary>
    /// <typeparam name="T">The row type.</typeparam>
    /// <param name="Entry">The row.</param>
    /// <param name="Aged">Whether no put has refreshed the row within the grace period.</param>
    internal readonly record struct ScannedRow<T>(T Entry, bool Aged);

    /// <summary>
    /// The result of importing resources into one database.
    /// </summary>
    /// <param name="Errors">The serialized import errors.</param>
    /// <param name="DatabaseMilliseconds">The database time, or <c>null</c> when unknown.</param>
    /// <param name="OverlongReferenceIds">The counts of truncated reference ids.</param>
    /// <param name="Loaded">The resources that were loaded or were already present.</param>
    internal sealed record ShardImportResult(IReadOnlyList<string> Errors, long? DatabaseMilliseconds, IReadOnlyList<OverlongReferenceIdCount> OverlongReferenceIds, IReadOnlyList<ImportResource> Loaded);
}
