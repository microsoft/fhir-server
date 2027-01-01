// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using EnsureThat;
using Microsoft.Health.Fhir.Core.Models;

namespace Microsoft.Health.Fhir.Core.Features.Search
{
    /// <summary>
    /// The search warning returned when a token or quantity system, quantity code, or reference base URI search value is
    /// at least as long as the prefix the data store indexes, or a number or quantity search value needs more decimal places
    /// than the data store indexes.
    /// </summary>
    internal static class TruncatedSearchValueIssue
    {
        private static readonly string DiagnosticsPrefix = GetDiagnosticsPrefix();

        /// <summary>
        /// Adds the warning to <paramref name="issues"/>, or, if the list already has it, updates that warning to also name
        /// <paramref name="searchParameterCodes"/>. A request can run several searches, and gets a single warning.
        /// </summary>
        /// <param name="issues">The issues of the request.</param>
        /// <param name="searchParameterCodes">The codes of the affected search parameters.</param>
        /// <returns><c>true</c> if the warning was added or changed; <c>false</c> if it already named all the codes.</returns>
        public static bool AddOrMerge(IList<OperationOutcomeIssue> issues, IEnumerable<string> searchParameterCodes)
        {
            EnsureArg.IsNotNull(issues, nameof(issues));
            EnsureArg.IsNotNull(searchParameterCodes, nameof(searchParameterCodes));

            var codes = new SortedSet<string>(searchParameterCodes, StringComparer.Ordinal);
            for (int i = 0; i < issues.Count; i++)
            {
                if (issues[i] is Issue existing)
                {
                    if (existing.Codes.IsSupersetOf(codes))
                    {
                        return false;
                    }

                    codes.UnionWith(existing.Codes);
                    issues[i] = new Issue(codes);
                    return true;
                }
            }

            issues.Add(new Issue(codes));
            return true;
        }

        /// <summary>
        /// Returns whether <paramref name="issue"/> is this warning.
        /// </summary>
        /// <param name="issue">The issue to check.</param>
        /// <returns><c>true</c> if the issue is this warning; otherwise <c>false</c>.</returns>
        public static bool IsMatch(OperationOutcomeIssue issue)
        {
            return issue != null
                && string.Equals(issue.Severity, OperationOutcomeConstants.IssueSeverity.Warning, StringComparison.Ordinal)
                && string.Equals(issue.Code, OperationOutcomeConstants.IssueType.Informational, StringComparison.Ordinal)
                && issue.Diagnostics?.StartsWith(DiagnosticsPrefix, StringComparison.Ordinal) == true;
        }

        private static string GetDiagnosticsPrefix()
        {
            string format = Core.Resources.TruncatedSearchValue;
            int index = format.IndexOf("{0}", StringComparison.Ordinal);
            return index > 0 ? format[..index] : format;
        }

        private sealed class Issue : OperationOutcomeIssue
        {
            public Issue(SortedSet<string> codes)
                : base(
                    OperationOutcomeConstants.IssueSeverity.Warning,
                    OperationOutcomeConstants.IssueType.Informational,
                    string.Format(CultureInfo.InvariantCulture, Core.Resources.TruncatedSearchValue, string.Join(", ", codes)))
            {
                Codes = codes;
            }

            public SortedSet<string> Codes { get; }
        }
    }
}
