// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.SearchValues;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.ValueSets;
using SearchParamType = Microsoft.Health.Fhir.ValueSets.SearchParamType;

namespace Microsoft.Health.Fhir.Ignixa.Features.Search.Converters
{
    /// <summary>
    /// Extracts <see cref="ISearchValue"/> instances directly from <see cref="JsonElement"/> nodes without
    /// materializing <c>JsonNode</c> DOM trees or <c>IElement</c> wrappers. Mirrors the exact semantics of
    /// <see cref="IgnixaElementToSearchValueConverterManager"/> across STU3, R4, R4B, and R5.
    /// </summary>
    internal sealed class IgnixaJsonElementSearchValueExtractor
    {
        private readonly ICodeSystemResolver _codeSystemResolver;
        private readonly IReferenceSearchValueParser _referenceParser;
        private readonly bool _isStu3;
        private readonly bool _isR5;

        internal IgnixaJsonElementSearchValueExtractor(IgnixaElementToSearchValueConverterManager converterManager)
        {
            _codeSystemResolver = converterManager.CodeSystemResolver;
            _referenceParser = converterManager.ReferenceSearchValueParser;
            _isStu3 = converterManager.IsStu3;
            _isR5 = converterManager.IsR5;
        }

        internal bool IsSupported(string fhirType, SearchParamType? searchParamType)
        {
            if (string.IsNullOrEmpty(fhirType) || !searchParamType.HasValue)
            {
                return false;
            }

            if (string.Equals(fhirType, "Extension", StringComparison.Ordinal))
            {
                return searchParamType.Value is SearchParamType.Token
                    or SearchParamType.String
                    or SearchParamType.Date
                    or SearchParamType.Number
                    or SearchParamType.Quantity
                    or SearchParamType.Reference
                    or SearchParamType.Uri;
            }

            return searchParamType.Value switch
            {
                SearchParamType.Token => fhirType is "boolean" or "System.Boolean"
                    or "code" or "codeOfT" or "System.Code"
                    or "CodeableConcept"
                    or "CodeableReference"
                    or "Coding"
                    or "ContactPoint"
                    or "id"
                    or "Identifier"
                    or "string" or "System.String",

                SearchParamType.String => fhirType is "Address"
                    or "HumanName"
                    or "markdown"
                    or "string" or "System.String"
                    || (_isR5 && fhirType == "Identifier"),

                SearchParamType.Date => fhirType is "date" or "dateTime" or "System.DateTime" or "System.Date"
                    or "instant"
                    or "Period",

                SearchParamType.Number => fhirType is "decimal" or "System.Decimal"
                    or "integer" or "positiveInt" or "unsignedInt" or "System.Integer"
                    or "Range",

                SearchParamType.Quantity => fhirType is "Money"
                    or "Quantity" or "System.Quantity"
                    or "Range",

                SearchParamType.Reference => fhirType is "CodeableReference"
                    or "Reference"
                    or "uri" or "url"
                    || (_isR5 && fhirType is "canonical" or "id"),

                SearchParamType.Uri => fhirType is "canonical"
                    or "oid"
                    or "Reference"
                    or "uri" or "url",

                _ => false,
            };
        }

        internal bool TryAppendSearchValues(
            JsonElement element,
            string fhirType,
            SearchParamType searchParamType,
            string canonicalLocation,
            string preResolvedCodeSystem,
            List<ISearchValue> results)
        {
            if (element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            {
                return true;
            }

            if (string.Equals(fhirType, "Extension", StringComparison.Ordinal))
            {
                AppendExtension(element, searchParamType, canonicalLocation, results);
                return true;
            }

            switch (searchParamType)
            {
                case SearchParamType.Token:
                    return TryAppendToken(element, fhirType, canonicalLocation, preResolvedCodeSystem, results);
                case SearchParamType.String:
                    return TryAppendString(element, fhirType, results);
                case SearchParamType.Date:
                    return TryAppendDate(element, fhirType, results);
                case SearchParamType.Number:
                    return TryAppendNumber(element, fhirType, results);
                case SearchParamType.Quantity:
                    return TryAppendQuantity(element, fhirType, results);
                case SearchParamType.Reference:
                    return TryAppendReference(element, fhirType, results);
                case SearchParamType.Uri:
                    return TryAppendUri(element, fhirType, results);
                default:
                    return false;
            }
        }

        internal static string GetTrimmedString(JsonElement element)
        {
            if (element.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            string raw = element.GetString();
            if (string.IsNullOrEmpty(raw))
            {
                return null;
            }

            string trimmed = raw.Trim();
            return trimmed.Length > 0 ? trimmed : null;
        }

        internal static string GetChildTrimmedString(JsonElement obj, string propertyName)
        {
            return obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(propertyName, out JsonElement child)
                ? GetTrimmedString(child)
                : null;
        }

        private bool TryAppendToken(
            JsonElement element,
            string fhirType,
            string canonicalLocation,
            string preResolvedCodeSystem,
            List<ISearchValue> results)
        {
            switch (fhirType)
            {
                case "boolean":
                case "System.Boolean":
                    AppendBoolean(element, results);
                    return true;
                case "code":
                case "codeOfT":
                case "System.Code":
                    AppendCode(element, canonicalLocation, preResolvedCodeSystem, results);
                    return true;
                case "CodeableConcept":
                    AppendCodeableConcept(element, results);
                    return true;
                case "CodeableReference":
                    if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty("concept", out JsonElement concept))
                    {
                        AppendCodeableConcept(concept, results);
                    }

                    return true;
                case "Coding":
                    AppendCoding(element, results);
                    return true;
                case "ContactPoint":
                    AppendContactPoint(element, results);
                    return true;
                case "id":
                    AppendIdToken(element, results);
                    return true;
                case "Identifier":
                    AppendIdentifierToken(element, results);
                    return true;
                case "string":
                case "System.String":
                    AppendStringToken(element, results);
                    return true;
                default:
                    return false;
            }
        }

        private bool TryAppendString(JsonElement element, string fhirType, List<ISearchValue> results)
        {
            switch (fhirType)
            {
                case "Address":
                    AppendAddress(element, results);
                    return true;
                case "HumanName":
                    AppendHumanName(element, results);
                    return true;
                case "markdown":
                case "string":
                case "System.String":
                    string text = GetTrimmedString(element);
                    if (text != null)
                    {
                        results.Add(new StringSearchValue(text));
                    }

                    return true;
                case "Identifier" when _isR5:
                    // Matches IgnixaStringConverters.AppendIdentifier (IElement.GetTrimmedString on complex Identifier yields null).
                    string idStr = GetTrimmedString(element);
                    if (idStr != null)
                    {
                        results.Add(new StringSearchValue(idStr));
                    }

                    return true;
                default:
                    return false;
            }
        }

        private static bool TryAppendDate(JsonElement element, string fhirType, List<ISearchValue> results)
        {
            switch (fhirType)
            {
                case "date":
                case "dateTime":
                case "System.DateTime":
                case "System.Date":
                    AppendDate(element, isDateOnly: fhirType == "date", results);
                    return true;
                case "instant":
                    AppendInstant(element, results);
                    return true;
                case "Period":
                    AppendPeriod(element, results);
                    return true;
                default:
                    return false;
            }
        }

        private static bool TryAppendNumber(JsonElement element, string fhirType, List<ISearchValue> results)
        {
            switch (fhirType)
            {
                case "decimal":
                case "System.Decimal":
                    decimal? dec = GetDecimal(element);
                    if (dec.HasValue)
                    {
                        results.Add(new NumberSearchValue(dec.Value));
                    }

                    return true;
                case "integer":
                case "positiveInt":
                case "unsignedInt":
                case "System.Integer":
                    decimal? intVal = GetIntegerAsDecimal(element);
                    if (intVal.HasValue)
                    {
                        results.Add(new NumberSearchValue(intVal.Value));
                    }

                    return true;
                case "Range":
                    AppendRangeNumber(element, results);
                    return true;
                default:
                    return false;
            }
        }

        private bool TryAppendQuantity(JsonElement element, string fhirType, List<ISearchValue> results)
        {
            switch (fhirType)
            {
                case "Money":
                    AppendMoneyQuantity(element, results);
                    return true;
                case "Quantity":
                case "System.Quantity":
                    AppendQuantity(element, results);
                    return true;
                case "Range":
                    AppendRangeQuantity(element, results);
                    return true;
                default:
                    return false;
            }
        }

        private bool TryAppendReference(JsonElement element, string fhirType, List<ISearchValue> results)
        {
            switch (fhirType)
            {
                case "CodeableReference":
                    if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty("reference", out JsonElement refObj))
                    {
                        AppendReference(refObj, results);
                    }

                    return true;
                case "Reference":
                    AppendReference(element, results);
                    return true;
                case "uri":
                case "url":
                    AppendReferenceString(GetTrimmedString(element), skipInternalOrUrn: true, results);
                    return true;
                case "canonical" when _isR5:
                    AppendReferenceString(GetTrimmedString(element), skipInternalOrUrn: false, results);
                    return true;
                case "id" when _isR5:
                    AppendReferenceString(GetTrimmedString(element), skipInternalOrUrn: false, results);
                    return true;
                default:
                    return false;
            }
        }

        private static bool TryAppendUri(JsonElement element, string fhirType, List<ISearchValue> results)
        {
            switch (fhirType)
            {
                case "canonical":
                    string canonical = GetTrimmedString(element);
                    if (!string.IsNullOrWhiteSpace(canonical))
                    {
                        results.Add(new UriSearchValue(canonical, true));
                    }

                    return true;
                case "oid":
                case "uri":
                case "url":
                    string uri = GetTrimmedString(element);
                    if (!string.IsNullOrWhiteSpace(uri))
                    {
                        results.Add(new UriSearchValue(uri, false));
                    }

                    return true;
                case "Reference":
                    string reference = GetChildTrimmedString(element, "reference");
                    if (!string.IsNullOrWhiteSpace(reference) &&
                        !reference.StartsWith("#", StringComparison.Ordinal) &&
                        !reference.StartsWith("urn:", StringComparison.Ordinal))
                    {
                        results.Add(new UriSearchValue(reference, true));
                    }

                    return true;
                default:
                    return false;
            }
        }

        private void AppendExtension(JsonElement element, SearchParamType searchParamType, string canonicalLocation, List<ISearchValue> results)
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            foreach (JsonProperty prop in element.EnumerateObject())
            {
                string name = prop.Name;
                if (name.Length > 5 && name.StartsWith("value", StringComparison.Ordinal))
                {
                    string fhirType = ResolveExtensionValueType(name.AsSpan(5));
                    if (fhirType != null)
                    {
                        string valueLocation = string.IsNullOrEmpty(canonicalLocation) ? null : $"{canonicalLocation}.value";
                        TryAppendSearchValues(prop.Value, fhirType, searchParamType, valueLocation, preResolvedCodeSystem: null, results);
                    }

                    return;
                }
            }
        }

        private static string ResolveExtensionValueType(ReadOnlySpan<char> suffix)
        {
            return suffix switch
            {
                "Boolean" => "boolean",
                "Code" => "code",
                "CodeableConcept" => "CodeableConcept",
                "CodeableReference" => "CodeableReference",
                "Coding" => "Coding",
                "ContactPoint" => "ContactPoint",
                "Id" => "id",
                "Identifier" => "Identifier",
                "String" => "string",
                "Address" => "Address",
                "HumanName" => "HumanName",
                "Markdown" => "markdown",
                "Date" => "date",
                "DateTime" => "dateTime",
                "Instant" => "instant",
                "Period" => "Period",
                "Decimal" => "decimal",
                "Integer" => "integer",
                "PositiveInt" => "positiveInt",
                "UnsignedInt" => "unsignedInt",
                "Range" => "Range",
                "Money" => "Money",
                "Quantity" => "Quantity",
                "Reference" => "Reference",
                "Uri" => "uri",
                "Url" => "url",
                "Canonical" => "canonical",
                "Oid" => "oid",
                _ => null,
            };
        }

        private static void AppendBoolean(JsonElement element, List<ISearchValue> results)
        {
            if (element.ValueKind == JsonValueKind.True)
            {
                results.Add(new TokenSearchValue(SpecialValues.System, "true", null));
            }
            else if (element.ValueKind == JsonValueKind.False)
            {
                results.Add(new TokenSearchValue(SpecialValues.System, "false", null));
            }
            else if (element.ValueKind == JsonValueKind.String)
            {
                string s = GetTrimmedString(element);
                if (bool.TryParse(s, out bool parsed))
                {
                    results.Add(new TokenSearchValue(SpecialValues.System, parsed ? "true" : "false", null));
                }
            }
        }

        private void AppendCode(JsonElement element, string canonicalLocation, string preResolvedCodeSystem, List<ISearchValue> results)
        {
            string code;
            string system;

            if (element.ValueKind == JsonValueKind.String)
            {
                code = GetTrimmedString(element);
                system = null;
            }
            else if (element.ValueKind == JsonValueKind.Object)
            {
                code = GetChildTrimmedString(element, "code");
                system = GetChildTrimmedString(element, "system");
            }
            else
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(code))
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(system))
            {
                if (preResolvedCodeSystem != null)
                {
                    system = preResolvedCodeSystem.Length > 0 ? preResolvedCodeSystem : null;
                }
                else if (!string.IsNullOrWhiteSpace(canonicalLocation))
                {
                    string lookupSystem = _codeSystemResolver.ResolveSystem(canonicalLocation);
                    if (!string.IsNullOrWhiteSpace(lookupSystem))
                    {
                        system = lookupSystem;
                    }
                }
            }

            results.Add(new TokenSearchValue(system, code, null));
        }

        private static void AppendCodeableConcept(JsonElement element, List<ISearchValue> results)
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            string text = GetChildTrimmedString(element, "text");
            bool conceptTextNeedsToBeAdded = !string.IsNullOrWhiteSpace(text);

            if (element.TryGetProperty("coding", out JsonElement codingProp) && codingProp.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement coding in codingProp.EnumerateArray())
                {
                    TokenSearchValue token = ToTokenSearchValue(coding);
                    if (token != null)
                    {
                        if (conceptTextNeedsToBeAdded &&
                            string.Equals(token.Text, text, StringComparison.OrdinalIgnoreCase))
                        {
                            conceptTextNeedsToBeAdded = false;
                        }

                        results.Add(token);
                    }
                }
            }

            if (conceptTextNeedsToBeAdded)
            {
                results.Add(new TokenSearchValue(null, null, text));
            }
        }

        private static void AppendCoding(JsonElement element, List<ISearchValue> results)
        {
            TokenSearchValue token = ToTokenSearchValue(element);
            if (token != null)
            {
                results.Add(token);
            }
        }

        private static TokenSearchValue ToTokenSearchValue(JsonElement coding)
        {
            if (coding.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            string system = GetChildTrimmedString(coding, "system");
            string code = GetChildTrimmedString(coding, "code");
            string display = GetChildTrimmedString(coding, "display");

            if (string.IsNullOrWhiteSpace(system) &&
                string.IsNullOrWhiteSpace(code) &&
                string.IsNullOrWhiteSpace(display))
            {
                return null;
            }

            return new TokenSearchValue(system, code, display);
        }

        private static void AppendContactPoint(JsonElement element, List<ISearchValue> results)
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            string contactValue = GetChildTrimmedString(element, "value");
            if (string.IsNullOrWhiteSpace(contactValue))
            {
                return;
            }

            string use = GetChildTrimmedString(element, "use");
            results.Add(new TokenSearchValue(use, contactValue, null));
        }

        private static void AppendIdToken(JsonElement element, List<ISearchValue> results)
        {
            string idValue = GetTrimmedString(element);
            if (!string.IsNullOrWhiteSpace(idValue))
            {
                results.Add(new TokenSearchValue(null, idValue, null));
            }
        }

        private static void AppendIdentifierToken(JsonElement element, List<ISearchValue> results)
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            string identifierValue = GetChildTrimmedString(element, "value");
            if (string.IsNullOrEmpty(identifierValue))
            {
                return;
            }

            string system = GetChildTrimmedString(element, "system");
            string typeText = null;
            if (element.TryGetProperty("type", out JsonElement typeObj) && typeObj.ValueKind == JsonValueKind.Object)
            {
                typeText = GetChildTrimmedString(typeObj, "text");
            }

            results.Add(new TokenSearchValue(system, identifierValue, typeText));
        }

        private static void AppendStringToken(JsonElement element, List<ISearchValue> results)
        {
            string stringValue = GetTrimmedString(element);
            if (stringValue != null)
            {
                results.Add(new TokenSearchValue(null, stringValue, null));
            }
        }

        private static void AppendAddress(JsonElement element, List<ISearchValue> results)
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            AppendTrimmedChildString(element, "city", results);
            AppendTrimmedChildString(element, "country", results);
            AppendTrimmedChildString(element, "district", results);
            AppendTrimmedChildStringArray(element, "line", results);
            AppendTrimmedChildString(element, "postalCode", results);
            AppendTrimmedChildString(element, "state", results);
            AppendTrimmedChildString(element, "text", results);
        }

        private static void AppendHumanName(JsonElement element, List<ISearchValue> results)
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            AppendTrimmedChildStringArray(element, "given", results);
            AppendTrimmedChildString(element, "family", results);
            AppendTrimmedChildStringArray(element, "prefix", results);
            AppendTrimmedChildStringArray(element, "suffix", results);
            AppendTrimmedChildString(element, "text", results);
        }

        private static void AppendTrimmedChildString(JsonElement obj, string childName, List<ISearchValue> results)
        {
            string text = GetChildTrimmedString(obj, childName);
            if (!string.IsNullOrWhiteSpace(text))
            {
                results.Add(new StringSearchValue(text));
            }
        }

        private static void AppendTrimmedChildStringArray(JsonElement obj, string childName, List<ISearchValue> results)
        {
            if (!obj.TryGetProperty(childName, out JsonElement arr) || arr.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            foreach (JsonElement item in arr.EnumerateArray())
            {
                string text = GetTrimmedString(item);
                if (!string.IsNullOrWhiteSpace(text))
                {
                    results.Add(new StringSearchValue(text));
                }
            }
        }

        private static void AppendDate(JsonElement element, bool isDateOnly, List<ISearchValue> results)
        {
            string dateString = GetTrimmedString(element);
            if (string.IsNullOrWhiteSpace(dateString))
            {
                return;
            }

            if (isDateOnly)
            {
                int timeIndex = dateString.IndexOf('T', StringComparison.Ordinal);
                if (timeIndex > 0)
                {
                    dateString = dateString[..timeIndex];
                }
            }

            results.Add(new DateTimeSearchValue(PartialDateTime.Parse(dateString)));
        }

        private static void AppendInstant(JsonElement element, List<ISearchValue> results)
        {
            string instantString = GetTrimmedString(element);
            if (string.IsNullOrWhiteSpace(instantString))
            {
                return;
            }

            DateTimeStyles styles = instantString.Contains('T', StringComparison.Ordinal)
                ? DateTimeStyles.AssumeLocal
                : DateTimeStyles.AssumeUniversal;

            DateTimeOffset parsed = DateTimeOffset.Parse(instantString, CultureInfo.InvariantCulture, styles);
            results.Add(new DateTimeSearchValue(parsed));
        }

        private static void AppendPeriod(JsonElement element, List<ISearchValue> results)
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            string startStr = GetChildTrimmedString(element, "start");
            string endStr = GetChildTrimmedString(element, "end");

            PartialDateTime start = !string.IsNullOrWhiteSpace(startStr)
                ? PartialDateTime.Parse(startStr)
                : PartialDateTime.MinValue;

            PartialDateTime end = !string.IsNullOrWhiteSpace(endStr)
                ? PartialDateTime.Parse(endStr)
                : PartialDateTime.MaxValue;

            results.Add(new DateTimeSearchValue(start, end));
        }

        private static decimal? GetDecimal(JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.Number)
            {
                if (element.TryGetDecimal(out decimal d))
                {
                    return d;
                }

                if (element.TryGetDouble(out double dbl))
                {
                    return Convert.ToDecimal(dbl, CultureInfo.InvariantCulture);
                }

                return null;
            }

            if (element.ValueKind == JsonValueKind.String)
            {
                string s = GetTrimmedString(element);
                if (s != null && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal parsed))
                {
                    return parsed;
                }
            }

            return null;
        }

        private static decimal? GetChildDecimal(JsonElement obj, string childName)
        {
            return obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(childName, out JsonElement child)
                ? GetDecimal(child)
                : null;
        }

        private static decimal? GetIntegerAsDecimal(JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.Number)
            {
                if (element.TryGetInt64(out long l))
                {
                    return l;
                }

                if (element.TryGetDecimal(out decimal d))
                {
                    return d;
                }

                return null;
            }

            if (element.ValueKind == JsonValueKind.String)
            {
                string s = GetTrimmedString(element);
                if (s != null && long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed))
                {
                    return parsed;
                }
            }

            return null;
        }

        private static void AppendRangeNumber(JsonElement element, List<ISearchValue> results)
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            decimal? low = element.TryGetProperty("low", out JsonElement lowObj) ? GetChildDecimal(lowObj, "value") : null;
            decimal? high = element.TryGetProperty("high", out JsonElement highObj) ? GetChildDecimal(highObj, "value") : null;

            if (low.HasValue || high.HasValue)
            {
                results.Add(new NumberSearchValue(low, high));
            }
        }

        private void AppendMoneyQuantity(JsonElement element, List<ISearchValue> results)
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            decimal? moneyValue = GetChildDecimal(element, "value");
            if (!moneyValue.HasValue)
            {
                return;
            }

            if (_isStu3)
            {
                string code = GetChildTrimmedString(element, "code");
                if (string.IsNullOrWhiteSpace(code))
                {
                    return;
                }

                string system = GetChildTrimmedString(element, "system");
                results.Add(new QuantitySearchValue(system, code, moneyValue.Value));
            }
            else
            {
                string currency = GetChildTrimmedString(element, "currency");
                if (string.IsNullOrWhiteSpace(currency))
                {
                    return;
                }

                results.Add(new QuantitySearchValue(CurrencyValueSet.CodeSystemUri, currency, moneyValue.Value));
            }
        }

        private static void AppendQuantity(JsonElement element, List<ISearchValue> results)
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            decimal? quantityValue = GetChildDecimal(element, "value");
            if (!quantityValue.HasValue)
            {
                return;
            }

            string system = GetChildTrimmedString(element, "system");
            string code = GetChildTrimmedString(element, "code");
            results.Add(new QuantitySearchValue(system, code, quantityValue.Value));
        }

        private static void AppendRangeQuantity(JsonElement element, List<ISearchValue> results)
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            bool hasLow = element.TryGetProperty("low", out JsonElement lowObj) && lowObj.ValueKind == JsonValueKind.Object;
            bool hasHigh = element.TryGetProperty("high", out JsonElement highObj) && highObj.ValueKind == JsonValueKind.Object;

            decimal? lowValue = hasLow ? GetChildDecimal(lowObj, "value") : null;
            decimal? highValue = hasHigh ? GetChildDecimal(highObj, "value") : null;

            if (!lowValue.HasValue && !highValue.HasValue)
            {
                return;
            }

            JsonElement representative = lowValue.HasValue ? lowObj : highObj;
            string system = GetChildTrimmedString(representative, "system");
            string code = GetChildTrimmedString(representative, "code");
            results.Add(new QuantitySearchValue(system, code, lowValue, highValue));
        }

        private void AppendReference(JsonElement element, List<ISearchValue> results)
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            AppendReferenceString(GetChildTrimmedString(element, "reference"), skipInternalOrUrn: true, results);
        }

        private void AppendReferenceString(string reference, bool skipInternalOrUrn, List<ISearchValue> results)
        {
            if (string.IsNullOrWhiteSpace(reference))
            {
                return;
            }

            if (skipInternalOrUrn &&
                (reference.StartsWith("#", StringComparison.Ordinal) || reference.StartsWith("urn:", StringComparison.Ordinal)))
            {
                return;
            }

            ReferenceSearchValue parsed = _referenceParser.Parse(reference);
            if (parsed != null)
            {
                results.Add(parsed);
            }
        }
    }
}
