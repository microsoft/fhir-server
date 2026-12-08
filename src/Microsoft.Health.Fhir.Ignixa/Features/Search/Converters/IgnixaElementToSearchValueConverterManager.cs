// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using EnsureThat;
using Ignixa.Abstractions;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.SearchValues;
using Microsoft.Health.Fhir.Core.Models;

namespace Microsoft.Health.Fhir.Ignixa.Features.Search.Converters
{
    /// <summary>
    /// Resolves native Ignixa <see cref="IElement"/> search-value converters by FHIR element type and target search value type.
    /// Mirrors <c>FhirTypedElementToSearchValueConverterManager</c> and <c>SearchModule</c> version gating without Firely dependencies.
    /// </summary>
    public sealed class IgnixaElementToSearchValueConverterManager
    {
        private readonly FrozenDictionary<(string FhirType, Type SearchValueType), IElementToSearchValueConverter> _converters;

        /// <summary>
        /// Initializes a new instance of the <see cref="IgnixaElementToSearchValueConverterManager"/> class.
        /// </summary>
        /// <param name="codeSystemResolver">The code system resolver for implicit <c>code</c> systems.</param>
        /// <param name="referenceSearchValueParser">The reference search value parser.</param>
        /// <param name="modelInfoProvider">The model info provider supplying the active FHIR version.</param>
        public IgnixaElementToSearchValueConverterManager(
            ICodeSystemResolver codeSystemResolver,
            IReferenceSearchValueParser referenceSearchValueParser,
            IModelInfoProvider modelInfoProvider)
            : this(codeSystemResolver, referenceSearchValueParser, EnsureArg.IsNotNull(modelInfoProvider, nameof(modelInfoProvider)).Version)
        {
        }

        internal IgnixaElementToSearchValueConverterManager(
            ICodeSystemResolver codeSystemResolver,
            IReferenceSearchValueParser referenceSearchValueParser,
            FhirSpecification fhirVersion)
        {
            EnsureArg.IsNotNull(codeSystemResolver, nameof(codeSystemResolver));
            EnsureArg.IsNotNull(referenceSearchValueParser, nameof(referenceSearchValueParser));

            CodeSystemResolver = codeSystemResolver;
            ReferenceSearchValueParser = referenceSearchValueParser;
            IsStu3 = fhirVersion == FhirSpecification.Stu3;
            IsR5 = fhirVersion == FhirSpecification.R5;

            bool isStu3 = IsStu3;
            bool isR5 = IsR5;

            var registered = new List<IElementToSearchValueConverter>(32)
            {
                // Token converters (9)
                new DelegateConverter(typeof(TokenSearchValue), IgnixaTokenConverters.AppendBoolean, "boolean", "System.Boolean"),
                new DelegateConverter(typeof(TokenSearchValue), (e, r) => IgnixaTokenConverters.AppendCode(e, codeSystemResolver, r), "code", "codeOfT", "System.Code"),
                new DelegateConverter(typeof(TokenSearchValue), IgnixaTokenConverters.AppendCodeableConcept, "CodeableConcept"),
                new DelegateConverter(typeof(TokenSearchValue), IgnixaTokenConverters.AppendCodeableReference, "CodeableReference"),
                new DelegateConverter(typeof(TokenSearchValue), IgnixaTokenConverters.AppendCoding, "Coding"),
                new DelegateConverter(typeof(TokenSearchValue), IgnixaTokenConverters.AppendContactPoint, "ContactPoint"),
                new DelegateConverter(typeof(TokenSearchValue), IgnixaTokenConverters.AppendId, "id"),
                new DelegateConverter(typeof(TokenSearchValue), IgnixaTokenConverters.AppendIdentifier, "Identifier"),
                new DelegateConverter(typeof(TokenSearchValue), IgnixaTokenConverters.AppendString, "string", "System.String"),

                // String converters (4 shared + 1 R5-only below)
                new DelegateConverter(typeof(StringSearchValue), IgnixaStringConverters.AppendAddress, "Address"),
                new DelegateConverter(typeof(StringSearchValue), IgnixaStringConverters.AppendHumanName, "HumanName"),
                new DelegateConverter(typeof(StringSearchValue), IgnixaStringConverters.AppendMarkdown, "markdown"),
                new DelegateConverter(typeof(StringSearchValue), IgnixaStringConverters.AppendString, "string", "System.String"),

                // DateTime converters (3)
                new DelegateConverter(typeof(DateTimeSearchValue), IgnixaDateTimeConverters.AppendDate, "date", "dateTime", "System.DateTime", "System.Date"),
                new DelegateConverter(typeof(DateTimeSearchValue), IgnixaDateTimeConverters.AppendInstant, "instant"),
                new DelegateConverter(typeof(DateTimeSearchValue), IgnixaDateTimeConverters.AppendPeriod, "Period"),

                // Number and Quantity converters (6)
                new DelegateConverter(typeof(NumberSearchValue), IgnixaNumberAndQuantityConverters.AppendDecimal, "decimal", "System.Decimal"),
                new DelegateConverter(typeof(NumberSearchValue), IgnixaNumberAndQuantityConverters.AppendInteger, "integer", "positiveInt", "unsignedInt", "System.Integer"),
                new DelegateConverter(typeof(NumberSearchValue), IgnixaNumberAndQuantityConverters.AppendRangeNumber, "Range"),
                new DelegateConverter(typeof(QuantitySearchValue), (e, r) => IgnixaNumberAndQuantityConverters.AppendMoneyQuantity(e, isStu3, r), "Money"),
                new DelegateConverter(typeof(QuantitySearchValue), IgnixaNumberAndQuantityConverters.AppendQuantity, "Quantity", "System.Quantity"),
                new DelegateConverter(typeof(QuantitySearchValue), IgnixaNumberAndQuantityConverters.AppendRangeQuantity, "Range"),

                // Reference and Uri converters (7 shared + 2 R5-only below)
                new DelegateConverter(typeof(ReferenceSearchValue), (e, r) => IgnixaReferenceAndUriConverters.AppendCodeableReference(e, referenceSearchValueParser, r), "CodeableReference"),
                new DelegateConverter(typeof(ReferenceSearchValue), (e, r) => IgnixaReferenceAndUriConverters.AppendReference(e, referenceSearchValueParser, r), "Reference"),
                new DelegateConverter(typeof(ReferenceSearchValue), (e, r) => IgnixaReferenceAndUriConverters.AppendUriReference(e, referenceSearchValueParser, r), "uri", "url"),
                new DelegateConverter(typeof(UriSearchValue), IgnixaReferenceAndUriConverters.AppendCanonicalUri, "canonical"),
                new DelegateConverter(typeof(UriSearchValue), IgnixaReferenceAndUriConverters.AppendOidUri, "oid"),
                new DelegateConverter(typeof(UriSearchValue), IgnixaReferenceAndUriConverters.AppendReferenceUri, "Reference"),
                new DelegateConverter(typeof(UriSearchValue), IgnixaReferenceAndUriConverters.AppendUri, "uri", "url"),
            };

            if (isR5)
            {
                // Matches SearchModule.cs #if STU3 || R4 || R4B exclusions.
                registered.Add(new DelegateConverter(typeof(StringSearchValue), IgnixaStringConverters.AppendIdentifier, "Identifier"));
                registered.Add(new DelegateConverter(typeof(ReferenceSearchValue), (e, r) => IgnixaReferenceAndUriConverters.AppendCanonicalReference(e, referenceSearchValueParser, r), "canonical"));
                registered.Add(new DelegateConverter(typeof(ReferenceSearchValue), (e, r) => IgnixaReferenceAndUriConverters.AppendIdReference(e, referenceSearchValueParser, r), "id"));
            }

            var lookup = new Dictionary<(string, Type), IElementToSearchValueConverter>();
            foreach (IElementToSearchValueConverter converter in registered)
            {
                foreach (string fhirType in converter.FhirTypes)
                {
                    lookup.Add((fhirType, converter.SearchValueType), converter);
                }
            }

            // Register one Extension converter per target SearchValueType, matching FhirTypedElementToSearchValueConverterManager.
            foreach (IGrouping<Type, IElementToSearchValueConverter> group in registered.GroupBy(c => c.SearchValueType))
            {
                var extensionConverter = new ExtensionConverter(group.Key, group);
                lookup.Add(("Extension", group.Key), extensionConverter);
            }

            _converters = lookup.ToFrozenDictionary();
        }

        internal ICodeSystemResolver CodeSystemResolver { get; }

        internal IReferenceSearchValueParser ReferenceSearchValueParser { get; }

        internal bool IsStu3 { get; }

        internal bool IsR5 { get; }

        /// <summary>
        /// Gets the converter for the specified FHIR element type and search value type.
        /// </summary>
        /// <param name="fhirType">The FHIR element <see cref="IElement.InstanceType"/>.</param>
        /// <param name="searchValueType">The target <see cref="ISearchValue"/> CLR type.</param>
        /// <param name="converter">When found, the matching converter.</param>
        /// <returns><c>true</c> if a converter is registered; otherwise <c>false</c>.</returns>
        internal bool TryGetConverter(string fhirType, Type searchValueType, out IElementToSearchValueConverter converter)
        {
            EnsureArg.IsNotNull(fhirType, nameof(fhirType));
            EnsureArg.IsNotNull(searchValueType, nameof(searchValueType));

            return _converters.TryGetValue((fhirType, searchValueType), out converter);
        }

        private sealed class DelegateConverter : IElementToSearchValueConverter
        {
            private readonly Action<IElement, List<ISearchValue>> _append;

            public DelegateConverter(Type searchValueType, Action<IElement, List<ISearchValue>> append, params string[] fhirTypes)
            {
                SearchValueType = searchValueType;
                _append = append;
                FhirTypes = fhirTypes;
            }

            public IReadOnlyList<string> FhirTypes { get; }

            public Type SearchValueType { get; }

            public void AppendSearchValues(IElement value, List<ISearchValue> results)
            {
                if (value == null)
                {
                    return;
                }

                _append(value, results);
            }

            public IReadOnlyList<ISearchValue> ConvertTo(IElement value)
            {
                if (value == null)
                {
                    return Array.Empty<ISearchValue>();
                }

                var results = new List<ISearchValue>();
                _append(value, results);
                return results;
            }
        }

        private sealed class ExtensionConverter : IElementToSearchValueConverter
        {
            private static readonly string[] ExtensionTypes = { "Extension" };
            private readonly FrozenDictionary<string, IElementToSearchValueConverter> _byFhirType;

            public ExtensionConverter(Type searchValueType, IEnumerable<IElementToSearchValueConverter> converters)
            {
                SearchValueType = searchValueType;

                var byType = new Dictionary<string, IElementToSearchValueConverter>(StringComparer.Ordinal);
                foreach (IElementToSearchValueConverter converter in converters)
                {
                    foreach (string fhirType in converter.FhirTypes)
                    {
                        byType[fhirType] = converter;
                    }
                }

                _byFhirType = byType.ToFrozenDictionary(StringComparer.Ordinal);
            }

            public IReadOnlyList<string> FhirTypes => ExtensionTypes;

            public Type SearchValueType { get; }

            public void AppendSearchValues(IElement value, List<ISearchValue> results)
            {
                if (value == null)
                {
                    return;
                }

                IElement typed = value.GetChildElement("value");
                if (typed?.InstanceType != null && _byFhirType.TryGetValue(typed.InstanceType, out IElementToSearchValueConverter converter))
                {
                    converter.AppendSearchValues(typed, results);
                }
            }

            public IReadOnlyList<ISearchValue> ConvertTo(IElement value)
            {
                if (value == null)
                {
                    return Array.Empty<ISearchValue>();
                }

                var results = new List<ISearchValue>();
                AppendSearchValues(value, results);
                return results;
            }
        }
    }
}
