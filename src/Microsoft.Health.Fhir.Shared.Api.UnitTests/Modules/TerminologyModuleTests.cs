// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using Hl7.Fhir.Specification.Source;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Health.Fhir.Api.Modules;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using Xunit;

namespace Microsoft.Health.Fhir.Api.UnitTests.Modules
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Validate)]
    public class TerminologyModuleTests
    {
        [Fact]
        public void GivenAConfiguredCacheDuration_WhenResolvingTheSpecificationResolver_ThenItsEntriesExpireAfterThatDuration()
        {
            // Arrange
            var services = new ServiceCollection();
            services.AddSingleton(Options.Create(new ValidateOperationConfiguration { CacheDurationInSeconds = 60 }));
            new TerminologyModule().Load(services);
            using ServiceProvider provider = services.BuildServiceProvider();

            // Act
            IAsyncResourceResolver resolver = provider.GetRequiredService<IAsyncResourceResolver>();

            // Assert
            Assert.Equal(60, Assert.IsType<CachedResolver>(resolver).CacheDuration);
        }
    }
}
