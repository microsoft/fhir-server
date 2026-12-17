// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Buffers;
using System.Text.Encodings.Web;
using System.Text.Json;
using EnsureThat;
using Hl7.Fhir.Model;
using Hl7.Fhir.Serialization;

namespace Microsoft.Health.Fhir.Api.Features.Resources.Bundle
{
    /// <summary>
    /// Measures the size of a resource serialized as compact UTF-8 JSON without keeping the serialized bytes.
    /// Characters outside the Basic Multilingual Plane are counted escaped (12 bytes instead of 4).
    /// </summary>
    internal static class ResourceJsonSize
    {
        private static readonly FhirJsonPocoSerializer Serializer = new FhirJsonPocoSerializer();

        // Escape nothing extra, so non-ASCII text counts as its UTF-8 bytes; the output is never emitted.
        private static readonly JsonWriterOptions WriterOptions = new JsonWriterOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            SkipValidation = true,
        };

        /// <summary>
        /// Returns the number of bytes the resource occupies when serialized as compact UTF-8 JSON.
        /// </summary>
        /// <param name="resource">The resource to measure.</param>
        /// <returns>The serialized size in bytes.</returns>
        public static long Measure(Resource resource)
        {
            EnsureArg.IsNotNull(resource, nameof(resource));

            using var output = new DiscardingBufferWriter();
            using var writer = new Utf8JsonWriter(output, WriterOptions);

            Serializer.Serialize(resource, writer);
            writer.Flush();

            return writer.BytesCommitted;
        }

        private sealed class DiscardingBufferWriter : IBufferWriter<byte>, IDisposable
        {
            private const int MinimumBufferSize = 4096;

            private byte[] _buffer = ArrayPool<byte>.Shared.Rent(MinimumBufferSize);

            public void Advance(int count)
            {
            }

            public Memory<byte> GetMemory(int sizeHint = 0)
            {
                EnsureCapacity(sizeHint);
                return _buffer;
            }

            public Span<byte> GetSpan(int sizeHint = 0)
            {
                EnsureCapacity(sizeHint);
                return _buffer;
            }

            public void Dispose()
            {
                ArrayPool<byte>.Shared.Return(_buffer);
                _buffer = null;
            }

            private void EnsureCapacity(int sizeHint)
            {
                if (sizeHint > _buffer.Length)
                {
                    ArrayPool<byte>.Shared.Return(_buffer);
                    _buffer = ArrayPool<byte>.Shared.Rent(sizeHint);
                }
            }
        }
    }
}
