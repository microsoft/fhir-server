// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Buffers;
using System.IO;
using System.Text;

namespace Microsoft.Health.Internal.Fhir.PatientShardingSpike.Json
{
    /// <summary>
    /// Rewrites a UTF-8 NDJSON line so every byte is ASCII, by replacing each non-ASCII character with its JSON
    /// <c>\uXXXX</c> escape (one per UTF-16 code unit). The JSON value is unchanged.
    /// </summary>
    /// <remarks>
    /// <c>$import</c> counts each line as the UTF-8 length of its decoded text, not the bytes it read, so a range that starts
    /// inside a multi-byte character over-counts and can silently skip the line that straddles its end. ASCII-only input
    /// cannot drift.
    /// </remarks>
    internal static class AsciiJsonEscaper
    {
        private static readonly byte[] HexDigits = "0123456789abcdef"u8.ToArray();

        /// <summary>Returns <see langword="true"/> when <paramref name="utf8"/> has no byte above 0x7F.</summary>
        public static bool IsAscii(ReadOnlySpan<byte> utf8) => Ascii.IsValid(utf8);

        /// <summary>Writes <paramref name="utf8"/> to <paramref name="output"/> with every non-ASCII character escaped.</summary>
        /// <exception cref="InvalidDataException">The line is not valid UTF-8.</exception>
        public static void Escape(ReadOnlySpan<byte> utf8, IBufferWriter<byte> output)
        {
            ArgumentNullException.ThrowIfNull(output);
            Span<char> units = stackalloc char[2];
            while (!utf8.IsEmpty)
            {
                int ascii = utf8.IndexOfAnyExceptInRange((byte)0, (byte)0x7F);
                if (ascii < 0)
                {
                    output.Write(utf8);
                    return;
                }

                output.Write(utf8[..ascii]);
                utf8 = utf8[ascii..];
                if (Rune.DecodeFromUtf8(utf8, out Rune rune, out int consumed) != OperationStatus.Done)
                {
                    throw new InvalidDataException("The line is not valid UTF-8.");
                }

                int count = rune.EncodeToUtf16(units);
                Span<byte> escaped = output.GetSpan(6 * count);
                for (int i = 0; i < count; i++)
                {
                    WriteEscape(units[i], escaped.Slice(6 * i, 6));
                }

                output.Advance(6 * count);
                utf8 = utf8[consumed..];
            }
        }

        private static void WriteEscape(char unit, Span<byte> destination)
        {
            destination[0] = (byte)'\\';
            destination[1] = (byte)'u';
            destination[2] = HexDigits[(unit >> 12) & 0xF];
            destination[3] = HexDigits[(unit >> 8) & 0xF];
            destination[4] = HexDigits[(unit >> 4) & 0xF];
            destination[5] = HexDigits[unit & 0xF];
        }
    }
}
