// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using Medino;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Health.Fhir.Core.Features.Search.Registry;
using Microsoft.Health.Fhir.Core.Messages.Search;

namespace Microsoft.Health.Fhir.Tests.E2E.Rest.Search
{
    /// <summary>
    /// Startup that causes the status manager stage to fail by replacing its service and notification handler
    /// with one that throws when handling SearchParameterDefinitionManagerInitialized.
    /// This allows the definition stage to complete but prevents the status stage from completing.
    /// </summary>
    public class StartupWithStatusInitializationFailure : StartupBaseForCustomProviders
    {
        public StartupWithStatusInitializationFailure(IConfiguration configuration)
            : base(configuration)
        {
        }

        public override void ConfigureServices(IServiceCollection services)
        {
            base.ConfigureServices(services);

            services.AddSingleton<FailingSearchParameterStatusManager>();
            services.Replace(ServiceDescriptor.Singleton<ISearchParameterStatusManager>(provider => provider.GetRequiredService<FailingSearchParameterStatusManager>()));
            services.Replace(ServiceDescriptor.Singleton<INotificationHandler<SearchParameterDefinitionManagerInitialized>>(provider => provider.GetRequiredService<FailingSearchParameterStatusManager>()));
        }
    }
}
