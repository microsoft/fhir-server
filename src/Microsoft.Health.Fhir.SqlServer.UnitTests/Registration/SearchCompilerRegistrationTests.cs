// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Health.Fhir.Core.Registration;
using Microsoft.Health.Fhir.SqlServer.Features.Search;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Emission;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Execution;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Lowering;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Registration
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Search)]
    public class SearchCompilerRegistrationTests
    {
        [Fact]
        public void GivenSqlServerRegistration_WhenInspected_ThenEveryPartOfTheSearchCompilerIsRegistered()
        {
            var services = new ServiceCollection();
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>()).Build());
            var builder = Substitute.For<IFhirServerBuilder>();
            builder.Services.Returns(services);

            builder.AddSqlServer(_ => { });

            // The search service takes its compiler through the container, so a missing registration fails every search at startup.
            string searchNamespace = typeof(SqlServerSearchService).Namespace + ".";
            Type[] compilerParts = typeof(SqlServerSearchService).GetConstructors().Single().GetParameters()
                .Select(parameter => parameter.ParameterType)
                .Where(type => type.Namespace.StartsWith(searchNamespace, StringComparison.Ordinal))
                .ToArray();

            Assert.Equal(
                [typeof(SearchPlanner), typeof(SearchSqlEmitter), typeof(ISearchStatementExecutor), typeof(ResourceIdLookup), typeof(SearchStatisticsCollector)],
                compilerParts);
            Assert.All(compilerParts, part => Assert.Contains(services, descriptor => descriptor.ServiceType == part));
            Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(SqlServerSearchService));
            Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(SqlSearchStatementExecutor));
        }
    }
}
