// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Operations.Import;
using Microsoft.Health.Fhir.Core.Features.Partitions;
using Microsoft.Health.Fhir.Core.Features.Security.Authorization;
using Microsoft.Health.Fhir.Core.Messages.Import;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.JobManagement;
using Microsoft.Health.JobManagement.UnitTests;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.Core.UnitTests.Features.Operations.Import
{
    [Trait(Traits.OwningTeam, OwningTeam.FhirImport)]
    [Trait(Traits.Category, Categories.Import)]
    public class CreateImportRequestHandlerTests
    {
        [Fact]
        public async Task GivenDifferentPartitions_WhenCreatingImports_ThenStableArtifactKeysArePersisted()
        {
            // Arrange
            string partitionA = "A/--" + new string('x', 200);
            string partitionB = "a/--" + new string('x', 200);

            // Act
            var first = await CreateDefinitionAsync(partitionA);
            var repeated = await CreateDefinitionAsync(partitionA);
            var second = await CreateDefinitionAsync(partitionB);
            var unpartitioned = await CreateDefinitionAsync(null);

            // Assert
            Assert.Matches("^[0-9a-f]{32}$", first.ArtifactPartitionKey);
            Assert.Equal(first.ArtifactPartitionKey, repeated.ArtifactPartitionKey);
            Assert.NotEqual(first.ArtifactPartitionKey, second.ArtifactPartitionKey);
            Assert.Null(unpartitioned.ArtifactPartitionKey);
        }

        private static async Task<ImportOrchestratorJobDefinition> CreateDefinitionAsync(string partitionId)
        {
            var queue = new TestQueueClient();
            var context = Substitute.For<IFhirRequestContext>();
            if (partitionId != null)
            {
                var partition = Substitute.For<IPartitionInfo>();
                partition.Id.Returns(partitionId);
                context.Partition.Returns(partition);
            }
            else
            {
                context.Partition.Returns((IPartitionInfo)null);
            }

            var accessor = new FhirRequestContextAccessor { RequestContext = context };
            var handler = new CreateImportRequestHandler(
                queue,
                NullLogger<CreateImportRequestHandler>.Instance,
                DisabledFhirAuthorizationService.Instance,
                accessor);
            var request = new CreateImportRequest(
                new Uri("https://localhost/$import"),
                "application/fhir+ndjson",
                new Uri("https://example.com"),
                input: null,
                storageDetail: null,
                importMode: ImportMode.InitialLoad,
                allowNegativeVersions: false,
                errorContainerName: null,
                eventualConsistency: false,
                processingUnitBytesToRead: 0);

            await handler.HandleAsync(request, CancellationToken.None);
            return Assert.Single(queue.JobInfos).DeserializeDefinition<ImportOrchestratorJobDefinition>();
        }
    }
}
