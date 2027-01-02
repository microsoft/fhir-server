// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using Hl7.Fhir.Model;
using Hl7.Fhir.Utility;

namespace Microsoft.Health.Fhir.Api.Features.Resources.Bundle
{
    /// <summary>
    /// Finds coded values that the bundle parser accepted but the strict single-request parser rejects.
    /// </summary>
    /// <remarks>
    /// The bundle parser allows unrecognized enum literals so one bad entry does not fail the whole bundle.
    /// Entries that contain one must still be parsed by the strict parser to return the same per-entry error.
    /// </remarks>
    internal static class UnrecognizedCodeDetector
    {
        private static readonly ConcurrentDictionary<Type, Type> EnumTypesByCodeType = new();

        public static bool HasUnrecognizedCode(Base element)
        {
            if (element == null)
            {
                return false;
            }

            Type enumType = EnumTypesByCodeType.GetOrAdd(
                element.GetType(),
                type => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Code<>) ? type.GenericTypeArguments[0] : null);

            if (enumType != null &&
                ((PrimitiveType)element).ObjectValue is string literal &&
                EnumUtility.ParseLiteral(literal, enumType) == null)
            {
                return true;
            }

            // Also visits extensions on coded values, which can hold their own coded values.
            foreach (Base child in element.Children)
            {
                if (HasUnrecognizedCode(child))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
