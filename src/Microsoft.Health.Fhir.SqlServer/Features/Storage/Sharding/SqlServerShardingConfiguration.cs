// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;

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
        /// Gets or sets an explicit override for the Branch 2 application-level transaction search query rewrite
        /// (visibility watermark predicate + <c>ROW_NUMBER()</c> deduplication + deferred <c>TOP</c>).
        /// When <c>null</c> (default), the rewrite is active automatically when <see cref="Enabled"/> is <c>true</c>
        /// and <see cref="TransactionMode"/> is <see cref="ShardTransactionMode.AppLevelTx"/>.
        /// Set to <c>true</c> even with <see cref="Enabled"/> = <c>false</c> to A/B benchmark SQL search query plans on a single shard.
        /// </summary>
        public bool? EnableAppLevelTxSearchRewrite { get; set; }

        /// <summary>
        /// Gets or sets the search query rewrite strategy used when <see cref="IsAppLevelTxSearchRewriteEnabled"/> is <c>true</c>.
        /// Defaults to <see cref="AppLevelTxSearchRewriteMode.FullDedup"/> (baseline rewrite with deferred <c>TOP</c>).
        /// </summary>
        public AppLevelTxSearchRewriteMode AppLevelTxSearchRewriteMode { get; set; } = AppLevelTxSearchRewriteMode.FullDedup;

        /// <summary>
        /// Gets or sets the in-memory cache TTL (in milliseconds) for the Control DB global visibility watermark.
        /// Defaults to <c>1000</c> ms. Set to <c>0</c> to query the Control DB on every search.
        /// </summary>
        public int VisibilityBoundaryCacheTtlMs { get; set; } = 1000;

        /// <summary>
        /// Gets or sets the lease duration (in seconds) assigned to new global transactions in <c>dbo.GlobalTransactions</c>.
        /// Defaults to <c>300</c> seconds.
        /// </summary>
        public int GlobalTransactionLeaseSeconds { get; set; } = 300;

        /// <summary>
        /// Gets or sets how many minutes <c>Finalized</c> rows are retained in <c>dbo.GlobalTransactions</c> before being purged by the sweeper.
        /// Defaults to <c>60</c> minutes.
        /// </summary>
        public int FinalizedTransactionRetentionMinutes { get; set; } = 60;

        /// <summary>
        /// Gets or sets an optional static visibility boundary used instead of querying the Control DB.
        /// Useful for single-shard SQL plan A/B benchmarking without deploying <c>dbo.GlobalTransactions</c>.
        /// </summary>
        public long? StaticVisibilityBoundary { get; set; }

        /// <summary>
        /// Gets a value indicating whether full application-level cross-shard transaction mode is active.
        /// </summary>
        public bool IsAppLevelTxActive => Enabled && TransactionMode == ShardTransactionMode.AppLevelTx;

        /// <summary>
        /// Gets a value indicating whether the Branch 2 search query rewrite is currently active.
        /// </summary>
        public bool IsAppLevelTxSearchRewriteEnabled =>
            EnableAppLevelTxSearchRewrite ?? IsAppLevelTxActive;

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
            if (VisibilityBoundaryCacheTtlMs < 0)
            {
                throw new InvalidOperationException(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "{0}:VisibilityBoundaryCacheTtlMs must be greater than or equal to 0, but was {1}.",
                        SectionName,
                        VisibilityBoundaryCacheTtlMs));
            }

            if (GlobalTransactionLeaseSeconds < 1)
            {
                throw new InvalidOperationException(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "{0}:GlobalTransactionLeaseSeconds must be at least 1, but was {1}.",
                        SectionName,
                        GlobalTransactionLeaseSeconds));
            }

            if (FinalizedTransactionRetentionMinutes < 0)
            {
                throw new InvalidOperationException(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "{0}:FinalizedTransactionRetentionMinutes must be greater than or equal to 0, but was {1}.",
                        SectionName,
                        FinalizedTransactionRetentionMinutes));
            }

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
