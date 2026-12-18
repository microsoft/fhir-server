// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Generic;
using Ignixa.Abstractions;
using Microsoft.Health.Fhir.Core.Features.Search.SearchValues;
using Microsoft.Health.Fhir.ValueSets;

namespace Microsoft.Health.Fhir.Ignixa.Features.Search.Converters
{
    /// <summary>
    /// Native Ignixa <see cref="IElement"/> converters producing <see cref="NumberSearchValue"/>
    /// and <see cref="QuantitySearchValue"/>.
    /// </summary>
    internal static class IgnixaNumberAndQuantityConverters
    {
        internal static void AppendDecimal(IElement value, List<ISearchValue> results)
        {
            decimal? decimalValue = value.GetDecimal();
            if (decimalValue.HasValue)
            {
                results.Add(new NumberSearchValue(decimalValue.Value));
            }
        }

        internal static void AppendInteger(IElement value, List<ISearchValue> results)
        {
            decimal? intValue = value.GetIntegerAsDecimal();
            if (intValue.HasValue)
            {
                results.Add(new NumberSearchValue(intValue.Value));
            }
        }

        internal static void AppendRangeNumber(IElement value, List<ISearchValue> results)
        {
            decimal? low = value.GetChildElement("low")?.GetChildDecimal("value");
            decimal? high = value.GetChildElement("high")?.GetChildDecimal("value");

            if (low.HasValue || high.HasValue)
            {
                results.Add(new NumberSearchValue(low, high));
            }
        }

        internal static void AppendMoneyQuantity(IElement value, bool isStu3, List<ISearchValue> results)
        {
            decimal? decimalValue = value.GetChildDecimal("value");
            if (!decimalValue.HasValue)
            {
                return;
            }

            if (isStu3)
            {
                string code = value.GetChildTrimmedString("code");
                if (code == null)
                {
                    return;
                }

                string system = value.GetChildTrimmedString("system");
                results.Add(new QuantitySearchValue(system, code, decimalValue.Value));
            }
            else
            {
                string currency = value.GetChildTrimmedString("currency");
                if (currency == null)
                {
                    return;
                }

                results.Add(new QuantitySearchValue(CurrencyValueSet.CodeSystemUri, currency, decimalValue.Value));
            }
        }

        internal static void AppendQuantity(IElement value, List<ISearchValue> results)
        {
            decimal? decimalValue = value.GetChildDecimal("value");
            if (!decimalValue.HasValue)
            {
                return;
            }

            string system = value.GetChildTrimmedString("system");
            string code = value.GetChildTrimmedString("code");
            results.Add(new QuantitySearchValue(system, code, decimalValue.Value));
        }

        internal static void AppendRangeQuantity(IElement value, List<ISearchValue> results)
        {
            IElement lowElement = value.GetChildElement("low");
            IElement highElement = value.GetChildElement("high");

            decimal? low = lowElement?.GetChildDecimal("value");
            decimal? high = highElement?.GetChildDecimal("value");

            IElement representative = low.HasValue ? lowElement : high.HasValue ? highElement : null;
            if (representative != null)
            {
                string system = representative.GetChildTrimmedString("system");
                string code = representative.GetChildTrimmedString("code");
                results.Add(new QuantitySearchValue(system, code, low, high));
            }
        }
    }
}
