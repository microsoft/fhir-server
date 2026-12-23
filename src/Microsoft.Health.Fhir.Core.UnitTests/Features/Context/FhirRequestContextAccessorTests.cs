// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Threading.Tasks;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Partitions;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.Core.UnitTests.Features.Context
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Operations)]
    public class FhirRequestContextAccessorTests
    {
        [Fact]
        public async Task GivenBackgroundContextScopes_WhenNestedScopeThrows_ThenPreviousContextsAreRestored()
        {
            var partition = Substitute.For<IPartitionInfo>();
            var original = Substitute.For<IFhirRequestContext>();
            original.Partition.Returns(partition);
            var accessor = new FhirRequestContextAccessor { RequestContext = original };

            using (var outer = BackgroundFhirRequestContextScope.Begin(accessor, "Import", "https://example.test/import", "https://example.test/", "123"))
            {
                Assert.Same(outer.Context, accessor.RequestContext);
                Assert.Same(partition, outer.Context.Partition);
                Assert.True(outer.Context.IsBackgroundTask);
                Assert.Equal("Import", outer.Context.Method);
                Assert.Equal("123", outer.Context.CorrelationId);
                Assert.Equal(new Uri("https://example.test/import"), outer.Context.Uri);
                Assert.Equal(new Uri("https://example.test/"), outer.Context.BaseUri);
                Assert.Empty(outer.Context.RequestHeaders);
                Assert.Empty(outer.Context.ResponseHeaders);
                await Task.Yield();
                Assert.Same(outer.Context, accessor.RequestContext);

                Action nested = () =>
                {
                    using var inner = BackgroundFhirRequestContextScope.Begin(accessor, "Export", "https://example.test/export", "https://example.test/", "456");
                    Assert.Same(partition, inner.Context.Partition);
                    throw new InvalidOperationException();
                };
                Assert.Throws<InvalidOperationException>(nested);
                Assert.Same(outer.Context, accessor.RequestContext);
            }

            Assert.Same(original, accessor.RequestContext);
        }

        [Fact]
        public async Task GivenAFhirRequestContextAccessor_WhenOnDifferentAsyncThreads_TheFhirContextIsDifferent()
        {
            var fhirRequestContextAccessor = new FhirRequestContextAccessor();

            var thread1 = Task.Run(async () =>
            {
                IFhirRequestContext fhirRequestContext = Substitute.For<IFhirRequestContext>();
                fhirRequestContext.CorrelationId.Returns(Guid.NewGuid().ToString());

                fhirRequestContextAccessor.RequestContext = fhirRequestContext;
                await Task.Delay(50);
                return fhirRequestContextAccessor.RequestContext;
            });

            var thread2 = Task.Run(async () =>
            {
                IFhirRequestContext fhirRequestContext = Substitute.For<IFhirRequestContext>();
                fhirRequestContext.CorrelationId.Returns(Guid.NewGuid().ToString());

                fhirRequestContextAccessor.RequestContext = fhirRequestContext;
                await Task.Delay(0);
                return fhirRequestContextAccessor.RequestContext;
            });

            var correlationId1 = (await thread1).CorrelationId;
            var correlationId2 = (await thread2).CorrelationId;

            Assert.NotEqual(Guid.Empty.ToString(), correlationId1);
            Assert.NotEqual(Guid.Empty.ToString(), correlationId2);

            Assert.NotEqual(correlationId1, correlationId2);
        }
    }
}
