// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Linq;
using System.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.Health.Fhir.Api.Features.Security;
using Microsoft.Health.Fhir.Core.Features.Conformance;
using Microsoft.Health.Fhir.Core.Features.Routing;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using Xunit;

namespace Microsoft.Health.Fhir.Shared.Web.UnitTests
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Conformance)]
    public class CapabilityProviderTests
    {
        [Fact]
        public void GivenCapabilityProvidersThatDependOnTheRequest_WhenInspected_ThenAllAreExcludedFromWarmup()
        {
            // Arrange
            Assembly[] assemblies =
            {
                typeof(IProvideCapability).Assembly,
                typeof(SecurityProvider).Assembly,
                typeof(Microsoft.Health.Fhir.SqlServer.Features.Operations.PurgeOperationCapabilityProvider).Assembly,
                typeof(Microsoft.Health.Fhir.CosmosDb.Features.Operations.PurgeOperationCapabilityProvider).Assembly,
            };

            // Act
            Type[] requestDependentProviders = assemblies
                .SelectMany(assembly => assembly.GetTypes())
                .Where(type => type.IsClass && !type.IsAbstract && typeof(IProvideCapability).IsAssignableFrom(type))
                .Where(type => type.GetConstructors().SelectMany(constructor => constructor.GetParameters()).Any(parameter => parameter.ParameterType == typeof(IUrlResolver) || parameter.ParameterType == typeof(IHttpContextAccessor)))
                .ToArray();

            // Assert
            // Warmup runs without a request, so an unmarked provider would cache wrong URLs or fail the warmup.
            Assert.Contains(typeof(SecurityProvider), requestDependentProviders);
            Assert.All(requestDependentProviders, type => Assert.True(typeof(IProvideRequestDependentCapability).IsAssignableFrom(type), $"{type.FullName} must implement {nameof(IProvideRequestDependentCapability)}."));
        }
    }
}
