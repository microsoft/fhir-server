// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;
using Microsoft.Extensions.Logging;
using Microsoft.Health.Fhir.Scoping;
using Newtonsoft.Json;

namespace Microsoft.Health.JobManagement
{
    public class JobHosting
    {
        private static readonly ActivitySource _jobHostingActivitySource = new ActivitySource(nameof(JobHosting));
        private readonly IQueueClient _queueClient;
        private readonly IJobFactory _jobFactory;
        private readonly IJobMetricFactory _jobMetricFactory;
        private readonly ILogger<JobHosting> _logger;
        private DateTime _lastHeartbeatLog;

        public JobHosting(IQueueClient queueClient, IJobFactory jobFactory, IJobMetricFactory jobMetricFactory, ILogger<JobHosting> logger)
        {
            EnsureArg.IsNotNull(queueClient, nameof(queueClient));
            EnsureArg.IsNotNull(jobFactory, nameof(jobFactory));
            EnsureArg.IsNotNull(jobMetricFactory, nameof(jobMetricFactory));
            EnsureArg.IsNotNull(logger, nameof(logger));

            _queueClient = queueClient;
            _jobFactory = jobFactory;
            _jobMetricFactory = jobMetricFactory;
            _logger = logger;
            RunningJobsTarget = new ConcurrentDictionary<byte, int>();
        }

        public int PollingFrequencyInSeconds { get; set; } = Constants.DefaultPollingFrequencyInSeconds;

        public int JobHeartbeatTimeoutThresholdInSeconds { get; set; } = Constants.DefaultJobHeartbeatTimeoutThresholdInSeconds;

        public double JobHeartbeatIntervalInSeconds { get; set; } = Constants.DefaultJobHeartbeatIntervalInSeconds;

        public ConcurrentDictionary<byte, int> RunningJobsTarget { get; private set; }

        public Task ExecuteAsync(byte queueType, short runningJobCount, string workerName, CancellationTokenSource cancellationTokenSource)
        {
            return ExecuteShardedAsync(queueType, runningJobCount, workerName, cancellationTokenSource, _queueClient);
        }

        private async Task ExecuteShardedAsync(byte queueType, short runningJobCount, string workerName, CancellationTokenSource cancellationTokenSource, IQueueClient shardedQueueClient)
        {
            int numberOfShards = shardedQueueClient.IsShardedQueue(queueType) ? shardedQueueClient.NumberOfShards : 1;
            int startingShard = RandomNumberGenerator.GetInt32(numberOfShards);
            var workersPerShard = new int[numberOfShards];
            for (int worker = 0; worker < runningJobCount; worker++)
            {
                workersPerShard[(startingShard + worker) % numberOfShards]++;
            }

            var shardWorkers = new List<Task>();
            for (int shardId = 0; shardId < numberOfShards; shardId++)
            {
                if (workersPerShard[shardId] == 0)
                {
                    continue;
                }

                var shardQueue = shardedQueueClient.ForShard(shardId);
                int databaseShardId = await shardQueue.GetCurrentShardIdAsync(cancellationTokenSource.Token);
                if (databaseShardId != shardId)
                {
                    throw new InvalidOperationException($"Queue client for shard {shardId} connected to shard {databaseShardId}.");
                }

                shardWorkers.Add(ExecuteQueueAsync(
                    queueType,
                    (short)workersPerShard[shardId],
                    $"{workerName}-{shardId}",
                    cancellationTokenSource,
                    shardQueue,
                    databaseShardId,
                    fixedWorkerTarget: numberOfShards > 1));
            }

            await Task.WhenAll(shardWorkers);
        }

        private async Task ExecuteQueueAsync(byte queueType, short runningJobCount, string workerName, CancellationTokenSource cancellationTokenSource, IQueueClient queueClient, int? shardId, bool fixedWorkerTarget = false)
        {
            _logger.LogInformation("Queue={QueueType}, Shard={ShardId}: job hosting is starting...", queueType, shardId);
            if (!fixedWorkerTarget)
            {
                SetRunningJobsTarget(queueType, runningJobCount);
            }

            _lastHeartbeatLog = DateTime.UtcNow;
            var workers = new List<Task<JobInfo>>();
            var dequeueDelay = true;
            var dequeueTimeoutJobsStopwatch = Stopwatch.StartNew();
            var dequeueTimeoutJobsCounter = 0;
            while (!cancellationTokenSource.Token.IsCancellationRequested)
            {
                int runningJobsTarget = runningJobCount;
                if (!fixedWorkerTarget)
                {
                    RunningJobsTarget.TryGetValue(queueType, out runningJobsTarget);
                }

                while (workers.Count < runningJobsTarget && !cancellationTokenSource.Token.IsCancellationRequested)
                {
                    workers.Add(Task.Run(async () =>
                    {
                        if (dequeueDelay)
                        {
                            var delay = TimeSpan.FromSeconds(((RandomNumberGenerator.GetInt32(20) / 100.0) + 0.9) * PollingFrequencyInSeconds);
                            _logger.LogDebug("Queue={QueueType}, Shard={ShardId}: delaying job execution for {DequeueDelay}.", queueType, shardId, delay);
                            await Task.Delay(delay);
                        }

                        JobInfo job = null;
                        if (queueClient.IsInitialized())
                        {
                            try
                            {
                                _logger.LogDebug("Queue={QueueType}, Shard={ShardId}: dequeuing next job...", queueType, shardId);

                                if (Interlocked.Decrement(ref dequeueTimeoutJobsCounter) >= 0)
                                {
                                    job = await queueClient.DequeueAsync(queueType, workerName, JobHeartbeatTimeoutThresholdInSeconds, cancellationTokenSource.Token, null, true);
                                }

                                job ??= await queueClient.DequeueAsync(queueType, workerName, JobHeartbeatTimeoutThresholdInSeconds, cancellationTokenSource.Token);
                            }
                            catch (Exception ex)
                            {
                                _logger.LogError(ex, "Queue={QueueType}, Shard={ShardId}: failed to dequeue new job.", queueType, shardId);
                            }
                        }

                        if (job != null)
                        {
                            await ExecuteJobWithQueueClientActivityAsync(job, queueClient);
                        }

                        return job;
                    }));

                    _logger.LogDebug("Queue={QueueType}, Shard={ShardId}: total workers = {Workers}.", queueType, shardId, workers.Count);
                }

                try
                {
                    var completed = await Task.WhenAny(workers);
                    workers.Remove(completed);
                    dequeueDelay = await completed == null;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Queue={QueueType}, Shard={ShardId}: job hosting task failed.", queueType, shardId);
                    await cancellationTokenSource.CancelAsync();
                }

                if (dequeueTimeoutJobsStopwatch.Elapsed.TotalSeconds > 600)
                {
                    dequeueTimeoutJobsCounter = runningJobsTarget;
                    dequeueTimeoutJobsStopwatch.Restart();
                }

                if (DateTime.UtcNow - _lastHeartbeatLog > TimeSpan.FromHours(1))
                {
                    _lastHeartbeatLog = DateTime.UtcNow;
                    _logger.LogInformation("Queue={QueueType}, Shard={ShardId}: job hosting is running, total workers = {Workers}.", queueType, shardId, workers.Count);
                }
            }

            try
            {
                await Task.WhenAll(workers.ToArray());
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Queue={QueueType}, Shard={ShardId}: job hosting task failed.", queueType, shardId);
            }
        }

        public void SetRunningJobsTarget(byte queueType, int target)
        {
            if (!RunningJobsTarget.ContainsKey(queueType))
            {
                RunningJobsTarget.TryAdd(queueType, target);
            }
            else
            {
                RunningJobsTarget[queueType] = target;
            }

            _logger.LogInformation("Queue={QueueType}: running jobs target is set to {RunningJobsTarget}.", queueType, target);
        }

        private Task ExecuteJobWithActivityAsync(JobInfo nextJob)
        {
            return ExecuteJobWithQueueClientActivityAsync(nextJob, _queueClient);
        }

        private async Task ExecuteJobWithQueueClientActivityAsync(JobInfo nextJob, IQueueClient queueClient)
        {
            using (Activity activity = _jobHostingActivitySource.StartActivity(_jobHostingActivitySource.Name, ActivityKind.Server))
            {
                if (activity == null)
                {
                    _logger.LogWarning("Failed to start an activity.");
                }

                activity?.SetTag("CreateDate", nextJob.CreateDate);
                activity?.SetTag("HeartbeatDateTime", nextJob.HeartbeatDateTime);
                activity?.SetTag("Id", nextJob.Id);
                activity?.SetTag("QueueType", nextJob.QueueType);
                activity?.SetTag("Version", nextJob.Version);

                _logger.LogJobInformation(nextJob, "Job dequeued.");
                await ExecuteJobWithQueueClientAsync(nextJob, queueClient);

                switch (nextJob.Status)
                {
                    case JobStatus.Completed:
                        activity?.SetStatus(ActivityStatusCode.Ok);
                        break;
                    case JobStatus.Failed:
                    case JobStatus.Cancelled:
                    case JobStatus.CancelledByUser:
                        activity?.SetStatus(ActivityStatusCode.Error);
                        break;
                }
            }
        }

        private Task ExecuteJobAsync(JobInfo jobInfo)
        {
            return ExecuteJobWithQueueClientAsync(jobInfo, _queueClient);
        }

        private async Task ExecuteJobWithQueueClientAsync(JobInfo jobInfo, IQueueClient queueClient)
        {
            EnsureArg.IsNotNull(jobInfo, nameof(jobInfo));
            using var jobCancellationToken = new CancellationTokenSource();

            using IScoped<IJob> job = _jobFactory.Create(jobInfo);

            // jobMetric can be null if the job type is not registered in the JobMetricFactory.
            // Not all types of jobs emit metrics to avoid duplicates.
            IJobMetric jobMetric = _jobMetricFactory.Create(jobInfo);

            if (job?.Value == null)
            {
                _logger.LogJobWarning(jobInfo, "Not supported job type.", jobInfo.Id);
                return;
            }

            try
            {
                _logger.LogJobInformation(jobInfo, "Job starting.", jobInfo.Id, jobInfo.QueueType);

                if (jobInfo.CancelRequested)
                {
                    // For cancelled job, try to execute it for potential cleanup.
                    await jobCancellationToken.CancelAsync();
                }

                Task<string> runningJob = ExecuteJobWithHeartbeatsAsync(
                                    queueClient,
                                    jobInfo.QueueType,
                                    jobInfo.Id,
                                    jobInfo.Version,
                                    cancellationSource => job.Value.ExecuteAsync(jobInfo, queueClient, cancellationSource.Token),
                                    TimeSpan.FromSeconds(JobHeartbeatIntervalInSeconds),
                                    jobCancellationToken);

                jobInfo.Result = await runningJob;
            }
            catch (JobExecutionException ex)
            {
                if (ex.IsCustomerCaused)
                {
                    _logger.LogJobWarning(ex, jobInfo, "Job failed due to customer caused issue.", jobInfo.Id, jobInfo.GroupId, jobInfo.QueueType);
                }
                else
                {
                    _logger.LogJobError(ex, jobInfo, "Job failed.", jobInfo.Id, jobInfo.GroupId, jobInfo.QueueType);
                    jobMetric?.EmitFailure(nameof(JobExecutionException));
                }

                jobInfo.Result = JsonConvert.SerializeObject(ex.Error);
                jobInfo.Status = JobStatus.Failed;

                try
                {
                    await queueClient.CompleteJobAsync(jobInfo, true, CancellationToken.None);
                }
                catch (Exception completeEx)
                {
                    _logger.LogJobError(completeEx, jobInfo, "Job failed to complete.", jobInfo.Id, jobInfo.GroupId, jobInfo.QueueType);
                }

                return;
            }
            catch (JobExecutionSoftFailureException ex)
            {
                if (ex.IsCustomerCaused)
                {
                    _logger.LogJobWarning(ex, jobInfo, "Job soft failed due to customer caused issue.", jobInfo.Id, jobInfo.GroupId, jobInfo.QueueType);
                }
                else
                {
                    _logger.LogJobError(ex, jobInfo, "Job soft failed.", jobInfo.Id, jobInfo.GroupId, jobInfo.QueueType);
                    jobMetric?.EmitFailure(nameof(JobExecutionSoftFailureException));
                }

                jobInfo.Result = JsonConvert.SerializeObject(ex.Error);
                jobInfo.Status = JobStatus.Failed;

                try
                {
                    await queueClient.CompleteJobAsync(jobInfo, false, CancellationToken.None);
                }
                catch (Exception completeEx)
                {
                    _logger.LogJobError(completeEx, jobInfo, "Job failed to complete on soft job failure.", jobInfo.Id, jobInfo.GroupId, jobInfo.QueueType);
                }

                return;
            }
            catch (OperationCanceledException ex)
            {
                _logger.LogJobWarning(ex, jobInfo, "Job canceled due to unhandled cancellation exception.", jobInfo.Id, jobInfo.GroupId, jobInfo.QueueType);
                jobInfo.Status = JobStatus.Cancelled;

                try
                {
                    await queueClient.CompleteJobAsync(jobInfo, true, CancellationToken.None);
                }
                catch (Exception completeEx)
                {
                    _logger.LogJobError(completeEx, jobInfo, "Job failed to complete.", jobInfo.Id, jobInfo.GroupId, jobInfo.QueueType);
                }

                return;
            }
            catch (Exception ex)
            {
                _logger.LogJobError(ex, jobInfo, "Job failed with generic exception.", jobInfo.Id, jobInfo.GroupId, jobInfo.QueueType);

                object error = new { message = ex.Message, stackTrace = ex.StackTrace };
                jobInfo.Result = JsonConvert.SerializeObject(error);
                jobInfo.Status = JobStatus.Failed;
                jobMetric?.EmitFailure(ex.GetType().Name);

                try
                {
                    await queueClient.CompleteJobAsync(jobInfo, true, CancellationToken.None);
                }
                catch (Exception completeEx)
                {
                    _logger.LogJobError(completeEx, jobInfo, "Job failed to complete.", jobInfo.Id, jobInfo.GroupId, jobInfo.QueueType);
                }

                return;
            }

            try
            {
                jobInfo.Status = JobStatus.Completed;
                await queueClient.CompleteJobAsync(jobInfo, true, CancellationToken.None);
                _logger.LogJobInformation(jobInfo, "Job completed.", jobInfo.Id, jobInfo.GroupId, jobInfo.QueueType);
                jobMetric?.EmitSuccess();
            }
            catch (Exception completeEx)
            {
                _logger.LogJobError(completeEx, jobInfo, "Job failed to complete.", jobInfo.Id, jobInfo.GroupId, jobInfo.QueueType);
            }
        }

        public static async Task<string> ExecuteJobWithHeartbeatsAsync(IQueueClient queueClient, byte queueType, long jobId, long version, Func<CancellationTokenSource, Task<string>> action, TimeSpan heartbeatPeriod, CancellationTokenSource cancellationTokenSource)
        {
            EnsureArg.IsNotNull(queueClient, nameof(queueClient));
            EnsureArg.IsNotNull(action, nameof(action));

            var jobInfo = new JobInfo { QueueType = queueType, Id = jobId, Version = version }; // not other data points

            // WARNING: Avoid using 'async' lambda when delegate type returns 'void'
            await using (new Timer(async _ => await PutJobHeartbeatAsync(queueClient, jobInfo, cancellationTokenSource), null, TimeSpan.FromSeconds(RandomNumberGenerator.GetInt32(100) / 100.0 * heartbeatPeriod.TotalSeconds), heartbeatPeriod))
            {
                return await action(cancellationTokenSource);
            }
        }

        private static async Task PutJobHeartbeatAsync(IQueueClient queueClient, JobInfo jobInfo, CancellationTokenSource cancellationTokenSource)
        {
            try // this try/catch is redundant with try/catch in queueClient.PutJobHeartbeatAsync, but it is extra guarantee
            {
                var cancel = await queueClient.PutJobHeartbeatAsync(jobInfo, cancellationTokenSource.Token);
                if (cancel)
                {
                    await cancellationTokenSource.CancelAsync();
                }
            }
            catch
            {
                // do nothing
            }
        }
    }
}
