// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using Ignixa.Abstractions;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.SearchValues;
using Microsoft.Health.Fhir.ValueSets;

namespace Microsoft.Health.Fhir.Ignixa.Features.Search.Converters
{
    /// <summary>
    /// Native Ignixa <see cref="IElement"/> converters producing <see cref="TokenSearchValue"/>.
    /// </summary>
    internal static class IgnixaTokenConverters
    {
        internal static void AppendBoolean(IElement value, List<ISearchValue> results)
        {
            if (value.Value is bool boolValue)
            {
                results.Add(new TokenSearchValue(SpecialValues.System, boolValue ? "true" : "false", null));
            }
        }

        internal static void AppendCode(IElement value, ICodeSystemResolver codeSystemResolver, List<ISearchValue> results)
        {
            string code = value.GetChildTrimmedString("code") ?? value.GetTrimmedString();
            string system = value.GetChildTrimmedString("system");

            if (string.IsNullOrWhiteSpace(system) && !string.IsNullOrWhiteSpace(code) && !string.IsNullOrWhiteSpace(value.Location))
            {
                string lookupSystem = codeSystemResolver.ResolveSystem(value.Location);
                if (!string.IsNullOrWhiteSpace(lookupSystem))
                {
                    system = lookupSystem;
                }
            }

            if (string.IsNullOrEmpty(code) && string.IsNullOrEmpty(system))
            {
                return;
            }

            results.Add(new TokenSearchValue(system, code, null));
        }

        internal static void AppendCodeableConcept(IElement value, List<ISearchValue> results)
        {
            string text = value.GetChildTrimmedString("text");
            bool conceptTextNeedsToBeAdded = !string.IsNullOrWhiteSpace(text);

            IReadOnlyList<IElement> codings = value.Children("coding");
            for (int i = 0; i < codings.Count; i++)
            {
                TokenSearchValue token = codings[i].ToTokenSearchValue();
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

            if (conceptTextNeedsToBeAdded)
            {
                results.Add(new TokenSearchValue(null, null, text));
            }
        }

        internal static void AppendCodeableReference(IElement value, List<ISearchValue> results)
        {
            IElement concept = value.GetChildElement("concept");
            if (concept != null)
            {
                AppendCodeableConcept(concept, results);
            }
        }

        internal static void AppendCoding(IElement value, List<ISearchValue> results)
        {
            TokenSearchValue token = value.ToTokenSearchValue();
            if (token != null)
            {
                results.Add(token);
            }
        }

        internal static void AppendContactPoint(IElement value, List<ISearchValue> results)
        {
            string contactValue = value.GetChildTrimmedString("value");
            if (!string.IsNullOrWhiteSpace(contactValue))
            {
                string use = value.GetChildTrimmedString("use");
                results.Add(new TokenSearchValue(use, contactValue, null));
            }
        }

        internal static void AppendId(IElement value, List<ISearchValue> results)
        {
            string idValue = value.GetTrimmedString();
            if (!string.IsNullOrWhiteSpace(idValue))
            {
                results.Add(new TokenSearchValue(null, idValue, null));
            }
        }

        internal static void AppendIdentifier(IElement value, List<ISearchValue> results)
        {
            string identifierValue = value.GetChildTrimmedString("value");
            if (!string.IsNullOrEmpty(identifierValue))
            {
                string system = value.GetChildTrimmedString("system");
                string typeText = value.GetChildElement("type")?.GetChildTrimmedString("text");
                results.Add(new TokenSearchValue(system, identifierValue, typeText));
            }
        }

        internal static void AppendString(IElement value, List<ISearchValue> results)
        {
            string stringValue = value.GetTrimmedString();
            if (stringValue != null)
            {
                results.Add(new TokenSearchValue(null, stringValue, null));
            }
        }
    }
}
