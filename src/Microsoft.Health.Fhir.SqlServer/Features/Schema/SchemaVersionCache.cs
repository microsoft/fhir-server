// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Health.Abstractions.Exceptions;
using Microsoft.Health.Fhir.Core.Features.Partitions;
using Microsoft.Health.Fhir.SqlServer.Features.Caching;
using Microsoft.Health.SqlServer;
using Microsoft.Health.SqlServer.Configs;
using Microsoft.Health.SqlServer.Features.Schema;

namespace Microsoft.Health.Fhir.SqlServer.Features.Schema
{
    /// <summary>
    /// Caches each partition's current schema version, which decides the SQL features and procedures its requests use.
    /// Reloaded every <see cref="SqlServerSchemaOptions.JobPollingFrequencyInSeconds"/>, as the shared schema job polls the
    /// application database.
    /// </summary>
    /// <remarks>
    /// The unpartitioned value is the application's <see cref="SchemaInformation"/>, which the shared schema initializer and
    /// job keep current, so single-database behavior is unchanged. A partition's version is the highest completed version
    /// in its <c>dbo.SchemaVersion</c> that this build supports, read the way the shared schema job reads a read-only
    /// database. The version is reported even when it's below the minimum supported version; blocking such a partition is
    /// left to per-partition readiness. A partition whose version can't be read, or that has no such completed version (not
    /// initialized, which the shared schema job also leaves unset), fails with <see cref="ServiceUnavailableException"/>,
    /// as the application database does before its schema is initialized. A failed first load isn't cached, so the next
    /// request tries again; a failed refresh keeps the previous version.
    /// </remarks>
    internal sealed class SchemaVersionCache : SqlPartitionCache<SchemaInformation>
    {
        private readonly SchemaInformation _applicationSchema;
        private readonly ILogger<SchemaVersionCache> _logger;

        public SchemaVersionCache(
            ISqlConnectionBuilder connectionBuilder,
            IOptions<SqlServerDataStoreConfiguration> sqlServerDataStoreConfiguration,
            SchemaInformation applicationSchema,
            ILogger<SchemaVersionCache> logger,
            TimeProvider timeProvider = null)
            : base(
                connectionBuilder,
                logger,
                TimeSpan.FromSeconds(EnsureArg.IsNotNull(sqlServerDataStoreConfiguration?.Value, nameof(sqlServerDataStoreConfiguration)).SchemaOptions.JobPollingFrequencyInSeconds),
                timeProvider)
        {
            _applicationSchema = EnsureArg.IsNotNull(applicationSchema, nameof(applicationSchema));
            _logger = logger;
        }

        /// <inheritdoc />
        protected override async ValueTask<SchemaInformation> GetRemoteDataAsync(IPartitionInfo partition, bool async, CancellationToken cancellationToken)
        {
            if (partition == null)
            {
                return _applicationSchema;
            }

            int? current;
            try
            {
                IReadOnlyList<int?> rows = await QueryAsync<int?>(
                    partition,
                    names =>
                    {
#pragma warning disable CA2100 // The only interpolated value is an object name quoted by SqlObjectNameFormatter.
                        var command = new SqlCommand($"SELECT MAX(Version) FROM {names.GetObjectName("dbo.SchemaVersion")} WHERE Status IN ('complete', 'completed') AND Version <= @MaxVersion");
#pragma warning restore CA2100
                        command.Parameters.AddWithValue("@MaxVersion", _applicationSchema.MaximumSupportedVersion);
                        return command;
                    },
                    reader => reader.IsDBNull(0) ? null : reader.GetInt32(0),
                    async,
                    cancellationToken);
                current = rows[0];
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogError(ex, "Failed to read the schema version of partition '{PartitionId}'.", partition.Id);
                throw new ServiceUnavailableException();
            }

            if (current == null)
            {
                _logger.LogError("Partition '{PartitionId}' has no completed schema version that this build supports.", partition.Id);
                throw new ServiceUnavailableException();
            }

            return new SchemaInformation(_applicationSchema.MinimumSupportedVersion, _applicationSchema.MaximumSupportedVersion) { Current = current };
        }
    }
}
