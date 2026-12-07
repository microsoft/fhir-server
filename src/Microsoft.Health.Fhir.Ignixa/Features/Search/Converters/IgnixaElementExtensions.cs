// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using Ignixa.Abstractions;
using Microsoft.Health.Fhir.Core.Features.Search.SearchValues;

namespace Microsoft.Health.Fhir.Ignixa.Features.Search.Converters
{
    /// <summary>
    /// Fast direct child-access and primitive-extraction helpers over Ignixa <see cref="IElement"/>.
    /// Avoids FHIRPath evaluation inside converters and mirrors Firely's <c>TrimWhitespaces = true</c>
    /// JSON parsing normalization.
    /// </summary>
    internal static class IgnixaElementExtensions
    {
        internal static IElement GetChildElement(this IElement element, string name)
        {
            if (element == null)
            {
                return null;
            }

            IReadOnlyList<IElement> children = element.Children(name);
            return children.Count > 0 ? children[0] : null;
        }

        internal static string GetTrimmedString(this IElement element)
        {
            if (element?.Value is string s)
            {
                string trimmed = s.Trim();
                return trimmed.Length > 0 ? trimmed : null;
            }

            return null;
        }

        internal static string GetTemporalOrTrimmedString(this IElement element)
        {
            object raw = element?.Value;
            if (raw == null)
            {
                return null;
            }

            string text = raw as string ?? raw.ToString();
            if (text == null)
            {
                return null;
            }

            string trimmed = text.Trim();
            return trimmed.Length > 0 ? trimmed : null;
        }

        internal static string GetChildTrimmedString(this IElement element, string childName)
        {
            return element.GetChildElement(childName)?.GetTrimmedString();
        }

        internal static string GetChildTemporalOrTrimmedString(this IElement element, string childName)
        {
            return element.GetChildElement(childName)?.GetTemporalOrTrimmedString();
        }

        internal static decimal? GetDecimal(this IElement element)
        {
            object raw = element?.Value;
            return raw switch
            {
                decimal d => d,
                int i => i,
                long l => l,
                double dbl => Convert.ToDecimal(dbl, CultureInfo.InvariantCulture),
                string s when decimal.TryParse(s.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out decimal parsed) => parsed,
                _ => null,
            };
        }

        internal static decimal? GetChildDecimal(this IElement element, string childName)
        {
            return element.GetChildElement(childName)?.GetDecimal();
        }

        internal static decimal? GetIntegerAsDecimal(this IElement element)
        {
            object raw = element?.Value;
            return raw switch
            {
                int i => i,
                long l => l,
                decimal d => d,
                string s when long.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed) => parsed,
                _ => null,
            };
        }

        internal static TokenSearchValue ToTokenSearchValue(this IElement coding)
        {
            if (coding == null)
            {
                return null;
            }

            string system = coding.GetChildTrimmedString("system");
            string code = coding.GetChildTrimmedString("code");
            string display = coding.GetChildTrimmedString("display");

            if (string.IsNullOrWhiteSpace(system) &&
                string.IsNullOrWhiteSpace(code) &&
                string.IsNullOrWhiteSpace(display))
            {
                return null;
            }

            return new TokenSearchValue(system, code, display);
        }

        internal static void AppendTrimmedChildStrings(this IElement element, string childName, List<ISearchValue> results)
        {
            IReadOnlyList<IElement> children = element.Children(childName);
            for (int i = 0; i < children.Count; i++)
            {
                string text = children[i].GetTrimmedString();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    results.Add(new StringSearchValue(text));
                }
            }
        }

        internal static void AppendTrimmedChildString(this IElement element, string childName, List<ISearchValue> results)
        {
            string text = element.GetChildTrimmedString(childName);
            if (!string.IsNullOrWhiteSpace(text))
            {
                results.Add(new StringSearchValue(text));
            }
        }
    }
}
