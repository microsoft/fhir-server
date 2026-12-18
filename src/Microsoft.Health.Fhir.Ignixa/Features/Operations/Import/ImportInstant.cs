// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Xml;

namespace Microsoft.Health.Fhir.Ignixa.Features.Operations.Import
{
    internal static class ImportInstant
    {
        internal static DateTimeOffset Parse(string text) =>
            XmlConvert.ToDateTimeOffset(text.Length == 10 ? text + "Z" : text);

        internal static string Format(DateTimeOffset value) =>
            XmlConvert.ToString(value, "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK");

        // The writer has already validated the calendar, time and offset syntax.
        internal static bool IsCanonicalInstant(ReadOnlySpan<char> text) =>
            (text.Length == 25 || (text.Length is >= 27 and <= 33 && text[^7] != '0'))
            && text[^6] is '+' or '-'
            && !text.EndsWith("-00:00", StringComparison.Ordinal);
    }
}
