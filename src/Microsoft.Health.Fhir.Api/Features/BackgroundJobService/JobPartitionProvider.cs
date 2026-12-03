// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using EnsureThat;
using Microsoft.Extensions.Primitives;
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
        /// Does this work? I'm concerned that since the jobs are created in parallel that each job is overriding the context of the last one since they are all using the same contextAccessor.
        public IDisposable BeginScope(string partitionId)
        {
            IPartitionInfo partition = null;
            if (_partitionManager.IsEnabled && (partitionId == null || !_partitionManager.TryGetPartition(partitionId, out partition)))
            {
                throw new InvalidOperationException($"Background job partition '{partitionId}' is not configured.");
            }

            IFhirRequestContext previous = _contextAccessor.RequestContext;
            _contextAccessor.RequestContext = new FhirRequestContext(
                "BackgroundJob",
                "http://localhost/",
                "http://localhost/",
                Guid.NewGuid().ToString(),
                new Dictionary<string, StringValues>(),
                new Dictionary<string, StringValues>())
            {
                IsBackgroundTask = true,
                Partition = partition,
            };
            return new PartitionScope(_contextAccessor, previous);
        }

        private sealed class PartitionScope(RequestContextAccessor<IFhirRequestContext> contextAccessor, IFhirRequestContext previous) : IDisposable
        {
            public void Dispose()
            {
                contextAccessor.RequestContext = previous;
            }
        }
    }
}
