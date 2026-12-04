// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Microsoft.Health.Internal.Fhir.ShardsManager
{
    /// <summary>Splits SQL scripts into executable batches.</summary>
    internal static partial class SqlScriptBatches
    {
        internal static IReadOnlyList<string> Parse(string script)
        {
            if (script.Contains("$(", StringComparison.Ordinal))
            {
                throw new FormatException("SQLCMD variable substitution is not supported.");
            }

            var batches = new List<string>();
            var current = new StringBuilder();
            int blockDepth = 0;
            char quote = '\0';
            int offset = 0;
            while (offset < script.Length)
            {
                int end = script.IndexOfAny(['\r', '\n'], offset);
                if (end < 0)
                {
                    end = script.Length;
                }

                int next = end;
                if (next < script.Length && script[next++] == '\r' && next < script.Length && script[next] == '\n')
                {
                    next++;
                }

                string line = script[offset..end];
                if (blockDepth == 0 && quote == '\0')
                {
                    var match = GoLine().Match(line);
                    if (match.Success)
                    {
                        int count = 1;
                        if (match.Groups[1].Success && (!int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out count) || count < 1))
                        {
                            throw new FormatException("GO requires a positive repeat count.");
                        }

                        string batch = current.ToString();
                        if (string.IsNullOrWhiteSpace(batch))
                        {
                            throw new FormatException("GO must follow a SQL batch.");
                        }

                        for (int i = 0; i < count; i++)
                        {
                            batches.Add(batch);
                        }

                        current.Clear();
                        offset = next;
                        continue;
                    }

                    if (InvalidGoLine().IsMatch(line) || line.TrimStart().StartsWith(":", StringComparison.Ordinal))
                    {
                        throw new FormatException("Unsupported GO syntax or SQLCMD directive.");
                    }
                }

                UpdateState(line, ref blockDepth, ref quote);
                current.Append(script, offset, next - offset);
                offset = next;
            }

            if (blockDepth != 0 || quote != '\0')
            {
                throw new FormatException("The SQL script contains an unterminated comment or quoted value.");
            }

            if (!string.IsNullOrWhiteSpace(current.ToString()))
            {
                batches.Add(current.ToString());
            }

            if (batches.Count == 0)
            {
                throw new FormatException("The SQL script contains no batches.");
            }

            return batches;
        }

        private static void UpdateState(string line, ref int blockDepth, ref char quote)
        {
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                char next = i + 1 < line.Length ? line[i + 1] : '\0';
                if (blockDepth > 0)
                {
                    if (c == '/' && next == '*')
                    {
                        blockDepth++;
                        i++;
                    }
                    else if (c == '*' && next == '/')
                    {
                        blockDepth--;
                        i++;
                    }
                }
                else if (quote != '\0')
                {
                    char closing = quote == '[' ? ']' : quote;
                    if (c == closing)
                    {
                        if (next == closing)
                        {
                            i++;
                        }
                        else
                        {
                            quote = '\0';
                        }
                    }
                }
                else if (c == '-' && next == '-')
                {
                    break;
                }
                else if (c == '/' && next == '*')
                {
                    blockDepth++;
                    i++;
                }
                else if (c is '\'' or '"' or '[')
                {
                    quote = c;
                }
            }
        }

        [GeneratedRegex(@"^\s*GO(?:\s+(\d+))?\s*(?:--.*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex GoLine();

        [GeneratedRegex(@"^\s*GO\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex InvalidGoLine();
    }
}
