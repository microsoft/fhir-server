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
    /// Converts a native Ignixa <see cref="IElement"/> into one or more <see cref="ISearchValue"/> instances.
    /// </summary>
    internal interface IElementToSearchValueConverter
    {
        /// <summary>
        /// Gets the FHIR element type names supported by this converter.
        /// </summary>
        IReadOnlyList<string> FhirTypes { get; }

        /// <summary>
        /// Gets the target <see cref="ISearchValue"/> CLR type produced by this converter.
        /// </summary>
        Type SearchValueType { get; }

        /// <summary>
        /// Appends converted search values for <paramref name="value"/> directly into <paramref name="results"/>.
        /// </summary>
        /// <param name="value">The element to convert.</param>
        /// <param name="results">The destination buffer.</param>
        void AppendSearchValues(IElement value, List<ISearchValue> results);

        /// <summary>
        /// Converts <paramref name="value"/> into a list of <see cref="ISearchValue"/> instances.
        /// </summary>
        /// <param name="value">The element to convert.</param>
        /// <returns>The converted search values.</returns>
        IReadOnlyList<ISearchValue> ConvertTo(IElement value);
    }
}
