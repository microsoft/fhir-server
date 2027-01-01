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
        internal static DateTimeOffset Parse(string value)
        {
            value = value.Trim();
            return XmlConvert.ToDateTimeOffset(value.Contains('T', StringComparison.Ordinal) ? value : value + "Z");
        }

        internal static string Format(DateTimeOffset value) => XmlConvert.ToString(value, "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK");
    }
}
