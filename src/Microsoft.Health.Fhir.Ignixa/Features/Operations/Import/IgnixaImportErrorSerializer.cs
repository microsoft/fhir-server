// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using EnsureThat;
using Microsoft.Health.Fhir.Core.Features.Operations.Import;

namespace Microsoft.Health.Fhir.Ignixa.Features.Operations.Import
{
    /// <summary>
    /// Zero-Firely implementation of <see cref="IImportErrorSerializer"/> that writes FHIR
    /// <c>OperationOutcome</c> JSON directly with <see cref="Utf8JsonWriter"/>.
    /// </summary>
    public sealed class IgnixaImportErrorSerializer : IImportErrorSerializer
    {
        private static readonly JsonWriterOptions WriterOptions = new()
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            Indented = false,
            SkipValidation = true,
        };

        /// <inheritdoc />
        public string Serialize(long index, Exception ex, long offset)
        {
            EnsureArg.IsNotNull(ex, nameof(ex));

            return Serialize(index, ex.Message, offset);
        }

        /// <inheritdoc />
        public string Serialize(long index, string errorMessage, long offset)
        {
            EnsureArg.IsNotNullOrEmpty(errorMessage, nameof(errorMessage));

            var buffer = new ArrayBufferWriter<byte>(256);
            using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
            {
                writer.WriteStartObject();
                writer.WriteString("resourceType", "OperationOutcome");
                writer.WriteStartArray("issue");
                writer.WriteStartObject();
                writer.WriteString("severity", "error");
                writer.WriteStartObject("details");
                writer.WriteString("text", errorMessage);
                writer.WriteEndObject();
                writer.WriteString(
                    "diagnostics",
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"Failed to process resource at line: {index} with stream start offset: {offset}"));
                writer.WriteEndObject();
                writer.WriteEndArray();
                writer.WriteEndObject();
            }

            return Encoding.UTF8.GetString(buffer.WrittenSpan);
        }
    }
}
