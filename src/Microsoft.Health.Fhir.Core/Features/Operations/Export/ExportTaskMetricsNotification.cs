// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Linq;
using Microsoft.Health.Fhir.Core.Features.Metrics;
using Microsoft.Health.Fhir.Core.Features.Operations.Export.Models;
using Microsoft.Health.Fhir.ValueSets;

namespace Microsoft.Health.Fhir.Core.Features.Operations.Export
{
    public class ExportTaskMetricsNotification : IMetricsNotification
    {
        public ExportTaskMetricsNotification(ExportJobRecord exportJobRecord)
            : this(exportJobRecord, GetTotalDataSize(exportJobRecord))
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="ExportTaskMetricsNotification"/> class.
        /// </summary>
        /// <param name="exportJobRecord">The export job record.</param>
        /// <param name="dataSize">The number of bytes to report for this notification.</param>
        public ExportTaskMetricsNotification(ExportJobRecord exportJobRecord, long dataSize)
        {
            FhirOperation = AuditEventSubType.Export;
            ResourceType = null;

            Id = exportJobRecord.Id ?? string.Empty;
            Status = exportJobRecord.Status.ToString();
            QueuedTime = exportJobRecord.QueuedTime;
            EndTime = exportJobRecord.EndTime;
            DataSize = dataSize;
            IsAnonymizedExport = !string.IsNullOrEmpty(exportJobRecord.AnonymizationConfigurationLocation);
            IsAcrMode = !string.IsNullOrEmpty(exportJobRecord.AnonymizationConfigurationCollectionReference);
        }

        public string FhirOperation { get; }

        public string ResourceType { get; }

        public string Id { get; }

        public string Status { get; }

        public DateTimeOffset QueuedTime { get; }

        public DateTimeOffset? EndTime { get; }

        public long DataSize { get; }

        public bool IsAnonymizedExport { get; }

        public bool IsAcrMode { get; }

        /// <summary>
        /// Gets the total number of bytes written across all output files of the export job record.
        /// </summary>
        /// <param name="exportJobRecord">The export job record.</param>
        /// <returns>The total committed bytes.</returns>
        public static long GetTotalDataSize(ExportJobRecord exportJobRecord)
        {
            return exportJobRecord?.Output?.Values.Sum(fileList => fileList.Sum(job => job?.CommittedBytes ?? 0)) ?? 0;
        }
    }
}
