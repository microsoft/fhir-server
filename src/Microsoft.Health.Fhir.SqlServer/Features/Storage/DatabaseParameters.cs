// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using EnsureThat;

namespace Microsoft.Health.Fhir.SqlServer.Features.Storage
{
    /// <summary>
    /// The settings in one partition's <c>dbo.Parameters</c> table (feature flags, thresholds and connection settings ops
    /// can change without redeploying).
    /// </summary>
    /// <remarks>
    /// IDs match case-insensitively and ignore trailing spaces, like the SQL lookup this replaces under the default
    /// database collation.
    /// </remarks>
    public sealed class DatabaseParameters
    {
        private readonly FrozenDictionary<string, double> _numbers;
        private readonly FrozenDictionary<string, string> _strings;

        internal DatabaseParameters(IReadOnlyDictionary<string, double> numbers, IReadOnlyDictionary<string, string> strings)
        {
            _numbers = Normalize(EnsureArg.IsNotNull(numbers, nameof(numbers)));
            _strings = Normalize(EnsureArg.IsNotNull(strings, nameof(strings)));
        }

        /// <summary>
        /// Gets the settings to use when <c>dbo.Parameters</c> can't be read: every parameter takes its default.
        /// </summary>
        internal static DatabaseParameters Empty { get; } = new(new Dictionary<string, double>(), new Dictionary<string, string>());

        /// <summary>
        /// Gets a numeric parameter.
        /// </summary>
        /// <param name="parameterId">The parameter ID.</param>
        /// <param name="defaultValue">The value when the parameter has no number.</param>
        /// <returns>The parameter's number, or <paramref name="defaultValue"/>.</returns>
        public double GetNumber(string parameterId, double defaultValue) =>
            _numbers.TryGetValue(NormalizeId(parameterId), out double value) ? value : defaultValue;

        /// <summary>
        /// Gets a feature flag, where 1 means enabled and any other number means disabled.
        /// </summary>
        /// <param name="parameterId">The parameter ID.</param>
        /// <param name="defaultValue">Whether the flag is enabled when the parameter has no number.</param>
        /// <returns>Whether the flag is enabled.</returns>
        public bool IsEnabled(string parameterId, bool defaultValue) =>
            Convert.ToInt32(GetNumber(parameterId, defaultValue ? 1 : 0)) == 1;

        /// <summary>
        /// Gets a text parameter (the <c>Char</c> column).
        /// </summary>
        /// <param name="parameterId">The parameter ID.</param>
        /// <returns>The parameter's text, or <see langword="null"/> when it has none.</returns>
        public string GetString(string parameterId) =>
            _strings.TryGetValue(NormalizeId(parameterId), out string value) ? value : null;

        private static string NormalizeId(string parameterId) => EnsureArg.IsNotNull(parameterId, nameof(parameterId)).TrimEnd();

        private static FrozenDictionary<string, TValue> Normalize<TValue>(IReadOnlyDictionary<string, TValue> values)
        {
            var normalized = new Dictionary<string, TValue>(StringComparer.OrdinalIgnoreCase);
            foreach ((string id, TValue value) in values)
            {
                normalized[id.TrimEnd()] = value;
            }

            return normalized.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
        }
    }
}
