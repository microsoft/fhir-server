// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Globalization;
using System.Text.Json;

#pragma warning disable CA1303 // Console output is not localized.

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// Minimal "--name value" argument parser.
    /// </summary>
    internal sealed class CliArgs
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);

        public static CliArgs Parse(IEnumerable<string> args, IReadOnlySet<string> allowed)
        {
            ArgumentNullException.ThrowIfNull(args);
            ArgumentNullException.ThrowIfNull(allowed);
            var result = new CliArgs();
            using var e = args.GetEnumerator();
            while (e.MoveNext())
            {
                var name = e.Current;
                if (!name.StartsWith("--", StringComparison.Ordinal) || !allowed.Contains(name[2..]))
                {
                    throw new ArgumentException($"Unknown option '{name}'. Allowed: {string.Join(", ", allowed.Order(StringComparer.Ordinal).Select(a => "--" + a))}.");
                }

                if (!e.MoveNext())
                {
                    throw new ArgumentException($"Option {name} needs a value.");
                }

                result._values[name[2..]] = e.Current;
            }

            return result;
        }

        public string Get(string name)
        {
            return _values.TryGetValue(name, out var value) ? value : null;
        }

        public int? GetInt(string name)
        {
            var value = Get(name);
            return value == null ? null : int.Parse(value, NumberStyles.Integer, CultureInfo.InvariantCulture);
        }

        public IReadOnlyList<string> GetList(string name)
        {
            return Get(name)?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
    }
}
