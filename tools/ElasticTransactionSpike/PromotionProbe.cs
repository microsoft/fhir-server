// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

namespace Microsoft.Health.Internal.Fhir.ElasticTransactionSpike;

/// <summary>
/// Proves or disproves promotion. Success means, for a transaction spanning all targets:
/// the client sees a non-empty DistributedIdentifier with Azure SQL's promoter type, every participant's server-side
/// transaction is enlisted with the same non-empty unit of work, the commit succeeds, and the data is all-or-none.
/// </summary>
internal sealed class PromotionProbe
{
    private readonly SpikeOptions _options;
    private readonly SqlConnectionFactory _factory;
    private readonly DistributedTransactionRunner _runner;

    public PromotionProbe(SpikeOptions options, SqlConnectionFactory factory, DistributedTransactionRunner runner)
    {
        _options = options;
        _factory = factory;
        _runner = runner;
    }

    public async Task RunAsync(SpikeReport report, CancellationToken cancellationToken)
    {
        IReadOnlyList<SqlTarget> all = _factory.Targets;
        var cases = new List<object>();

        // 1. One participant: must stay local (no promotion). Sanity check for the diagnostics themselves.
        cases.Add((await RunCaseAsync("single-participant-commit", [all[0]], complete: true, report, cancellationToken)).Summary);

        if (all.Count < 2)
        {
            report.Notes.Add("probe: only one target, so promotion was not exercised.");
            report.Probe = new { promoted = false, cases };
            return;
        }

        // 2. All participants, commit. This is the promotion proof.
        var distributed = await RunCaseAsync("distributed-commit", all, complete: true, report, cancellationToken);
        cases.Add(distributed.Summary);

        // 3. All participants, rollback (no Complete): nothing may persist anywhere.
        cases.Add((await RunCaseAsync("distributed-rollback", all, complete: false, report, cancellationToken)).Summary);

        TxnResult r = distributed.Result;
        var uows = r.Participants.Select(p => p.TransactionUow).ToList();
        bool sameUow = uows.Count == all.Count && uows.TrueForAll(u => u.HasValue && u.Value != Guid.Empty) && uows.Distinct().Count() == 1;
        bool promoted = r.Committed && r.DistributedId != Guid.Empty && r.PromoterType == DistributedTransactionRunner.AzureSqlPromoterType;
        report.Probe = new
        {
            promoted,
            committed = r.Committed,
            distributedIdentifier = r.DistributedId,
            promoterType = r.PromoterType,
            promoterIsAzureSql = r.PromoterType == DistributedTransactionRunner.AzureSqlPromoterType,
            serverUowsEqualAndNonEmpty = sameUow,
            error = r.Error,
            errorType = r.ErrorType,
            cases,
        };

        SpikeLog.Info($"PROBE promoted={promoted} committed={r.Committed} distributedId={r.DistributedId} promoterType={r.PromoterType} sameServerUow={sameUow} error={r.ErrorType}: {r.Error}");
        if (!promoted)
        {
            report.Notes.Add("probe: distributed transaction did NOT promote/commit as an Azure SQL elastic transaction. Expected against on-premises SQL Server; a failure against Azure SQL is the decision signal for the ADR fallback.");
        }
    }

    private async Task<(object Summary, TxnResult Result)> RunCaseAsync(string name, IReadOnlyList<SqlTarget> participants, bool complete, SpikeReport report, CancellationToken cancellationToken)
    {
        var context = new TxnContext(Guid.NewGuid(), RunKeys.New(), 0);
        var plan = new TxnPlan
        {
            Participants = participants,
            CaptureDiagnostics = true,
            Timeout = _options.ScopeTimeout,
            BeforeComplete = complete ? null : (_, _) => throw new RollbackRequestedException(),
        };

        TxnResult result = await _runner.RunAsync(context, plan, cancellationToken);
        AtomicityOutcome outcome = await _runner.VerifyAsync(context, participants, _options.VerifyTimeout, cancellationToken);
        string expected = complete && result.Committed ? "all" : "none";
        bool pass = outcome.Outcome == expected && (!complete || result.Committed);
        if (outcome.Outcome is "partial" or "unresolved" || (result.Committed && outcome.Outcome != "all"))
        {
            report.InvariantViolations.Add($"probe {name}: committed={result.Committed} but data outcome={outcome.Outcome} counts=[{string.Join(',', outcome.RowCounts)}]");
        }

        foreach (ParticipantDiagnostics p in result.Participants)
        {
            SpikeLog.Info($"  {name} participant {p.Participant} {p.Target} spid={p.Spid} open={p.OpenMs:F1}ms distributedIdAfterOpen={p.DistributedIdAfterOpen} " +
                          $"server: is_local={p.IsLocal} is_enlisted={p.IsEnlisted} uow={p.TransactionUow} type={p.TransactionType} dtc_state={p.DtcState} {p.ServerTransaction}{p.DmvError}");
        }

        SpikeLog.Info($"{name}: committed={result.Committed} outcome={outcome.Outcome} pass={pass} total={result.TotalMs:F1}ms commit={result.CommitMs:F1}ms {result.ErrorType} {result.Error}");
        object summary = new
        {
            name,
            pass,
            committed = result.Committed,
            outcome = outcome.Outcome,
            distributedIdentifier = result.DistributedId,
            promoterType = result.PromoterType,
            totalMs = Math.Round(result.TotalMs, 2),
            promotionMs = Math.Round(result.PromotionMs, 2),
            commitMs = Math.Round(result.CommitMs, 2),
            errorType = result.ErrorType,
            error = result.Error,
            participants = result.Participants,
        };
        return (summary, result);
    }
}

/// <summary>Thrown by a hook to abandon the scope without Complete(), i.e. an intentional rollback.</summary>
internal sealed class RollbackRequestedException : Exception
{
    public RollbackRequestedException()
        : base("Intentional rollback (scope not completed).")
    {
    }

    public RollbackRequestedException(string message)
        : base(message)
    {
    }

    public RollbackRequestedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

internal static class RunKeys
{
    public static string New() => Guid.NewGuid().ToString("N")[..8];
}
