// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Text.RegularExpressions;

namespace Microsoft.Health.Fhir.Core.Features.Operations
{
    /// <summary>
    /// Validates customer-supplied Azure Blob container names used by bulk operations (export destination, import error logs).
    /// </summary>
    public static class BlobContainerNameValidator
    {
        // Azure Blob container naming rules: 3-63 chars, lowercase letters, digits and single hyphens,
        // starting and ending with a letter or digit. This also excludes reserved system containers
        // such as $web, $logs and $root.
        private static readonly Regex ValidContainerNameRegex = new Regex(
            "^(?!.*--)[a-z0-9][a-z0-9-]{1,61}[a-z0-9]\\z",
            RegexOptions.Compiled | RegexOptions.CultureInvariant,
            matchTimeout: TimeSpan.FromSeconds(1));

        /// <summary>
        /// Returns whether <paramref name="containerName"/> is a valid, non-reserved Azure Blob container name.
        /// </summary>
        /// <param name="containerName">The container name to validate.</param>
        /// <returns><c>true</c> if the name is valid; otherwise <c>false</c>.</returns>
        public static bool IsValid(string containerName)
        {
            return containerName != null && ValidContainerNameRegex.IsMatch(containerName);
        }
    }
}
