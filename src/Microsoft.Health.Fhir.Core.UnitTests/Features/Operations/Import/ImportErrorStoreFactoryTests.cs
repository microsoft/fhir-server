// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Health.Fhir.Core.Features.Operations;
using Microsoft.Health.Fhir.Core.Features.Operations.Import;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.Core.UnitTests.Features.Operations.Import
{
    [Trait(Traits.OwningTeam, OwningTeam.FhirImport)]
    [Trait(Traits.Category, Categories.Import)]
    public class ImportErrorStoreFactoryTests
    {
        private readonly IIntegrationDataStoreClient _integrationDataStoreClient = Substitute.For<IIntegrationDataStoreClient>();
        private readonly ImportErrorStoreFactory _factory;

        public ImportErrorStoreFactoryTests()
        {
            _factory = new ImportErrorStoreFactory(_integrationDataStoreClient, NullLoggerFactory.Instance);
        }

        [Theory]
        [InlineData("$web")]
        [InlineData("$logs")]
        [InlineData("UPPER")]
        [InlineData("a--b")]
        public async Task GivenInvalidContainerName_WhenInitializing_ThenBadRequestIsThrownAndResourceIsNotPrepared(string containerName)
        {
            await Assert.ThrowsAsync<BadRequestException>(() => _factory.InitializeAsync(containerName, "file.ndjson", CancellationToken.None));

            await _integrationDataStoreClient.DidNotReceive().PrepareResourceAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task GivenValidContainerName_WhenInitializing_ThenResourceIsPrepared()
        {
            _integrationDataStoreClient.PrepareResourceAsync("fhirlogs", "file.ndjson", Arg.Any<CancellationToken>())
                .Returns(new Uri("https://test.blob.core.windows.net/fhirlogs/file.ndjson"));

            IImportErrorStore store = await _factory.InitializeAsync("fhirlogs", "file.ndjson", CancellationToken.None);

            Assert.NotNull(store);
            await _integrationDataStoreClient.Received(1).PrepareResourceAsync("fhirlogs", "file.ndjson", Arg.Any<CancellationToken>());
        }
    }
}
