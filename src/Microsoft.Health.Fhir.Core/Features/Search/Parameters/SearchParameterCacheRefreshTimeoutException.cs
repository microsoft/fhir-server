// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;

namespace Microsoft.Health.Fhir.Core.Features.Search.Parameters
{
    /// <summary>
    /// The SearchParameter cache refresh lock could not be acquired within the allowed time.
    /// </summary>
    public sealed class SearchParameterCacheRefreshTimeoutException : InvalidOperationException
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="SearchParameterCacheRefreshTimeoutException"/> class.
        /// </summary>
        /// <param name="message">The timeout description.</param>
        public SearchParameterCacheRefreshTimeoutException(string message)
            : base(message)
        {
        }
    }
}
