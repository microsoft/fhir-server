// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using Ignixa.Abstractions;
using Microsoft.Health.Fhir.Core.Features.Search.SearchValues;

namespace Microsoft.Health.Fhir.Ignixa.Features.Search.Converters
{
    /// <summary>
    /// Native Ignixa <see cref="IElement"/> converters producing <see cref="ReferenceSearchValue"/>
    /// and <see cref="UriSearchValue"/>.
    /// </summary>
    internal static class IgnixaReferenceAndUriConverters
    {
        internal static void AppendCanonicalReference(IElement value, IReferenceSearchValueParser referenceParser, List<ISearchValue> results)
        {
            string uri = value.GetTrimmedString();
            if (!string.IsNullOrEmpty(uri))
            {
                results.Add(referenceParser.Parse(uri));
            }
        }

        internal static void AppendCodeableReference(IElement value, IReferenceSearchValueParser referenceParser, List<ISearchValue> results)
        {
            IElement reference = value.GetChildElement("reference");
            if (reference != null)
            {
                AppendReference(reference, referenceParser, results);
            }
        }

        internal static void AppendIdReference(IElement value, IReferenceSearchValueParser referenceParser, List<ISearchValue> results)
        {
            string id = value.GetTrimmedString();
            if (id != null)
            {
                results.Add(referenceParser.Parse(id));
            }
        }

        internal static void AppendReference(IElement value, IReferenceSearchValueParser referenceParser, List<ISearchValue> results)
        {
            string reference = value.GetChildTrimmedString("reference");
            if (reference == null || IsContainedOrUrnReference(reference))
            {
                return;
            }

            results.Add(referenceParser.Parse(reference));
        }

        internal static void AppendUriReference(IElement value, IReferenceSearchValueParser referenceParser, List<ISearchValue> results)
        {
            string uri = value.GetTrimmedString();
            if (uri == null || IsContainedOrUrnReference(uri))
            {
                return;
            }

            results.Add(referenceParser.Parse(uri));
        }

        internal static void AppendCanonicalUri(IElement value, List<ISearchValue> results)
        {
            string uri = value.GetTrimmedString();
            if (uri != null)
            {
                results.Add(new UriSearchValue(uri, true));
            }
        }

        internal static void AppendOidUri(IElement value, List<ISearchValue> results)
        {
            string oid = value.GetTrimmedString();
            if (oid != null)
            {
                results.Add(new UriSearchValue(oid, false));
            }
        }

        internal static void AppendReferenceUri(IElement value, List<ISearchValue> results)
        {
            string reference = value.GetChildTrimmedString("reference");
            if (reference == null || IsContainedOrUrnReference(reference))
            {
                return;
            }

            results.Add(new UriSearchValue(reference, true));
        }

        internal static void AppendUri(IElement value, List<ISearchValue> results)
        {
            string uri = value.GetTrimmedString();
            if (uri != null)
            {
                results.Add(new UriSearchValue(uri, false));
            }
        }

        private static bool IsContainedOrUrnReference(string reference)
        {
            return (reference.Length > 0 && reference[0] == '#') || reference.StartsWith("urn:", StringComparison.Ordinal);
        }
    }
}
