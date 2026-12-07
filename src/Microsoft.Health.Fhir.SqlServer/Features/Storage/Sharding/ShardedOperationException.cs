// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using EnsureThat;

namespace Microsoft.Health.Fhir.SqlServer.Features.Storage.Sharding
{
    /// <summary>
    /// Thrown by an <see cref="IShardedMergeCoordinator"/> when one or more shards fail in a multi-shard operation.
    /// Shards are independent, so shards listed in <see cref="CompletedResults"/> have already committed.
    /// <see cref="Exception.InnerException"/> is the first shard failure.
    /// </summary>
    /// <typeparam name="TResult">The per-shard result type.</typeparam>
    public sealed class ShardedOperationException<TResult> : Exception
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="ShardedOperationException{TResult}"/> class.
        /// </summary>
        /// <param name="completedResults">Results of the shards that completed, keyed by shard ID.</param>
        /// <param name="failures">Failures of the shards that did not complete, keyed by shard ID.</param>
        /// <param name="primaryFailure">The first shard failure.</param>
        public ShardedOperationException(
            IReadOnlyDictionary<int, TResult> completedResults,
            IReadOnlyDictionary<int, Exception> failures,
            Exception primaryFailure)
            : base(BuildMessage(completedResults, failures), EnsureArg.IsNotNull(primaryFailure, nameof(primaryFailure)))
        {
            CompletedResults = completedResults;
            Failures = failures;
        }

        /// <summary>
        /// Gets the results of the shards that completed (and committed), keyed by shard ID.
        /// </summary>
        public IReadOnlyDictionary<int, TResult> CompletedResults { get; }

        /// <summary>
        /// Gets the failures of the shards that did not complete, keyed by shard ID.
        /// </summary>
        public IReadOnlyDictionary<int, Exception> Failures { get; }

        private static string BuildMessage(IReadOnlyDictionary<int, TResult> completedResults, IReadOnlyDictionary<int, Exception> failures)
        {
            EnsureArg.IsNotNull(completedResults, nameof(completedResults));
            EnsureArg.IsNotNull(failures, nameof(failures));

            return string.Format(
                CultureInfo.InvariantCulture,
                "Sharded operation failed on shard(s) [{0}]; shard(s) [{1}] completed and were not rolled back.",
                string.Join(",", failures.Keys.Order()),
                string.Join(",", completedResults.Keys.Order()));
        }
    }
}
