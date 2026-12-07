// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Transactions;

namespace Microsoft.Health.Fhir.SqlServer.Features.Storage.Sharding
{
    /// <summary>
    /// Configuration options for horizontal SQL Server sharding bound from the <c>SqlServer:Sharding</c> section.
    /// </summary>
    public class SqlServerShardingConfiguration
    {
        /// <summary>
        /// Configuration section name for SQL Server sharding settings.
        /// </summary>
        public const string SectionName = "SqlServer:Sharding";

        /// <summary>
        /// Gets or sets a value indicating whether SQL Server sharding is enabled. Defaults to <c>false</c>.
        /// </summary>
        public bool Enabled { get; set; }

        /// <summary>
        /// Gets or sets the number of data shards. Defaults to <c>1</c>.
        /// </summary>
        public int ShardCount { get; set; } = 1;

        /// <summary>
        /// Gets the explicit list of per-shard SQL Server connection strings ordered by zero-based shard ID.
        /// </summary>
        public IList<string> ShardConnectionStrings { get; } = new List<string>();

        /// <summary>
        /// Gets or sets a format template for shard connection strings (for example,
        /// <c>Server=myserver.database.windows.net;Database=shard_{0:D3};...</c>), where <c>{0}</c> is the zero-based shard ID.
        /// Used when <see cref="ShardConnectionStrings"/> is empty.
        /// </summary>
        public string ShardConnectionStringTemplate { get; set; }

        /// <summary>
        /// Gets or sets the cross-shard transaction coordination mode. Defaults to <see cref="ShardTransactionMode.None"/>.
        /// </summary>
        public ShardTransactionMode TransactionMode { get; set; } = ShardTransactionMode.None;

        /// <summary>
        /// Gets or sets the timeout applied to ambient <see cref="System.Transactions.TransactionScope"/> instances
        /// when <see cref="TransactionMode"/> is <see cref="ShardTransactionMode.Elastic2PC"/>. Defaults to 5 minutes.
        /// Must not exceed <see cref="TransactionManager.MaximumTimeout"/>.
        /// </summary>
        public TimeSpan ElasticTransactionTimeout { get; set; } = TimeSpan.FromMinutes(5);

        /// <summary>
        /// Gets or sets whether shard merges inside an Elastic 2PC <see cref="TransactionScope"/> execute
        /// sequentially or concurrently via <see cref="Transaction.DependentClone(DependentCloneOption)"/>.
        /// Defaults to <see cref="Elastic2PCShardExecutionMode.Sequential"/>.
        /// </summary>
        public Elastic2PCShardExecutionMode Elastic2PCShardExecution { get; set; } = Elastic2PCShardExecutionMode.Sequential;

        /// <summary>
        /// Gets the active shard count (<see cref="ShardCount"/> when <see cref="Enabled"/> is true; otherwise <c>1</c>).
        /// </summary>
        public int EffectiveShardCount => Enabled ? ShardCount : 1;

        /// <summary>
        /// Gets a value indicating whether sharding is enabled and separate shard connection strings are configured.
        /// </summary>
        public bool UseSeparateShardConnections =>
            Enabled && (ShardConnectionStrings.Count > 0 || !string.IsNullOrWhiteSpace(ShardConnectionStringTemplate));

        /// <summary>
        /// Validates the sharding configuration and throws <see cref="InvalidOperationException"/> if invalid.
        /// </summary>
        public void Validate()
        {
            if (!Enabled)
            {
                return;
            }

            if (ShardCount < 1)
            {
                throw new InvalidOperationException(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "{0}:ShardCount must be at least 1 when sharding is enabled, but was {1}.",
                        SectionName,
                        ShardCount));
            }

            if (!Enum.IsDefined(TransactionMode))
            {
                throw new InvalidOperationException(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "{0}:TransactionMode value '{1}' is not valid.",
                        SectionName,
                        TransactionMode));
            }

            if (!Enum.IsDefined(Elastic2PCShardExecution))
            {
                throw new InvalidOperationException(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "{0}:Elastic2PCShardExecution value '{1}' is not valid.",
                        SectionName,
                        Elastic2PCShardExecution));
            }

            if (TransactionMode == ShardTransactionMode.Elastic2PC)
            {
                if (ElasticTransactionTimeout <= TimeSpan.Zero)
                {
                    throw new InvalidOperationException(
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "{0}:ElasticTransactionTimeout must be greater than zero when TransactionMode is Elastic2PC, but was {1}.",
                            SectionName,
                            ElasticTransactionTimeout));
                }

                if (ElasticTransactionTimeout > TransactionManager.MaximumTimeout)
                {
                    throw new InvalidOperationException(
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "{0}:ElasticTransactionTimeout ({1}) exceeds System.Transactions.TransactionManager.MaximumTimeout ({2}), which would silently cap the scope timeout.",
                            SectionName,
                            ElasticTransactionTimeout,
                            TransactionManager.MaximumTimeout));
                }
            }

            if (ShardConnectionStrings.Count > 0)
            {
                if (ShardConnectionStrings.Count < ShardCount)
                {
                    throw new InvalidOperationException(
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "{0}:ShardConnectionStrings contains {1} entries, which is fewer than ShardCount ({2}).",
                            SectionName,
                            ShardConnectionStrings.Count,
                            ShardCount));
                }

                for (int i = 0; i < ShardCount; i++)
                {
                    if (string.IsNullOrWhiteSpace(ShardConnectionStrings[i]))
                    {
                        throw new InvalidOperationException(
                            string.Format(
                                CultureInfo.InvariantCulture,
                                "{0}:ShardConnectionStrings[{1}] cannot be null or whitespace.",
                                SectionName,
                                i));
                    }
                }
            }
        }

        /// <summary>
        /// Resolves the SQL Server connection string for the specified zero-based <paramref name="shardId"/>.
        /// </summary>
        /// <param name="shardId">The zero-based shard identifier in <c>[0, EffectiveShardCount)</c>.</param>
        /// <param name="fallbackConnectionString">Optional fallback connection string (typically the control DB connection string).</param>
        /// <returns>The resolved SQL Server connection string for the shard.</returns>
        public string GetShardConnectionString(int shardId, string fallbackConnectionString = null)
        {
            Validate();

            int shardCount = EffectiveShardCount;
            if (shardId < 0 || shardId >= shardCount)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(shardId),
                    shardId,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Shard ID must be between 0 and {0}.",
                        shardCount - 1));
            }

            if (!Enabled)
            {
                if (!string.IsNullOrWhiteSpace(fallbackConnectionString))
                {
                    return fallbackConnectionString;
                }

                throw new InvalidOperationException("A fallback connection string is required when sharding is disabled.");
            }

            if (ShardConnectionStrings.Count > 0)
            {
                return ShardConnectionStrings[shardId];
            }

            if (!string.IsNullOrWhiteSpace(ShardConnectionStringTemplate))
            {
                string formatted = string.Format(CultureInfo.InvariantCulture, ShardConnectionStringTemplate, shardId);
                if (string.IsNullOrWhiteSpace(formatted))
                {
                    throw new InvalidOperationException(
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "{0}:ShardConnectionStringTemplate produced an empty connection string for shard {1}.",
                            SectionName,
                            shardId));
                }

                return formatted;
            }

            if (!string.IsNullOrWhiteSpace(fallbackConnectionString))
            {
                return fallbackConnectionString;
            }

            throw new InvalidOperationException(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "No shard connection string is configured for shard {0}. Set {1}:ShardConnectionStrings or {1}:ShardConnectionStringTemplate.",
                    shardId,
                    SectionName));
        }
    }
}
