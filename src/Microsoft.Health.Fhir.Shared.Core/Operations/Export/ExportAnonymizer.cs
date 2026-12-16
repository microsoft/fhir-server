// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using EnsureThat;
using Microsoft.Health.Fhir.Anonymizer.Core;
using Microsoft.Health.Fhir.Anonymizer.Core.Exceptions;
using Microsoft.Health.Fhir.Core.Models;

namespace Microsoft.Health.Fhir.Core.Features.Operations.Export
{
    public class ExportAnonymizer : IAnonymizer
    {
        private AnonymizerEngine _engine;

        public ExportAnonymizer(AnonymizerEngine engine)
        {
            EnsureArg.IsNotNull(engine, nameof(engine));

            _engine = engine;
        }

        /// <summary>
        /// Anonymizes the resource with the customer's anonymization configuration.
        /// </summary>
        /// <param name="resourceElement">The resource to anonymize.</param>
        /// <returns>The anonymized resource.</returns>
        /// <exception cref="FailedToAnonymizeResourceException">A configuration rule cannot be applied, for example an unsupported method. The failure is customer caused.</exception>
        public ResourceElement Anonymize(ResourceElement resourceElement)
        {
            EnsureArg.IsNotNull(resourceElement, nameof(resourceElement));

            try
            {
                return new ResourceElement(_engine.AnonymizeElement(resourceElement.Instance));
            }
            catch (AnonymizerConfigurationException ex)
            {
                // Covers AnonymizerRuleNotApplicableException. Other anonymizer failures depend on the stored resource or the engine and stay service failures.
                throw new FailedToAnonymizeResourceException(ex.Message, ex, isCustomerCaused: true);
            }
        }
    }
}
