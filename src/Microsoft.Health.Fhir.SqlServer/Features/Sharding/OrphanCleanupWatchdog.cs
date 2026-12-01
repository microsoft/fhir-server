// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Threading;
using System.Threading.Tasks;
using EnsureThat;
using Microsoft.Extensions.Logging;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.Fhir.SqlServer.Features.Watchdogs;

namespace Microsoft.Health.Fhir.SqlServer.Features.Sharding
{
    /// <summary>
    /// Runs the <see cref="ShardOrphanSweeper"/> of one shard under that shard's watchdog lease.
    /// </summary>
    internal sealed class OrphanCleanupWatchdog : Watchdog<OrphanCleanupWatchdog>
    {
        private readonly ShardOrphanSweeper _sweeper;
        private readonly ILogger<OrphanCleanupWatchdog> _logger;

        public OrphanCleanupWatchdog(ShardOrphanSweeper sweeper, ISqlRetryService sqlRetryService, ILogger<OrphanCleanupWatchdog> logger)
            : base(sqlRetryService, logger)
        {
            _sweeper = EnsureArg.IsNotNull(sweeper, nameof(sweeper));
            _logger = EnsureArg.IsNotNull(logger, nameof(logger));
        }

        internal OrphanCleanupWatchdog()
        {
            // this is used to get param names for testing
        }

        public override double LeasePeriodSec { get; internal set; } = 10 * 60;

        public override bool AllowRebalance { get; internal set; } = true;

        public override double PeriodSec { get; internal set; } = 5 * 60;

        protected override async Task RunWorkAsync(CancellationToken cancellationToken)
        {
            _logger.LogInformation($"{Name}: starting...");
            OrphanSweepResult result = await _sweeper.SweepAsync(cancellationToken);
            _logger.LogInformation(
                $"{Name}: completed. locators scanned={result.LocatorsScanned} deleted={result.LocatorsDeleted}, pointers scanned={result.PointersScanned} deleted={result.PointersDeleted}");
        }
    }
}
