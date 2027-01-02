// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Globalization;
using System.Text.Json;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Models;

namespace Microsoft.Health.Fhir.Api.Features.Resources.Bundle
{
    /// <summary>
    /// Wraps a bundle sub-request JSON response as a <see cref="RawResourceElement"/> so it can be copied into the
    /// response bundle without parsing it into a POCO and serializing it again.
    /// </summary>
    internal static class RawBundleEntryResourceReader
    {
        private static ReadOnlySpan<byte> Utf8Bom => [0xEF, 0xBB, 0xBF];

        /// <summary>
        /// Tries to create a raw resource element from a sub-request response body.
        /// </summary>
        /// <param name="utf8Json">The response body as UTF-8 bytes.</param>
        /// <param name="json">The same response body as a string.</param>
        /// <param name="resourceElement">The raw resource element, when successful.</param>
        /// <returns>
        /// True for a well-formed JSON resource that is not an OperationOutcome and has id, meta.versionId and meta.lastUpdated.
        /// Callers must fall back to parsing the body otherwise.
        /// </returns>
        public static bool TryCreate(ReadOnlySpan<byte> utf8Json, string json, out RawResourceElement resourceElement)
        {
            resourceElement = null;

            if (string.IsNullOrWhiteSpace(json))
            {
                return false;
            }

            if (utf8Json.StartsWith(Utf8Bom))
            {
                utf8Json = utf8Json[Utf8Bom.Length..];
            }

            string resourceType = null;
            string id = null;
            string versionId = null;
            DateTimeOffset? lastUpdated = null;

            try
            {
                var reader = new Utf8JsonReader(utf8Json);

                if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                {
                    return false;
                }

                while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                {
                    if (reader.ValueTextEquals("resourceType"u8))
                    {
                        resourceType = ReadStringValue(ref reader);
                    }
                    else if (reader.ValueTextEquals("id"u8))
                    {
                        id = ReadStringValue(ref reader);
                    }
                    else if (reader.ValueTextEquals("meta"u8))
                    {
                        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                        {
                            return false;
                        }

                        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                        {
                            if (reader.ValueTextEquals("versionId"u8))
                            {
                                versionId = ReadStringValue(ref reader);
                            }
                            else if (reader.ValueTextEquals("lastUpdated"u8))
                            {
                                string value = ReadStringValue(ref reader);
                                if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTimeOffset parsed))
                                {
                                    lastUpdated = parsed;
                                }
                            }
                            else
                            {
                                reader.Read();
                                reader.Skip();
                            }
                        }
                    }
                    else
                    {
                        reader.Read();
                        reader.Skip();
                    }
                }

                // The whole document must be a single object, so nothing invalid gets embedded in the bundle.
                if (reader.TokenType != JsonTokenType.EndObject || reader.CurrentDepth != 0 || reader.Read())
                {
                    return false;
                }
            }
            catch (JsonException)
            {
                return false;
            }

            if (string.IsNullOrEmpty(resourceType) ||
                string.Equals(resourceType, KnownResourceTypes.OperationOutcome, StringComparison.Ordinal) ||
                string.IsNullOrEmpty(id) ||
                string.IsNullOrEmpty(versionId) ||
                lastUpdated == null)
            {
                return false;
            }

            resourceElement = new RawResourceElement(new RawResource(json, FhirResourceFormat.Json, isMetaSet: true), resourceType, id, versionId, lastUpdated);
            return true;
        }

        private static string ReadStringValue(ref Utf8JsonReader reader)
        {
            reader.Read();

            if (reader.TokenType == JsonTokenType.String)
            {
                return reader.GetString();
            }

            reader.Skip();
            return null;
        }
    }
}
