// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using EnsureThat;
using Microsoft.Health.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Partitions;
using Microsoft.Health.JobManagement;

namespace Microsoft.Health.Fhir.Api.Features.BackgroundJobService
{
    /// <summary>Establishes an isolated FHIR partition context for each background job slot.</summary>
    public sealed class JobPartitionProvider : IJobPartitionProvider
    {
        private readonly IPartitionManager _partitionManager;
        private readonly RequestContextAccessor<IFhirRequestContext> _contextAccessor;

        /// <summary>Initializes a provider using the configured partition registry.</summary>
        public JobPartitionProvider(IPartitionManager partitionManager, RequestContextAccessor<IFhirRequestContext> contextAccessor)
        {
            _partitionManager = EnsureArg.IsNotNull(partitionManager, nameof(partitionManager));
            _contextAccessor = EnsureArg.IsNotNull(contextAccessor, nameof(contextAccessor));
        }

        /// <inheritdoc />
        public IReadOnlyList<string> PartitionIds => _partitionManager.IsEnabled ? _partitionManager.GetPartitions().Select(p => p.Id).ToList() : new string[] { null };

        /// <inheritdoc />
        public IDisposable BeginScope(string partitionId)
        {
            IPartitionInfo partition = null;
            if (_partitionManager.IsEnabled && (partitionId == null || !_partitionManager.TryGetPartition(partitionId, out partition)))
            {
                throw new InvalidOperationException($"Background job partition '{partitionId}' is not configured.");
            }

            var context = BackgroundFhirRequestContextScope.Create(
                "BackgroundJob",
                "http://localhost/",
                "http://localhost/",
                Guid.NewGuid().ToString(),
                partition);
            return BackgroundFhirRequestContextScope.Begin(_contextAccessor, context);
        }
    }
}
