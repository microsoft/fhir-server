// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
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
        private readonly IJobPartitionProvider _partitionProvider;
        private DateTime _lastHeartbeatLog;

        public JobHosting(IQueueClient queueClient, IJobFactory jobFactory, IJobMetricFactory jobMetricFactory, ILogger<JobHosting> logger, IJobPartitionProvider partitionProvider)
        {
            EnsureArg.IsNotNull(queueClient, nameof(queueClient));
            EnsureArg.IsNotNull(jobFactory, nameof(jobFactory));
            EnsureArg.IsNotNull(jobMetricFactory, nameof(jobMetricFactory));
            EnsureArg.IsNotNull(logger, nameof(logger));
            EnsureArg.IsNotNull(partitionProvider, nameof(partitionProvider));

            _queueClient = queueClient;
            _jobFactory = jobFactory;
            _jobMetricFactory = jobMetricFactory;
            _logger = logger;
            _partitionProvider = partitionProvider;
            RunningJobsTarget = new ConcurrentDictionary<byte, int>();
        }

        public int PollingFrequencyInSeconds { get; set; } = Constants.DefaultPollingFrequencyInSeconds;

        public int JobHeartbeatTimeoutThresholdInSeconds { get; set; } = Constants.DefaultJobHeartbeatTimeoutThresholdInSeconds;

        public double JobHeartbeatIntervalInSeconds { get; set; } = Constants.DefaultJobHeartbeatIntervalInSeconds;

        /// <summary>Cancellation timeout for a partition's dequeue attempt.</summary>
        public TimeSpan DequeueTimeout { get; set; } = TimeSpan.FromSeconds(10);

        /// <summary>Interval between prioritizing timed-out jobs in each partition.</summary>
        public TimeSpan TimeoutJobRecoveryInterval { get; set; } = TimeSpan.FromMinutes(10);

        /// <summary>Identifies dequeued jobs that do not consume a running-job slot.</summary>
        public Func<JobInfo, bool> IsSlotExempt { get; set; }

        public ConcurrentDictionary<byte, int> RunningJobsTarget { get; private set; }

        /// <summary>Hosts one queue type with a shared job limit across its configured partitions.</summary>
        /// <remarks>
        /// Each freed slot polls after its last job's partition, wrapping past empty or unavailable partitions.
        /// A full empty sweep uses the polling delay before retrying. Unpartitioned services poll their default queue.
        /// Exempt jobs remain tracked through completion, but release their slot immediately after dequeue.
        /// </remarks>
        public async Task ExecuteAsync(byte queueType, short runningJobCount, string workerName, CancellationTokenSource cancellationTokenSource)
        {
            _logger.LogInformation("Queue={QueueType}: job hosting is starting...", queueType);
            SetRunningJobsTarget(queueType, runningJobCount); // this happens only once according to our current logic
            _lastHeartbeatLog = DateTime.UtcNow;
            IReadOnlyList<string> partitions = _partitionProvider.PartitionIds;
            if (partitions.Count == 0)
            {
                throw new InvalidOperationException("Job hosting requires at least one partition.");
            }

            var workers = new List<Worker>();
            var nextPartition = 0;
            var dequeueDelay = true;
            var pollingStopwatch = Stopwatch.StartNew();
            var partitionStateLock = new object();
            var recoveryDue = new TimeSpan[partitions.Count];
            var recoveryRemaining = new int[partitions.Count];
            var retryAfter = new TimeSpan[partitions.Count];
            Array.Fill(recoveryDue, TimeoutJobRecoveryInterval);

            try
            {
                while (!cancellationTokenSource.Token.IsCancellationRequested)
                {
                    RunningJobsTarget.TryGetValue(queueType, out var runningJobsTarget);
                    bool delayDequeue = dequeueDelay;

                    while (workers.Count(worker => !worker.IsSlotExempt) < runningJobsTarget && !cancellationTokenSource.Token.IsCancellationRequested)
                    {
                        int startingPartition = nextPartition;
                        bool isSlotExempt = false;
                        Task jobExecution = Task.CompletedTask;
                        JobInfo job = null;

                        //// wait
                        if (delayDequeue)
                        {
                            var delay = TimeSpan.FromSeconds(((RandomNumberGenerator.GetInt32(20) / 100.0) + 0.9) * PollingFrequencyInSeconds); // random delay to avoid convoys
                            _logger.LogDebug("Queue={QueueType}: delaying job execution for {DequeueDelay}.", queueType, delay);
                            await Task.Delay(delay, cancellationTokenSource.Token);
                            delayDequeue = false;
                        }

                        for (int offset = 0; offset < partitions.Count && !cancellationTokenSource.IsCancellationRequested; offset++)
                        {
                            int partitionIndex = (startingPartition + offset) % partitions.Count;
                            nextPartition = (nextPartition + 1) % partitions.Count;
                            string partitionId = partitions[partitionIndex];
                            bool checkTimeoutJobs;
                            TimeSpan recoveryCycle;
                            lock (partitionStateLock)
                            {
                                TimeSpan now = pollingStopwatch.Elapsed;
                                if (now < retryAfter[partitionIndex])
                                {
                                    continue;
                                }

                                if (now >= recoveryDue[partitionIndex])
                                {
                                    recoveryRemaining[partitionIndex] = runningJobsTarget;
                                    recoveryDue[partitionIndex] = now + TimeoutJobRecoveryInterval;
                                }

                                checkTimeoutJobs = recoveryRemaining[partitionIndex] > 0;
                                if (checkTimeoutJobs)
                                {
                                    recoveryRemaining[partitionIndex]--;
                                }

                                recoveryCycle = recoveryDue[partitionIndex];
                            }

                            using IDisposable partitionScope = _partitionProvider.BeginScope(partitionId);
                            {
                                bool recoveryCheckPending = checkTimeoutJobs;
                                try
                                {
                                    if (_queueClient.IsInitialized())
                                    {
                                        _logger.LogDebug("Queue={QueueType}, Partition={PartitionId}: dequeuing next job...", queueType, partitionId);

                                        using var dequeueCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationTokenSource.Token);
                                        dequeueCancellation.CancelAfter(DequeueTimeout);
                                        if (checkTimeoutJobs)
                                        {
                                            job = await _queueClient.DequeueAsync(queueType, workerName, JobHeartbeatTimeoutThresholdInSeconds, dequeueCancellation.Token, null, true);
                                            recoveryCheckPending = false;
                                        }

                                        job ??= await _queueClient.DequeueAsync(queueType, workerName, JobHeartbeatTimeoutThresholdInSeconds, dequeueCancellation.Token);
                                    }
                                }
                                catch (OperationCanceledException) when (cancellationTokenSource.IsCancellationRequested)
                                {
                                    break;
                                }
                                catch (Exception ex)
                                {
                                    _logger.LogError(ex, "Queue={QueueType}, Partition={PartitionId}: failed to dequeue new job.", queueType, partitionId);
                                    if (partitions.Count > 1)
                                    {
                                        lock (partitionStateLock)
                                        {
                                            retryAfter[partitionIndex] = pollingStopwatch.Elapsed + TimeSpan.FromSeconds(10);
                                        }
                                    }
                                }
                                finally
                                {
                                    if (recoveryCheckPending)
                                    {
                                        lock (partitionStateLock)
                                        {
                                            if (recoveryDue[partitionIndex] == recoveryCycle)
                                            {
                                                recoveryRemaining[partitionIndex]++;
                                            }
                                        }
                                    }
                                }

                                if (job != null)
                                {
                                    job.PartitionId = partitionId;
                                    isSlotExempt = IsSlotExempt?.Invoke(job) ?? false;

                                    jobExecution = ExecuteJobWithActivityAsync(job);
                                    break;
                                }
                            }
                        }

                        workers.Add(new Worker(jobExecution, job, nextPartition, isSlotExempt));

                        _logger.LogDebug("Queue={QueueType}: total workers = {Workers}.", queueType, workers.Count);
                    }

                    try
                    {
                        Task completed = await Task.WhenAny(workers.Select(worker => worker.JobExecution));
                        Worker worker = workers.First(item => item.JobExecution == completed);

                        workers.Remove(worker);
                        await completed;

                        nextPartition = worker.NextPartition;
                        dequeueDelay = worker.Job == null; // no job info == all partitions were empty
                    }
                    catch (OperationCanceledException) when (cancellationTokenSource.IsCancellationRequested)
                    {
                        _logger.LogDebug("Queue={QueueType}: job hosting task canceled during shutdown.", queueType);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Queue={QueueType}: job hosting task failed.", queueType);
                        await cancellationTokenSource.CancelAsync();
                    }

                    if (DateTime.UtcNow - _lastHeartbeatLog > TimeSpan.FromHours(1))
                    {
                        _lastHeartbeatLog = DateTime.UtcNow;
                        _logger.LogInformation("Queue={QueueType}: job hosting is running, total workers = {Workers}.", queueType, workers.Count);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationTokenSource.IsCancellationRequested)
            {
                _logger.LogDebug("Queue={QueueType}: job hosting workers canceled during shutdown.", queueType);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Queue={QueueType}: job hosting task failed.", queueType);
                await cancellationTokenSource.CancelAsync();
            }
            finally
            {
                try
                {
                    await Task.WhenAll(workers.Select(worker => worker.JobExecution));
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Queue={QueueType}: a job hosting worker failed during shutdown.", queueType);
                }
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

        private async Task ExecuteJobWithActivityAsync(JobInfo nextJob)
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
                activity?.SetTag("PartitionId", nextJob.PartitionId);
                activity?.SetTag("Version", nextJob.Version);

                _logger.LogJobInformation(nextJob, "Job dequeued.");
                await ExecuteJobAsync(nextJob);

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

        private async Task ExecuteJobAsync(JobInfo jobInfo)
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
                                    _queueClient,
                                    jobInfo.QueueType,
                                    jobInfo.Id,
                                    jobInfo.Version,
                                    cancellationSource => job.Value.ExecuteAsync(jobInfo, cancellationSource.Token),
                                    TimeSpan.FromSeconds(JobHeartbeatIntervalInSeconds),
                                    jobCancellationToken,
                                    jobInfo.PartitionId);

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
                    await _queueClient.CompleteJobAsync(jobInfo, true, CancellationToken.None);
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
                    await _queueClient.CompleteJobAsync(jobInfo, false, CancellationToken.None);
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
                    await _queueClient.CompleteJobAsync(jobInfo, true, CancellationToken.None);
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
                    await _queueClient.CompleteJobAsync(jobInfo, true, CancellationToken.None);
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
                await _queueClient.CompleteJobAsync(jobInfo, true, CancellationToken.None);
                _logger.LogJobInformation(jobInfo, "Job completed.", jobInfo.Id, jobInfo.GroupId, jobInfo.QueueType);
                jobMetric?.EmitSuccess();
            }
            catch (Exception completeEx)
            {
                _logger.LogJobError(completeEx, jobInfo, "Job failed to complete.", jobInfo.Id, jobInfo.GroupId, jobInfo.QueueType);
            }
        }

        public static async Task<string> ExecuteJobWithHeartbeatsAsync(IQueueClient queueClient, byte queueType, long jobId, long version, Func<CancellationTokenSource, Task<string>> action, TimeSpan heartbeatPeriod, CancellationTokenSource cancellationTokenSource, string partitionId = null)
        {
            EnsureArg.IsNotNull(queueClient, nameof(queueClient));
            EnsureArg.IsNotNull(action, nameof(action));

            var jobInfo = new JobInfo { QueueType = queueType, Id = jobId, Version = version, PartitionId = partitionId };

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

        private sealed class Worker(Task jobExecution, JobInfo job, int nextPartition, bool isSlotExempt)
        {
            public Task JobExecution { get; } = jobExecution;

            public JobInfo Job { get; } = job;

            public int NextPartition { get; } = nextPartition;

            public bool IsSlotExempt { get; } = isSlotExempt;
        }
    }
}
