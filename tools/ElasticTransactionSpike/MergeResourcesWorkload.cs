// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Data;
using System.Text;
using Microsoft.Data.SqlClient;

namespace Microsoft.Health.Internal.Fhir.ElasticTransactionSpike;

/// <summary>
/// Calls the FHIR server's dbo.MergeResources on schema-initialized databases, the way ADR 2611 section 5 describes:
/// MergeResourcesBeginTransaction and MergeResourcesCommitTransaction run outside the distributed transaction
/// (they raise an error when @@trancount > 0), MergeResources runs inside it on the enlisted connection.
/// Each participant writes new Patient rows plus one token search parameter row per resource.
/// Resource ids are "{runKey}.{txnId:N}.{participant}.{i}" so atomicity can be checked per transaction and per run.
/// </summary>
internal sealed class MergeResourcesWorkload : ISpikeWorkload
{
    private const short FallbackPatientTypeId = 103;
    private const short FallbackIdentifierSearchParamId = 1;
    private readonly SpikeOptions _options;
    private readonly SqlConnectionFactory _factory;
    private readonly Dictionary<int, (short TypeId, short SearchParamId)> _ids = [];

    public MergeResourcesWorkload(SpikeOptions options, SqlConnectionFactory factory)
    {
        _options = options;
        _factory = factory;
    }

    public string Name => "merge";

    public async Task InitializeAsync(bool createObjects, CancellationToken cancellationToken)
    {
        foreach (SqlTarget target in _factory.Targets)
        {
            await using SqlConnection connection = await _factory.OpenControlAsync(target, cancellationToken);
            await using var command = new SqlCommand(
                """
                SELECT CASE WHEN OBJECT_ID('dbo.MergeResources') IS NULL THEN 0 ELSE 1 END
                      ,(SELECT max(Version) FROM dbo.SchemaVersion WHERE Status = 'completed')
                      ,(SELECT ResourceTypeId FROM dbo.ResourceType WHERE Name = 'Patient')
                      ,(SELECT SearchParamId FROM dbo.SearchParam WHERE Uri = 'http://hl7.org/fhir/SearchParameter/Patient-identifier')
                """,
                connection);
            try
            {
                await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
                await reader.ReadAsync(cancellationToken);
                if (reader.GetInt32(0) == 0)
                {
                    throw new InvalidOperationException($"{target.Name}: dbo.MergeResources not found. Run 'init-schema' first.");
                }

                // dbo.ResourceType / dbo.SearchParam are normally populated by the FHIR server at startup; the schema has
                // no foreign keys, so constant fallbacks are fine for a spike database.
                short typeId = reader.IsDBNull(2) ? FallbackPatientTypeId : reader.GetInt16(2);
                short searchParamId = reader.IsDBNull(3) ? FallbackIdentifierSearchParamId : reader.GetInt16(3);
                _ids[target.Index] = (typeId, searchParamId);
                SpikeLog.Info($"init merge: {target.Name} schema version={(reader.IsDBNull(1) ? "?" : reader.GetInt32(1))} PatientTypeId={typeId} SearchParamId={searchParamId}");
            }
            catch (SqlException ex)
            {
                throw new InvalidOperationException($"{target.Name}: FHIR schema not found ({ex.Message}). Run 'init-schema' first.", ex);
            }
        }
    }

    public async Task<object> PrepareAsync(SqlTarget target, CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await _factory.OpenControlAsync(target, cancellationToken);
        await using var command = new SqlCommand("dbo.MergeResourcesBeginTransaction", connection) { CommandType = CommandType.StoredProcedure };
        command.Parameters.Add("@Count", SqlDbType.Int).Value = Math.Max(1, _options.RowsPerParticipant);
        SqlParameter transactionId = command.Parameters.Add("@TransactionId", SqlDbType.BigInt);
        transactionId.Direction = ParameterDirection.Output;
        await command.ExecuteNonQueryAsync(cancellationToken);
        return (long)transactionId.Value;
    }

    public async Task ExecuteAsync(SqlConnection connection, SqlTarget target, TxnContext txn, int participant, object state, CancellationToken cancellationToken)
    {
        long transactionId = (long)state;
        (short typeId, short searchParamId) = _ids[target.Index];
        using var resources = new DataTable();
        resources.Columns.Add("ResourceTypeId", typeof(short));
        resources.Columns.Add("ResourceSurrogateId", typeof(long));
        resources.Columns.Add("ResourceId", typeof(string));
        resources.Columns.Add("Version", typeof(int));
        resources.Columns.Add("HasVersionToCompare", typeof(bool));
        resources.Columns.Add("IsDeleted", typeof(bool));
        resources.Columns.Add("IsHistory", typeof(bool));
        resources.Columns.Add("KeepHistory", typeof(bool));
        resources.Columns.Add("RawResource", typeof(byte[]));
        resources.Columns.Add("IsRawResourceMetaSet", typeof(bool));
        resources.Columns.Add("RequestMethod", typeof(string));
        resources.Columns.Add("SearchParamHash", typeof(string));

        using var tokens = new DataTable();
        tokens.Columns.Add("ResourceTypeId", typeof(short));
        tokens.Columns.Add("ResourceSurrogateId", typeof(long));
        tokens.Columns.Add("SearchParamId", typeof(short));
        tokens.Columns.Add("SystemId", typeof(int));
        tokens.Columns.Add("Code", typeof(string));
        tokens.Columns.Add("CodeOverflow", typeof(string));

        for (int i = 0; i < Math.Max(1, _options.RowsPerParticipant); i++)
        {
            string resourceId = $"{txn.RunKey}.{txn.TxnId:N}.{participant}.{i}";
            long surrogateId = transactionId + i;
            string json = $"{{\"resourceType\":\"Patient\",\"id\":\"{resourceId}\",\"text\":\"{new string('x', Math.Max(0, _options.PayloadBytes - 64))}\"}}";
            resources.Rows.Add(typeId, surrogateId, resourceId, 1, true, false, false, true, Encoding.UTF8.GetBytes(json), false, "PUT", null);
            tokens.Rows.Add(typeId, surrogateId, searchParamId, DBNull.Value, resourceId, DBNull.Value);
        }

        await using var command = new SqlCommand("dbo.MergeResources", connection) { CommandType = CommandType.StoredProcedure };
        command.Parameters.Add("@AffectedRows", SqlDbType.Int).Direction = ParameterDirection.Output;
        command.Parameters.Add("@RaiseExceptionOnConflict", SqlDbType.Bit).Value = true;
        command.Parameters.Add("@IsResourceChangeCaptureEnabled", SqlDbType.Bit).Value = false;
        command.Parameters.Add("@TransactionId", SqlDbType.BigInt).Value = transactionId;
        command.Parameters.Add("@SingleTransaction", SqlDbType.Bit).Value = true;
        command.Parameters.Add(new SqlParameter("@Resources", SqlDbType.Structured) { TypeName = "dbo.ResourceList", Value = resources });
        command.Parameters.Add(new SqlParameter("@TokenSearchParams", SqlDbType.Structured) { TypeName = "dbo.TokenSearchParamList", Value = tokens });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task FinalizeAsync(SqlTarget target, object state, bool committed, CancellationToken cancellationToken)
    {
        if (state is not long transactionId)
        {
            return;
        }

        await using SqlConnection connection = await _factory.OpenControlAsync(target, cancellationToken);
        await using var command = new SqlCommand("dbo.MergeResourcesCommitTransaction", connection) { CommandType = CommandType.StoredProcedure };
        command.Parameters.Add("@TransactionId", SqlDbType.BigInt).Value = transactionId;
        command.Parameters.Add("@FailureReason", SqlDbType.VarChar, -1).Value = committed ? DBNull.Value : "elastic transaction spike: distributed transaction aborted";
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<int?> TryCountAsync(SqlTarget target, TxnContext txn, CancellationToken cancellationToken)
    {
        try
        {
            await using SqlConnection connection = await _factory.OpenControlAsync(target, cancellationToken);
            await using var command = new SqlCommand(
                "SET LOCK_TIMEOUT 2000; SELECT count(*) FROM dbo.Resource WITH (READCOMMITTEDLOCK) WHERE ResourceTypeId = @TypeId AND ResourceId LIKE @Prefix",
                connection);
            command.Parameters.Add("@TypeId", SqlDbType.SmallInt).Value = _ids[target.Index].TypeId;
            command.Parameters.Add("@Prefix", SqlDbType.VarChar, 128).Value = $"{txn.RunKey}.{txn.TxnId:N}.%";
            return (int)await command.ExecuteScalarAsync(cancellationToken);
        }
        catch (SqlException ex) when (WorkloadFactory.IsLockTimeout(ex))
        {
            return null;
        }
    }

    public async Task<HashSet<Guid>> TryGetCommittedTxnIdsAsync(SqlTarget target, string runKey, CancellationToken cancellationToken)
    {
        try
        {
            await using SqlConnection connection = await _factory.OpenControlAsync(target, cancellationToken);
            await using var command = new SqlCommand(
                "SET LOCK_TIMEOUT 5000; SELECT DISTINCT substring(ResourceId, 10, 32) FROM dbo.Resource WITH (READCOMMITTEDLOCK) WHERE ResourceTypeId = @TypeId AND ResourceId LIKE @Prefix",
                connection);
            command.Parameters.Add("@TypeId", SqlDbType.SmallInt).Value = _ids[target.Index].TypeId;
            command.Parameters.Add("@Prefix", SqlDbType.VarChar, 128).Value = $"{runKey}.%";
            var result = new HashSet<Guid>();
            await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                result.Add(Guid.ParseExact(reader.GetString(0), "N"));
            }

            return result;
        }
        catch (SqlException ex) when (WorkloadFactory.IsLockTimeout(ex))
        {
            return null;
        }
    }

    public Task<string> CheckLocalInvariantAsync(SqlTarget target, CancellationToken cancellationToken) => Task.FromResult<string>(null);
}
