// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;
using Medino;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Health.Fhir.Core.Messages.Search;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;

namespace Microsoft.Health.Fhir.SqlServer.Features.Sharding
{
    /// <summary>
    /// Keeps dictionary ids (resource types, search parameters, systems, quantity codes and so on) identical on every shard.
    /// The catalog owns the ids; shards receive them through <c>dbo.MergeDictionaries</c>.
    /// </summary>
    internal sealed class ShardDictionarySynchronizer : INotificationHandler<SearchParametersUpdatedNotification>
    {
        private readonly IShardCatalogStore _catalogStore;
        private readonly IShardContextProvider _shards;
        private readonly ShardReadiness _readiness;
        private readonly ILogger<ShardDictionarySynchronizer> _logger;

        public ShardDictionarySynchronizer(
            IShardCatalogStore catalogStore,
            IShardContextProvider shards,
            ShardReadiness readiness,
            ILogger<ShardDictionarySynchronizer> logger)
        {
            _catalogStore = EnsureArg.IsNotNull(catalogStore, nameof(catalogStore));
            _shards = EnsureArg.IsNotNull(shards, nameof(shards));
            _readiness = EnsureArg.IsNotNull(readiness, nameof(readiness));
            _logger = EnsureArg.IsNotNull(logger, nameof(logger));
        }

        /// <summary>
        /// Copies every catalog dictionary to every shard.
        /// </summary>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task.</returns>
        public async Task SyncAllAsync(CancellationToken cancellationToken)
        {
            string dictionaries = await _catalogStore.GetDictionariesAsync(cancellationToken);
            await MergeOnAllShardsAsync(dictionaries, cancellationToken);
            _logger.LogInformation("Synchronized dictionaries to {ShardCount} shards.", _shards.Shards.Count);
        }

        /// <summary>
        /// Copies one system or quantity code id to every shard. Called synchronously before the id is cached; it throws on failure.
        /// </summary>
        /// <param name="dictionaryName">The dictionary name.</param>
        /// <param name="value">The value.</param>
        /// <param name="id">The catalog id.</param>
        public void PushStringId(string dictionaryName, string value, int id)
        {
            string dictionaries = BuildStringIdDocument(dictionaryName, value, id);

            // The caller is synchronous by design (see SqlServerFhirModel.GetStringId).
            MergeOnAllShardsAsync(dictionaries, CancellationToken.None).GetAwaiter().GetResult();
        }

        /// <inheritdoc />
        public async Task HandleAsync(SearchParametersUpdatedNotification notification, CancellationToken cancellationToken)
        {
            // Before readiness, the startup flow runs a full sync after the catalog is initialized.
            if (!_readiness.IsReady)
            {
                return;
            }

            await SyncAllAsync(cancellationToken);
        }

        internal static string BuildStringIdDocument(string dictionaryName, string value, int id)
        {
            EnsureArg.IsNotNullOrWhiteSpace(dictionaryName, nameof(dictionaryName));
            EnsureArg.IsNotNull(value, nameof(value));

            var document = new Dictionary<string, object>
            {
                { dictionaryName, new[] { new Dictionary<string, object> { { "Id", id }, { "Value", value } } } },
            };

            return JsonSerializer.Serialize(document);
        }

        private Task MergeOnAllShardsAsync(string dictionaries, CancellationToken cancellationToken)
            => Task.WhenAll(_shards.Shards.Select(shard => MergeAsync(shard, dictionaries, cancellationToken)));

        private async Task MergeAsync(ShardContext shard, string dictionaries, CancellationToken cancellationToken)
        {
            using var cmd = new SqlCommand("dbo.MergeDictionaries") { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.Add(new SqlParameter("@Dictionaries", SqlDbType.NVarChar, -1) { Value = dictionaries });
            await cmd.ExecuteNonQueryAsync(shard.RetryService, _logger, cancellationToken);
        }
    }
}
