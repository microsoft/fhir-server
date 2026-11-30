// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.Health.Fhir.SqlServer.Features.Storage
{
    internal static class RawResourceBlobWriter
    {
        private static readonly byte[] _newline = Encoding.UTF8.GetBytes(Environment.NewLine);

        internal static async Task<IReadOnlyList<int>> WriteAsync(Stream destination, IReadOnlyList<string> resources, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(destination);
            ArgumentNullException.ThrowIfNull(resources);

            var offsets = new int[resources.Count];
            var offset = 0;
            for (var i = 0; i < resources.Count; i++)
            {
                var resource = resources[i];
                ArgumentNullException.ThrowIfNull(resource);
                if (resource.Contains('\r', StringComparison.Ordinal) || resource.Contains('\n', StringComparison.Ordinal))
                {
                    throw new ArgumentException("Raw resources must not contain line breaks when stored as NDJSON.", nameof(resources));
                }

                var bytes = Encoding.UTF8.GetBytes(resource);
                offsets[i] = offset;
                offset = checked(offset + bytes.Length + _newline.Length);
                await destination.WriteAsync(bytes, cancellationToken);
                await destination.WriteAsync(_newline, cancellationToken);
            }

            return offsets;
        }
    }
}
