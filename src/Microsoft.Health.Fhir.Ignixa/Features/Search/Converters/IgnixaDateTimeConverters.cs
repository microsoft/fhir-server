// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using Ignixa.Abstractions;
using Microsoft.Health.Fhir.Core.Features.Search.SearchValues;
using Microsoft.Health.Fhir.Core.Models;

namespace Microsoft.Health.Fhir.Ignixa.Features.Search.Converters
{
    /// <summary>
    /// Native Ignixa <see cref="IElement"/> converters producing <see cref="DateTimeSearchValue"/>.
    /// </summary>
    internal static class IgnixaDateTimeConverters
    {
        internal static void AppendDate(IElement value, List<ISearchValue> results)
        {
            string stringValue = value.GetTemporalOrTrimmedString();
            if (string.IsNullOrWhiteSpace(stringValue))
            {
                return;
            }

            // Match Firely's FhirJsonParser(TruncateDateTimeToDate = true) configured in FhirModule.
            if (string.Equals(value.InstanceType, "date", StringComparison.Ordinal))
            {
                int timeIndex = stringValue.IndexOf('T', StringComparison.Ordinal);
                if (timeIndex > 0)
                {
                    stringValue = stringValue[..timeIndex];
                }
            }

            results.Add(new DateTimeSearchValue(PartialDateTime.Parse(stringValue)));
        }

        internal static void AppendInstant(IElement value, List<ISearchValue> results)
        {
            string stringValue = value.GetTemporalOrTrimmedString();
            if (string.IsNullOrWhiteSpace(stringValue))
            {
                return;
            }

            DateTimeStyles styles = stringValue.Contains('T', StringComparison.Ordinal)
                ? DateTimeStyles.AssumeLocal
                : DateTimeStyles.AssumeUniversal;
            DateTimeOffset parsed = DateTimeOffset.Parse(stringValue, CultureInfo.InvariantCulture, styles);
            results.Add(new DateTimeSearchValue(parsed));
        }

        internal static void AppendPeriod(IElement value, List<ISearchValue> results)
        {
            string startString = value.GetChildTemporalOrTrimmedString("start");
            string endString = value.GetChildTemporalOrTrimmedString("end");

            PartialDateTime start = string.IsNullOrWhiteSpace(startString)
                ? PartialDateTime.MinValue
                : PartialDateTime.Parse(startString);

            PartialDateTime end = string.IsNullOrWhiteSpace(endString)
                ? PartialDateTime.MaxValue
                : PartialDateTime.Parse(endString);

            results.Add(new DateTimeSearchValue(start, end));
        }
    }
}
