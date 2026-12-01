// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Generic;
using System.Linq;
using EnsureThat;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search
{
    /// <summary>
    /// Resource ids grouped by resource type: the value of <see cref="SqlSearchParameters.ResourceKeyParameter"/>.
    /// </summary>
    public sealed class ResourceIdsByType
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="ResourceIdsByType"/> class.
        /// </summary>
        /// <param name="idsByType">The resource ids of each resource type.</param>
        public ResourceIdsByType(IReadOnlyList<(string ResourceType, IReadOnlyList<string> ResourceIds)> idsByType)
        {
            IdsByType = EnsureArg.IsNotNull(idsByType, nameof(idsByType));
        }

        /// <summary>
        /// Gets the resource ids of each resource type.
        /// </summary>
        public IReadOnlyList<(string ResourceType, IReadOnlyList<string> ResourceIds)> IdsByType { get; }

        /// <inheritdoc />
        public override string ToString() => string.Join(" ", IdsByType.Select(t => $"{t.ResourceType}:[{string.Join(",", t.ResourceIds)}]"));
    }
}
