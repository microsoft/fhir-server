// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using Xunit;

namespace Microsoft.Health.Fhir.Api.UnitTests.Registration
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Operations)]
    public sealed class FhirServerServiceCollectionExtensionsTests
    {
        [Fact]
        public void GivenNestedKeyUnderFhirPathProviderFromSeparateSources_WhenFhirServerIsAdded_ThenStartupValidationFails()
        {
            // Arrange: a lower layer selects Ignixa and a higher layer attempts a rollback with a nested key, which
            // the binder would ignore and leave the server on Ignixa.
            IConfiguration configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string>
                {
                    ["FhirServer:CoreFeatures:FhirSdkProvider:FhirPath"] = "Ignixa",
                })
                .AddInMemoryCollection(new Dictionary<string, string>
                {
                    ["FhirServer:CoreFeatures:FhirSdkProvider:FhirPath:Provider"] = "Firely",
                })
                .Build();
            var services = new ServiceCollection();

            // Act
            Action addFhirServer = () => services.AddFhirServer(configuration);

            // Assert
            InvalidOperationException exception = Assert.Throws<InvalidOperationException>(addFhirServer);
            Assert.Contains("FhirServer:CoreFeatures:FhirSdkProvider:FhirPath:Provider", exception.Message, StringComparison.Ordinal);
        }
    }
}
