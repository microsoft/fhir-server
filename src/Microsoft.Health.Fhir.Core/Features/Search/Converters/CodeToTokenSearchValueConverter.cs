// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Generic;
using System.Text.RegularExpressions;
using EnsureThat;
using Hl7.Fhir.ElementModel;
using Microsoft.Health.Fhir.Core.Features.FhirPath;
using Microsoft.Health.Fhir.Core.Features.Search.SearchValues;

namespace Microsoft.Health.Fhir.Core.Features.Search.Converters
{
    /// <summary>
    /// A converter used to convert from <see cref="Code"/> to a list of <see cref="TokenSearchValue"/>.
    /// </summary>
    public class CodeToTokenSearchValueConverter : FhirTypedElementToSearchValueConverter<TokenSearchValue>
    {
        private readonly CodeSystemMapCache _codeSystemMapCache;

        public CodeToTokenSearchValueConverter(CodeSystemMapCache codeSystemMapCache)
            : base("code", "codeOfT", "System.Code")
        {
            EnsureArg.IsNotNull(codeSystemMapCache, nameof(codeSystemMapCache));

            _codeSystemMapCache = codeSystemMapCache;
        }

        protected override IEnumerable<ISearchValue> Convert(ITypedElement value)
        {
            string code = value.Scalar("code") as string ?? value.Value as string;
            var system = value.Scalar("system") as string;

            // From spec: http://hl7.org/fhir/terminologies.html#4.1
            // The instance represents the code only.
            // The system is implicit - it is defined as part of
            // the definition of the element, and not carried in the instance.
            if (string.IsNullOrWhiteSpace(system) && !string.IsNullOrWhiteSpace(code))
            {
                var lookupSystem = _codeSystemMapCache.Get().GetValueOrDefault(NormalizePath(value.Location));
                if (!string.IsNullOrWhiteSpace(lookupSystem))
                {
                    system = lookupSystem;
                }
            }

            if (string.IsNullOrEmpty(code) && string.IsNullOrEmpty(system))
            {
                yield break;
            }

            yield return new TokenSearchValue(system, code, null);
        }

        // The map is keyed by element path without indexes, so Observation.status[0] becomes Observation.status.
        private static string NormalizePath(string path) =>
            Regex.Replace(path, "\\[\\w+\\]", string.Empty);
    }
}
