// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using EnsureThat;
using Hl7.Fhir.Serialization;
using Hl7.Fhir.Utility;
using Microsoft.Health.Fhir.Core.Extensions;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.Shared.Core.Features.Search;

namespace Microsoft.Health.Fhir.Api.Features.Resources.Bundle
{
    public class BundleSerializer
    {
        private readonly FhirJsonSerializer _fhirJsonSerializer;

        private readonly JsonWriterOptions _writerOptions = new JsonWriterOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        private readonly JsonWriterOptions _indentedWriterOptions = new JsonWriterOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            Indented = true,
        };

        /// <summary>
        /// Initializes a new instance of the <see cref="BundleSerializer"/> class.
        /// </summary>
        /// <param name="fhirJsonSerializer">The serializer for FHIR search metadata fragments.</param>
        public BundleSerializer(FhirJsonSerializer fhirJsonSerializer)
        {
            _fhirJsonSerializer = EnsureArg.IsNotNull(fhirJsonSerializer, nameof(fhirJsonSerializer));
        }

        /// <summary>
        /// Determines whether <paramref name="bundle"/> can be written by <see cref="Serialize"/> without losing any element.
        /// </summary>
        /// <param name="bundle">The bundle to check.</param>
        /// <returns>True when every entry is raw, or when a batch/transaction response only contains raw entries and regular entries without extra elements.</returns>
        public static bool CanSerialize(Hl7.Fhir.Model.Bundle bundle)
        {
            EnsureArg.IsNotNull(bundle, nameof(bundle));

            if (bundle.Entry.All(x => x is RawBundleEntryComponent { ResourceElement: not null }))
            {
                return true;
            }

            if (bundle.Type is not (Hl7.Fhir.Model.Bundle.BundleType.BatchResponse or Hl7.Fhir.Model.Bundle.BundleType.TransactionResponse))
            {
                return false;
            }

            if (bundle.Meta != null || bundle.Identifier != null || bundle.Timestamp != null || bundle.Signature != null)
            {
                return false;
            }

            if (bundle.ImplicitRules != null || bundle.Language != null || bundle.Link.Count > 0)
            {
                return false;
            }

            return bundle.Entry.All(CanWriteBatchOrTransactionEntry);
        }

        public async Task Serialize(Hl7.Fhir.Model.Bundle bundle, Stream outputStream, bool pretty = false)
        {
            if (!CanSerialize(bundle))
            {
                throw new ArgumentException("BundleSerializer can only be used when all Entry elements are of type RawBundleEntryComponent, or for batch/transaction responses without unsupported elements.", nameof(bundle));
            }

            await using Utf8JsonWriter writer = new Utf8JsonWriter(outputStream, pretty ? _indentedWriterOptions : _writerOptions);
            await using StreamWriter streamWriter = new StreamWriter(outputStream, leaveOpen: true);

            writer.WriteStartObject();

            writer.WriteString("resourceType", bundle.TypeName);

            if (bundle.Id != null)
            {
                writer.WriteString("id", bundle.Id);
            }

            SerializeMetadata();

            writer.WriteString("type", bundle.Type?.GetLiteral());

            SerializeLinks();

            if (bundle.Total.HasValue)
            {
                writer.WriteNumber("total", bundle.Total.Value);
            }

            await SerializeEntries();

            writer.WriteEndObject();
            await writer.FlushAsync();

            void SerializeMetadata()
            {
                if (bundle.Meta != null)
                {
                    writer.WriteStartObject("meta");
                    writer.WriteString("lastUpdated", bundle.Meta?.LastUpdated?.ToInstantString());
                    writer.WriteEndObject();
                }
            }

            void SerializeLinks()
            {
                if (bundle.Link?.Any() == true)
                {
                    writer.WriteStartArray("link");

                    foreach (var link in bundle.Link)
                    {
                        writer.WriteStartObject();
                        writer.WritePropertyName("relation");
                        writer.WriteStringValue(link.Relation);
                        writer.WritePropertyName("url");
                        writer.WriteStringValue(link.Url);
                        writer.WriteEndObject();
                    }

                    writer.WriteEndArray();
                }
            }

            async Task SerializeEntries()
            {
                if (bundle.Entry?.Any() == true)
                {
                    writer.WriteStartArray("entry");
                    foreach (var entry in bundle.Entry)
                    {
                        RawResourceElement resourceElement = (entry as RawBundleEntryComponent)?.ResourceElement;

                        // Ordinary results carry only a plain mode, written directly as before so non-semantic responses keep their bytes and cost.
                        // Other metadata, such as a semantic score, is serialized by the SDK without materializing the resource.
                        Hl7.Fhir.Model.Bundle.SearchComponent search = entry.Search;
                        bool plainModeOnly = HasOnlyPlainMode(search);
                        string searchJson = search == null || plainModeOnly ? null : await _fhirJsonSerializer.SerializeToStringAsync(search);

                        // The SDK omits empty search components when serializing a bundle.
                        bool hasSearch = plainModeOnly || (searchJson != null && searchJson != "{}");
                        bool wroteFullUrl = false;
                        writer.WriteStartObject();

                        if (!string.IsNullOrEmpty(entry.FullUrl))
                        {
                            writer.WriteString("fullUrl", entry.FullUrl);
                            wroteFullUrl = true;
                        }

                        if (resourceElement != null)
                        {
                            await writer.FlushAsync();

                            if (wroteFullUrl)
                            {
                                await streamWriter.WriteAsync(",");
                            }

                            await streamWriter.WriteAsync("\"resource\":");
                            await streamWriter.FlushAsync();

                            await resourceElement.SerializeToStreamAsUtf8Json(outputStream);

                            if (!wroteFullUrl && (hasSearch || entry.Request != null || entry.Response != null))
                            {
                                // If fullUrl was written, the Utf8JsonWriter knows it needs to write a comma before the next property since a comma is needed, and will do so.
                                // If fullUrl wasn't written, since we are writing resource in a separate writer, we need to add this comma manually.
                                await streamWriter.WriteAsync(",");
                                await streamWriter.FlushAsync();
                            }
                        }
                        else if (entry.Resource != null)
                        {
                            writer.WritePropertyName("resource");
                            writer.WriteRawValue(await _fhirJsonSerializer.SerializeToStringAsync(entry.Resource), skipInputValidation: true);
                        }

                        if (plainModeOnly)
                        {
                            writer.WriteStartObject("search");
                            writer.WriteString("mode", search.Mode.Value.GetLiteral());
                            writer.WriteEndObject();
                        }
                        else if (hasSearch)
                        {
                            writer.WritePropertyName("search");
                            writer.WriteRawValue(searchJson, skipInputValidation: true);
                        }

                        if (entry.Request != null)
                        {
                            writer.WriteStartObject("request");

                            writer.WriteString("method", entry.Request.Method.GetLiteral());
                            writer.WriteString("url", entry.Request.Url);

                            writer.WriteEndObject();
                        }

                        if (entry.Response != null)
                        {
                            writer.WriteStartObject("response");

                            WriteStringIfNotNull("status", entry.Response.Status);
                            WriteStringIfNotNull("location", entry.Response.Location);
                            WriteStringIfNotNull("etag", entry.Response.Etag);
                            WriteStringIfNotNull("lastModified", entry.Response.LastModified?.ToInstantString());

                            if (entry.Response.Outcome != null)
                            {
                                writer.WritePropertyName("outcome");
                                writer.WriteRawValue(await _fhirJsonSerializer.SerializeToStringAsync(entry.Response.Outcome), skipInputValidation: true);
                            }

                            writer.WriteEndObject();
                        }

                        writer.WriteEndObject();
                    }

                    writer.WriteEndArray();
                }
            }

            void WriteStringIfNotNull(string propertyName, string value)
            {
                if (value != null)
                {
                    writer.WriteString(propertyName, value);
                }
            }
        }

        private static bool CanWriteBatchOrTransactionEntry(Hl7.Fhir.Model.Bundle.EntryComponent entry)
        {
            if (entry == null || entry.Search != null || entry.Request != null || entry.ElementId != null)
            {
                return false;
            }

            if (entry.Link.Count > 0 || entry.Extension.Count > 0 || entry.ModifierExtension.Count > 0)
            {
                return false;
            }

            if (entry is RawBundleEntryComponent rawEntry && (rawEntry.ResourceElement == null || rawEntry.Resource != null))
            {
                return false;
            }

            Hl7.Fhir.Model.Bundle.ResponseComponent response = entry.Response;
            return response == null ||
                (response.Extension.Count == 0 && response.ModifierExtension.Count == 0 && response.ElementId == null);
        }

        private static bool HasOnlyPlainMode(Hl7.Fhir.Model.Bundle.SearchComponent search)
        {
            return search?.ModeElement?.Value != null &&
                search.ModeElement.ElementId == null &&
                !search.ModeElement.Extension.Any() &&
                search.ScoreElement == null &&
                search.ElementId == null &&
                !search.Extension.Any() &&
                !search.ModifierExtension.Any();
        }
    }
}
