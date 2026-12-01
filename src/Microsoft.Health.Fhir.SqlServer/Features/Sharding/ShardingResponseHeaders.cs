// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Globalization;
using EnsureThat;
using Microsoft.AspNetCore.Http;

namespace Microsoft.Health.Fhir.SqlServer.Features.Sharding
{
    /// <summary>
    /// Reports how a transaction bundle committed in sharded mode, on the response of the request that sent it.
    /// </summary>
    internal sealed class ShardingResponseHeaders
    {
        /// <summary>
        /// The number of times the server retried the whole transaction. <c>0</c> when it wasn't retried.
        /// </summary>
        public const string TransactionRetries = "x-ms-sharding-transaction-retries";

        /// <summary>
        /// The number of databases the transaction wrote.
        /// </summary>
        public const string TransactionShards = "x-ms-sharding-transaction-shards";

        private readonly IHttpContextAccessor _httpContextAccessor;

        public ShardingResponseHeaders(IHttpContextAccessor httpContextAccessor)
        {
            _httpContextAccessor = EnsureArg.IsNotNull(httpContextAccessor, nameof(httpContextAccessor));
        }

        /// <summary>
        /// Sets the transaction headers on the current response, if it hasn't started.
        /// </summary>
        /// <param name="retries">The number of whole-transaction retries.</param>
        /// <param name="shards">The number of databases written.</param>
        public void SetTransaction(int retries, int shards)
        {
            HttpResponse response = _httpContextAccessor.HttpContext?.Response;
            if (response == null || response.HasStarted)
            {
                return;
            }

            response.Headers[TransactionRetries] = retries.ToString(CultureInfo.InvariantCulture);
            response.Headers[TransactionShards] = shards.ToString(CultureInfo.InvariantCulture);
        }
    }
}
