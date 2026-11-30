// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

namespace Microsoft.Health.Fhir.SqlServer.Features.Sharding
{
    /// <summary>
    /// One shard database.
    /// </summary>
    public class ShardConfiguration
    {
        /// <summary>
        /// Gets or sets the shard id stored in the catalog shard map.
        /// </summary>
        public short Id { get; set; }

        /// <summary>
        /// Gets or sets the connection string. Use Entra authentication (for example
        /// <c>Authentication=Active Directory Managed Identity</c>) for Azure SQL.
        /// </summary>
        public string ConnectionString { get; set; }
    }
}
