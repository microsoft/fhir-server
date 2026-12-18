// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Linq;
using Hl7.Fhir.ElementModel;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using Xunit;

namespace Microsoft.Health.Fhir.Core.UnitTests.Features.Definition
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Search)]
    public class BuiltInSearchParameterCacheTests
    {
        [Fact]
        public void GivenTheEmbeddedFiles_WhenLoaded_ThenSpecAndMicrosoftDefaultSearchParametersAreReturned()
        {
            BuiltInSearchParameterCache cache = TestBuiltInSearchParameterCache.Create(ModelInfoProvider.Instance);

            string[] urls = cache.Get().Select(resource => resource.Children("url").Single().Value.ToString()).ToArray();

            Assert.Contains("http://hl7.org/fhir/SearchParameter/Resource-id", urls);
            Assert.Contains("https://azurehealthcareapis.com/data-extensions/expiry-date", urls);
        }
    }
}
