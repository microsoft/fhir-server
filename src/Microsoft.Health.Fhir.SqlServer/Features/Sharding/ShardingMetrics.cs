// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Threading;
using EnsureThat;

namespace Microsoft.Health.Fhir.SqlServer.Features.Sharding
{
    /// <summary>
    /// Metrics of the sharded data store: replica writes, failures and the repair backlog.
    /// </summary>
    public sealed class ShardingMetrics
    {
        /// <summary>
        /// The meter name, shared with the server's other metrics.
        /// </summary>
        public const string MeterName = "FhirServer";

        private readonly Counter<long> _replicaWrites;
        private readonly Counter<long> _replicaFailures;
        private readonly Counter<long> _replicaRepairs;
        private readonly Histogram<double> _replicaLatency;
        private readonly Counter<long> _importedResources;
        private readonly Counter<long> _chainResolutions;
        private readonly Counter<long> _chainLimitExceeded;
        private readonly Counter<long> _chainsRestrictedToOuter;
        private readonly Counter<long> _crossShardIncludes;
        private readonly Counter<long> _includesWithheld;
        private readonly Counter<long> _chainsEvaluatedPerShard;
        private readonly Counter<long> _transactionCommits;
        private readonly Counter<long> _transactionRollbacks;
        private readonly Counter<long> _transactionRetries;
        private readonly Histogram<int> _transactionShards;
        private readonly Counter<long> _locatorsReleased;
        private readonly Counter<long> _locatorsReplaced;
        private readonly Counter<long> _locatorReleaseFailures;
        private readonly Counter<long> _orphanRowsScanned;
        private readonly Counter<long> _orphanRowsDeleted;
        private readonly Histogram<double> _orphanPassDuration;
        private readonly TimeProvider _timeProvider;
        private ReplicaRepairStats _repairStats = ReplicaRepairStats.Empty;

        /// <summary>
        /// Initializes a new instance of the <see cref="ShardingMetrics"/> class.
        /// </summary>
        /// <param name="meterFactory">The meter factory.</param>
        public ShardingMetrics(IMeterFactory meterFactory)
            : this(meterFactory, TimeProvider.System)
        {
        }

        internal ShardingMetrics(IMeterFactory meterFactory, TimeProvider timeProvider)
        {
            EnsureArg.IsNotNull(meterFactory, nameof(meterFactory));
            _timeProvider = EnsureArg.IsNotNull(timeProvider, nameof(timeProvider));

#pragma warning disable CA2000 // The meter factory owns and disposes the meters it creates.
            Meter meter = meterFactory.Create(MeterName);
#pragma warning restore CA2000
            _replicaWrites = meter.CreateCounter<long>("Sharding.Replica.Writes", description: "Replica copies written to a shard.");
            _replicaFailures = meter.CreateCounter<long>("Sharding.Replica.Failures", description: "Replica copies that failed and were queued for repair.");
            _replicaRepairs = meter.CreateCounter<long>("Sharding.Replica.Repairs", description: "Queued replica copies that were repaired.");
            _replicaLatency = meter.CreateHistogram<double>("Sharding.Replica.Latency", unit: "ms", description: "Time to copy a replicated resource to the other shards.");
            _importedResources = meter.CreateCounter<long>("Sharding.Import.Resources", description: "Resources imported into a shard.");
            _chainResolutions = meter.CreateCounter<long>("Sharding.Search.ChainResolutions", description: "Chained or _has search parameters resolved across shards.");
            _chainLimitExceeded = meter.CreateCounter<long>("Sharding.Search.ChainLimitExceeded", description: "Cross-shard chained searches rejected because the intermediate result exceeded the limit.");
            _chainsRestrictedToOuter = meter.CreateCounter<long>("Sharding.Search.ChainsRestrictedToOuter", description: "Cross-shard chained searches evaluated outer-first because their other conditions name few resources.");
            _crossShardIncludes = meter.CreateCounter<long>("Sharding.Search.CrossShardIncludes", description: "Included resources read from other shards than their matches.");
            _includesWithheld = meter.CreateCounter<long>("Sharding.Search.CrossShardIncludesWithheld", description: "Search pages whose cross-shard includes were withheld because fine-grained access control applies.");
            _chainsEvaluatedPerShard = meter.CreateCounter<long>("Sharding.Search.ChainsEvaluatedPerShard", description: "Cross-shard chained searches evaluated within each shard because fine-grained access control applies.");
            _transactionCommits = meter.CreateCounter<long>("Sharding.Transaction.Commits", description: "Cross-shard transactions committed.");
            _transactionRollbacks = meter.CreateCounter<long>("Sharding.Transaction.Rollbacks", description: "Cross-shard transactions rolled back.");
            _transactionRetries = meter.CreateCounter<long>("Sharding.Transaction.Retries", description: "Whole cross-shard transactions retried after a transient failure or conflict.");
            _transactionShards = meter.CreateHistogram<int>("Sharding.Transaction.Shards", description: "Shards enlisted by a transaction bundle.");
            _locatorsReleased = meter.CreateCounter<long>("Sharding.Locators.Released", description: "Locators removed because the write that placed the resource failed.");
            _locatorsReplaced = meter.CreateCounter<long>("Sharding.Locators.Replaced", description: "Locators of resources that don't exist, replaced by the placement of a new write.");
            _locatorReleaseFailures = meter.CreateCounter<long>("Sharding.Locators.ReleaseFailures", description: "Locators of failed writes that could not be removed.");
            _orphanRowsScanned = meter.CreateCounter<long>("Sharding.OrphanCleanup.RowsScanned", description: "Locator and compartment pointer rows read by the orphan cleanup.");
            _orphanRowsDeleted = meter.CreateCounter<long>("Sharding.OrphanCleanup.RowsDeleted", description: "Orphaned locator and compartment pointer rows deleted by the orphan cleanup.");
            _orphanPassDuration = meter.CreateHistogram<double>("Sharding.OrphanCleanup.PassDuration", unit: "s", description: "Time for the orphan cleanup to visit every row of a routing table once.");
            meter.CreateObservableGauge("Sharding.Replica.RepairBacklog", () => Volatile.Read(ref _repairStats).Backlog, description: "Replica copies waiting for repair.");
            meter.CreateObservableGauge("Sharding.Replica.RepairLag", GetRepairLagSeconds, unit: "s", description: "Age of the oldest replica copy waiting for repair.");
        }

        /// <summary>
        /// Gets the last observed repair statistics.
        /// </summary>
        public ReplicaRepairStats RepairStats => Volatile.Read(ref _repairStats);

        /// <summary>
        /// Gets the age of the oldest pending repair in seconds, or 0 when the backlog is empty.
        /// </summary>
        /// <returns>The age.</returns>
        public double GetRepairLagSeconds()
        {
            DateTime? oldest = Volatile.Read(ref _repairStats).OldestEnqueueDate;
            return oldest == null ? 0 : Math.Max(0, (_timeProvider.GetUtcNow().UtcDateTime - oldest.Value).TotalSeconds);
        }

        /// <summary>
        /// Records successful replica copies.
        /// </summary>
        /// <param name="shardId">The shard.</param>
        /// <param name="count">The number of resources.</param>
        public void ReplicaWritten(short shardId, int count) => _replicaWrites.Add(count, new KeyValuePair<string, object>("shard", shardId));

        /// <summary>
        /// Records failed replica copies.
        /// </summary>
        /// <param name="shardId">The shard.</param>
        /// <param name="count">The number of resources.</param>
        public void ReplicaFailed(short shardId, int count) => _replicaFailures.Add(count, new KeyValuePair<string, object>("shard", shardId));

        /// <summary>
        /// Records a repaired replica copy.
        /// </summary>
        /// <param name="shardId">The shard.</param>
        public void ReplicaRepaired(short shardId) => _replicaRepairs.Add(1, new KeyValuePair<string, object>("shard", shardId));

        /// <summary>
        /// Records the time taken to copy resources to the other shards.
        /// </summary>
        /// <param name="milliseconds">The elapsed time.</param>
        public void RecordReplicaLatency(double milliseconds) => _replicaLatency.Record(milliseconds);

        /// <summary>
        /// Records resources imported into a shard.
        /// </summary>
        /// <param name="shardId">The shard.</param>
        /// <param name="count">The number of resources.</param>
        public void ResourcesImported(short shardId, int count) => _importedResources.Add(count, new KeyValuePair<string, object>("shard", shardId));

        /// <summary>
        /// Records a chained or <c>_has</c> search parameter resolved across shards.
        /// </summary>
        /// <param name="reversed">Whether the chain is reversed (<c>_has</c>).</param>
        public void ChainResolved(bool reversed) => _chainResolutions.Add(1, new KeyValuePair<string, object>("reversed", reversed));

        /// <summary>
        /// Records a cross-shard chained search rejected because its intermediate result exceeded the limit.
        /// </summary>
        public void ChainLimitExceeded() => _chainLimitExceeded.Add(1);

        /// <summary>
        /// Records a cross-shard chained search evaluated outer-first.
        /// </summary>
        public void ChainRestrictedToOuter() => _chainsRestrictedToOuter.Add(1);

        /// <summary>
        /// Records a search page whose cross-shard includes were withheld because fine-grained access control applies.
        /// </summary>
        public void IncludesWithheld() => _includesWithheld.Add(1);

        /// <summary>
        /// Records a cross-shard chained search evaluated within each shard because fine-grained access control applies.
        /// </summary>
        public void ChainEvaluatedPerShard() => _chainsEvaluatedPerShard.Add(1);

        /// <summary>
        /// Records the end of a transaction bundle's write.
        /// </summary>
        /// <param name="shards">The number of shards the transaction enlisted.</param>
        /// <param name="committed">Whether the transaction committed.</param>
        public void TransactionCompleted(int shards, bool committed)
        {
            _transactionShards.Record(shards);
            if (committed)
            {
                _transactionCommits.Add(1, new KeyValuePair<string, object>("shards", shards));
            }
            else
            {
                _transactionRollbacks.Add(1, new KeyValuePair<string, object>("shards", shards));
            }
        }

        /// <summary>
        /// Records a whole cross-shard transaction retry.
        /// </summary>
        public void TransactionRetried() => _transactionRetries.Add(1);

        /// <summary>
        /// Records locators removed because the writes that placed their resources failed.
        /// </summary>
        /// <param name="count">The number of locators.</param>
        public void LocatorsReleased(int count) => _locatorsReleased.Add(count);

        /// <summary>
        /// Records locators of resources that don't exist, replaced by the placement of a new write.
        /// </summary>
        /// <param name="count">The number of locators.</param>
        public void LocatorsReplaced(int count) => _locatorsReplaced.Add(count);

        /// <summary>
        /// Records locators of failed writes that could not be removed.
        /// </summary>
        /// <param name="count">The number of locators.</param>
        public void LocatorReleaseFailed(int count) => _locatorReleaseFailures.Add(count);

        /// <summary>
        /// Records rows of a routing table read and deleted by one orphan cleanup cycle.
        /// </summary>
        /// <param name="table">The table.</param>
        /// <param name="shardId">The shard.</param>
        /// <param name="scanned">The number of rows read.</param>
        /// <param name="deleted">The number of orphaned rows deleted.</param>
        public void OrphanCleanupCycle(string table, short shardId, int scanned, int deleted)
        {
            var tags = new[] { new KeyValuePair<string, object>("table", table), new KeyValuePair<string, object>("shard", shardId) };
            _orphanRowsScanned.Add(scanned, tags);
            _orphanRowsDeleted.Add(deleted, tags);
        }

        /// <summary>
        /// Records the time the orphan cleanup took to visit every row of a routing table once.
        /// </summary>
        /// <param name="table">The table.</param>
        /// <param name="shardId">The shard.</param>
        /// <param name="seconds">The elapsed time.</param>
        public void OrphanCleanupPassCompleted(string table, short shardId, double seconds)
            => _orphanPassDuration.Record(seconds, new KeyValuePair<string, object>("table", table), new KeyValuePair<string, object>("shard", shardId));

        /// <summary>
        /// Records the included resources a search page read from other shards than their matches.
        /// </summary>
        /// <param name="count">The number of resources added.</param>
        public void IncludesCompleted(int count)
        {
            if (count > 0)
            {
                _crossShardIncludes.Add(count);
            }
        }

        /// <summary>
        /// Updates the repair backlog statistics reported by the gauges.
        /// </summary>
        /// <param name="stats">The statistics.</param>
        public void UpdateRepairStats(ReplicaRepairStats stats) => Volatile.Write(ref _repairStats, stats ?? ReplicaRepairStats.Empty);
    }
}
