// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Globalization;
using System.Xml;

namespace Microsoft.Health.Fhir.Ignixa.Features.Operations.Import
{
    internal static class ImportInstant
    {
        internal static DateTimeOffset Parse(string value)
        {
            value = value.Trim();
            return XmlConvert.ToDateTimeOffset(value.Contains('T', StringComparison.Ordinal) ? value : value + "Z");
        }

        internal static string Format(DateTimeOffset value) => XmlConvert.ToString(value, "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK");

        internal static string Normalize(string value) => IsCanonicalInstant(value) ? value : Format(Parse(value));

        private static bool IsCanonicalInstant(ReadOnlySpan<char> value)
        {
            if (value.Length != 25 && (value.Length is < 27 or > 33 || value[19] != '.' || value[^7] == '0'))
            {
                return false;
            }

            return value[^6] is '+' or '-' && value[^3] == ':' && !value.EndsWith("-00:00", StringComparison.Ordinal)
                && DateTimeOffset.TryParseExact(value, "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
        }
    }
}
