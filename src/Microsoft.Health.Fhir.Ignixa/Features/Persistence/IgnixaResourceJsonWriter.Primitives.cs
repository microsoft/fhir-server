// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Buffers;
using System.Collections.Frozen;
using System.Globalization;
using System.Text;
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
                string compact = text;
                if (text.AsSpan().IndexOfAny(Base64Whitespace) >= 0)
                {
                    var sb = new StringBuilder(text.Length);
                    foreach (char c in text)
                    {
                        if (c is not (' ' or '\t' or '\r' or '\n'))
                        {
                            sb.Append(c);
                        }
                    }

                    compact = sb.ToString();
                }

                if ((compact.Length & 3) != 0)
                {
                    throw Invalid("Invalid base64Binary primitive", errorSegment, errorIndex);
                }

                int decodedMaxLength = compact.Length / 4 * 3;
                byte[] rented = decodedMaxLength > 0 ? ArrayPool<byte>.Shared.Rent(decodedMaxLength) : Array.Empty<byte>();
                try
                {
                    if (!Convert.TryFromBase64String(compact, rented.AsSpan(0, decodedMaxLength), out int written))
                    {
                        throw Invalid("Invalid base64Binary primitive", errorSegment, errorIndex);
                    }

                    // Only the final 4-character quantum can contain non-zero unused padding bits.
                    if (compact.Length >= 4 && compact[^1] == '=')
                    {
                        int tailBytes = compact[^2] == '=' ? 1 : 2;
                        Span<char> canonicalTail = stackalloc char[4];
                        if (!Convert.TryToBase64Chars(rented.AsSpan(written - tailBytes, tailBytes), canonicalTail, out int charsWritten)
                            || charsWritten != 4
                            || !canonicalTail.SequenceEqual(compact.AsSpan(compact.Length - 4, 4)))
                        {
                            throw Invalid("Invalid base64Binary padding bits", errorSegment, errorIndex);
                        }
                    }
                }
                finally
                {
                    if (rented.Length > 0)
                    {
                        ArrayPool<byte>.Shared.Return(rented);
                    }
                }

                if (!ReferenceEquals(compact, text))
                {
                    NormalizedDivergedFromInput = true;
                }

                WriteString(compact);
            }

            private void WriteString(string value)
            {
                ReadOnlySpan<char> span = value.AsSpan();
                int firstSpecial = span.IndexOfAnyExcept(SafeAsciiJsonChars);
                if (firstSpecial < 0)
                {
                    _output.Append('"');
                    _output.Append(span);
                    _output.Append('"');
                    return;
                }

                _output.Append('"');
                int runStart = 0;
                for (int i = firstSpecial; i < span.Length; i++)
                {
                    char character = span[i];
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
                        if (i > runStart)
                        {
                            _output.Append(span.Slice(runStart, i - runStart));
                        }

                        _output.Append(escape);
                        runStart = i + 1;
                    }
                    else if (character is < '\u0020' or '\u0085' or '\u2028' or '\u2029')
                    {
                        if (i > runStart)
                        {
                            _output.Append(span.Slice(runStart, i - runStart));
                        }

                        _output.Append("\\u");
                        _output.Append(((int)character).ToString("x4", CultureInfo.InvariantCulture));
                        runStart = i + 1;
                    }
                    else if (char.IsSurrogate(character))
                    {
                        if (i + 1 == span.Length || !char.IsSurrogatePair(character, span[i + 1]))
                        {
                            throw new FormatException("Cannot write an unpaired UTF-16 surrogate to JSON.");
                        }

                        i++;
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
