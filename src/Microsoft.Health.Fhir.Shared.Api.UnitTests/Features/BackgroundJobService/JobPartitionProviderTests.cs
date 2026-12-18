// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Health.Fhir.Api.Features.BackgroundJobService;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Partitions;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.Api.UnitTests.Features.BackgroundJobService;

[Trait(Traits.OwningTeam, OwningTeam.Fhir)]
[Trait(Traits.Category, Categories.Operations)]
public sealed class JobPartitionProviderTests
{
    [Fact]
    public void GivenUnpartitionedService_WhenJobScopeEnds_ThenDefaultContextIsRestored()
    {
        // Arrange
        var manager = Substitute.For<IPartitionManager>();
        var accessor = new FhirRequestContextAccessor();
        var provider = new JobPartitionProvider(manager, accessor);

        // Act
        using (provider.BeginScope(null))
        {
            Assert.True(accessor.RequestContext.IsBackgroundTask);
            Assert.Null(accessor.RequestContext.Partition);
        }

        // Assert
        Assert.Null(Assert.Single(provider.PartitionIds));
        Assert.Null(accessor.RequestContext);
    }

    [Fact]
    public async Task GivenConcurrentJobPartitions_WhenContextsAreScoped_ThenEachJobKeepsItsOwnPartition()
    {
        // Arrange
        var manager = Substitute.For<IPartitionManager>();
        var partitionA = Substitute.For<IPartitionInfo>();
        partitionA.Id.Returns("a");
        var partitionB = Substitute.For<IPartitionInfo>();
        partitionB.Id.Returns("b");

        manager.IsEnabled.Returns(true);
        manager.GetPartitions().Returns(new[] { partitionA, partitionB });
        manager.TryGetPartition(Arg.Any<string>(), out Arg.Any<IPartitionInfo>())
            .Returns(call =>
            {
                var partition = Substitute.For<IPartitionInfo>();
                partition.Id.Returns((string)call[0]);
                call[1] = partition;
                return true;
            });
        var accessor = new FhirRequestContextAccessor();
        var original = Substitute.For<IFhirRequestContext>();
        accessor.RequestContext = original;
        var provider = new JobPartitionProvider(manager, accessor);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int count = 0;

        // Act
        await Task.WhenAll(provider.PartitionIds.Select(id => Task.Run(async () =>
        {
            using (provider.BeginScope(id))
            {
                Assert.True(accessor.RequestContext.IsBackgroundTask);
                Assert.Equal(id, accessor.RequestContext.Partition.Id);
                if (Interlocked.Increment(ref count) == 2)
                {
                    entered.SetResult();
                }

                await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(id, accessor.RequestContext.Partition.Id);
            }

            Assert.Same(original, accessor.RequestContext);
        })));

        // Assert
        Assert.Equal(new[] { "a", "b" }, provider.PartitionIds);
        Assert.Same(original, accessor.RequestContext);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("unknown")]
    public void GivenPartitionedService_WhenPartitionIsMissingOrUnknown_ThenNoDefaultDatabaseContextIsCreated(string partitionId)
    {
        // Arrange
        var manager = Substitute.For<IPartitionManager>();
        manager.IsEnabled.Returns(true);
        var accessor = new FhirRequestContextAccessor();
        var provider = new JobPartitionProvider(manager, accessor);

        // Act / Assert
        Assert.Throws<InvalidOperationException>(() => provider.BeginScope(partitionId));
        Assert.Null(accessor.RequestContext);
    }
}
