// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Diagnostics;
using System.Transactions;
using Microsoft.Data.SqlClient;

namespace Microsoft.Health.Internal.Fhir.ElasticTransactionSpike;

/// <summary>How one logical transaction is executed.</summary>
internal sealed class TxnPlan
{
    /// <summary>Storage target per logical participant (the baseline maps every participant to target 0).</summary>
    public IReadOnlyList<SqlTarget> Participants { get; init; }

    /// <summary>Re-use one connection for all participants: the non-promoting single-database baseline.</summary>
    public bool SingleConnection { get; init; }

    public bool CaptureDiagnostics { get; init; }

    public TimeSpan Timeout { get; init; }

    /// <summary>Fault hook: runs after every participant has executed, before scope.Complete().</summary>
    public Func<TxnRuntime, CancellationToken, Task> BeforeComplete { get; init; }

    /// <summary>
    /// Fault hook: runs after scope.Complete(), immediately before scope.Dispose() starts the commit. It runs without
    /// the ambient transaction (Transaction.Current throws once the scope is complete).
    /// </summary>
    public Func<TxnRuntime, Task> BeforeCommit { get; init; }
}

/// <summary>Live state of a running transaction, visible to fault hooks.</summary>
internal sealed class TxnRuntime
{
    public TxnContext Context { get; init; }

    public List<SqlConnection> Connections { get; } = [];

    public List<int> ServerProcessIds { get; } = [];

    public List<SqlTarget> Targets { get; } = [];
}

internal sealed class ParticipantDiagnostics
{
    public int Participant { get; set; }

    public string Target { get; set; }

    public int Spid { get; set; }

    public double OpenMs { get; set; }

    public Guid DistributedIdAfterOpen { get; set; }

    public string ServerTransaction { get; set; }

    public Guid? TransactionUow { get; set; }

    public bool? IsLocal { get; set; }

    public bool? IsEnlisted { get; set; }

    public int? TransactionType { get; set; }

    public int? DtcState { get; set; }

    public string DmvError { get; set; }
}

internal sealed class TxnResult
{
    public Guid TxnId { get; set; }

    public bool Committed { get; set; }

    public string ErrorType { get; set; }

    public string Error { get; set; }

    public string HookError { get; set; }

    public double PrepareMs { get; set; }

    public double TotalMs { get; set; }

    public double PromotionMs { get; set; }

    public double CommitMs { get; set; }

    public double LockHoldMs { get; set; }

    public Guid DistributedId { get; set; }

    public Guid PromoterType { get; set; }

    public List<ParticipantDiagnostics> Participants { get; } = [];
}

internal sealed class DistributedTransactionRunner
{
    private const string DmvSql = """
        SELECT ST.is_local, ST.is_enlisted, AT.transaction_id, AT.transaction_uow, AT.transaction_type, AT.dtc_state, AT.name
          FROM sys.dm_tran_session_transactions ST
               JOIN sys.dm_tran_active_transactions AT ON AT.transaction_id = ST.transaction_id
          WHERE ST.session_id = @@SPID
        """;

    private readonly SqlConnectionFactory _factory;
    private readonly ISpikeWorkload _workload;

    public DistributedTransactionRunner(SqlConnectionFactory factory, ISpikeWorkload workload)
    {
        _factory = factory;
        _workload = workload;
    }

    /// <summary>Azure SQL's non-MSDTC promoter type (SqlClient's GlobalTransactions promoter).</summary>
    public static Guid AzureSqlPromoterType { get; } = new("1C742CAF-6680-40EA-9C26-6B6846079764");

    public async Task<TxnResult> RunAsync(TxnContext context, TxnPlan plan, CancellationToken cancellationToken)
    {
        var result = new TxnResult { TxnId = context.TxnId };
        var runtime = new TxnRuntime { Context = context };
        int n = plan.Participants.Count;
        object[] states = new object[n];
        var total = Stopwatch.StartNew();
        bool committed = false;
        try
        {
            for (int i = 0; i < n; i++)
            {
                states[i] = await _workload.PrepareAsync(plan.Participants[i], cancellationToken);
            }

            result.PrepareMs = total.Elapsed.TotalMilliseconds;
            double firstWriteMs = 0;
            double commitStartMs;
            var options = new TransactionOptions { IsolationLevel = IsolationLevel.ReadCommitted, Timeout = plan.Timeout };
            using (var scope = new TransactionScope(TransactionScopeOption.RequiresNew, options, TransactionScopeAsyncFlowOption.Enabled))
            {
                try
                {
                    SqlConnection shared = null;
                    for (int i = 0; i < n; i++)
                    {
                        SqlConnection connection = shared;
                        if (connection == null)
                        {
                            var open = Stopwatch.StartNew();
                            connection = await _factory.OpenEnlistedAsync(plan.Participants[i], cancellationToken);
                            runtime.Connections.Add(connection);
                            runtime.ServerProcessIds.Add(connection.ServerProcessId);
                            runtime.Targets.Add(plan.Participants[i]);
                            double openMs = open.Elapsed.TotalMilliseconds;
                            if (i == 1)
                            {
                                result.PromotionMs = openMs;
                            }

                            if (plan.CaptureDiagnostics)
                            {
                                result.Participants.Add(new ParticipantDiagnostics
                                {
                                    Participant = i,
                                    Target = plan.Participants[i].Name,
                                    Spid = connection.ServerProcessId,
                                    OpenMs = openMs,
                                    DistributedIdAfterOpen = Transaction.Current.TransactionInformation.DistributedIdentifier,
                                });
                            }

                            if (plan.SingleConnection)
                            {
                                shared = connection;
                            }
                        }

                        await _workload.ExecuteAsync(connection, plan.Participants[i], context, i, states[i], cancellationToken);
                        if (i == 0)
                        {
                            firstWriteMs = total.Elapsed.TotalMilliseconds;
                        }
                    }

                    if (plan.CaptureDiagnostics)
                    {
                        for (int c = 0; c < runtime.Connections.Count; c++)
                        {
                            await CaptureServerTransactionAsync(runtime.Connections[c], result.Participants[c], cancellationToken);
                        }
                    }

                    if (plan.BeforeComplete != null)
                    {
                        await plan.BeforeComplete(runtime, cancellationToken);
                    }

                    result.DistributedId = Transaction.Current.TransactionInformation.DistributedIdentifier;
                    result.PromoterType = Transaction.Current.PromoterType;
                    scope.Complete();
                }
                finally
                {
                    foreach (SqlConnection connection in runtime.Connections)
                    {
                        await connection.DisposeAsync();
                    }
                }

                if (plan.BeforeCommit != null)
                {
                    Task hook;
                    using (ExecutionContext.SuppressFlow())
                    {
                        hook = Task.Run(() => plan.BeforeCommit(runtime), CancellationToken.None);
                    }

                    try
                    {
                        await hook;
                    }
                    catch (Exception ex)
                    {
                        // The scope is already complete, so throwing here would still commit; record it instead.
                        result.HookError = $"{ex.GetType().Name}: {ex.Message}";
                    }
                }

                commitStartMs = total.Elapsed.TotalMilliseconds;
            }

            double commitEndMs = total.Elapsed.TotalMilliseconds;
            result.CommitMs = commitEndMs - commitStartMs;
            result.LockHoldMs = commitEndMs - firstWriteMs;
            committed = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            Exception root = ex is TransactionAbortedException && ex.InnerException != null ? ex.InnerException : ex;
            result.ErrorType = ex is TransactionAbortedException ? $"TransactionAborted({root.GetType().Name})" : ex.GetType().Name;
            if (root is SqlException sql)
            {
                result.ErrorType += $"#{sql.Number}";
            }

            result.Error = root.Message;
        }
        finally
        {
            result.TotalMs = total.Elapsed.TotalMilliseconds;
            result.Committed = committed;
            for (int i = 0; i < n; i++)
            {
                if (states[i] != null)
                {
                    try
                    {
                        await _workload.FinalizeAsync(plan.Participants[i], states[i], committed, CancellationToken.None);
                    }
                    catch (Exception ex)
                    {
                        SpikeLog.Warn($"finalize failed for {plan.Participants[i].Name}: {ex.Message}");
                    }
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Polls every participant with locking reads until no rows are locked (any in-doubt branch is resolved) and
    /// classifies the outcome. "partial" is an atomicity violation.
    /// </summary>
    public async Task<AtomicityOutcome> VerifyAsync(TxnContext context, IReadOnlyList<SqlTarget> participants, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        int attempts = 0;
        while (true)
        {
            attempts++;
            var counts = new List<int?>();
            foreach (SqlTarget target in participants)
            {
                counts.Add(await _workload.TryCountAsync(target, context, cancellationToken));
            }

            if (counts.TrueForAll(c => c.HasValue))
            {
                int present = counts.Count(c => c.Value > 0);
                string outcome = present == 0 ? "none" : present == participants.Count ? "all" : "partial";
                return new AtomicityOutcome(outcome, sw.Elapsed.TotalSeconds, attempts, counts.Select(c => c.Value).ToArray());
            }

            if (sw.Elapsed > timeout)
            {
                return new AtomicityOutcome("unresolved", sw.Elapsed.TotalSeconds, attempts, counts.Select(c => c ?? -1).ToArray());
            }

            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
        }
    }

    private static async Task CaptureServerTransactionAsync(SqlConnection connection, ParticipantDiagnostics diagnostics, CancellationToken cancellationToken)
    {
        try
        {
            await using var command = new SqlCommand(DmvSql, connection);
            await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                diagnostics.IsLocal = reader.GetBoolean(0);
                diagnostics.IsEnlisted = reader.GetBoolean(1);
                diagnostics.TransactionUow = reader.IsDBNull(3) ? null : reader.GetGuid(3);
                diagnostics.TransactionType = reader.GetInt32(4);
                diagnostics.DtcState = reader.GetInt32(5);
                diagnostics.ServerTransaction = $"id={reader.GetInt64(2)} name={(reader.IsDBNull(6) ? string.Empty : reader.GetString(6))}";
            }
            else
            {
                diagnostics.DmvError = "no row in sys.dm_tran_session_transactions for @@SPID";
            }
        }
        catch (SqlException ex)
        {
            diagnostics.DmvError = ex.Message;
        }
    }
}

internal sealed record AtomicityOutcome(string Outcome, double SecondsToResolve, int Attempts, int[] RowCounts);
