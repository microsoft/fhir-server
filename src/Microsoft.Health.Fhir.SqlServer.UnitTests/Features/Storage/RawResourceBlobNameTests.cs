// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Storage
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.DataSourceValidation)]
    public class RawResourceBlobNameTests
    {
        [Theory]
        [InlineData(0L, "hash-048/transaction-0.ndjson")]
        [InlineData(1L, "hash-049/transaction-1.ndjson")]
        [InlineData(12L, "hash-061/transaction-12.ndjson")]
        [InlineData(123L, "hash-002/transaction-123.ndjson")]
        [InlineData(1234L, "hash-042/transaction-1234.ndjson")]
        [InlineData(123456789L, "hash-213/transaction-123456789.ndjson")]
        [InlineData(long.MaxValue, "hash-006/transaction-9223372036854775807.ndjson")]
        public void GivenATransaction_WhenCreatingABlobName_ThenTheLegacyNameIsPreserved(long transactionId, string expected)
        {
            string actual = RawResourceBlobName.ForTransaction(transactionId);

            Assert.Equal(expected, actual);
        }
    }
}
