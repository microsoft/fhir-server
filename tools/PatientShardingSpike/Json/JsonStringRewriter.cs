// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Buffers;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Microsoft.Health.Internal.Fhir.PatientShardingSpike.Json
{
    /// <summary>Callbacks that decide which JSON string values to replace.</summary>
    internal interface IJsonStringRewriter
    {
        /// <summary>Called for the root <c>id</c> property.</summary>
        bool TryRewriteRootId(string id, out string replacement);

        /// <summary>Called for every <c>reference</c> string property at any depth.</summary>
        bool TryRewriteReference(string reference, out string replacement);

        /// <summary>Called for every other unescaped string value.</summary>
        bool TryRewriteOther(ReadOnlySpan<byte> utf8Value, out string replacement);
    }

    /// <summary>
    /// Rewrites selected string values of one JSON document by splicing: every byte outside a replaced string is copied
    /// unchanged, so numbers, whitespace and escaping round-trip exactly.
    /// </summary>
    internal static class JsonStringRewriter
    {
        private static readonly byte[] IdName = "id"u8.ToArray();
        private static readonly byte[] ReferenceName = "reference"u8.ToArray();
        private static readonly byte[] ResourceTypeName = "resourceType"u8.ToArray();

        private enum Role
        {
            Other,
            RootId,
            Reference,
        }

        /// <summary>Reads the root <c>resourceType</c> and <c>id</c> without materializing the document.</summary>
        public static bool TryGetTypeAndId(ReadOnlySpan<byte> json, out string resourceType, out string id)
        {
            resourceType = null;
            id = null;
            var reader = new Utf8JsonReader(json);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return false;
            }

            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                bool isType = reader.ValueTextEquals(ResourceTypeName);
                bool isId = !isType && reader.ValueTextEquals(IdName);
                reader.Read();
                if (isType && reader.TokenType == JsonTokenType.String)
                {
                    resourceType = reader.GetString();
                }
                else if (isId && reader.TokenType == JsonTokenType.String)
                {
                    id = reader.GetString();
                }
                else
                {
                    reader.Skip();
                }

                if (resourceType != null && id != null)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>Writes <paramref name="json"/> to <paramref name="output"/>, applying <paramref name="rewriter"/>.</summary>
        /// <returns>The number of replaced values.</returns>
        public static int Rewrite(ReadOnlySpan<byte> json, IJsonStringRewriter rewriter, IBufferWriter<byte> output)
        {
            ArgumentNullException.ThrowIfNull(rewriter);
            ArgumentNullException.ThrowIfNull(output);

            var reader = new Utf8JsonReader(json);
            Role pending = Role.Other;
            int copied = 0;
            int replaced = 0;

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.PropertyName)
                {
                    pending = reader.CurrentDepth == 1 && reader.ValueTextEquals(IdName) ? Role.RootId
                        : reader.ValueTextEquals(ReferenceName) ? Role.Reference
                        : Role.Other;
                    continue;
                }

                Role role = pending;
                pending = Role.Other;
                if (reader.TokenType != JsonTokenType.String)
                {
                    continue;
                }

                string replacement;
                bool rewrite = role switch
                {
                    Role.RootId => rewriter.TryRewriteRootId(reader.GetString(), out replacement),
                    Role.Reference => rewriter.TryRewriteReference(reader.GetString(), out replacement),
                    _ => !reader.ValueIsEscaped & rewriter.TryRewriteOther(reader.ValueSpan, out replacement),
                };

                if (!rewrite)
                {
                    continue;
                }

                int start = (int)reader.TokenStartIndex;
                int end = (int)reader.BytesConsumed;
                Write(output, json[copied..start]);
                Write(output, JsonEncodedText.Encode(replacement, JavaScriptEncoder.UnsafeRelaxedJsonEscaping).EncodedUtf8Bytes, quote: true);
                copied = end;
                replaced++;
            }

            Write(output, json[copied..]);
            return replaced;
        }

        private static void Write(IBufferWriter<byte> output, ReadOnlySpan<byte> bytes, bool quote = false)
        {
            int length = bytes.Length + (quote ? 2 : 0);
            Span<byte> span = output.GetSpan(length);
            int offset = 0;
            if (quote)
            {
                span[offset++] = (byte)'"';
            }

            bytes.CopyTo(span[offset..]);
            offset += bytes.Length;
            if (quote)
            {
                span[offset++] = (byte)'"';
            }

            output.Advance(offset);
        }
    }
}
