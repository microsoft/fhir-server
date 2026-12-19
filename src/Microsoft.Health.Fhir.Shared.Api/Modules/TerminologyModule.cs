// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using Hl7.Fhir.Specification.Source;
using Hl7.Fhir.Specification.Terminology;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Health.Extensions.DependencyInjection;
using Microsoft.Health.Fhir.Core.Features.Conformance;
using Microsoft.Health.Fhir.Shared.Core.Features.Conformance;

namespace Microsoft.Health.Fhir.Api.Modules
{
    public class TerminologyModule : IStartupModule
    {
        public void Load(IServiceCollection services)
        {
            // The FHIR spec package is unpacked and indexed once for the whole app. The terminology code and
            // ProfileValidator each keep their own CachedResolver on top of it, because Firely stores ValueSet
            // expansions on the cached instances and each uses a different expansion limit.
            services.AddSingleton(_ => ZipSource.CreateValidationSource());

            services.AddSingleton<IAsyncResourceResolver>(
                provider =>
                {
                    return new MultiResolver(new CachedResolver(provider.GetRequiredService<ZipSource>()));
                });

            services.AddSingleton<ITerminologyService, LocalTerminologyService>();
            services.AddSingleton<ITerminologyServiceProxy, FirelyTerminologyServiceProxy>();
        }
    }
}
