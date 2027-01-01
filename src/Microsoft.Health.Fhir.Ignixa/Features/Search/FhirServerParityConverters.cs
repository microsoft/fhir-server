// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Generic;
using Ignixa.Abstractions;
using Ignixa.FhirPath.Evaluation;
using Ignixa.Search.Indexing;
using Ignixa.Search.Indexing.Converters;
using Ignixa.Search.Indexing.SearchValues;
using IgnixaSearchValues = Ignixa.Search.Indexing.SearchValues;

namespace Microsoft.Health.Fhir.Ignixa.Features.Search
{
    /// <summary>
    /// Builds the <c>Ignixa.Search</c> converter set with fhir-server's <see cref="Core.Features.Search.ICodeSystemResolver"/>
    /// and overrides for the 4 converters where fhir-server's indexing conventions differ from Ignixa's defaults
    /// (<c>boolean</c>, <c>ContactPoint</c>, <c>Quantity</c>, and <c>Range</c>).
    /// </summary>
    internal static class FhirServerParityConverters
    {
        public static List<IElementToSearchValueConverter> Create(
            IFhirSchemaProvider schemaProvider,
            IReferenceSearchValueParser referenceParser,
            Core.Features.Search.ICodeSystemResolver codeSystemResolver)
        {
            var ignixaCodeSystemResolver = new FhirServerCodeSystemResolverAdapter(codeSystemResolver);

            return
            [
                new AddressToStringSearchValueConverter(),
                new FhirServerBooleanToTokenConverter(),
                new CanonicalToUriSearchValueConverter(),
                new CodeableConceptToTokenSearchValueConverter(),
                new CodeableReferenceToReferenceSearchValueConverter(referenceParser),
                new CodeableReferenceToTokenSearchValueConverter(),
                new CodeToTokenSearchValueConverter(ignixaCodeSystemResolver),
                new CodingToTokenSearchValueConverter(),
                new FhirServerContactPointToTokenConverter(),
                new DateToDateTimeSearchValueConverter(),
                new DecimalToNumberSearchValueConverter(),
                new HumanNameToStringSearchValueConverter(),
                new IdentifierToTokenSearchValueConverter(),
                new IdToTokenSearchValueConverter(),
                new InstantToDateTimeSearchValueConverter(),
                new IntegerToNumberSearchValueConverter(),
                new MarkdownToStringSearchValueConverter(),
                new MoneyToQuantitySearchValueConverter(schemaProvider.Version),
                new OidToUriSearchValueConverter(),
                new PeriodToDateTimeSearchValueConverter(),
                new FhirServerQuantityToQuantityConverter(),
                new RangeToNumberSearchValueConverter(),
                new FhirServerRangeToQuantityConverter(),
                new ResourceReferenceToReferenceSearchValueConverter(referenceParser),
                new StringToStringSearchValueConverter(),
                new StringToTokenSearchValueConverter(),
                new TimingToDateTimeSearchValueConverter(),
                new UriToReferenceSearchValueConverter(referenceParser),
                new UriToUriSearchValueConverter(),
            ];
        }

        private sealed class FhirServerCodeSystemResolverAdapter : ICodeSystemResolver
        {
            private readonly Core.Features.Search.ICodeSystemResolver _inner;

            public FhirServerCodeSystemResolverAdapter(Core.Features.Search.ICodeSystemResolver inner)
            {
                _inner = inner;
            }

            public string ResolveSystem(string shortPath) => _inner.ResolveSystem(shortPath);
        }

        // Firely indexes booleans as lowercase true/false tokens under the FHIR special-values system.
        private sealed class FhirServerBooleanToTokenConverter : FhirElementToSearchValueConverter<IgnixaSearchValues.TokenSearchValue>
        {
            private const string SpecialValuesSystem = "http://hl7.org/fhir/special-values";

            public FhirServerBooleanToTokenConverter()
                : base("boolean", "System.Boolean")
            {
            }

            protected override IEnumerable<IgnixaSearchValues.ISearchValue> Convert(IElement value)
            {
                object raw = value?.Value;
                if (raw is bool b)
                {
                    yield return new IgnixaSearchValues.TokenSearchValue(SpecialValuesSystem, b ? "true" : "false", null);
                }
                else if (raw is string s && bool.TryParse(s, out bool parsed))
                {
                    yield return new IgnixaSearchValues.TokenSearchValue(SpecialValuesSystem, parsed ? "true" : "false", null);
                }
            }
        }

        // Firely skips blank values and uses ContactPoint.use, not ContactPoint.system, as the token system.
        private sealed class FhirServerContactPointToTokenConverter : FhirElementToSearchValueConverter<IgnixaSearchValues.TokenSearchValue>
        {
            public FhirServerContactPointToTokenConverter()
                : base("ContactPoint")
            {
            }

            protected override IEnumerable<IgnixaSearchValues.ISearchValue> Convert(IElement value)
            {
                string contactValue = value.Scalar("value") as string;
                if (string.IsNullOrWhiteSpace(contactValue))
                {
                    yield break;
                }

                string use = value.Scalar("use") as string;
                yield return new IgnixaSearchValues.TokenSearchValue(use, contactValue, null);
            }
        }

        // Firely indexes the numeric value, system and code without substituting the display unit for a missing code.
        private sealed class FhirServerQuantityToQuantityConverter : FhirElementToSearchValueConverter<IgnixaSearchValues.QuantitySearchValue>
        {
            public FhirServerQuantityToQuantityConverter()
                : base("Quantity", "System.Quantity")
            {
            }

            protected override IEnumerable<IgnixaSearchValues.ISearchValue> Convert(IElement value)
            {
                decimal? decimalValue = (decimal?)value.Scalar("value");
                if (!decimalValue.HasValue)
                {
                    yield break;
                }

                string system = value.Scalar("system")?.ToString();
                string code = value.Scalar("code")?.ToString();
                yield return new IgnixaSearchValues.QuantitySearchValue(system, code, decimalValue.Value);
            }
        }

        // Firely preserves open bounds and takes the system and code from low when it has a value, otherwise from high.
        private sealed class FhirServerRangeToQuantityConverter : FhirElementToSearchValueConverter<IgnixaSearchValues.QuantitySearchValue>
        {
            public FhirServerRangeToQuantityConverter()
                : base("Range")
            {
            }

            protected override IEnumerable<IgnixaSearchValues.ISearchValue> Convert(IElement value)
            {
                IElement highValue = value.FirstChild("high");
                IElement lowValue = value.FirstChild("low");
                decimal? low = lowValue != null ? (decimal?)lowValue.Scalar("value") : null;
                decimal? high = highValue != null ? (decimal?)highValue.Scalar("value") : null;

                if (!low.HasValue && !high.HasValue)
                {
                    yield break;
                }

                IElement representative = low.HasValue ? lowValue : highValue;
                string system = representative.Scalar("system") as string;
                string code = representative.Scalar("code") as string;
                yield return new IgnixaSearchValues.QuantitySearchValue(system, code, low, high);
            }
        }
    }
}
