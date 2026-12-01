// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Threading;
using System.Threading.Tasks;
using Medino;
using Microsoft.Health.Fhir.Core.Exceptions;
using Microsoft.Health.Fhir.Core.Messages.Reindex;

namespace Microsoft.Health.Fhir.SqlServer.Features.Sharding
{
    /// <summary>
    /// Rejects bulk <c>$reindex</c> jobs in sharded mode with a 400. The jobs need surrogate id ranges, which the sharded
    /// search service doesn't provide yet, so they'd be accepted and then fail in the background.
    /// Single-resource <c>$reindex</c> doesn't use ranges and stays available, which is why <c>$reindex</c> isn't turned off.
    /// </summary>
    internal sealed class ShardedBulkReindexBehavior : IPipelineBehavior<CreateReindexRequest, CreateReindexResponse>
    {
        internal const string Message = "Bulk $reindex isn't supported when sharding is enabled. Use $reindex on individual resources instead.";

        /// <inheritdoc />
        public Task<CreateReindexResponse> HandleAsync(CreateReindexRequest request, RequestHandlerDelegate<CreateReindexResponse> next, CancellationToken cancellationToken)
        {
            throw new RequestNotValidException(Message);
        }
    }
}
