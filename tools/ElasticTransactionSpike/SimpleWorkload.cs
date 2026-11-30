// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Data;
using Microsoft.Data.SqlClient;

namespace Microsoft.Health.Internal.Fhir.ElasticTransactionSpike;

/// <summary>
/// Representative table pair: every participant inserts a ledger row and increments one counter row.
/// Per database SUM(counter) must equal COUNT(ledger); per transaction the ledger row must exist in all or none of the databases.
/// The hot counter rows create real lock contention, so lock hold time under promotion shows up in throughput.
/// </summary>
internal sealed class SimpleWorkload : ISpikeWorkload
{
    private const string InitSql = """
        IF OBJECT_ID('dbo.SpikeLedger') IS NULL
          CREATE TABLE dbo.SpikeLedger
          (
             TxnId       uniqueidentifier NOT NULL
            ,Participant tinyint          NOT NULL
            ,RunKey      char(8)          NOT NULL
            ,Payload     varbinary(max)   NULL
            ,CreatedAt   datetime2(3)     NOT NULL CONSTRAINT DF_SpikeLedger_CreatedAt DEFAULT sysutcdatetime()
            ,CONSTRAINT PK_SpikeLedger PRIMARY KEY CLUSTERED (TxnId, Participant)
          )
        IF NOT EXISTS (SELECT * FROM sys.indexes WHERE object_id = OBJECT_ID('dbo.SpikeLedger') AND name = 'IX_SpikeLedger_RunKey')
          CREATE INDEX IX_SpikeLedger_RunKey ON dbo.SpikeLedger (RunKey, TxnId)
        IF OBJECT_ID('dbo.SpikeCounter') IS NULL
          CREATE TABLE dbo.SpikeCounter (Id int NOT NULL CONSTRAINT PK_SpikeCounter PRIMARY KEY, Value bigint NOT NULL)
        IF @Reset = 1
        BEGIN
          TRUNCATE TABLE dbo.SpikeLedger
          TRUNCATE TABLE dbo.SpikeCounter
        END
        INSERT INTO dbo.SpikeCounter (Id, Value)
          SELECT n, 0
            FROM (SELECT TOP (@HotKeys) row_number() OVER (ORDER BY (SELECT NULL)) - 1 AS n FROM sys.all_objects A CROSS JOIN sys.all_objects B) S
            WHERE NOT EXISTS (SELECT * FROM dbo.SpikeCounter C WHERE C.Id = S.n)
        """;

    private readonly SpikeOptions _options;
    private readonly SqlConnectionFactory _factory;
    private readonly byte[] _payload;

    public SimpleWorkload(SpikeOptions options, SqlConnectionFactory factory)
    {
        _options = options;
        _factory = factory;
        _payload = new byte[Math.Max(1, options.PayloadBytes)];
        Random.Shared.NextBytes(_payload);
    }

    public string Name => "simple";

    public async Task InitializeAsync(bool createObjects, CancellationToken cancellationToken)
    {
        if (!createObjects)
        {
            return;
        }

        foreach (SqlTarget target in _factory.Targets)
        {
            await using SqlConnection connection = await _factory.OpenControlAsync(target, cancellationToken);
            await using var command = new SqlCommand(InitSql, connection);
            command.Parameters.Add("@Reset", SqlDbType.Bit).Value = _options.Reset;
            command.Parameters.Add("@HotKeys", SqlDbType.Int).Value = Math.Max(1, _options.HotKeys);
            await command.ExecuteNonQueryAsync(cancellationToken);
            SpikeLog.Info($"init simple: {target.Name} ready (hot keys={_options.HotKeys}, reset={_options.Reset})");
        }
    }

    public Task<object> PrepareAsync(SqlTarget target, CancellationToken cancellationToken) => Task.FromResult<object>(null);

    public async Task ExecuteAsync(SqlConnection connection, SqlTarget target, TxnContext txn, int participant, object state, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            INSERT INTO dbo.SpikeLedger (TxnId, Participant, RunKey, Payload) VALUES (@TxnId, @Participant, @RunKey, @Payload)
            UPDATE dbo.SpikeCounter SET Value = Value + 1 WHERE Id = @Key
            """,
            connection);
        command.Parameters.Add("@TxnId", SqlDbType.UniqueIdentifier).Value = txn.TxnId;
        command.Parameters.Add("@Participant", SqlDbType.TinyInt).Value = (byte)participant;
        command.Parameters.Add("@RunKey", SqlDbType.Char, 8).Value = txn.RunKey;
        command.Parameters.Add("@Payload", SqlDbType.VarBinary, -1).Value = _payload;
        command.Parameters.Add("@Key", SqlDbType.Int).Value = Random.Shared.Next(Math.Max(1, _options.HotKeys));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public Task FinalizeAsync(SqlTarget target, object state, bool committed, CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task<int?> TryCountAsync(SqlTarget target, TxnContext txn, CancellationToken cancellationToken)
    {
        try
        {
            await using SqlConnection connection = await _factory.OpenControlAsync(target, cancellationToken);
            await using var command = new SqlCommand("SET LOCK_TIMEOUT 2000; SELECT count(*) FROM dbo.SpikeLedger WITH (READCOMMITTEDLOCK) WHERE TxnId = @TxnId", connection);
            command.Parameters.Add("@TxnId", SqlDbType.UniqueIdentifier).Value = txn.TxnId;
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
            await using var command = new SqlCommand("SET LOCK_TIMEOUT 5000; SELECT DISTINCT TxnId FROM dbo.SpikeLedger WITH (READCOMMITTEDLOCK) WHERE RunKey = @RunKey", connection);
            command.Parameters.Add("@RunKey", SqlDbType.Char, 8).Value = runKey;
            var result = new HashSet<Guid>();
            await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                result.Add(reader.GetGuid(0));
            }

            return result;
        }
        catch (SqlException ex) when (WorkloadFactory.IsLockTimeout(ex))
        {
            return null;
        }
    }

    public async Task<string> CheckLocalInvariantAsync(SqlTarget target, CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await _factory.OpenControlAsync(target, cancellationToken);
        await using var command = new SqlCommand(
            "SET LOCK_TIMEOUT 30000; SELECT (SELECT isnull(sum(Value), 0) FROM dbo.SpikeCounter WITH (READCOMMITTEDLOCK)), (SELECT count_big(*) FROM dbo.SpikeLedger WITH (READCOMMITTEDLOCK))",
            connection);
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        long counterSum = reader.GetInt64(0);
        long ledgerRows = reader.GetInt64(1);
        return counterSum == ledgerRows ? null : $"{target.Name}: SUM(SpikeCounter.Value)={counterSum} but COUNT(SpikeLedger)={ledgerRows}";
    }
}
