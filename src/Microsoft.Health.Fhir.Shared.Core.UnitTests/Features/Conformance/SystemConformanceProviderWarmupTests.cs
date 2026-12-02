// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Medino;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Microsoft.Health.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Features.Conformance;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Features.Routing;
using Microsoft.Health.Fhir.Core.Features.Search.Parameters;
using Microsoft.Health.Fhir.Core.Features.Search.Registry;
using Microsoft.Health.Fhir.Core.Features.Validation;
using Microsoft.Health.Fhir.Core.Messages.CapabilityStatement;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.Core.UnitTests.Extensions;
using Microsoft.Health.Fhir.Scoping;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.Core.UnitTests.Features.Conformance
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Conformance)]
    public class SystemConformanceProviderWarmupTests
    {
        private const string MetadataUrl = "https://localhost/metadata";

        private readonly IProvideCapability _requestIndependentProvider = Substitute.For<IProvideCapability>();
        private readonly IProvideRequestDependentCapability _requestDependentProvider = Substitute.For<IProvideRequestDependentCapability>();
        private readonly FieldRequestContextAccessor _contextAccessor = new FieldRequestContextAccessor();
        private readonly ISearchParameterDefinitionManager _searchParameterDefinitionManager = Substitute.For<ISearchParameterDefinitionManager>();
        private readonly SystemConformanceProvider _provider;

        public SystemConformanceProviderWarmupTests()
        {
            var scopedProviders = Substitute.For<IScoped<IEnumerable<IProvideCapability>>>();
            scopedProviders.Value.Returns(new List<IProvideCapability> { _requestIndependentProvider, _requestDependentProvider });

            var urlResolver = Substitute.For<IUrlResolver>();
            urlResolver.ResolveMetadataUrl(Arg.Any<bool>()).Returns(new Uri(MetadataUrl));

            _provider = new SystemConformanceProvider(
                ModelInfoProvider.Instance,
                () => _searchParameterDefinitionManager,
                scopedProviders.CreateMockScopeProviderFromScoped(),
                Options.Create(new CoreFeatureConfiguration()),
                Substitute.For<ISupportedProfilesStore>(),
                Substitute.For<ILogger<SystemConformanceProvider>>(),
                urlResolver,
                _contextAccessor,
                new SearchParameterStatusManager(
                    Substitute.For<ISearchParameterStatusDataStore>(),
                    _searchParameterDefinitionManager,
                    Substitute.For<ISearchParameterSupportResolver>(),
                    Substitute.For<IMediator>(),
                    Substitute.For<ILogger<SearchParameterStatusManager>>()));
        }

        [Fact]
        public async Task GivenWarmupCompleted_WhenFirstRequestBuildsCapabilityStatement_ThenOnlyRequestDependentProvidersRunForTheRequest()
        {
            await _provider.WarmUpAsync();
            await _requestIndependentProvider.Received(1).BuildAsync(Arg.Any<ICapabilityStatementBuilder>(), Arg.Any<CancellationToken>());
            await _requestDependentProvider.DidNotReceive().BuildAsync(Arg.Any<ICapabilityStatementBuilder>(), Arg.Any<CancellationToken>());

            _contextAccessor.RequestContext = CreateRequestContext();
            ResourceElement statement = await _provider.GetCapabilityStatementOnStartup();

            await _requestIndependentProvider.Received(1).BuildAsync(Arg.Any<ICapabilityStatementBuilder>(), Arg.Any<CancellationToken>());
            await _requestDependentProvider.Received(1).BuildAsync(Arg.Any<ICapabilityStatementBuilder>(), Arg.Any<CancellationToken>());
            Assert.Equal(MetadataUrl, statement.Scalar<string>("CapabilityStatement.url"));

            await _provider.DisposeAsync();
        }

        [Fact]
        public async Task GivenWarmupProviderFailed_WhenFirstRequestBuildsCapabilityStatement_ThenAllProvidersRunForTheRequest()
        {
            _requestIndependentProvider
                .BuildAsync(Arg.Any<ICapabilityStatementBuilder>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromException(new InvalidOperationException()), Task.CompletedTask);

            await _provider.WarmUpAsync();

            _contextAccessor.RequestContext = CreateRequestContext();
            ResourceElement statement = await _provider.GetCapabilityStatementOnStartup();

            await _requestIndependentProvider.Received(2).BuildAsync(Arg.Any<ICapabilityStatementBuilder>(), Arg.Any<CancellationToken>());
            await _requestDependentProvider.Received(1).BuildAsync(Arg.Any<ICapabilityStatementBuilder>(), Arg.Any<CancellationToken>());
            Assert.Equal(MetadataUrl, statement.Scalar<string>("CapabilityStatement.url"));

            await _provider.DisposeAsync();
        }

        [Fact]
        public async Task GivenBackgroundJobBuiltBeforeFirstRequest_WhenSearchParametersRebuilt_ThenFirstRequestIncludesTheUpdate()
        {
            await _provider.WarmUpAsync();

            FhirRequestContext backgroundContext = CreateRequestContext();
            backgroundContext.IsBackgroundTask = true;
            _contextAccessor.RequestContext = backgroundContext;
            await _provider.GetCapabilityStatementOnStartup();

            _searchParameterDefinitionManager
                .GetSearchParameters(KnownResourceTypes.Patient)
                .Returns(new[] { new SearchParameterInfo("custom-param", "custom-param", ValueSets.SearchParamType.String, new Uri("http://example.org/SearchParameter/custom-param")) });
            await _provider.HandleAsync(new RebuildCapabilityStatement(RebuildPart.SearchParameter), CancellationToken.None);

            _contextAccessor.RequestContext = CreateRequestContext();
            ResourceElement statement = await _provider.GetCapabilityStatementOnStartup();

            Assert.True(statement.Predicate("CapabilityStatement.rest.resource.where(type = 'Patient').searchParam.where(name = 'custom-param').exists()"));

            await _provider.DisposeAsync();
        }

        [Fact]
        public async Task GivenWarmupInProgress_WhenSearchParametersRebuilt_ThenFirstRequestIncludesTheUpdate()
        {
            var providerStarted = new TaskCompletionSource();
            var releaseProvider = new TaskCompletionSource();
            _requestIndependentProvider
                .BuildAsync(Arg.Any<ICapabilityStatementBuilder>(), Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    providerStarted.SetResult();
                    return releaseProvider.Task;
                });

            Task warmup = Task.Run(() => _provider.WarmUpAsync());
            await providerStarted.Task;

            _searchParameterDefinitionManager
                .GetSearchParameters(KnownResourceTypes.Patient)
                .Returns(new[] { new SearchParameterInfo("custom-param", "custom-param", ValueSets.SearchParamType.String, new Uri("http://example.org/SearchParameter/custom-param")) });
            await _provider.HandleAsync(new RebuildCapabilityStatement(RebuildPart.SearchParameter), CancellationToken.None);

            releaseProvider.SetResult();
            await warmup;

            _contextAccessor.RequestContext = CreateRequestContext();
            ResourceElement statement = await _provider.GetCapabilityStatementOnStartup();

            Assert.True(statement.Predicate("CapabilityStatement.rest.resource.where(type = 'Patient').searchParam.where(name = 'custom-param').exists()"));

            await _provider.DisposeAsync();
        }

        private static FhirRequestContext CreateRequestContext()
        {
            return new FhirRequestContext(
                method: "GET",
                uriString: MetadataUrl,
                baseUriString: "https://localhost/",
                correlationId: Guid.NewGuid().ToString(),
                requestHeaders: new Dictionary<string, StringValues>(),
                responseHeaders: new Dictionary<string, StringValues>());
        }

        private sealed class FieldRequestContextAccessor : RequestContextAccessor<IFhirRequestContext>
        {
            public override IFhirRequestContext RequestContext { get; set; }
        }
    }
}
