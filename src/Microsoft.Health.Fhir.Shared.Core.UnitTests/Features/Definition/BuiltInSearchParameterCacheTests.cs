// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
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

            string[] urls = cache.Get().Select(definition => definition.Url).ToArray();

            Assert.Contains("http://hl7.org/fhir/SearchParameter/Resource-id", urls);
            Assert.Contains("https://azurehealthcareapis.com/data-extensions/expiry-date", urls);
        }

        [Fact]
        public void GivenTheCachedDefinitions_WhenTheirListsAreChanged_ThenTheChangeIsRejected()
        {
            BuiltInSearchParameterCache cache = TestBuiltInSearchParameterCache.Create(ModelInfoProvider.Instance);
            SearchParameterDefinition reference = cache.Get().First(definition => definition.Target.Count > 0);
            SearchParameterDefinition composite = cache.Get().First(definition => definition.Component.Count > 0);

            Assert.Throws<NotSupportedException>(() => ((IList<string>)reference.Base)[0] = "Changed");
            Assert.Throws<NotSupportedException>(() => ((IList<string>)reference.Target)[0] = "Changed");
            Assert.Throws<NotSupportedException>(() => ((IList<(string, string)>)composite.Component)[0] = default);
        }
    }
}
