// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using Hl7.Fhir.Specification.Source;
using Hl7.Fhir.Specification.Terminology;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Health.Extensions.DependencyInjection;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Features.Conformance;
using Microsoft.Health.Fhir.Shared.Core.Features.Conformance;

namespace Microsoft.Health.Fhir.Api.Modules
{
    public class TerminologyModule : IStartupModule
    {
        public void Load(IServiceCollection services)
        {
            // The FHIR spec package, shared by the whole app (terminology operations and ProfileValidator).
            // CachedResolver is Firely's cache over the package; its entries expire after the configured duration.
            services.AddSingleton<IAsyncResourceResolver>(
                provider =>
                {
                    ValidateOperationConfiguration config = provider.GetRequiredService<IOptions<ValidateOperationConfiguration>>().Value;
                    int cacheDuration = config.CacheDurationInSeconds <= 0 ? ValidateOperationConfiguration.DefaultCacheDurationInSeconds : config.CacheDurationInSeconds;
                    return new CachedResolver(ZipSource.CreateValidationSource(), cacheDuration);
                });

            services.AddSingleton<ITerminologyService, LocalTerminologyService>();
            services.AddSingleton<ITerminologyServiceProxy, FirelyTerminologyServiceProxy>();
        }
    }
}
