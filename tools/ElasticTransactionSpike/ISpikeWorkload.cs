// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using Microsoft.Data.SqlClient;

namespace Microsoft.Health.Internal.Fhir.ElasticTransactionSpike;

/// <summary>Identifies one logical (possibly cross-database) transaction.</summary>
internal sealed record TxnContext(Guid TxnId, string RunKey, int Worker);

/// <summary>
/// The per-participant work done inside one distributed transaction.
/// Prepare/Finalize run outside the transaction (TransactionScopeOption.Suppress semantics via Enlist=false control
/// connections), mirroring how ADR 2611 section 5 calls MergeResourcesBeginTransaction/CommitTransaction.
/// </summary>
internal interface ISpikeWorkload
{
    string Name { get; }

    /// <summary>Creates/validates objects (<paramref name="createObjects"/>) and loads ids the workload needs.</summary>
    Task InitializeAsync(bool createObjects, CancellationToken cancellationToken);

    Task<object> PrepareAsync(SqlTarget target, CancellationToken cancellationToken);

    Task ExecuteAsync(SqlConnection connection, SqlTarget target, TxnContext txn, int participant, object state, CancellationToken cancellationToken);

    Task FinalizeAsync(SqlTarget target, object state, bool committed, CancellationToken cancellationToken);

    /// <summary>Counts committed rows of <paramref name="txn"/> using locking reads; returns null while rows are locked (in doubt).</summary>
    Task<int?> TryCountAsync(SqlTarget target, TxnContext txn, CancellationToken cancellationToken);

    /// <summary>Returns the transaction ids with committed rows for a run key; null while rows are locked.</summary>
    Task<HashSet<Guid>> TryGetCommittedTxnIdsAsync(SqlTarget target, string runKey, CancellationToken cancellationToken);

    /// <summary>Database-local invariant check; returns null when the invariant holds.</summary>
    Task<string> CheckLocalInvariantAsync(SqlTarget target, CancellationToken cancellationToken);
}

internal static class WorkloadFactory
{
    public static ISpikeWorkload Create(SpikeOptions options, SqlConnectionFactory factory)
    {
        return options.Workload switch
        {
            "merge" => new MergeResourcesWorkload(options, factory),
            _ => new SimpleWorkload(options, factory),
        };
    }

    public static bool IsLockTimeout(SqlException ex) => ex.Number == 1222;
}
