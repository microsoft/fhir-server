// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Health.Fhir.SqlServer.Features.Schema;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.SqlServer.Features.Schema;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Storage
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.DataSourceValidation)]
    public class SqlStoreClientTests
    {
        [Theory]
        [InlineData(true, true)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(false, false)]
        public async Task GivenThrottlingAndSchemaVersion_WhenBeginningTransaction_ThenCommandUsesSupportedThrottlingFlag(bool enableThrottling, bool supportedSchema)
        {
            var retryService = Substitute.For<ISqlRetryService>();
            var schema = new SchemaInformation(SchemaVersionConstants.Min, SchemaVersionConstants.Max)
            {
                Current = supportedSchema ? SchemaVersionConstants.MergeThrottling : SchemaVersionConstants.MergeThrottling - 1,
            };
            var client = new SqlStoreClient(retryService, NullLogger<SqlStoreClient>.Instance, schema);
            bool? actualThrottling = null;
            retryService.ExecuteSql(
                Arg.Any<SqlCommand>(),
                Arg.Any<Func<SqlCommand, CancellationToken, Task>>(),
                Arg.Any<ILogger>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>(),
                Arg.Any<bool>(),
                Arg.Any<string>())
                .Returns(call =>
                {
                    var command = call.Arg<SqlCommand>();
                    if (command.Parameters.Contains("@EnableThrottling"))
                    {
                        actualThrottling = (bool)command.Parameters["@EnableThrottling"].Value;
                    }

                    command.Parameters["@TransactionId"].Value = 41L;
                    command.Parameters["@SequenceRangeFirstValue"].Value = 5;
                    return Task.CompletedTask;
                });

            var result = await client.MergeResourcesBeginTransactionAsync(1, CancellationToken.None, enableThrottling: enableThrottling);

            Assert.Equal((41L, 5), result);
            Assert.Equal(supportedSchema ? enableThrottling : null, actualThrottling);
        }
    }
}
