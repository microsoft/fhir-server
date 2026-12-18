// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using Medino;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Health.Fhir.Api.Modules;
using Microsoft.Health.Fhir.Core.Features.Conformance;
using Microsoft.Health.Fhir.Core.Messages.CapabilityStatement;
using Microsoft.Health.Fhir.Core.Messages.Search;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using Xunit;

namespace Microsoft.Health.Fhir.Api.UnitTests.Modules
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Conformance)]
    public class FhirModuleTests
    {
        [Theory]
        [InlineData(typeof(INotificationHandler<SearchParametersInitializedNotification>))]
        [InlineData(typeof(INotificationHandler<RebuildCapabilityStatement>))]
        public void GivenMediationAndFhirModules_WhenLoaded_ThenSystemConformanceProviderHandlesNotificationsOnlyAsTheSingleton(Type handlerType)
        {
            // Arrange
            var services = new ServiceCollection();

            // Act
            // Startup loads MediationModule first; FhirModule then removes Medino's transient handler registrations.
            new MediationModule().Load(services);
            new FhirModule().Load(services);

            // Assert
            // A transient registration would hand notifications to a new instance instead of the singleton that serves /metadata.
            Assert.Contains(services, service => service.ServiceType == typeof(SystemConformanceProvider) && service.Lifetime == ServiceLifetime.Singleton);
            Assert.DoesNotContain(services, service => service.ServiceType == handlerType && service.ImplementationType == typeof(SystemConformanceProvider));
        }
    }
}
