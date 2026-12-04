// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;

namespace Microsoft.Health.Fhir.SqlServer.Features.Sharding
{
    /// <summary>
    /// Configuration of patient-centric sharding, bound from <c>SqlServer:Sharding</c>.
    /// </summary>
    public class ShardingConfiguration
    {
        /// <summary>
        /// The configuration section.
        /// </summary>
        public const string SectionName = "SqlServer:Sharding";

        /// <summary>
        /// The age after which putting an existing locator or pointer refreshes its <c>LastWriteDate</c>. It matches the
        /// threshold in <c>dbo.PutResourceLocators</c> and <c>dbo.PutCompartmentPointers</c>.
        /// </summary>
        public const int RoutingRowRefreshSeconds = 600;

        /// <summary>
        /// The resource types replicated to every shard by default: types whose volume doesn't grow with patient count.
        /// </summary>
        public static readonly IReadOnlyList<string> DefaultReplicatedResourceTypes = new[]
        {
            "Practitioner",
            "PractitionerRole",
            "Organization",
            "Location",
            "HealthcareService",
            "Medication",
            "Substance",
            "StructureDefinition",
            "ValueSet",
            "CodeSystem",
            "ConceptMap",
            "SearchParameter",
            "OperationDefinition",
            "CompartmentDefinition",
            "CapabilityStatement",
            "NamingSystem",
            "ImplementationGuide",
        };

        /// <summary>
        /// The resource types placed by a search parameter other than the Patient compartment, by default.
        /// </summary>
        /// <remarks>
        /// R4 gives Device no Patient compartment parameters, so without a rule it would be hashed by <c>Device/id</c>. Patient-specific
        /// devices grow with the patient count, so Device follows its <c>patient</c> instead of being replicated.
        /// </remarks>
        public static readonly IReadOnlyDictionary<string, string> DefaultPlacementRules = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { "Device", "patient" },
            { "Linkage", "source" },
        };

        /// <summary>
        /// Gets or sets a value indicating whether sharding is enabled. When <c>false</c>, the server uses a single database.
        /// </summary>
        public bool Enabled { get; set; }

        /// <summary>
        /// Gets or sets the operations that were configured on but are turned off because sharded mode doesn't support them yet.
        /// Set at registration and logged at startup; not bound from configuration.
        /// </summary>
        internal IReadOnlyList<string> DisabledOperations { get; set; } = Array.Empty<string>();

        /// <summary>
        /// Gets or sets the number of placement buckets. It can't change once data is written.
        /// </summary>
        public int BucketCount { get; set; } = ShardPlacementHash.DefaultBucketCount;

        /// <summary>
        /// Gets or sets the catalog connection string. When empty, the catalog is the database in <c>SqlServer:ConnectionString</c>.
        /// </summary>
        public string CatalogConnectionString { get; set; }

        /// <summary>
        /// Gets the shards.
        /// </summary>
        public IList<ShardConfiguration> Shards { get; } = new List<ShardConfiguration>();

        /// <summary>
        /// Gets or sets the replicated resource types. When <c>null</c>, <see cref="DefaultReplicatedResourceTypes"/> is used.
        /// </summary>
        public IReadOnlyList<string> ReplicatedResourceTypes { get; set; }

        /// <summary>
        /// Gets or sets the placement rules (resource type to search parameter code). When <c>null</c>, <see cref="DefaultPlacementRules"/> is used.
        /// </summary>
        public IReadOnlyDictionary<string, string> PlacementRules { get; set; }

        /// <summary>
        /// Gets or sets how often the shard map is refreshed from the catalog.
        /// </summary>
        public int ShardMapRefreshIntervalSeconds { get; set; } = 60;

        /// <summary>
        /// Gets or sets how often the replica repair worker runs.
        /// </summary>
        public int ReplicaRepairIntervalSeconds { get; set; } = 10;

        /// <summary>
        /// Gets or sets the timeout of a cross-shard transaction. Every sequential transaction bundle runs in one, timed from its
        /// first write, so keep this longer than the bundle limit (<c>FhirServer:Bundle:MaxExecutionTimeInSeconds</c>, 100 by
        /// default): a slow bundle then ends with the bundle's own 408 rather than an aborted transaction.
        /// </summary>
        public int CrossShardTransactionTimeoutSeconds { get; set; } = 120;

        /// <summary>
        /// Gets or sets how transaction bundles that write to more than one database commit.
        /// </summary>
        public CrossShardTransactionMode CrossShardTransactionMode { get; set; } = CrossShardTransactionMode.Elastic;

        /// <summary>
        /// Gets or sets how many times a cross-shard transaction that the server runs as a whole (a parallel transaction bundle)
        /// is retried after a conflict or a transient failure.
        /// </summary>
        public int MaxCrossShardTransactionRetries { get; set; } = 3;

        /// <summary>
        /// Gets or sets the maximum number of shards queried in parallel by one request.
        /// </summary>
        public int MaxShardQueryParallelism { get; set; } = 16;

        /// <summary>
        /// Gets or sets the maximum connection pool size of each shard, per server instance. When <c>null</c>, each shard uses
        /// the catalog's <c>SqlServer:MaxPoolSize</c>. A pool's size bounds how many queries a server instance runs on that shard
        /// at once; requests over it wait for a connection. Each shard is a fraction of a single database's size, so the
        /// single-database pool size can let a hot shard run more queries than its worker limit: size it so that the instance
        /// count times this value, times the workers a parallel query uses, stays under the shard's worker limit.
        /// </summary>
        public int? ShardMaxPoolSize { get; set; }

        /// <summary>
        /// Gets or sets how long a locator or compartment pointer must go unwritten before the orphan cleanup watchdog may
        /// delete it. Routing rows are written before the resource, outside its transaction, so the grace period protects
        /// rows whose write is still in flight. It must exceed the cross-shard transaction timeout plus the
        /// <see cref="RoutingRowRefreshSeconds"/> after which a put refreshes an existing row.
        /// </summary>
        public int OrphanCleanupGracePeriodSeconds { get; set; } = 3600;

        /// <summary>
        /// Gets or sets how many rows of each routing table one orphan cleanup cycle reads at most on a shard. A cycle resumes
        /// where the previous one stopped and wraps at the end of the table, so every row is visited within
        /// table size / this limit cycles.
        /// </summary>
        public int OrphanCleanupScanLimit { get; set; } = 100_000;

        /// <summary>
        /// Gets the effective replicated resource types.
        /// </summary>
        /// <returns>The replicated resource types.</returns>
        public IReadOnlySet<string> ResolveReplicatedResourceTypes()
            => (ReplicatedResourceTypes ?? DefaultReplicatedResourceTypes).ToHashSet(StringComparer.Ordinal);

        /// <summary>
        /// Gets the effective placement rules.
        /// </summary>
        /// <returns>The placement rules.</returns>
        public IReadOnlyDictionary<string, string> ResolvePlacementRules()
            => PlacementRules == null
                ? DefaultPlacementRules
                : PlacementRules.ToDictionary(r => r.Key, r => r.Value, StringComparer.Ordinal);

        /// <summary>
        /// Gets the shards ordered by id. A shard's ordinal is its position in this list.
        /// </summary>
        /// <returns>The ordered shards.</returns>
        public IReadOnlyList<ShardConfiguration> OrderShardsById() => Shards.OrderBy(s => s.Id).ToList();

        /// <summary>
        /// Validates an enabled configuration.
        /// </summary>
        public void Validate()
        {
            if (!Enabled)
            {
                return;
            }

            ShardPlacementHash.ValidateBucketCount(BucketCount);

            if (Shards.Count == 0)
            {
                throw new InvalidOperationException($"{SectionName}:Shards must list at least one shard when sharding is enabled.");
            }

            if (Shards.Count > BucketCount)
            {
                throw new InvalidOperationException($"{SectionName}: there can't be more shards than buckets.");
            }

            if (CrossShardTransactionTimeoutSeconds <= 0)
            {
                throw new InvalidOperationException($"{SectionName}:{nameof(CrossShardTransactionTimeoutSeconds)} must be positive.");
            }

            if (MaxCrossShardTransactionRetries < 0)
            {
                throw new InvalidOperationException($"{SectionName}:{nameof(MaxCrossShardTransactionRetries)} can't be negative.");
            }

            if (OrphanCleanupGracePeriodSeconds <= CrossShardTransactionTimeoutSeconds + RoutingRowRefreshSeconds)
            {
                throw new InvalidOperationException(
                    $"{SectionName}:{nameof(OrphanCleanupGracePeriodSeconds)} must exceed {nameof(CrossShardTransactionTimeoutSeconds)} plus {RoutingRowRefreshSeconds} seconds.");
            }

            if (OrphanCleanupScanLimit <= 0)
            {
                throw new InvalidOperationException($"{SectionName}:{nameof(OrphanCleanupScanLimit)} must be positive.");
            }

            if (ShardMaxPoolSize.HasValue && (ShardMaxPoolSize < SqlRetryService.MinimumMaxPoolSize || ShardMaxPoolSize >= SqlRetryService.MaxPoolSizeLimit))
            {
                throw new InvalidOperationException(
                    $"{SectionName}:{nameof(ShardMaxPoolSize)} must be at least {SqlRetryService.MinimumMaxPoolSize} and less than {SqlRetryService.MaxPoolSizeLimit}.");
            }

            var ids = new HashSet<short>();
            foreach (ShardConfiguration shard in Shards)
            {
                if (shard.Id < 0)
                {
                    throw new InvalidOperationException($"{SectionName}: shard id {shard.Id} is negative.");
                }

                if (!ids.Add(shard.Id))
                {
                    throw new InvalidOperationException($"{SectionName}: shard id {shard.Id} is listed more than once.");
                }

                if (string.IsNullOrWhiteSpace(shard.ConnectionString))
                {
                    throw new InvalidOperationException($"{SectionName}: shard {shard.Id} has no connection string.");
                }
            }

            IReadOnlySet<string> replicated = ResolveReplicatedResourceTypes();
            foreach (string type in ResolvePlacementRules().Keys)
            {
                if (replicated.Contains(type))
                {
                    throw new InvalidOperationException($"{SectionName}: {type} can't be both replicated and have a placement rule.");
                }
            }
        }
    }
}
