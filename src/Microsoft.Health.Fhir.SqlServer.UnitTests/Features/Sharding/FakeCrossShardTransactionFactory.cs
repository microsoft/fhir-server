// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using Microsoft.Health.Fhir.SqlServer.Features.Sharding;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Sharding
{
    /// <summary>
    /// Starts <see cref="FakeCrossShardTransaction"/>s and keeps them for assertions.
    /// </summary>
    internal sealed class FakeCrossShardTransactionFactory : ICrossShardTransactionFactory
    {
        public List<FakeCrossShardTransaction> Started { get; } = new();

        /// <summary>
        /// Gets or sets an action that configures each transaction as it starts.
        /// </summary>
        public Action<FakeCrossShardTransaction> OnBegin { get; set; }

        public ICrossShardTransaction Begin()
        {
            var transaction = new FakeCrossShardTransaction();
            OnBegin?.Invoke(transaction);
            Started.Add(transaction);
            return transaction;
        }
    }
}
