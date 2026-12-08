// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Health.Fhir.Api.Configs;
using Microsoft.Health.Fhir.Api.Modules;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Features.Operations.Import;
using Microsoft.Health.Fhir.Ignixa;
using Microsoft.Health.Fhir.Ignixa.Features.Search;
using Microsoft.Health.Fhir.Ignixa.Features.Search.Converters;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using Xunit;

namespace Microsoft.Health.Fhir.Api.UnitTests.Modules
{
    [Trait(Traits.OwningTeam, OwningTeam.FhirImport)]
    [Trait(Traits.Category, Categories.Import)]
    public class OperationsModuleTests
    {
        [Fact]
        public void GivenDefaultConfiguration_WhenModuleLoads_ThenFirelyParserIsRegistered()
        {
            var configuration = new FhirServerConfiguration();
            var services = new ServiceCollection();

            new OperationsModule(configuration).Load(services);

            ServiceDescriptor descriptor = Assert.Single(
                services, x => x.ServiceType == typeof(IImportResourceParser));
            Assert.Equal("FirelyImportResourceParser", descriptor.ImplementationType.Name);

            ServiceDescriptor errorSerializer = Assert.Single(
                services, x => x.ServiceType == typeof(IImportErrorSerializer));
            Assert.Equal("ImportErrorSerializer", errorSerializer.ImplementationType.Name);

            Assert.Contains(
                services,
                x => x.ServiceType == typeof(IHostedService) &&
                    x.ImplementationType == typeof(FhirSdkProviderStartupLogger));
        }

        [Fact]
        public void GivenIgnixaConfiguration_WhenModuleLoads_ThenIgnixaParserIsRegistered()
        {
            var configuration = new FhirServerConfiguration();
            configuration.CoreFeatures.FhirSdkProvider.Import = FhirSdkProvider.Ignixa;
            var services = new ServiceCollection();

            new OperationsModule(configuration).Load(services);

            ServiceDescriptor descriptor = Assert.Single(
                services, x => x.ServiceType == typeof(IImportResourceParser));
            Assert.Equal("IgnixaImportResourceParser", descriptor.ImplementationType.Name);
            Assert.Equal(ServiceLifetime.Transient, descriptor.Lifetime);

            ServiceDescriptor errorSerializer = Assert.Single(
                services, x => x.ServiceType == typeof(IImportErrorSerializer));
            Assert.Equal("IgnixaImportErrorSerializer", errorSerializer.ImplementationType.Name);
            Assert.Equal(ServiceLifetime.Transient, errorSerializer.Lifetime);

            Assert.Equal(
                ServiceLifetime.Singleton,
                Assert.Single(services, x => x.ServiceType == typeof(IgnixaSchemaContext)).Lifetime);
            Assert.Equal(
                ServiceLifetime.Singleton,
                Assert.Single(services, x => x.ServiceType == typeof(IgnixaElementToSearchValueConverterManager)).Lifetime);
            Assert.Equal(
                ServiceLifetime.Singleton,
                Assert.Single(services, x => x.ServiceType == typeof(IgnixaLightweightReferenceResolver)).Lifetime);

            ServiceDescriptor indexerImpl = Assert.Single(
                services, x => x.ServiceType == typeof(IgnixaElementSearchIndexer));
            Assert.Equal(typeof(IgnixaElementSearchIndexer), indexerImpl.ImplementationType);
            Assert.Equal(ServiceLifetime.Singleton, indexerImpl.Lifetime);

            ServiceDescriptor indexer = Assert.Single(
                services, x => x.ServiceType == typeof(IIgnixaElementSearchIndexer));
            Assert.NotNull(indexer.ImplementationFactory);
            Assert.Equal(ServiceLifetime.Singleton, indexer.Lifetime);
        }

        [Fact]
        public void GivenUnknownProvider_WhenModuleLoads_ThenStartupFails()
        {
            var configuration = new FhirServerConfiguration();
            configuration.CoreFeatures.FhirSdkProvider.Import = (FhirSdkProvider)999;

            Assert.Throws<InvalidOperationException>(
                () => new OperationsModule(configuration).Load(new ServiceCollection()));
        }
    }
}
