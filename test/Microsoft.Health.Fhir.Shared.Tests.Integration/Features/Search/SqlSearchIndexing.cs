// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hl7.Fhir.FhirPath;
using Hl7.Fhir.Serialization;
using Hl7.FhirPath;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Health.Core.Features.Security;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Features.FhirPath;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Converters;
using Microsoft.Health.Fhir.Core.Features.Search.SearchValues;
using Microsoft.Health.Fhir.Core.Features.Security;
using Microsoft.Health.Fhir.Core.Features.Validation.FhirPrimitiveTypes;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Fhir.Tests.Integration.Persistence;
using Microsoft.Health.Test.Utilities;
using NSubstitute;

namespace Microsoft.Health.Fhir.Shared.Tests.Integration.Features.Search;

/// <summary>Uses the production indexer instead of the storage fixture's empty search indices.</summary>
internal static class SqlSearchIndexing
{
    static SqlSearchIndexing()
    {
        FhirPathCompiler.DefaultSymbolTable.AddFhirExtensions();
    }

    internal static async Task<ResourceWrapperFactory> CreateAsync(FhirStorageTestsFixture fixture)
    {
        var parser = new ReferenceSearchValueParser(fixture.FhirRequestContextAccessor, new FhirServerInstanceConfiguration(), ResourceIdPolicy.Standard);
        var codeSystemResolver = new CodeSystemResolver(ModelInfoProvider.Instance);
        await codeSystemResolver.StartAsync(CancellationToken.None);
        var converters = typeof(ITypedElementToSearchValueConverter).Assembly.GetTypes()
            .Where(type => typeof(ITypedElementToSearchValueConverter).IsAssignableFrom(type) && !type.IsAbstract && !type.IsInterface
                && type != typeof(FhirTypedElementToSearchValueConverterManager.ExtensionConverter))
            .Select(type => (ITypedElementToSearchValueConverter)Mock.TypeWithArguments(type, parser, codeSystemResolver));
        var indexer = new TypedElementSearchIndexer(
            fixture.SupportedSearchParameterDefinitionManager,
            new FhirTypedElementToSearchValueConverterManager(converters),
            new LightweightReferenceToElementResolver(parser, ModelInfoProvider.Instance),
            ModelInfoProvider.Instance,
            new FirelyFhirPathProvider(),
            NullLogger<TypedElementSearchIndexer>.Instance);
        var compartments = new CompartmentDefinitionManager(ModelInfoProvider.Instance);
        await compartments.StartAsync(CancellationToken.None);
        var claims = Substitute.For<IClaimsExtractor>();
        claims.Extract().Returns(Array.Empty<KeyValuePair<string, string>>());
        return new ResourceWrapperFactory(
            new RawResourceFactory(new FhirJsonSerializer()),
            fixture.FhirRequestContextAccessor,
            indexer,
            claims,
            new CompartmentIndexer(compartments),
            fixture.SearchParameterDefinitionManager,
            fixture.Deserializer);
    }
}
