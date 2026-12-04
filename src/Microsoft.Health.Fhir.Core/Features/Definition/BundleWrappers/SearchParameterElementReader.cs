// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using EnsureThat;
using Hl7.Fhir.ElementModel;

namespace Microsoft.Health.Fhir.Core.Features.Definition.BundleWrappers
{
    /// <summary>
    /// Reads SearchParameter definition elements by direct child navigation, with the same
    /// cardinality semantics as FhirPath <c>Scalar</c> on a lowercase member path.
    /// </summary>
    internal static class SearchParameterElementReader
    {
        internal static object GetScalarChild(ITypedElement element, string name)
        {
            EnsureArg.IsNotNull(element, nameof(element));
            EnsureArg.IsNotNullOrWhiteSpace(name, nameof(name));
            return GetScalar(element.Children(name), name);
        }

        internal static string GetStringChild(ITypedElement element, string name)
            => GetScalarChild(element, name)?.ToString();

        // STU3 declares component.definition as a Reference; later versions declare it as a canonical.
        internal static string GetComponentDefinition(ITypedElement component)
        {
            EnsureArg.IsNotNull(component, nameof(component));
            return GetScalar(component.Children("definition").SelectMany(definition => definition.Children("reference")), "definition.reference")?.ToString() ??
                GetStringChild(component, "definition");
        }

        // Typed FHIR values are culture-neutral; formatting them with the server culture changes decimals.
        internal static string GetExtensionChoiceValue(ITypedElement nestedExtension)
        {
            EnsureArg.IsNotNull(nestedExtension, nameof(nestedExtension));
            return Convert.ToString(
                GetScalarChild(nestedExtension, "value") ??
                GetScalarChild(nestedExtension, "valueCode") ??
                GetScalarChild(nestedExtension, "valueInteger") ??
                GetScalarChild(nestedExtension, "valueDecimal"),
                CultureInfo.InvariantCulture);
        }

        internal static InvalidOperationException MultipleElements(string path)
            => new($"Expected at most one '{path}' element but found more than one.");

        private static object GetScalar(IEnumerable<ITypedElement> elements, string path)
        {
            using IEnumerator<ITypedElement> enumerator = elements.GetEnumerator();
            if (!enumerator.MoveNext())
            {
                return null;
            }

            ITypedElement first = enumerator.Current;
            if (enumerator.MoveNext())
            {
                throw MultipleElements(path);
            }

            return first.Value;
        }
    }
}
