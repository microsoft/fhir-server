// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Buffers;
using System.Collections.Frozen;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Health.Fhir.Core.Extensions;

namespace Microsoft.Health.Fhir.Ignixa.Features.Persistence
{
    /// <summary>
    /// Primitive validation and canonicalization helpers for <see cref="IgnixaResourceJsonWriter"/>.
    /// </summary>
    internal static partial class IgnixaResourceJsonWriter
    {
        private static readonly SearchValues<char> Base64Whitespace = SearchValues.Create(" \t\r\n");

        // All printable ASCII characters (0x20..0x7E) except '"' and '\', which never require JSON escaping.
        private static readonly SearchValues<char> SafeAsciiJsonChars = SearchValues.Create(
            " !#$%&'()*+,-./0123456789:;<=>?@ABCDEFGHIJKLMNOPQRSTUVWXYZ[]^_`abcdefghijklmnopqrstuvwxyz{|}~");

        private static readonly Regex DecimalPattern = new(
            @"\A-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?\z",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private static readonly Regex DateTimePattern = new(
            @"\A(?<y>[0-9]{4})(?:-(?<m>[0-9]{2})(?:-(?<d>[0-9]{2})(?:T(?<h>[0-9]{2}):(?<min>[0-9]{2})(?::(?<s>[0-9]{2})(?:\.[0-9]+)?)?(?<tz>Z|[+-][0-9]{2}:[0-9]{2})?)?)?)?\z",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private static readonly Regex InstantPattern = new(
            @"\A(?<y>[0-9]{4})-(?<m>[0-9]{2})-(?<d>[0-9]{2})(?:T(?<h>[0-9]{2}):(?<min>[0-9]{2}):(?<s>[0-9]{2})(?:\.[0-9]+)?(?<tz>Z|[+-][0-9]{2}:[0-9]{2})?)?\z",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private static readonly Regex TimePattern = new(
            @"\A(?<h>[0-9]{2}):(?<min>[0-9]{2})(?::(?<s>[0-9]{2})(?:\.[0-9]+)?)?\z",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);

        internal static bool TryParseInstant(string text, out DateTimeOffset parsed)
        {
            parsed = default;
            if (text is null)
            {
                return false;
            }

            Match match = InstantPattern.Match(text);
            if (!match.Success || !ValidateCalendarAndTimezone(match))
            {
                return false;
            }

            DateTimeStyles styles = text.Contains('T', StringComparison.Ordinal)
                ? DateTimeStyles.AssumeLocal
                : DateTimeStyles.AssumeUniversal;
            return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, styles, out parsed);
        }

        private static bool IsReadableTemporal(string type, string text, bool allowDateTimeInDate)
        {
            if (text.Length == 0)
            {
                return true;
            }

            return type switch
            {
                "date" => (allowDateTimeInDate || !text.Contains('T', StringComparison.Ordinal)) && IsValidDateTime(text),
                "dateTime" => IsValidDateTime(text),
                "time" => TimePattern.Match(text) is { Success: true } tm && ValidateCalendarAndTimezone(tm),
                _ => throw new ArgumentOutOfRangeException(nameof(type)),
            };
        }

        private static bool IsValidDecimalSyntax(ReadOnlySpan<char> text) => DecimalPattern.IsMatch(text);

        private static bool IsValidDateTime(string text)
        {
            Match match = DateTimePattern.Match(text);
            if (!match.Success || !ValidateCalendarAndTimezone(match))
            {
                return false;
            }

            // DateTimeOffset.TryParse enforces exact fractional-second rounding and UTC bounds
            // (e.g. rejecting 9999-12-31T23:59:59.99999995Z which rounds past DateTimeOffset.MaxValue).
            if (match.Groups["tz"].Success && match.Groups["d"].Success && match.Groups["h"].Success)
            {
                return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _);
            }

            return true;
        }

        private static bool ValidateCalendarAndTimezone(Match match)
        {
            int year = 0;
            int month = 0;
            int day = 0;
            int hour = 0;
            int min = 0;
            int sec = 0;

            if (match.Groups["y"].Success)
            {
                year = int.Parse(match.Groups["y"].ValueSpan, CultureInfo.InvariantCulture);
                if (year < 1)
                {
                    return false;
                }

                if (match.Groups["m"].Success)
                {
                    month = int.Parse(match.Groups["m"].ValueSpan, CultureInfo.InvariantCulture);
                    if (month < 1 || month > 12)
                    {
                        return false;
                    }

                    if (match.Groups["d"].Success)
                    {
                        day = int.Parse(match.Groups["d"].ValueSpan, CultureInfo.InvariantCulture);
                        if (day < 1 || day > DateTime.DaysInMonth(year, month))
                        {
                            return false;
                        }
                    }
                }
            }

            if (match.Groups["h"].Success)
            {
                hour = int.Parse(match.Groups["h"].ValueSpan, CultureInfo.InvariantCulture);
                min = int.Parse(match.Groups["min"].ValueSpan, CultureInfo.InvariantCulture);
                if (hour > 23 || min > 59)
                {
                    return false;
                }

                if (match.Groups["s"].Success)
                {
                    sec = int.Parse(match.Groups["s"].ValueSpan, CultureInfo.InvariantCulture);
                    if (sec > 59)
                    {
                        return false;
                    }
                }
            }

            if (match.Groups["tz"].Success)
            {
                ReadOnlySpan<char> tz = match.Groups["tz"].ValueSpan;
                long offsetTicks = 0;
                if (tz.Length == 6)
                {
                    int oh = int.Parse(tz.Slice(1, 2), CultureInfo.InvariantCulture);
                    int om = int.Parse(tz.Slice(4, 2), CultureInfo.InvariantCulture);
                    if (oh > 14 || om > 59 || (oh == 14 && om != 0))
                    {
                        return false;
                    }

                    offsetTicks = ((oh * 60L) + om) * TimeSpan.TicksPerMinute;
                    if (tz[0] == '-')
                    {
                        offsetTicks = -offsetTicks;
                    }
                }

                if (match.Groups["d"].Success && match.Groups["h"].Success)
                {
                    long utcTicks = new DateTime(year, month, day, hour, min, sec, DateTimeKind.Unspecified).Ticks - offsetTicks;
                    if (utcTicks < DateTime.MinValue.Ticks || utcTicks > DateTime.MaxValue.Ticks)
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        private sealed partial class Writer
        {
            private void WriteJsonPrimitiveValue(JsonElement value, bool isString, string literal, string type, string errorSegment, int errorIndex, bool normalizeInstant = false, FrozenSet<string> allowedCodes = null)
            {
                if (literal is null)
                {
                    throw Invalid($"Expected a {type} primitive", errorSegment, errorIndex);
                }

                WritePrimitiveValueCore(literal, isString, type, errorSegment, errorIndex, normalizeInstant, allowedCodes);
            }

            private void WritePrimitiveValueCore(string text, bool isString, string type, string errorSegment, int errorIndex, bool normalizeInstant, FrozenSet<string> allowedCodes)
            {
                if (type != "base64Binary")
                {
                    string trimmed = text.Trim();
                    if (isString && trimmed.Length != text.Length)
                    {
                        NormalizedDivergedFromInput = true;
                    }

                    text = trimmed;
                }

                if (normalizeInstant || type == "instant")
                {
                    if (!isString || !TryParseInstant(text, out DateTimeOffset parsed))
                    {
                        throw Invalid(normalizeInstant ? "Expected a FHIR instant or a full date" : "Invalid instant primitive", errorSegment, errorIndex);
                    }

                    string formattedInstant = parsed.ToInstantString();
                    if (!string.Equals(formattedInstant, text, StringComparison.Ordinal))
                    {
                        NormalizedDivergedFromInput = true;
                    }

                    WriteString(formattedInstant);
                    return;
                }

                switch (type)
                {
                    case "code":
                        if (allowedCodes is not null && !allowedCodes.Contains(text))
                        {
                            throw Invalid($"Literal '{text}' is not a valid code for required binding", errorSegment, errorIndex);
                        }

                        if (!isString)
                        {
                            NormalizedDivergedFromInput = true;
                        }

                        WriteString(text);
                        return;
                    case "base64Binary" when isString:
                        WriteBase64(text, errorSegment, errorIndex);
                        return;
                    case "boolean" when text is "true" or "false":
                        if (isString)
                        {
                            NormalizedDivergedFromInput = true;
                        }

                        _output.Append(text);
                        return;
                    case "integer":
                    case "positiveInt":
                    case "unsignedInt":
                        if (int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int number))
                        {
                            string formatted = number.ToString(CultureInfo.InvariantCulture);
                            if (isString || !string.Equals(formatted, text, StringComparison.Ordinal))
                            {
                                NormalizedDivergedFromInput = true;
                            }

                            _output.Append(formatted);
                            return;
                        }

                        break;
                    case "integer64" when long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long wideNumber):
                        string formattedWide = wideNumber.ToString(CultureInfo.InvariantCulture);
                        if (!isString || !string.Equals(formattedWide, text, StringComparison.Ordinal))
                        {
                            NormalizedDivergedFromInput = true;
                        }

                        WriteString(formattedWide);
                        return;
                    case "decimal" when IsValidDecimalSyntax(text.AsSpan()) && decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal decValue):
                        string formattedDecimal = FormatDecimal(text, decValue);
                        if (isString || !string.Equals(formattedDecimal, text, StringComparison.Ordinal))
                        {
                            NormalizedDivergedFromInput = true;
                        }

                        _output.Append(formattedDecimal);
                        return;
                    case "date" or "dateTime" or "time":
                        if (IsReadableTemporal(type, text, _truncateDateTimeToDate))
                        {
                            if (type == "date" && _truncateDateTimeToDate)
                            {
                                int tIndex = text.IndexOf('T', StringComparison.Ordinal);
                                if (tIndex > 0)
                                {
                                    text = text[..tIndex];
                                    NormalizedDivergedFromInput = true;
                                }
                            }

                            WriteString(text);
                            return;
                        }

                        break;
                    case "boolean":
                    case "integer64":
                    case "decimal":
                    case "base64Binary":
                    case "xhtml" when !isString:
                        break;
                    default:
                        if (!isString)
                        {
                            NormalizedDivergedFromInput = true;
                        }

                        WriteString(text);
                        return;
                }

                throw Invalid($"Invalid {type} primitive", errorSegment, errorIndex);
            }

            private static string FormatDecimal(string originalText, decimal parsed)
            {
                // Keep plain decimal literals intact (preserving trailing zeros such as 72.50),
                // but normalize exponent notation (e.g. 1e3 -> 1000) and negative zero (-0.0 -> 0.0)
                // to match Firely's FhirJsonSerializer output.
                bool hasExponent = originalText.IndexOfAny(['e', 'E']) >= 0;
                bool isNegativeZero = parsed == 0m && originalText.Length > 0 && originalText[0] == '-';
                if (!hasExponent && !isNegativeZero)
                {
                    return originalText;
                }

                return parsed.ToString(CultureInfo.InvariantCulture);
            }

            private void WriteBase64(string text, string errorSegment, int errorIndex)
            {
                const int ChunkChars = 4096;
                const int ChunkBytes = ChunkChars / 4 * 3;
                ReadOnlySpan<char> span = text.AsSpan();
                Span<byte> decodeBuf = stackalloc byte[ChunkBytes];

                if (span.IndexOfAny(Base64Whitespace) < 0)
                {
                    if ((span.Length & 3) != 0)
                    {
                        throw Invalid("Invalid base64Binary primitive", errorSegment, errorIndex);
                    }

                    for (int offset = 0; offset < span.Length; offset += ChunkChars)
                    {
                        int chunkLen = Math.Min(ChunkChars, span.Length - offset);
                        ReadOnlySpan<char> chunk = span.Slice(offset, chunkLen);
                        bool isFinalChunk = offset + chunkLen == span.Length;

                        if (!Convert.TryFromBase64Chars(chunk, decodeBuf, out int written)
                            || (!isFinalChunk && written != chunkLen / 4 * 3))
                        {
                            throw Invalid("Invalid base64Binary primitive", errorSegment, errorIndex);
                        }

                        if (isFinalChunk && chunkLen >= 4 && chunk[^1] == '=')
                        {
                            ValidateBase64PaddingBits(chunk[^4..], decodeBuf, written, errorSegment, errorIndex);
                        }
                    }

                    // Validated base64 characters are strictly ASCII [A-Za-z0-9+/=] and need no JSON escaping.
                    _output.Append('"');
                    _output.Append(span);
                    _output.Append('"');
                    return;
                }

                Span<char> charBuf = stackalloc char[ChunkChars];
                int bufLen = 0;
                bool sawPadding = false;
                _output.Append('"');

                while (!span.IsEmpty)
                {
                    int wsIndex = span.IndexOfAny(Base64Whitespace);
                    ReadOnlySpan<char> run = wsIndex < 0 ? span : span.Slice(0, wsIndex);
                    span = wsIndex < 0 ? ReadOnlySpan<char>.Empty : span.Slice(wsIndex + 1);

                    while (!run.IsEmpty)
                    {
                        if (sawPadding)
                        {
                            throw Invalid("Invalid base64Binary primitive", errorSegment, errorIndex);
                        }

                        int take = Math.Min(ChunkChars - bufLen, run.Length);
                        run.Slice(0, take).CopyTo(charBuf.Slice(bufLen));
                        bufLen += take;
                        run = run.Slice(take);

                        if (bufLen == ChunkChars)
                        {
                            if (!Convert.TryFromBase64Chars(charBuf, decodeBuf, out int written))
                            {
                                throw Invalid("Invalid base64Binary primitive", errorSegment, errorIndex);
                            }

                            if (written < ChunkBytes)
                            {
                                sawPadding = true;
                                ValidateBase64PaddingBits(charBuf.Slice(ChunkChars - 4, 4), decodeBuf, written, errorSegment, errorIndex);
                            }

                            _output.Append(charBuf);
                            bufLen = 0;
                        }
                    }
                }

                if (bufLen > 0)
                {
                    if (sawPadding || (bufLen & 3) != 0)
                    {
                        throw Invalid("Invalid base64Binary primitive", errorSegment, errorIndex);
                    }

                    ReadOnlySpan<char> tail = charBuf.Slice(0, bufLen);
                    if (!Convert.TryFromBase64Chars(tail, decodeBuf, out int written))
                    {
                        throw Invalid("Invalid base64Binary primitive", errorSegment, errorIndex);
                    }

                    if (tail[^1] == '=')
                    {
                        ValidateBase64PaddingBits(tail[^4..], decodeBuf, written, errorSegment, errorIndex);
                    }

                    _output.Append(tail);
                }

                _output.Append('"');
            }

            private void ValidateBase64PaddingBits(
                ReadOnlySpan<char> finalQuantum,
                ReadOnlySpan<byte> decodedChunk,
                int decodedLength,
                string errorSegment,
                int errorIndex)
            {
                int tailBytes = finalQuantum[2] == '=' ? 1 : 2;
                Span<char> canonicalTail = stackalloc char[4];
                if (!Convert.TryToBase64Chars(decodedChunk.Slice(decodedLength - tailBytes, tailBytes), canonicalTail, out int charsWritten)
                    || charsWritten != 4
                    || !canonicalTail.SequenceEqual(finalQuantum))
                {
                    throw Invalid("Invalid base64Binary padding bits", errorSegment, errorIndex);
                }
            }

            private void WriteString(string value)
            {
                ReadOnlySpan<char> span = value.AsSpan();
                int pos = span.IndexOfAnyExcept(SafeAsciiJsonChars);
                if (pos < 0)
                {
                    _output.Append('"');
                    _output.Append(span);
                    _output.Append('"');
                    return;
                }

                _output.Append('"');
                Span<char> hex = stackalloc char[6];
                hex[0] = '\\';
                hex[1] = 'u';
                int runStart = 0;
                while (pos < span.Length)
                {
                    char character = span[pos];
                    string escape = character switch
                    {
                        '"' => "\\\"",
                        '\\' => "\\\\",
                        '\b' => "\\b",
                        '\f' => "\\f",
                        '\n' => "\\n",
                        '\r' => "\\r",
                        '\t' => "\\t",
                        _ => null,
                    };

                    if (escape is not null)
                    {
                        if (pos > runStart)
                        {
                            _output.Append(span.Slice(runStart, pos - runStart));
                        }

                        _output.Append(escape);
                        runStart = ++pos;
                    }
                    else if (character is < '\u0020' or '\u0085' or '\u2028' or '\u2029')
                    {
                        if (pos > runStart)
                        {
                            _output.Append(span.Slice(runStart, pos - runStart));
                        }

                        const string HexDigits = "0123456789abcdef";
                        hex[2] = HexDigits[(character >> 12) & 0xF];
                        hex[3] = HexDigits[(character >> 8) & 0xF];
                        hex[4] = HexDigits[(character >> 4) & 0xF];
                        hex[5] = HexDigits[character & 0xF];
                        _output.Append(hex);
                        runStart = ++pos;
                    }
                    else if (char.IsSurrogate(character))
                    {
                        if (pos + 1 == span.Length || !char.IsSurrogatePair(character, span[pos + 1]))
                        {
                            throw new FormatException("Cannot write an unpaired UTF-16 surrogate to JSON.");
                        }

                        pos += 2;
                    }
                    else
                    {
                        pos++;
                    }

                    if (pos < span.Length)
                    {
                        int next = span.Slice(pos).IndexOfAnyExcept(SafeAsciiJsonChars);
                        if (next < 0)
                        {
                            break;
                        }

                        pos += next;
                    }
                }

                if (runStart < span.Length)
                {
                    _output.Append(span.Slice(runStart));
                }

                _output.Append('"');
            }
        }
    }
}
