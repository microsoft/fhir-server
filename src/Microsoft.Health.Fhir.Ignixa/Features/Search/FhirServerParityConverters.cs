// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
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
            ReferenceSearchValueParser referenceParser,
            global::Ignixa.Search.Indexing.IReferenceToElementResolver elementResolver,
            Core.Features.Search.ICodeSystemResolver codeSystemResolver)
        {
            var ignixaCodeSystemResolver = new FhirServerCodeSystemResolverAdapter(codeSystemResolver);

            var overrides = new Dictionary<Type, IElementToSearchValueConverter>
            {
                [typeof(BooleanToTokenSearchValueConverter)] = new FhirServerBooleanToTokenConverter(),
                [typeof(ContactPointToTokenSearchValueConverter)] = new FhirServerContactPointToTokenConverter(),
                [typeof(QuantityToQuantitySearchValueConverter)] = new FhirServerQuantityToQuantityConverter(),
                [typeof(RangeToQuantitySearchValueConverter)] = new FhirServerRangeToQuantityConverter(),
            };

            object[] argOverrides =
            {
                schemaProvider,
                referenceParser,
                elementResolver,
                ignixaCodeSystemResolver,
                schemaProvider.Version,
            };

            var converters = new List<IElementToSearchValueConverter>();
            foreach (Type type in typeof(ElementSearchIndexer).Assembly.ExportedTypes)
            {
                if (!typeof(IElementToSearchValueConverter).IsAssignableFrom(type) || type.IsAbstract || type.IsGenericType)
                {
                    continue;
                }

                if (overrides.TryGetValue(type, out IElementToSearchValueConverter custom))
                {
                    converters.Add(custom);
                }
                else
                {
                    converters.Add((IElementToSearchValueConverter)CreateConverterInstance(type, argOverrides));
                }
            }

            return converters;
        }

        private static object CreateConverterInstance(Type type, object[] argOverrides)
        {
            ConstructorInfo constructor = type.GetConstructors().OrderBy(c => c.GetParameters().Length).First();
            ParameterInfo[] parameters = constructor.GetParameters();
            var args = new object[parameters.Length];

            for (int i = 0; i < parameters.Length; i++)
            {
                Type paramType = parameters[i].ParameterType;
                object match = argOverrides.FirstOrDefault(a => paramType.IsAssignableFrom(a.GetType()));
                args[i] = match ?? CreateConverterInstance(paramType, argOverrides);
            }

            return Activator.CreateInstance(type, args);
        }

        private sealed class FhirServerCodeSystemResolverAdapter : global::Ignixa.Search.Indexing.ICodeSystemResolver
        {
            private readonly Core.Features.Search.ICodeSystemResolver _inner;

            public FhirServerCodeSystemResolverAdapter(Core.Features.Search.ICodeSystemResolver inner)
            {
                _inner = inner;
            }

            public string ResolveSystem(string shortPath) => _inner.ResolveSystem(shortPath);
        }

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

        private sealed class FhirServerRangeToQuantityConverter : FhirElementToSearchValueConverter<IgnixaSearchValues.QuantitySearchValue>
        {
            public FhirServerRangeToQuantityConverter()
                : base("Range")
            {
            }

            protected override IEnumerable<IgnixaSearchValues.ISearchValue> Convert(IElement value)
            {
                IReadOnlyList<IElement> highChildren = value.Children("high");
                IReadOnlyList<IElement> lowChildren = value.Children("low");
                IElement highValue = highChildren.Count > 0 ? highChildren[0] : null;
                IElement lowValue = lowChildren.Count > 0 ? lowChildren[0] : null;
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
