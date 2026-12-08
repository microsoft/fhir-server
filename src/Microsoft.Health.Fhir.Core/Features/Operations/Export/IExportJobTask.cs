// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Health.Fhir.Core.Features.Operations.Export.Models;
using Microsoft.Health.Fhir.Core.Features.Persistence;

namespace Microsoft.Health.Fhir.Core.Features.Operations.Export
{
    public interface IExportJobTask
    {
        Func<ExportJobRecord, WeakETag, CancellationToken, Task<ExportJobOutcome>> UpdateExportJob
        {
            get; set;
        }

        /// <summary>
        /// Gets or sets a value indicating whether the task skips publishing <see cref="ExportTaskMetricsNotification"/> when it completes.
        /// The processing job sets this when it publishes a single notification for several tasks that share one job record.
        /// </summary>
        bool SuppressMetricsNotification
        {
            get; set;
        }

        /// <summary>
        /// Executes the export job task.
        /// </summary>
        /// <param name="exportJobRecord">The export job record.</param>
        /// <param name="weakETag">The version ETag.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A <see cref="Task"/> representing the export job task.</returns>
        Task ExecuteAsync(ExportJobRecord exportJobRecord, WeakETag weakETag, CancellationToken cancellationToken);
    }
}
