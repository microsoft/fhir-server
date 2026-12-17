// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using EnsureThat;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Health.Fhir.SqlServer.Features.Schema;
using Microsoft.Health.Fhir.SqlServer.Features.Schema.Model;
using Microsoft.Health.JobManagement;
using Microsoft.Health.SqlServer.Features.Client;
using Microsoft.Health.SqlServer.Features.Schema;
using Microsoft.Health.SqlServer.Features.Storage;
using JobStatus = Microsoft.Health.JobManagement.JobStatus;
using QueueType = Microsoft.Health.Fhir.Core.Features.Operations.QueueType;

namespace Microsoft.Health.Fhir.SqlServer.Features.Storage
{
    public class SqlQueueClient : IQueueClient
    {
        private static CachedParameter<SqlQueueClient> _numberOfShardsParameter;
        private static readonly object _numberOfShardsLocker = new object();
        private readonly SchemaInformation _schemaInformation;
        private readonly ISqlRetryService _sqlRetryService;
        private readonly ISqlRetryService _centralSqlRetryService;
        private readonly ILogger<SqlQueueClient> _logger;
        private readonly SemaphoreSlim _shardIdLock = new SemaphoreSlim(1, 1);
        private int? _currentShardId;

        public SqlQueueClient(SchemaInformation schemaInformation, ISqlRetryService sqlRetryService, ILogger<SqlQueueClient> logger)
        {
            _schemaInformation = EnsureArg.IsNotNull(schemaInformation, nameof(schemaInformation));
            _sqlRetryService = EnsureArg.IsNotNull(sqlRetryService, nameof(sqlRetryService));
            _centralSqlRetryService = _sqlRetryService;
            _logger = EnsureArg.IsNotNull(logger, nameof(logger));
        }

        public SqlQueueClient(ISqlRetryService sqlRetryService, ILogger<SqlQueueClient> logger)
        {
            _sqlRetryService = EnsureArg.IsNotNull(sqlRetryService, nameof(sqlRetryService));
            _centralSqlRetryService = _sqlRetryService;
            _logger = EnsureArg.IsNotNull(logger, nameof(logger));
        }

        private SqlQueueClient(SqlQueueClient source, ISqlRetryService sqlRetryService)
        {
            _schemaInformation = source._schemaInformation;
            _sqlRetryService = sqlRetryService;
            _centralSqlRetryService = source._centralSqlRetryService;
            _logger = source._logger;
        }

        public byte NumberOfShards
        {
            get
            {
                if (_numberOfShardsParameter == null)
                {
                    lock (_numberOfShardsLocker)
                    {
                        _numberOfShardsParameter ??= new CachedParameter<SqlQueueClient>("NumberOfShards", 1, _logger, throwOnFirstReadFailure: true);
                    }
                }

                double count = _numberOfShardsParameter.GetValue(_centralSqlRetryService);
                if (!double.IsFinite(count) || count < 1 || count > byte.MaxValue || count != Math.Truncate(count))
                {
                    throw new InvalidOperationException("NumberOfShards must be an integer between 1 and 255.");
                }

                return (byte)count;
            }
        }

        public bool IsShardedQueue(byte queueType) => queueType == (byte)QueueType.Import;

        public IQueueClient ForShard(int shardId)
        {
            if (shardId < 0 || shardId >= NumberOfShards)
            {
                throw new ArgumentOutOfRangeException(nameof(shardId));
            }

            if (shardId == 0)
            {
                return _sqlRetryService == _centralSqlRetryService ? this : new SqlQueueClient(this, _centralSqlRetryService);
            }

            if (_centralSqlRetryService is not SqlRetryService retryService)
            {
                throw new InvalidOperationException("Shard routing requires SqlRetryService.");
            }

            return new SqlQueueClient(this, retryService.ForShard(shardId));
        }

        public async Task<int> GetCurrentShardIdAsync(CancellationToken cancellationToken)
        {
            await _shardIdLock.WaitAsync(cancellationToken);
            try
            {
                if (_currentShardId.HasValue)
                {
                    return _currentShardId.Value;
                }

                string databaseName = null;
                await _sqlRetryService.ExecuteSql(
                    (connection, token, sqlException) =>
                    {
                        databaseName = connection.Database;
                        return Task.CompletedTask;
                    },
                    _logger,
                    cancellationToken,
                    isReadOnly: true);

                if (string.IsNullOrEmpty(databaseName))
                {
                    throw new InvalidOperationException("The queue database name could not be determined.");
                }

                _currentShardId = databaseName.Length >= 4 && databaseName[^4] == '_' && int.TryParse(databaseName.AsSpan(databaseName.Length - 3), NumberStyles.None, CultureInfo.InvariantCulture, out int shardId)
                    ? shardId
                    : 0;
                return _currentShardId.Value;
            }
            finally
            {
                _shardIdLock.Release();
            }
        }

        public async Task CancelJobByGroupIdAsync(byte queueType, long groupId, CancellationToken cancellationToken)
        {
            using var cmd = new SqlCommand("dbo.PutJobCancelation") { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("@QueueType", queueType);
            cmd.Parameters.AddWithValue("@GroupId", groupId);
            await cmd.ExecuteNonQueryAsync(_sqlRetryService, _logger, cancellationToken);
        }

        public async Task CancelJobByIdAsync(byte queueType, long jobId, CancellationToken cancellationToken)
        {
            using var cmd = new SqlCommand("dbo.PutJobCancelation") { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("@QueueType", queueType);
            cmd.Parameters.AddWithValue("@JobId", jobId);
            await cmd.ExecuteNonQueryAsync(_sqlRetryService, _logger, cancellationToken);
        }

        public virtual async Task CompleteJobAsync(JobInfo jobInfo, bool requestCancellationOnFailure, CancellationToken cancellationToken)
        {
            using var sqlCommand = new SqlCommand() { CommandText = "dbo.PutJobStatus", CommandType = CommandType.StoredProcedure };
            sqlCommand.Parameters.AddWithValue("@QueueType", jobInfo.QueueType);
            sqlCommand.Parameters.AddWithValue("@JobId", jobInfo.Id);
            sqlCommand.Parameters.AddWithValue("@Version", jobInfo.Version);
            sqlCommand.Parameters.AddWithValue("@Failed", jobInfo.Status == JobStatus.Failed);
            sqlCommand.Parameters.AddWithValue("@Data", jobInfo.Data.HasValue ? jobInfo.Data.Value : DBNull.Value);
            sqlCommand.Parameters.AddWithValue("@FinalResult", jobInfo.Result != null ? jobInfo.Result : DBNull.Value);
            sqlCommand.Parameters.AddWithValue("@RequestCancellationOnFailure", requestCancellationOnFailure);

            await _sqlRetryService.ExecuteSql(
                sqlCommand,
                async (cmd, cancel) =>
                {
                    try
                    {
                        await cmd.ExecuteNonQueryAsync(cancel);
                    }
                    catch (SqlException sqlEx)
                    {
                        if (sqlEx.Number == SqlErrorCodes.PreconditionFailed)
                        {
                            throw new JobNotExistException(sqlEx.Message, sqlEx);
                        }

                        throw;
                    }
                },
                _logger,
                null,
                cancellationToken);
        }

        public async Task<IReadOnlyCollection<JobInfo>> DequeueJobsAsync(byte queueType, int numberOfJobsToDequeue, string worker, int heartbeatTimeoutSec, CancellationToken cancellationToken)
        {
            var dequeuedJobs = new List<JobInfo>();

            while (dequeuedJobs.Count < numberOfJobsToDequeue)
            {
                var jobInfo = await DequeueAsync(queueType, worker, heartbeatTimeoutSec, cancellationToken);

                if (jobInfo != null)
                {
                    dequeuedJobs.Add(jobInfo);
                }
                else
                {
                    // No more jobs in queue
                    break;
                }
            }

            return dequeuedJobs;
        }

        public async Task<JobInfo> DequeueAsync(byte queueType, string worker, int heartbeatTimeoutSec, CancellationToken cancellationToken, long? jobId = null, bool checkTimeoutJobsOnly = false)
        {
            using var sqlCommand = new SqlCommand() { CommandText = "dbo.DequeueJob", CommandType = CommandType.StoredProcedure };
            sqlCommand.Parameters.AddWithValue("@QueueType", queueType);
            sqlCommand.Parameters.AddWithValue("@Worker", worker);
            sqlCommand.Parameters.AddWithValue("@HeartbeatTimeoutSec", heartbeatTimeoutSec);
            sqlCommand.Parameters.AddWithValue("@CheckTimeoutJobs", checkTimeoutJobsOnly);
            if (jobId.HasValue)
            {
                sqlCommand.Parameters.AddWithValue("@InputJobId", jobId.Value);
            }

            // Return object
            JobInfo jobInfo = null;

            try
            {
                _logger.LogDebug("Dequeuing next job.");
                var jobInfos = await sqlCommand.ExecuteReaderAsync(_sqlRetryService, JobInfoExtensions.LoadJobInfo, _logger, cancellationToken);
                jobInfo = jobInfos.Count == 0 ? null : jobInfos[0];
                if (jobInfo != null)
                {
                    jobInfo.QueueType = queueType;
                }
            }
            catch (Exception ex) when (ex.IsExecutionTimeout())
            {
                _logger.LogWarning(ex, "SQL timeout when dequeuing new job.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to dequeue new job.");
            }

            return jobInfo;
        }

        public async Task<IReadOnlyList<JobInfo>> EnqueueAsync(byte queueType, string[] definitions, long? groupId, bool forceOneActiveJobGroup, CancellationToken cancellationToken)
        {
            using var sqlCommand = new SqlCommand() { CommandText = "dbo.EnqueueJobs", CommandType = CommandType.StoredProcedure, CommandTimeout = 300 };
            sqlCommand.Parameters.AddWithValue("@QueueType", queueType);
            new StringListTableValuedParameterDefinition("@Definitions").AddParameter(sqlCommand.Parameters, definitions.Select(d => new StringListRow(d)));
            if (groupId.HasValue)
            {
                sqlCommand.Parameters.AddWithValue("@GroupId", groupId.Value);
            }

            sqlCommand.Parameters.AddWithValue("@ForceOneActiveJobGroup", forceOneActiveJobGroup);

            try
            {
                return await sqlCommand.ExecuteReaderAsync(_sqlRetryService, JobInfoExtensions.LoadJobInfo, _logger, cancellationToken);
            }
            catch (SqlException sqlEx) when (forceOneActiveJobGroup && sqlEx.State == 127 && sqlEx.Message.Contains("other active job", StringComparison.OrdinalIgnoreCase))
            {
                throw new JobConflictException(sqlEx.Message);
            }
            catch (SqlException sqlEx) when (sqlEx.State == 127 && sqlEx.Message.Contains("cancel", StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogError(sqlEx, "EnqueueAsync failed due to job orchestrator being cancelled.");
                throw new OperationCanceledException("Job has been cancelled.", sqlEx);
            }
        }

        public async Task<JobInfo> EnqueueWithStatusAsync(byte queueType, long? groupId, string definition, JobStatus jobStatus, string result, DateTime? startDate, CancellationToken cancellationToken)
        {
            using var sqlCommand = new SqlCommand() { CommandText = "dbo.EnqueueJobs", CommandType = CommandType.StoredProcedure, CommandTimeout = 300 };
            sqlCommand.Parameters.AddWithValue("@QueueType", queueType);
            new StringListTableValuedParameterDefinition("@Definitions").AddParameter(sqlCommand.Parameters, [new StringListRow(definition)]);
            if (groupId.HasValue)
            {
                sqlCommand.Parameters.AddWithValue("@GroupId", groupId.Value);
            }

            sqlCommand.Parameters.AddWithValue("@Status", jobStatus);
            if (startDate.HasValue)
            {
                sqlCommand.Parameters.AddWithValue("@StartDate", startDate.Value);
            }

            sqlCommand.Parameters.AddWithValue("@ForceOneActiveJobGroup", false);
            if (result != null)
            {
                sqlCommand.Parameters.AddWithValue("@Result", result);
            }

            return (await sqlCommand.ExecuteReaderAsync(_sqlRetryService, JobInfoExtensions.LoadJobInfo, _logger, cancellationToken))[0];
        }

        public async Task<IReadOnlyList<JobInfo>> GetJobByGroupIdAsync(byte queueType, long groupId, bool returnDefinition, CancellationToken cancellationToken)
        {
            using var sqlCommand = new SqlCommand();
            PopulateGetJobsCommand(sqlCommand, queueType, null, null, groupId, returnDefinition);
            return await sqlCommand.ExecuteReaderAsync(_sqlRetryService, JobInfoExtensions.LoadJobInfo, _logger, cancellationToken, "GetJobByGroupIdAsync failed.");
        }

        public async Task<JobInfo> GetJobByIdAsync(byte queueType, long jobId, bool returnDefinition, CancellationToken cancellationToken)
        {
            using var sqlCommand = new SqlCommand();
            PopulateGetJobsCommand(sqlCommand, queueType, jobId, returnDefinition: returnDefinition);
            var jobs = await sqlCommand.ExecuteReaderAsync(_sqlRetryService, JobInfoExtensions.LoadJobInfo, _logger, cancellationToken, "GetJobByIdAsync failed.");
            return jobs.Count == 0 ? null : jobs[0];
        }

        public async Task<IReadOnlyList<JobInfo>> GetJobsByIdsAsync(byte queueType, long[] jobIds, bool returnDefinition, CancellationToken cancellationToken)
        {
            using var cmd = new SqlCommand();
            PopulateGetJobsCommand(cmd, queueType, jobIds: jobIds, returnDefinition: returnDefinition);
            return await cmd.ExecuteReaderAsync(_sqlRetryService, JobInfoExtensions.LoadJobInfo, _logger, cancellationToken, "GetJobsByIdsAsync failed.");
        }

        public async Task<IReadOnlyList<JobInfo>> GetActiveJobsByQueueTypeAsync(byte queueType, bool returnParentOnly, CancellationToken cancellationToken)
        {
            using var sqlCommand = new SqlCommand();
            PopulateGetActiveJobsCommand(sqlCommand, queueType, returnParentOnly);
            return await sqlCommand.ExecuteReaderAsync(_sqlRetryService, JobInfoExtensions.LoadJobInfo, _logger, cancellationToken, "GetActiveJobByQueueType failed.");
        }

        public bool IsInitialized()
        {
            if (_schemaInformation == null)
            {
                throw new InvalidOperationException("This method cannot be called with schema information = null");
            }

            return _schemaInformation.Current != null && _schemaInformation.Current != 0;
        }

        public async Task ArchiveJobsAsync(byte queueType, CancellationToken cancellationToken)
        {
            using var cmd = new SqlCommand("dbo.ArchiveJobs") { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("@QueueType", queueType);
            await cmd.ExecuteNonQueryAsync(_sqlRetryService, _logger, cancellationToken);
        }

        public async Task<bool> PutJobHeartbeatAsync(JobInfo jobInfo, CancellationToken cancellationToken)
        {
            var cancel = false;
            try
            {
                using var cmd = new SqlCommand("dbo.PutJobHeartbeat") { CommandType = CommandType.StoredProcedure };
                cmd.Parameters.AddWithValue("@QueueType", jobInfo.QueueType);
                cmd.Parameters.AddWithValue("@JobId", jobInfo.Id);
                cmd.Parameters.AddWithValue("@Version", jobInfo.Version);
                var cancelParam = new SqlParameter("@CancelRequested", SqlDbType.Bit) { Direction = ParameterDirection.Output };
                cmd.Parameters.Add(cancelParam);
                await cmd.ExecuteNonQueryAsync(_sqlRetryService, _logger, cancellationToken, disableRetries: true); // this should be fire and forget
                cancel = (bool)cancelParam.Value;
            }
            catch (Exception ex)
            {
                _logger.LogJobWarning(ex, jobInfo, "Failed to put job heartbeat.");
            }

            return cancel;
        }

        private static void PopulateGetJobsCommand(SqlCommand cmd, byte queueType, long? jobId = null, IEnumerable<long> jobIds = null, long? groupId = null, bool? returnDefinition = null)
        {
            cmd.CommandType = CommandType.StoredProcedure;
            cmd.CommandText = "dbo.GetJobs";
            cmd.Parameters.AddWithValue("@QueueType", queueType);
            if (jobId.HasValue)
            {
                cmd.Parameters.AddWithValue("@JobId", jobId.Value);
            }

            if (jobIds != null)
            {
                new BigintListTableValuedParameterDefinition("@JobIds").AddParameter(cmd.Parameters, jobIds.Select(_ => new BigintListRow(_)));
            }

            if (groupId.HasValue)
            {
                cmd.Parameters.AddWithValue("@GroupId", groupId.Value);
            }

            if (returnDefinition.HasValue)
            {
                cmd.Parameters.AddWithValue("@ReturnDefinition", returnDefinition.Value);
            }
        }

        private static void PopulateGetActiveJobsCommand(SqlCommand cmd, byte queueType, bool returnParentOnly)
        {
            cmd.CommandType = CommandType.StoredProcedure;
            cmd.CommandText = "dbo.GetActiveJobs";
            cmd.Parameters.AddWithValue("@QueueType", queueType);
            cmd.Parameters.AddWithValue("@ReturnParentOnly", returnParentOnly);
        }
    }
}
