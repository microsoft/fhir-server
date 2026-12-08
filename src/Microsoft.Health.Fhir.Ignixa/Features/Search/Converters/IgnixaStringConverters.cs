// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Generic;
using Ignixa.Abstractions;
using Microsoft.Health.Fhir.Core.Features.Search.SearchValues;

namespace Microsoft.Health.Fhir.Ignixa.Features.Search.Converters
{
    /// <summary>
    /// Native Ignixa <see cref="IElement"/> converters producing <see cref="StringSearchValue"/>.
    /// </summary>
    internal static class IgnixaStringConverters
    {
        internal static void AppendAddress(IElement value, List<ISearchValue> results)
        {
            // Order matches AddressToStringSearchValueConverter: city, country, district, line, postalCode, state, text.
            value.AppendTrimmedChildString("city", results);
            value.AppendTrimmedChildString("country", results);
            value.AppendTrimmedChildString("district", results);
            value.AppendTrimmedChildStrings("line", results);
            value.AppendTrimmedChildString("postalCode", results);
            value.AppendTrimmedChildString("state", results);
            value.AppendTrimmedChildString("text", results);
        }

        internal static void AppendHumanName(IElement value, List<ISearchValue> results)
        {
            // Order matches HumanNameToStringSearchValueConverter: given, family, prefix, suffix, text.
            value.AppendTrimmedChildStrings("given", results);
            value.AppendTrimmedChildString("family", results);
            value.AppendTrimmedChildStrings("prefix", results);
            value.AppendTrimmedChildStrings("suffix", results);
            value.AppendTrimmedChildString("text", results);
        }

        internal static void AppendIdentifier(IElement value, List<ISearchValue> results)
        {
            string identifier = value.GetTrimmedString();
            if (!string.IsNullOrEmpty(identifier))
            {
                results.Add(new StringSearchValue(identifier));
            }
        }

        internal static void AppendMarkdown(IElement value, List<ISearchValue> results)
        {
            string text = value.GetTrimmedString();
            if (text != null)
            {
                results.Add(new StringSearchValue(text));
            }
        }

        internal static void AppendString(IElement value, List<ISearchValue> results)
        {
            string text = value.GetTrimmedString();
            if (text != null)
            {
                results.Add(new StringSearchValue(text));
            }
        }
    }
}
