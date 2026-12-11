// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hl7.Fhir.Rest;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.SqlServer.Features.Schema.Model;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search
{
    /// <summary>Implements the sharded Patient city and Condition code search.</summary>
    internal partial class SqlServerSearchService
    {
        private static bool TryGetPatientCityConditionQuery(SearchOptions options, out PatientCityConditionQuery query)
        {
            query = null;
            if (options.Sort.Count != 0 || options.ResourceVersionTypes != ResourceVersionType.Latest ||
                options.Expression is not MultiaryExpression { MultiaryOperation: MultiaryOperator.And } root || root.Expressions.Count != 3)
            {
                return false;
            }

            var type = root.Expressions.OfType<SearchParameterExpression>().FirstOrDefault(e => e.Parameter.Code == SearchParameterNames.ResourceType);
            var city = root.Expressions.OfType<SearchParameterExpression>().FirstOrDefault(e => e.Parameter.Code == "address-city");
            var chain = root.Expressions.OfType<ChainedExpression>().FirstOrDefault();
            if (type?.Expression is not StringExpression { StringOperator: StringOperator.Equals, FieldName: FieldName.TokenCode, Value: "Patient", IgnoreCase: false } ||
                city?.Expression is not StringExpression { StringOperator: StringOperator.Equals, FieldName: FieldName.String, IgnoreCase: false } cityValue ||
                cityValue.Value.Length >= 256 ||
                chain is not { Reversed: true, ReferenceSearchParameter.Code: "patient" } ||
                chain.ResourceTypes.Length != 1 || chain.ResourceTypes[0] != "Condition" ||
                chain.TargetResourceTypes.Length != 1 || chain.TargetResourceTypes[0] != "Patient" ||
                chain.Expression is not SearchParameterExpression { Parameter.Code: "code" } code ||
                code.Expression is not StringExpression { StringOperator: StringOperator.Equals, FieldName: FieldName.TokenCode, IgnoreCase: false } codeValue ||
                codeValue.Value.Length >= 256)
            {
                return false;
            }

            bool conditionFirst = ReferenceEquals(root.Expressions.First(expression => ReferenceEquals(expression, chain) || ReferenceEquals(expression, city)), chain);
            query = new PatientCityConditionQuery(city.Parameter, cityValue.Value, chain.ReferenceSearchParameter, code.Parameter, codeValue.Value, conditionFirst);
            return true;
        }

        private async Task<SqlSearchQueryResult> ExecutePatientCityConditionQueryAsync(SqlConnection centralConnection, SqlSearchOptions options, PatientCityConditionQuery query, CancellationToken cancellationToken)
        {
            if (_sqlRetryService is not SqlRetryService retryService)
            {
                throw new InvalidOperationException("Shard routing requires SqlRetryService.");
            }

            short patientType = _model.GetResourceTypeId("Patient");
            short conditionType = _model.GetResourceTypeId("Condition");
            short cityParameter = _model.GetSearchParamId(query.CityParameter.Url);
            short referenceParameter = _model.GetSearchParamId(query.ReferenceParameter.Url);
            short codeParameter = _model.GetSearchParamId(query.CodeParameter.Url);

            string cityFirstSql = $@"
SELECT A.ResourceTypeId, B.ResourceId, A.ResourceSurrogateId
  FROM dbo.StringSearchParam A
       JOIN dbo.Resource B ON B.ResourceTypeId = {patientType} AND B.ResourceSurrogateId = A.ResourceSurrogateId
  WHERE A.SearchParamId = {cityParameter}
    AND A.Text = @city AND A.Text = @city COLLATE Latin1_General_100_CS_AS
    AND A.ResourceTypeId = {patientType}
    AND B.IsHistory = 0 
    AND B.IsDeleted = 0
            ";
            string conditionSecondSql = $@"
SELECT DISTINCT TOP (@top) P.ResourceTypeId, P.ResourceSurrogateId, P.ResourceId
  FROM @ResourceIds P
       JOIN dbo.ReferenceSearchParam R ON R.ReferenceResourceTypeId = P.ResourceTypeId AND R.ReferenceResourceId = P.ResourceId
       JOIN dbo.TokenSearchParam T ON T.ResourceTypeId = R.ResourceTypeId AND T.ResourceSurrogateId = R.ResourceSurrogateId
  WHERE R.SearchParamId = {referenceParameter} AND R.ResourceTypeId = {conditionType}
    AND R.ReferenceResourceTypeId = {patientType} AND P.ResourceTypeId = {patientType}
    AND T.SearchParamId = {codeParameter} AND T.Code = @code
  ORDER BY P.ResourceTypeId, P.ResourceSurrogateId, P.ResourceId
            ";
            string conditionFirstSql = $@"
SELECT DISTINCT R.ReferenceResourceTypeId, R.ReferenceResourceId
  FROM dbo.TokenSearchParam T
       JOIN dbo.ReferenceSearchParam R ON R.ResourceTypeId = T.ResourceTypeId AND R.ResourceSurrogateId = T.ResourceSurrogateId
  WHERE T.ResourceTypeId = {conditionType} AND T.SearchParamId = {codeParameter} AND T.Code = @code
    AND R.SearchParamId = {referenceParameter} AND R.ReferenceResourceTypeId = {patientType}
            ";
            string citySecondSql = $@"
SELECT DISTINCT TOP (@top) B.ResourceTypeId, B.ResourceSurrogateId, B.ResourceId
  FROM @ResourceIds P
       JOIN dbo.Resource B ON B.ResourceTypeId = P.ResourceTypeId AND B.ResourceId = P.ResourceId
       JOIN dbo.StringSearchParam A ON A.ResourceTypeId = B.ResourceTypeId AND A.ResourceSurrogateId = B.ResourceSurrogateId
  WHERE B.ResourceTypeId = {patientType} AND B.IsHistory = 0 AND B.IsDeleted = 0
    AND A.SearchParamId = {cityParameter}
    AND A.Text = @city AND A.Text = @city COLLATE Latin1_General_100_CS_AS
  ORDER BY B.ResourceTypeId, B.ResourceSurrogateId, B.ResourceId
            ";
            string fetchSql = $@"
SELECT R.ResourceTypeId, R.ResourceId, R.Version, R.IsDeleted, R.ResourceSurrogateId, R.RequestMethod, CAST(1 AS bit) AS IsMatch, CAST(0 AS bit) AS IsPartial, R.IsRawResourceMetaSet, R.SearchParamHash, R.RawResource
  FROM @ResourceIds P
       JOIN dbo.Resource R ON R.ResourceTypeId = P.ResourceTypeId AND R.ResourceSurrogateId = P.ResourceSurrogateId
  WHERE R.ResourceTypeId = {patientType} 
    AND R.IsHistory = 0 
    AND R.IsDeleted = 0
  ORDER BY R.ResourceTypeId, R.ResourceSurrogateId
            ";

            async Task<T> OnShardAsync<T>(int shard, Func<SqlCommand, CancellationToken, Task<T>> execute)
            {
                using var command = new SqlCommand { CommandTimeout = (int)_sqlServerDataStoreConfiguration.CommandTimeout.TotalSeconds };
                if (shard == 0)
                {
                    command.Connection = centralConnection;
                    return await execute(command, cancellationToken);
                }

                T value = default;
                await retryService.ForShard(shard).ExecuteSql(command, async (cmd, token) => value = await execute(cmd, token), _logger, null, cancellationToken, isReadOnly: true);
                return value;
            }

            async Task<List<ResourceDateKeyListRow>> ReadKeysAsync(SqlCommand command, bool candidateOrder, CancellationToken token)
            {
                var rows = new List<ResourceDateKeyListRow>();
                using var reader = await command.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token))
                {
                    rows.Add(candidateOrder
                        ? new ResourceDateKeyListRow(reader.GetInt16(0), reader.GetString(1), reader.GetInt64(2))
                        : new ResourceDateKeyListRow(reader.GetInt16(0), reader.GetString(2), reader.GetInt64(1)));
                }

                return rows;
            }

            ResourceDateKeyListRow[] matches;
            if (query.ConditionFirst)
            {
                _logger.LogInformation("Sharded Patient city and Condition search: first filter is {FirstFilter}", "Condition code");
                var referencedPatients = (await Task.WhenAll(Enumerable.Range(0, _numberOfShards.Value).Select(shard => OnShardAsync(shard, async (command, token) =>
                {
                    command.Parameters.Clear();
#pragma warning disable CA2100 // Only model-derived numeric IDs are interpolated.
                    command.CommandText = conditionFirstSql;
#pragma warning restore CA2100
                    command.Parameters.Add("@code", SqlDbType.VarChar, 256).Value = query.Code;
                    var rows = new List<ResourceKeyListRow>();
                    using var reader = await command.ExecuteReaderAsync(token);
                    while (await reader.ReadAsync(token))
                    {
                        rows.Add(new ResourceKeyListRow(reader.GetInt16(0), reader.GetString(1), null));
                    }

                    return rows;
                })))).SelectMany(rows => rows).DistinctBy(row => (row.ResourceTypeId, row.ResourceId)).ToArray();

                if (referencedPatients.Length == 0)
                {
                    return options.CountOnly ? new SqlSearchQueryResult { TotalCount = 0 } : new SqlSearchQueryResult { MatchedResources = new(), IncludedResources = new() };
                }

                matches = (await Task.WhenAll(Enumerable.Range(0, _numberOfShards.Value).Select(shard => OnShardAsync(shard, async (command, token) =>
                {
                    command.Parameters.Clear();
#pragma warning disable CA2100 // Only model-derived numeric IDs are interpolated.
                    command.CommandText = citySecondSql;
#pragma warning restore CA2100
                    command.Parameters.Add("@top", SqlDbType.Int).Value = options.CountOnly ? int.MaxValue : options.MaxItemCount;
                    command.Parameters.Add("@city", SqlDbType.NVarChar, 256).Value = query.City;
                    new ResourceKeyListTableValuedParameterDefinition("@ResourceIds").AddParameter(command.Parameters, referencedPatients);
                    return await ReadKeysAsync(command, false, token);
                })))).SelectMany(rows => rows)
                    .DistinctBy(row => (row.ResourceTypeId, row.ResourceId, row.ResourceSurrogateId))
                    .OrderBy(row => row.ResourceTypeId).ThenBy(row => row.ResourceSurrogateId)
                    .ToArray();
            }
            else
            {
                _logger.LogInformation("Sharded Patient city and Condition search: first filter is {FirstFilter}", "Patient city");
                var candidates = (await Task.WhenAll(Enumerable.Range(0, _numberOfShards.Value).Select(shard => OnShardAsync(shard, async (command, token) =>
                {
                    command.Parameters.Clear();
#pragma warning disable CA2100 // Only model-derived numeric IDs are interpolated.
                    command.CommandText = cityFirstSql;
#pragma warning restore CA2100
                    command.Parameters.Add("@city", SqlDbType.NVarChar, 256).Value = query.City;
                    return await ReadKeysAsync(command, true, token);
                })))).SelectMany(rows => rows).DistinctBy(row => (row.ResourceTypeId, row.ResourceId, row.ResourceSurrogateId)).ToArray();

                if (candidates.Length == 0)
                {
                    return options.CountOnly ? new SqlSearchQueryResult { TotalCount = 0 } : new SqlSearchQueryResult { MatchedResources = new(), IncludedResources = new() };
                }

                matches = (await Task.WhenAll(Enumerable.Range(0, _numberOfShards.Value).Select(shard => OnShardAsync(shard, async (command, token) =>
                {
                    command.Parameters.Clear();
#pragma warning disable CA2100 // Only model-derived numeric IDs are interpolated.
                    command.CommandText = conditionSecondSql;
#pragma warning restore CA2100
                    command.Parameters.Add("@top", SqlDbType.Int).Value = options.CountOnly ? int.MaxValue : options.MaxItemCount;
                    command.Parameters.Add("@code", SqlDbType.VarChar, 256).Value = query.Code;
                    new ResourceDateKeyListTableValuedParameterDefinition("@ResourceIds").AddParameter(command.Parameters, candidates);
                    return await ReadKeysAsync(command, false, token);
                })))).SelectMany(rows => rows)
                    .DistinctBy(row => (row.ResourceTypeId, row.ResourceId, row.ResourceSurrogateId))
                    .OrderBy(row => row.ResourceTypeId).ThenBy(row => row.ResourceSurrogateId)
                    .ToArray();
            }

            if (options.CountOnly)
            {
                return new SqlSearchQueryResult { TotalCount = matches.Length };
            }

            var selected = matches.Take(options.MaxItemCount).ToArray();
            var groups = selected.GroupBy(row => SqlStoreClient.GetResourceIdHash(row.ResourceId) % _numberOfShards.Value);
            var results = await Task.WhenAll(groups.Select(group => OnShardAsync(group.Key, async (command, token) =>
            {
                command.Parameters.Clear();
#pragma warning disable CA2100 // Only model-derived numeric IDs are interpolated.
                command.CommandText = fetchSql;
#pragma warning restore CA2100
                new ResourceDateKeyListTableValuedParameterDefinition("@ResourceIds").AddParameter(command.Parameters, group.ToArray());
                return await ExecuteSearchCommandAsync(command, options, false, false, token);
            })));
            var entries = results.SelectMany(result => result.MatchedResources)
                .OrderBy(entry => entry.Resource.ResourceSurrogateId)
                .ToList();
            if (entries.Count != selected.Length)
            {
                throw new InvalidOperationException("Selected Patient resources could not be retrieved from their hash-assigned shards.");
            }

            return new SqlSearchQueryResult { MatchedResources = entries, IncludedResources = new() };
        }
    }
}
