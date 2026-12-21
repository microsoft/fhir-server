// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Linq;
using System.Threading.Tasks;
using Hl7.Fhir.Specification.Source;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Health.Fhir.Api.Modules;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Features.Validation;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;
using ValueSet = Hl7.Fhir.Model.ValueSet;

namespace Microsoft.Health.Fhir.Api.UnitTests.Modules
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Validate)]
    public class SpecificationSourceRegistrationTests
    {
        [Fact]
        public async Task GivenTheTerminologyAndValidationModules_WhenResolvingSpecResources_ThenTheyShareOneZipSourceButKeepSeparateCaches()
        {
            // Arrange
            var services = new ServiceCollection();
            new TerminologyModule().Load(services);
            new ValidationModule().Load(services);
            services.AddSingleton(Substitute.For<IProvideProfilesForValidation>());
            services.AddSingleton(Options.Create(new ValidateOperationConfiguration()));
            services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
            services.AddSingleton(ModelInfoProvider.Instance);
            using ServiceProvider provider = services.BuildServiceProvider();

            ZipSource zipSource = provider.GetRequiredService<ZipSource>();
            CachedResolver terminologyCache = GetCachedResolver(provider.GetRequiredService<IAsyncResourceResolver>());
            var profileValidator = (ProfileValidator)provider.GetRequiredService<IProfileValidator>();
            CachedResolver validatorCache = GetCachedResolver((IAsyncResourceResolver)profileValidator.GetValidator().Settings.ResourceResolver);

            // Act
            const string url = "http://hl7.org/fhir/ValueSet/administrative-gender";
            var terminologyValueSet = await terminologyCache.ResolveByCanonicalUriAsync(url);
            var validatorValueSet = await validatorCache.ResolveByCanonicalUriAsync(url);

            // Assert - one unpacked spec package, but each keeps its own parsed instances (and so its own ValueSet expansions).
            Assert.Same(zipSource, terminologyCache.AsyncResolver);
            Assert.Same(zipSource, validatorCache.AsyncResolver);
            Assert.Equal(url, Assert.IsType<ValueSet>(terminologyValueSet).Url);
            Assert.Equal(url, Assert.IsType<ValueSet>(validatorValueSet).Url);
            Assert.NotSame(terminologyValueSet, validatorValueSet);
        }

        private static CachedResolver GetCachedResolver(IAsyncResourceResolver resolver)
        {
            return Assert.Single(Assert.IsType<MultiResolver>(resolver).AsyncSources.OfType<CachedResolver>());
        }
    }
}
