// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Health.Extensions.DependencyInjection;
using Microsoft.Health.Fhir.Api.Features.BackgroundJobService;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Features.Operations;
using Microsoft.Health.Fhir.Core.Messages.Search;
using Microsoft.Health.Fhir.Scoping;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using Newtonsoft.Json;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.JobManagement.UnitTests
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.AnonymizedExport)]
    [Trait(Traits.Category, Categories.BackgroundJobs)]
    public class JobHostingTests
    {
        private ILogger<JobHosting> _logger;
        private readonly IJobPartitionProvider _unpartitioned = new TestJobPartitionProvider(new string[] { null });

        public JobHostingTests()
        {
            _logger = Substitute.For<ILogger<JobHosting>>();
        }

        [Fact]
        public void GivenNoPartitionProvider_WhenConstructingHost_ThenItIsRejected()
        {
            Assert.Throws<ArgumentNullException>(() => new JobHosting(
                Substitute.For<IQueueClient>(),
                new TestJobFactory(_ => new TestJob(_ => Task.FromResult("done"))),
                new TestJobMetricFactory(),
                _logger,
                null));
        }

        [Fact]
        public async Task GivenAJobFactoryFailure_WhenAWorkerCompletes_ThenTheHostStops()
        {
            // Arrange
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var queue = Substitute.For<IQueueClient>();
            queue.IsInitialized().Returns(true);
            int calls = 0;
            queue.DequeueAsync(0, "test", Arg.Any<int>(), Arg.Any<CancellationToken>(), null, false)
                .Returns(_ => Task.FromResult(Interlocked.Increment(ref calls) == 1 ? new JobInfo() : null));
            var factory = new TestJobFactory(_ => throw new InvalidOperationException("Job factory failed."));
            var host = new JobHosting(queue, factory, new TestJobMetricFactory(), _logger, _unpartitioned)
            {
                PollingFrequencyInSeconds = 1,
            };

            // Act
            Task running = host.ExecuteAsync(0, 1, "test", cancellation);
            try
            {
                await running.WaitAsync(TimeSpan.FromSeconds(3));
                Assert.True(cancellation.IsCancellationRequested);
            }
            finally
            {
                cancellation.Cancel();
                await running;
            }
        }

        [Fact]
        public async Task GivenAnExemptJobRunning_WhenShutdownInterruptsPolling_ThenTheHostWaitsForTheJob()
        {
            // Arrange
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var jobStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var shutdownObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseJob = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _logger.When(logger => logger.Log(
                LogLevel.Debug,
                Arg.Any<EventId>(),
                Arg.Is<object>(state => state.ToString().Contains("delaying job execution", StringComparison.Ordinal)),
                null,
                Arg.Any<Func<object, Exception, string>>()))
                .Do(_ =>
                {
                    if (jobStarted.Task.IsCompleted)
                    {
                        cancellation.Cancel();
                    }
                });
            _logger.When(logger => logger.Log(
                LogLevel.Debug,
                Arg.Any<EventId>(),
                Arg.Is<object>(state => state.ToString().Contains("job hosting workers canceled during shutdown", StringComparison.Ordinal)),
                null,
                Arg.Any<Func<object, Exception, string>>()))
                .Do(_ => shutdownObserved.TrySetResult());
            int calls = 0;
            var queue = Substitute.For<IQueueClient>();
            queue.IsInitialized().Returns(true);
            queue.DequeueAsync(0, "test", Arg.Any<int>(), Arg.Any<CancellationToken>(), null, false)
                .Returns(_ =>
                {
                    if (Interlocked.Increment(ref calls) == 1)
                    {
                        return Task.FromResult(new JobInfo());
                    }

                    return Task.FromResult<JobInfo>(null);
                });
            var factory = new TestJobFactory(_ => new TestJob(async _ =>
            {
                jobStarted.TrySetResult();
                await releaseJob.Task;
                return "done";
            }));
            var host = new JobHosting(queue, factory, new TestJobMetricFactory(), _logger, _unpartitioned)
            {
                PollingFrequencyInSeconds = 1,
                IsSlotExempt = _ => true,
            };

            // Act
            Task running = host.ExecuteAsync(0, 1, "test", cancellation);
            try
            {
                await Task.WhenAll(jobStarted.Task, shutdownObserved.Task).WaitAsync(TimeSpan.FromSeconds(4));
                Assert.False(running.IsCompleted);
            }
            finally
            {
                cancellation.Cancel();
                releaseJob.TrySetResult();
                await running;
            }
        }

        [Fact]
        public async Task GivenReindexHosting_WhenOrchestratorWaits_ThenProcessingCanStart()
        {
            // Arrange
            var processingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseOrchestrator = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var jobs = new ConcurrentQueue<JobInfo>(new[]
            {
                new JobInfo { Definition = JsonConvert.SerializeObject(new { TypeId = (int)JobType.ReindexOrchestrator }) },
                new JobInfo { Definition = JsonConvert.SerializeObject(new { TypeId = (int)JobType.ReindexProcessing }) },
            });
            var queue = Substitute.For<IQueueClient>();
            queue.IsInitialized().Returns(true);
            queue.DequeueAsync((byte)QueueType.Reindex, Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>(), null, false)
                .Returns(_ => Task.FromResult(jobs.TryDequeue(out var job) ? job : null));
            var factory = new TestJobFactory(info => new TestJob(async _ =>
            {
                if (info.GetJobTypeId() == (int)JobType.ReindexOrchestrator)
                {
                    await releaseOrchestrator.Task;
                }
                else
                {
                    processingStarted.TrySetResult();
                }

                return "done";
            }));
            var host = new JobHosting(queue, factory, new TestJobMetricFactory(), _logger, _unpartitioned);
            var scope = Substitute.For<IScoped<JobHosting>>();
            scope.Value.Returns(host);
            var hostFactory = Substitute.For<IScopeProvider<JobHosting>>();
            hostFactory.Invoke().Returns(scope);
            using var service = new HostingBackgroundService(
                hostFactory,
                Options.Create(new TaskHostingConfiguration { PollingFrequencyInSeconds = 0 }),
                Options.Create(new OperationsConfiguration { Reindex = new ReindexJobConfiguration { Enabled = true, MaxRunningTaskCount = 1 } }),
                Substitute.For<ILogger<HostingBackgroundService>>());

            // Act
            await service.HandleAsync(new SearchParametersInitializedNotification(), CancellationToken.None);
            await service.StartAsync(CancellationToken.None);
            try
            {
                await processingStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            }
            finally
            {
                releaseOrchestrator.TrySetResult();
                await service.StopAsync(CancellationToken.None);
            }

            // Assert
            Assert.True(processingStarted.Task.IsCompletedSuccessfully);
        }

        [Fact]
        public async Task GivenOrchestratorsInMultiplePartitions_WhenTheyWaitForProcessing_ThenProcessingCanUseTheSlot()
        {
            // Arrange
            var partitions = new TestJobPartitionProvider("a", "b");
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var orchestratorsStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var processingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseOrchestrators = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseProcessing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var queues = new Dictionary<string, ConcurrentQueue<JobInfo>>
            {
                ["a"] = new ConcurrentQueue<JobInfo>(new[] { new JobInfo { Definition = "orchestrator" }, new JobInfo { Definition = "processing" } }),
                ["b"] = new ConcurrentQueue<JobInfo>(new[] { new JobInfo { Definition = "orchestrator" } }),
            };
            int runningOrchestrators = 0;
            var queue = Substitute.For<IQueueClient>();
            queue.IsInitialized().Returns(true);
            queue.DequeueAsync(0, "test", Arg.Any<int>(), Arg.Any<CancellationToken>(), null, false)
                .Returns(_ => Task.FromResult(queues[partitions.Current].TryDequeue(out var job) ? job : null));
            var factory = new TestJobFactory(info => new TestJob(async _ =>
            {
                if (info.Definition == "orchestrator")
                {
                    if (Interlocked.Increment(ref runningOrchestrators) == 2)
                    {
                        orchestratorsStarted.TrySetResult();
                    }

                    await releaseOrchestrators.Task;
                }
                else
                {
                    processingStarted.TrySetResult();
                    await releaseProcessing.Task;
                }

                return "done";
            }));
            var host = new JobHosting(queue, factory, new TestJobMetricFactory(), _logger, partitions)
            {
                PollingFrequencyInSeconds = 0,
                IsSlotExempt = job => job.Definition == "orchestrator",
            };

            // Act
            Task running = host.ExecuteAsync(0, 1, "test", cancellation);
            try
            {
                await Task.WhenAll(orchestratorsStarted.Task, processingStarted.Task).WaitAsync(TimeSpan.FromSeconds(3));
                releaseProcessing.TrySetResult();
                cancellation.Cancel();
                await Task.Delay(100);
                Assert.False(running.IsCompleted);
            }
            finally
            {
                cancellation.Cancel();
                releaseOrchestrators.TrySetResult();
                releaseProcessing.TrySetResult();
                await running;
            }

            // Assert
            Assert.Equal(2, runningOrchestrators);
            Assert.True(processingStarted.Task.IsCompletedSuccessfully);
        }

        [Fact]
        public async Task GivenAnExemptJobCompletes_WhenProcessingOccupiesTheSlot_ThenAnotherProcessingJobWaits()
        {
            // Arrange
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var firstProcessingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondProcessingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var orchestratorCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseOrchestrator = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFirstProcessing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var jobs = new ConcurrentQueue<JobInfo>(new[]
            {
                new JobInfo { Id = 1, Definition = "orchestrator" },
                new JobInfo { Id = 2, Definition = "processing" },
                new JobInfo { Id = 3, Definition = "processing" },
            });
            var queue = Substitute.For<IQueueClient>();
            queue.IsInitialized().Returns(true);
            queue.DequeueAsync(0, "test", Arg.Any<int>(), Arg.Any<CancellationToken>(), null, false)
                .Returns(_ => Task.FromResult(jobs.TryDequeue(out var job) ? job : null));
            queue.CompleteJobAsync(Arg.Any<JobInfo>(), true, Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    if (call.Arg<JobInfo>().Id == 1)
                    {
                        orchestratorCompleted.TrySetResult();
                    }

                    return Task.CompletedTask;
                });
            var factory = new TestJobFactory(info => new TestJob(async _ =>
            {
                if (info.Id == 1)
                {
                    await releaseOrchestrator.Task;
                }
                else if (info.Id == 2)
                {
                    firstProcessingStarted.TrySetResult();
                    await releaseFirstProcessing.Task;
                }
                else
                {
                    secondProcessingStarted.TrySetResult();
                }

                return "done";
            }));
            var host = new JobHosting(queue, factory, new TestJobMetricFactory(), _logger, _unpartitioned)
            {
                PollingFrequencyInSeconds = 0,
                IsSlotExempt = job => job.Definition == "orchestrator",
            };

            // Act
            Task running = host.ExecuteAsync(0, 1, "test", cancellation);
            try
            {
                await firstProcessingStarted.Task.WaitAsync(TimeSpan.FromSeconds(3000));
                releaseOrchestrator.TrySetResult();
                await orchestratorCompleted.Task.WaitAsync(TimeSpan.FromSeconds(3));
                await Task.Delay(100);
                Assert.False(secondProcessingStarted.Task.IsCompleted);

                releaseFirstProcessing.TrySetResult();
                await secondProcessingStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            }
            finally
            {
                cancellation.Cancel();
                releaseOrchestrator.TrySetResult();
                releaseFirstProcessing.TrySetResult();
                await running;
            }

            // Assert
            Assert.True(secondProcessingStarted.Task.IsCompletedSuccessfully);
        }

        [Fact]
        public async Task GivenAStuckPartition_WhenDequeueTimesOut_ThenItIsCancelledBeforePollingAnotherPartition()
        {
            var partitions = new TestJobPartitionProvider("a", "b");
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bool stoppedBeforeNextPartition = false;
            var queue = Substitute.For<IQueueClient>();
            queue.IsInitialized().Returns(true);
            queue.DequeueAsync(0, "test", Arg.Any<int>(), Arg.Any<CancellationToken>(), null, false)
                .Returns(async call =>
                {
                    if (partitions.Current == "a")
                    {
                        try
                        {
                            await Task.Delay(Timeout.InfiniteTimeSpan, call.Arg<CancellationToken>());
                        }
                        finally
                        {
                            stopped.TrySetResult();
                        }
                    }

                    stoppedBeforeNextPartition = stopped.Task.IsCompleted;
                    return new JobInfo();
                });
            var factory = new TestJobFactory(_ => new TestJob(_ =>
            {
                cancellation.Cancel();
                return Task.FromResult("done");
            }));
            var host = new JobHosting(queue, factory, new TestJobMetricFactory(), _logger, partitions)
            {
                PollingFrequencyInSeconds = 0,
                DequeueTimeout = TimeSpan.FromMilliseconds(100),
            };

            await host.ExecuteAsync(0, 1, "test", cancellation);

            Assert.True(stoppedBeforeNextPartition);
            Assert.True(stopped.Task.IsCompleted);
        }

        [Fact]
        public async Task GivenAFailedPartition_WhenOtherPartitionsAreBusy_ThenTheFailedPartitionIsBackedOff()
        {
            var partitions = new TestJobPartitionProvider("a", "b");
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            int failedAttempts = 0;
            int completedJobs = 0;
            var executionPartitions = new ConcurrentQueue<string>();
            var queue = Substitute.For<IQueueClient>();
            queue.IsInitialized().Returns(true);
            queue.DequeueAsync(0, "test", Arg.Any<int>(), Arg.Any<CancellationToken>(), null, false)
                .Returns(_ =>
                {
                    if (partitions.Current == "a")
                    {
                        Interlocked.Increment(ref failedAttempts);
                        throw new InvalidOperationException("Partition unavailable.");
                    }

                    return Task.FromResult(new JobInfo());
                });
            var factory = new TestJobFactory(info => new TestJob(_ =>
            {
                if (Interlocked.Increment(ref completedJobs) == 4)
                {
                    cancellation.Cancel();
                }

                executionPartitions.Enqueue(info.PartitionId);

                return Task.FromResult("done");
            }));
            var host = new JobHosting(queue, factory, new TestJobMetricFactory(), _logger, partitions)
            {
                PollingFrequencyInSeconds = 0,
            };

            await host.ExecuteAsync(0, 1, "test", cancellation);

            Assert.Equal(4, completedJobs);
            Assert.Equal(1, failedAttempts);
            Assert.All(executionPartitions, partition => Assert.Equal("b", partition));
        }

        [Fact]
        public async Task GivenBusyPartitions_WhenRecoveryIsDue_ThenEachPartitionChecksTimedOutJobs()
        {
            var partitions = new TestJobPartitionProvider("a", "b");
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var recoveryChecks = new ConcurrentQueue<string>();
            int firstPoll = 0;
            var queue = Substitute.For<IQueueClient>();

            queue.IsInitialized().Returns(true);
            queue.DequeueAsync(0, "test", Arg.Any<int>(), Arg.Any<CancellationToken>(), null, true)
                .Returns(_ =>
                {
                    recoveryChecks.Enqueue(partitions.Current);
                    return Task.FromResult<JobInfo>(null);
                });
            queue.DequeueAsync(0, "test", Arg.Any<int>(), Arg.Any<CancellationToken>(), null, false)
                .Returns(async _ =>
                {
                    if (Interlocked.Increment(ref firstPoll) == 1)
                    {
                        await Task.Delay(150, cancellation.Token);
                    }

                    return new JobInfo();
                });
            var factory = new TestJobFactory(_ => new TestJob(_ =>
            {
                if (recoveryChecks.Contains("a") && recoveryChecks.Contains("b"))
                {
                    cancellation.Cancel();
                }

                return Task.FromResult("done");
            }));
            var host = new JobHosting(queue, factory, new TestJobMetricFactory(), _logger, partitions)
            {
                PollingFrequencyInSeconds = 0,
                TimeoutJobRecoveryInterval = TimeSpan.FromMilliseconds(50),
            };

            await host.ExecuteAsync(0, 1, "test", cancellation);

            Assert.Contains("a", recoveryChecks);
            Assert.Contains("b", recoveryChecks);
        }

        [Fact]
        public async Task GivenConcurrentSlots_WhenRecoveryIsDue_ThenEachPartitionSharesItsOwnRecoveryBudget()
        {
            var partitions = new TestJobPartitionProvider("a", "b");
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(1000));
            var initialPollsStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseInitialPolls = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int initialPolls = 0;
            int aChecks = 0;
            int bChecks = 0;
            var queue = Substitute.For<IQueueClient>();

            queue.IsInitialized().Returns(true);
            queue.DequeueAsync(0, "test", Arg.Any<int>(), Arg.Any<CancellationToken>(), null, true)
                .Returns(_ =>
                {
                    if (partitions.Current == "a")
                    {
                        Interlocked.Increment(ref aChecks);
                    }
                    else
                    {
                        Interlocked.Increment(ref bChecks);
                    }

                    return Task.FromResult<JobInfo>(null);
                });
            queue.DequeueAsync(0, "test", Arg.Any<int>(), Arg.Any<CancellationToken>(), null, false)
                .Returns(async call =>
                {
                    int poll = Interlocked.Increment(ref initialPolls);
                    if (poll == 2)
                    {
                        initialPollsStarted.TrySetResult();
                    }

                    return new JobInfo();
                });
            var factory = new TestJobFactory(_ => new TestJob(_ =>
            {
                if (Volatile.Read(ref aChecks) >= 2 && Volatile.Read(ref bChecks) >= 2)
                {
                    cancellation.Cancel();
                }

                return Task.Run(async () =>
                    {
                        await releaseInitialPolls.Task.WaitAsync(cancellation.Token);
                        return "done";
                    });
            }));
            var host = new JobHosting(queue, factory, new TestJobMetricFactory(), _logger, partitions)
            {
                PollingFrequencyInSeconds = 0,
                TimeoutJobRecoveryInterval = TimeSpan.FromSeconds(1),
            };

            Task running = host.ExecuteAsync(0, 2, "test", cancellation);
            try
            {
                await initialPollsStarted.Task.WaitAsync(cancellation.Token); // Wait for both partitions to start their initial polls
                await Task.Delay(TimeSpan.FromMilliseconds(1100), cancellation.Token); // Wait for the recovery interval to elapse so that both partitions can check for timed out jobs
                releaseInitialPolls.TrySetResult(); // Release the initial polls so that the recovery checks can complete and the test can finish
                await running;
            }
            finally
            {
                cancellation.Cancel();
                releaseInitialPolls.TrySetResult();
                await running;
            }

            Assert.Equal(2, aChecks);
            Assert.Equal(2, bChecks);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task GivenPartitionedQueues_WhenJobsFinish_ThenSlotsRotatePastEmptyOrUnavailablePartitions(bool unavailable)
        {
            // Arrange
            var partitions = new TestJobPartitionProvider("a", "empty", "b");
            var executed = new List<string>();
            var executionPartitions = new List<(string Expected, string Actual)>();
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var queue = Substitute.For<IQueueClient>();
            queue.IsInitialized().Returns(true);
            queue.DequeueAsync(0, "test", Arg.Any<int>(), Arg.Any<CancellationToken>(), null, false)
                .Returns(_ =>
                {
                    if (partitions.Current == "empty")
                    {
                        if (unavailable)
                        {
                            throw new InvalidOperationException("Partition unavailable.");
                        }

                        return Task.FromResult<JobInfo>(null);
                    }

                    return Task.FromResult(new JobInfo { Id = executed.Count + 1 });
                });
            var factory = new TestJobFactory(info => new TestJob(_ =>
            {
                executionPartitions.Add((info.PartitionId, partitions.Current));
                executed.Add(info.PartitionId);
                if (executed.Count == 6)
                {
                    cancellation.Cancel();
                }

                return Task.FromResult("done");
            }));
            var host = new JobHosting(queue, factory, new TestJobMetricFactory(), _logger, partitions)
            {
                PollingFrequencyInSeconds = 0,
            };

            // Act
            await host.ExecuteAsync(0, 1, "test", cancellation);

            // Assert
            Assert.Equal(new[] { "a", "b", "a", "b", "a", "b" }, executed);
            Assert.All(executionPartitions, item => Assert.Equal(item.Expected, item.Actual));
            Assert.Null(partitions.Current);
        }

        [Fact]
        public async Task GivenConcurrentSlots_WhenOneJobFinishes_ThenItsReplacementStartsAfterItsOwnPartition()
        {
            // Arrange
            var partitions = new TestJobPartitionProvider("a", "b", "c");
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var startedA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var startedB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var startedC = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var replacementB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseC = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var heartbeatA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var heartbeatB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var executionPartitions = new ConcurrentQueue<(string Expected, string Actual)>();
            var completionPartitions = new ConcurrentQueue<(string Expected, string Actual)>();
            var heartbeatPartitions = new ConcurrentQueue<(string Expected, string Actual)>();
            int bCount = 0;

            var queue = Substitute.For<IQueueClient>();

            queue.IsInitialized().Returns(true);

            queue.DequeueAsync(0, "test", Arg.Any<int>(), Arg.Any<CancellationToken>(), null, false)
                .Returns(_ => Task.FromResult(new JobInfo()));

            queue.CompleteJobAsync(Arg.Any<JobInfo>(), true, Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    completionPartitions.Enqueue((call.Arg<JobInfo>().PartitionId, partitions.Current));
                    return Task.CompletedTask;
                });

            queue.PutJobHeartbeatAsync(Arg.Any<JobInfo>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    heartbeatPartitions.Enqueue((partitions.Current, call.Arg<JobInfo>().PartitionId));
                    if (partitions.Current == "a")
                    {
                        heartbeatA.TrySetResult();
                    }
                    else if (partitions.Current == "b")
                    {
                        heartbeatB.TrySetResult();
                    }

                    return Task.FromResult(false);
                });

            var factory = new TestJobFactory(info => new TestJob(async _ =>
            {
                switch (info.PartitionId)
                {
                    case "a":
                        startedA.TrySetResult();
                        await releaseA.Task.WaitAsync(cancellation.Token);
                        break;
                    case "b":
                        if (Interlocked.Increment(ref bCount) == 1)
                        {
                            startedB.SetResult();
                            await releaseB.Task.WaitAsync(cancellation.Token);
                        }
                        else
                        {
                            replacementB.TrySetResult();
                            cancellation.Cancel();
                        }

                        break;
                    case "c":
                        startedC.TrySetResult();
                        await releaseC.Task.WaitAsync(cancellation.Token);
                        break;
                }

                executionPartitions.Enqueue((info.PartitionId, partitions.Current));
                return "done";
            }));

            var host = new JobHosting(queue, factory, new TestJobMetricFactory(), _logger, partitions)
            {
                PollingFrequencyInSeconds = 0,
                JobHeartbeatIntervalInSeconds = 0.01,
            };

            // Act
            Task running = host.ExecuteAsync(0, 2, "test", cancellation);
            try
            {
                await Task.WhenAll(startedA.Task, startedB.Task, heartbeatA.Task, heartbeatB.Task).WaitAsync(cancellation.Token);
                releaseB.SetResult();
                await startedC.Task.WaitAsync(cancellation.Token);
                releaseA.SetResult();
                await replacementB.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
            finally
            {
                releaseA.TrySetResult();
                releaseB.TrySetResult();
                releaseC.TrySetResult();
                cancellation.Cancel();
                await running;
            }

            // Assert
            Assert.Equal(2, bCount);
            Assert.NotEmpty(executionPartitions);
            Assert.All(executionPartitions, item => Assert.Equal(item.Expected, item.Actual));
            Assert.NotEmpty(completionPartitions);
            Assert.All(completionPartitions, item => Assert.Equal(item.Expected, item.Actual));
            Assert.NotEmpty(heartbeatPartitions);
            Assert.All(heartbeatPartitions, item => Assert.Equal(item.Expected, item.Actual));
        }

        [Fact]
        public async Task GivenEmptyPartitions_WhenWorkArrivesOnALaterSweep_ThenPollingWrapsUntilAJobIsFound()
        {
            // Arrange
            var partitions = new TestJobPartitionProvider("a", "b", "c");
            var attempts = new List<string>();
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var queue = Substitute.For<IQueueClient>();
            queue.IsInitialized().Returns(true);
            queue.DequeueAsync(0, "test", Arg.Any<int>(), Arg.Any<CancellationToken>(), null, false)
                .Returns(_ =>
                {
                    attempts.Add(partitions.Current);
                    return Task.FromResult(attempts.Count > 3 && partitions.Current == "b" ? new JobInfo() : null);
                });
            var factory = new TestJobFactory(_ => new TestJob(_ =>
            {
                cancellation.Cancel();
                return Task.FromResult("done");
            }));
            var host = new JobHosting(queue, factory, new TestJobMetricFactory(), _logger, partitions) { PollingFrequencyInSeconds = 0 };

            // Act
            await host.ExecuteAsync(0, 1, "test", cancellation);

            // Assert
            Assert.Equal(new[] { "a", "b", "c", "a", "b" }, attempts);
        }

        [Fact]
        public async Task GivenValidJobs_WhenJobHostingStart_ThenJobsShouldBeExecute()
        {
            TestQueueClient queueClient = new TestQueueClient();
            int jobCount = 10;
            List<string> definitions = new List<string>();
            for (int i = 0; i < jobCount; ++i)
            {
                definitions.Add(i.ToString());
            }

            IEnumerable<JobInfo> jobs = await queueClient.EnqueueAsync(0, definitions.ToArray(), null, false, CancellationToken.None);

            int executedJobCount = 0;
            TestJobFactory factory = new TestJobFactory(t =>
            {
                return new TestJob(
                    async (cancellationToken) =>
                    {
                        Interlocked.Increment(ref executedJobCount);

                        await Task.Delay(TimeSpan.FromMilliseconds(20));
                        return t.Definition;
                    });
            });

            IJobMetricFactory metricFactory = new TestJobMetricFactory();

            JobHosting jobHosting = new JobHosting(queueClient, factory, metricFactory, _logger, _unpartitioned);
            jobHosting.PollingFrequencyInSeconds = 0;

            CancellationTokenSource tokenSource = new CancellationTokenSource();

            tokenSource.CancelAfter(TimeSpan.FromSeconds(2));
            await jobHosting.ExecuteAsync(0, 5, "test", tokenSource);

            Assert.Equal(jobCount, executedJobCount);
            foreach (JobInfo job in jobs)
            {
                Assert.Equal(JobStatus.Completed, job.Status);
                Assert.Equal(job.Definition, job.Result);
            }
        }

        [Fact]
        public async Task GivenJobWithCriticalException_WhenJobHostingStart_ThenJobShouldFailWithErrorMessage()
        {
            string errorMessage = "Test error";
            object error = new { error = errorMessage };

            string definition1 = "definition1";
            string definition2 = "definition2";
            string groupDefinition1 = "groupDefinition1";
            string groupDefinition2 = "groupDefinition2";

            TestQueueClient queueClient = new TestQueueClient();
            JobInfo jobGroup1 = (await queueClient.EnqueueAsync(0, [groupDefinition1], 1, false, CancellationToken.None)).First();
            JobInfo job1 = (await queueClient.EnqueueAsync(0, [definition1], 1, false, CancellationToken.None)).First();
            JobInfo jobGroup2 = (await queueClient.EnqueueAsync(0, [groupDefinition2], 2, false, CancellationToken.None)).First();
            JobInfo job2 = (await queueClient.EnqueueAsync(0, [definition2], 2, false, CancellationToken.None)).First();

            int executeCount = 0;
            TestJobFactory factory = new TestJobFactory(t =>
            {
                if (definition1.Equals(t.Definition))
                {
                    return new TestJob(
                        (token) =>
                        {
                            Interlocked.Increment(ref executeCount);
                            throw new JobExecutionException(errorMessage, error, false);
                        });
                }
                else if (definition2.Equals(t.Definition))
                {
                    return new TestJob(
                        (token) =>
                        {
                            Interlocked.Increment(ref executeCount);
                            throw new Exception(errorMessage);
                        });
                }
                else
                {
                    return new TestJob(
                        (token) =>
                        {
                            return Task.FromResult("end");
                        });
                }
            });

            IJobMetricFactory metricFactory = new TestJobMetricFactory();

            JobHosting jobHosting = new JobHosting(queueClient, factory, metricFactory, _logger, _unpartitioned);
            jobHosting.PollingFrequencyInSeconds = 0;

            CancellationTokenSource tokenSource = new CancellationTokenSource();

            tokenSource.CancelAfter(TimeSpan.FromSeconds(1));
            await jobHosting.ExecuteAsync(0, 1, "test", tokenSource);

            Assert.Equal(2, executeCount);

            Assert.Equal(JobStatus.Failed, job1.Status);
            Assert.Equal(JsonConvert.SerializeObject(error), job1.Result);
            Assert.Equal(JobStatus.Completed, jobGroup1.Status);

            Assert.Equal(JobStatus.Failed, job2.Status);

            // Job2's error includes the stack trace whitch can't be easily added to the expected value, so we just look for the message.
            Assert.Contains(errorMessage, job2.Result);
            Assert.Equal(JobStatus.Completed, jobGroup2.Status);
        }

        [Fact]
        public async Task GivenAnCrashJob_WhenJobHostingStart_ThenJobShouldBeRePickup()
        {
            int executeCount0 = 0;
            TestQueueClient queueClient = new TestQueueClient();
            TestJobFactory factory = new TestJobFactory(t =>
            {
                return new TestJob(
                        (token) =>
                        {
                            Interlocked.Increment(ref executeCount0);

                            return Task.FromResult(t.Definition);
                        });
            });

            IJobMetricFactory metricFactory = new TestJobMetricFactory();

            JobInfo job1 = (await queueClient.EnqueueAsync(0, new string[] { "job1" }, null, false, CancellationToken.None)).First();
            job1.Status = JobStatus.Running;
            job1.HeartbeatDateTime = DateTime.Now.AddSeconds(-3);

            JobHosting jobHosting = new JobHosting(queueClient, factory, metricFactory, _logger, _unpartitioned);
            jobHosting.PollingFrequencyInSeconds = 0;
            jobHosting.JobHeartbeatTimeoutThresholdInSeconds = 1;
            jobHosting.TimeoutJobRecoveryInterval = TimeSpan.FromSeconds(1);

            CancellationTokenSource tokenSource = new CancellationTokenSource();

            tokenSource.CancelAfter(TimeSpan.FromSeconds(2));
            await jobHosting.ExecuteAsync(0, 1, "test", tokenSource);

            Assert.Equal(JobStatus.Completed, job1.Status);
            Assert.Equal(1, executeCount0);
        }

        [Fact]
        public async Task GivenAnLongRunningJob_WhenJobHostingStop_ThenJobShouldBeCompleted()
        {
            AutoResetEvent autoResetEvent = new AutoResetEvent(false);

            int executeCount0 = 0;
            TestJobFactory factory = new TestJobFactory(t =>
            {
                return new TestJob(
                        async (token) =>
                        {
                            autoResetEvent.Set();
                            await Task.Delay(TimeSpan.FromSeconds(1), token);
                            Interlocked.Increment(ref executeCount0);

                            return t.Definition;
                        });
            });

            IJobMetricFactory metricFactory = new TestJobMetricFactory();

            TestQueueClient queueClient = new TestQueueClient();
            JobInfo job1 = (await queueClient.EnqueueAsync(0, new string[] { "job1" }, null, false, CancellationToken.None)).First();
            JobHosting jobHosting = new JobHosting(queueClient, factory, metricFactory, _logger, _unpartitioned);
            jobHosting.PollingFrequencyInSeconds = 0;
            jobHosting.JobHeartbeatTimeoutThresholdInSeconds = 1;

            CancellationTokenSource tokenSource = new CancellationTokenSource();

            Task hostingTask = jobHosting.ExecuteAsync(0, 1, "test", tokenSource);
            autoResetEvent.WaitOne();
            tokenSource.Cancel();

            await hostingTask;

            // If job failcount > MaxRetryCount + 1, the Job should failed with error message.
            Assert.Equal(JobStatus.Completed, job1.Status);
            Assert.Equal(1, executeCount0);
        }

        [Fact]
        public async Task GivenJobWithInvalidOperationException_WhenJobHostingStart_ThenJobFail()
        {
            int executeCount0 = 0;
            TestJobFactory factory = new TestJobFactory(t =>
            {
                return new TestJob(
                    (token) =>
                    {
                        Interlocked.Increment(ref executeCount0);
                        if (executeCount0 <= 1)
                        {
                            throw new InvalidOperationException("test");
                        }

                        return Task.FromResult(t.Result);
                    });
            });

            IJobMetricFactory metricFactory = new TestJobMetricFactory();

            TestQueueClient queueClient = new TestQueueClient();
            JobInfo job1 = (await queueClient.EnqueueAsync(0, new string[] { "task1" }, null, false, CancellationToken.None)).First();

            JobHosting jobHosting = new JobHosting(queueClient, factory, metricFactory, _logger, _unpartitioned);
            jobHosting.PollingFrequencyInSeconds = 0;
            jobHosting.JobHeartbeatTimeoutThresholdInSeconds = 1;

            CancellationTokenSource tokenSource = new CancellationTokenSource();

            tokenSource.CancelAfter(TimeSpan.FromSeconds(2));
            await jobHosting.ExecuteAsync(0, 1, "test", tokenSource);

            Assert.Equal(JobStatus.Failed, job1.Status);
            Assert.Equal(1, executeCount0);
        }

        [Theory]
        [InlineData(typeof(OperationCanceledException))]
        [InlineData(typeof(TaskCanceledException))]
        public async Task GivenJobWithCanceledException_WhenJobHostingStart_ThenJobShouldBeCanceled(Type exceptionType)
        {
            int executeCount0 = 0;
            TestJobFactory factory = new TestJobFactory(t =>
            {
                return new TestJob(
                    (token) =>
                    {
                        Interlocked.Increment(ref executeCount0);
                        if (executeCount0 <= 1)
                        {
                            throw (Exception)Activator.CreateInstance(exceptionType, "test");
                        }

                        return Task.FromResult(t.Result);
                    });
            });

            IJobMetricFactory metricFactory = new TestJobMetricFactory();

            TestQueueClient queueClient = new TestQueueClient();
            JobInfo job1 = (await queueClient.EnqueueAsync(0, ["task1"], null, false, CancellationToken.None)).First();

            JobHosting jobHosting = new JobHosting(queueClient, factory, metricFactory, _logger, _unpartitioned);
            jobHosting.PollingFrequencyInSeconds = 0;
            jobHosting.JobHeartbeatTimeoutThresholdInSeconds = 15;

            CancellationTokenSource tokenSource = new CancellationTokenSource();
            tokenSource.CancelAfter(TimeSpan.FromSeconds(2));
            await jobHosting.ExecuteAsync(0, 1, "test", tokenSource);

            Assert.Equal(JobStatus.Cancelled, job1.Status);
            Assert.Equal(1, executeCount0);
        }

        [Fact]
        public async Task GivenJobRunning_WhenCancel_ThenJobShouldBeCancelled()
        {
            AutoResetEvent autoResetEvent = new AutoResetEvent(false);
            TestJobFactory factory = new TestJobFactory(t =>
            {
                return new TestJob(
                        async (token) =>
                        {
                            autoResetEvent.Set();

                            while (!token.IsCancellationRequested)
                            {
                                await Task.Delay(TimeSpan.FromMilliseconds(100));
                            }

                            return t.Definition;
                        });
            });

            IJobMetricFactory metricFactory = new TestJobMetricFactory();

            TestQueueClient queueClient = new TestQueueClient();
            JobInfo job1 = (await queueClient.EnqueueAsync(0, new string[] { "task1" }, null, false, CancellationToken.None)).First();

            JobHosting jobHosting = new JobHosting(queueClient, factory, metricFactory, _logger, _unpartitioned);
            jobHosting.PollingFrequencyInSeconds = 0;
            jobHosting.JobHeartbeatIntervalInSeconds = 1;

            CancellationTokenSource tokenSource = new CancellationTokenSource();
            tokenSource.CancelAfter(TimeSpan.FromSeconds(2));
            Task hostingTask = jobHosting.ExecuteAsync(0, 1, "test", tokenSource);

            autoResetEvent.WaitOne();
            await queueClient.CancelJobByGroupIdAsync(0, job1.GroupId, CancellationToken.None);

            await hostingTask;

            Assert.Equal(JobStatus.Completed, job1.Status);
        }

        [Fact]
        public async Task GivenRandomFailuresInQueueClient_WhenStartHosting_ThenAllTasksShouldBeCompleted()
        {
            var factory = new TestJobFactory(t =>
            {
                return new TestJob(
                        async (token) =>
                        {
                            await Task.Delay(TimeSpan.FromSeconds(0.01));
                            return t.Definition;
                        });
            });

            IJobMetricFactory metricFactory = new TestJobMetricFactory();

            var queueClient = new TestQueueClient();
            var randomNumber = 0;
            var completeErrorNumber = 0;
            Action completeFaultAction = () =>
            {
                if (Interlocked.Increment(ref randomNumber) % 3 == 0)
                {
                    Interlocked.Increment(ref completeErrorNumber);
                    Task.Delay(TimeSpan.FromSeconds(0.001)).Wait();
                    throw new InvalidOperationException();
                }
            };

            var dequeueErrorNumber = 0;
            Action dequeueFaultAction = () =>
            {
                if (Interlocked.Increment(ref randomNumber) % 3 == 0)
                {
                    Interlocked.Increment(ref dequeueErrorNumber);
                    Task.Delay(TimeSpan.FromSeconds(0.001)).Wait();
                    throw new InvalidOperationException();
                }
            };

            var heartbeatErrorNumber = 0;
            Action heartbeatFaultAction = () =>
            {
                if (Interlocked.Increment(ref randomNumber) % 3 == 0)
                {
                    Interlocked.Increment(ref heartbeatErrorNumber);
                    Task.Delay(TimeSpan.FromSeconds(0.001)).Wait();
                    throw new InvalidOperationException();
                }
            };

            queueClient.CompleteFaultAction = completeFaultAction;
            queueClient.DequeueFaultAction = dequeueFaultAction;
            queueClient.HeartbeatFaultAction = heartbeatFaultAction;

            var definitions = new List<string>();
            var numberOfJobs = 50;
            for (var i = 0; i < numberOfJobs; ++i)
            {
                definitions.Add(i.ToString());
            }

            var jobs = await queueClient.EnqueueAsync(0, definitions.ToArray(), null, false, CancellationToken.None);
            Assert.Equal(numberOfJobs, jobs.Count);
            Assert.True(jobs.All(t => t.Status == JobStatus.Created));

            var jobHosting = new JobHosting(queueClient, factory, metricFactory, _logger, _unpartitioned);
            jobHosting.PollingFrequencyInSeconds = 0;
            jobHosting.JobHeartbeatIntervalInSeconds = 0.001;
            jobHosting.JobHeartbeatTimeoutThresholdInSeconds = 1;

            var tokenSource = new CancellationTokenSource();
            tokenSource.CancelAfter(TimeSpan.FromSeconds(60));
            var host = Task.Run(async () => await jobHosting.ExecuteAsync(0, 10, "test", tokenSource));
            while (jobs.Where(t => t.Status == JobStatus.Completed).Count() < numberOfJobs && !tokenSource.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(1));
            }

            tokenSource.Cancel();
            await host;

            Assert.Equal(numberOfJobs, jobs.Where(t => t.Status == JobStatus.Completed).Count());
            Assert.True(completeErrorNumber > 5, $"completeErrorNumber={completeErrorNumber} > 5");
            Assert.True(dequeueErrorNumber > 5, $"dequeueErrorNumber={dequeueErrorNumber} > 5");
            Assert.True(heartbeatErrorNumber > 5, $"heartbeatErrorNumber={heartbeatErrorNumber} > 5");
        }

        [Theory]
        [InlineData("success", JobStatus.Completed)]
        [InlineData("failure", JobStatus.Failed)]
        [InlineData("cancellation", JobStatus.Cancelled)]
        public async Task GivenJobExecutionIsAsync_WhenExecutionEnds_ThenJobHandleLivesUntilCompletionAndIsDisposed(string outcome, JobStatus expectedStatus)
        {
            // Arrange
            var queueClient = new TestQueueClient();
            JobInfo jobInfo = (await queueClient.EnqueueAsync(0, ["job"], null, false, CancellationToken.None)).Single();
            var continueExecution = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int disposeCountSeenOnResume = -1;
            int disposeCountSeenOnStart = -1;
            CountingJobFactory factory = null;
            factory = new CountingJobFactory(async _ =>
            {
                disposeCountSeenOnStart = factory.Handle.DisposeCount;
                await continueExecution.Task;
                disposeCountSeenOnResume = factory.Handle.DisposeCount;
                return outcome switch
                {
                    "success" => "Done",
                    "failure" => throw new InvalidOperationException("Job failed."),
                    "cancellation" => throw new OperationCanceledException("Job cancelled."),
                    _ => throw new ArgumentOutOfRangeException(nameof(outcome)),
                };
            });
            var jobHosting = new JobHosting(queueClient, factory, new TestJobMetricFactory(), _logger, Substitute.For<IJobPartitionProvider>())
            {
                PollingFrequencyInSeconds = 0,
                JobHeartbeatIntervalInSeconds = 60,
            };

            // Invoke synchronously to reach the execution await before resuming the job, without racing a worker thread.
            var executeJob = typeof(JobHosting).GetMethod("ExecuteJobAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Task execution = Assert.IsAssignableFrom<Task>(executeJob.Invoke(jobHosting, new object[] { jobInfo }));

            // Act
            Assert.False(execution.IsCompleted);
            Assert.Equal(0, disposeCountSeenOnStart);
            continueExecution.SetResult();
            await execution.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            Assert.Equal(expectedStatus, jobInfo.Status);
            Assert.Equal(0, disposeCountSeenOnResume);
            Assert.Equal(1, factory.Handle.DisposeCount);
        }

        [Theory]
        [InlineData("success", ActivityStatusCode.Ok)]
        [InlineData("failure", ActivityStatusCode.Error)]
        [InlineData("cancellation", ActivityStatusCode.Error)]
        public async Task GivenJobResult_WhenActivityEnds_ThenActivityStatusMatchesJobResult(string outcome, ActivityStatusCode expectedStatus)
        {
            ActivityStatusCode status = ActivityStatusCode.Unset;
            using var listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == nameof(JobHosting),
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = activity => status = activity.Status,
            };
            ActivitySource.AddActivityListener(listener);

            await ExecuteHostedJobAsync(outcome);

            Assert.Equal(expectedStatus, status);
        }

        [Fact]
        public async Task GivenActivitySamplingDropsTheSpan_WhenJobCompletes_ThenNoActivityIsStopped()
        {
            Activity stoppedActivity = null;
            using var listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == nameof(JobHosting),
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.None,
                ActivityStopped = activity => stoppedActivity = activity,
            };
            ActivitySource.AddActivityListener(listener);

            await ExecuteHostedJobAsync("success");

            Assert.Null(stoppedActivity);
        }

        private async Task ExecuteHostedJobAsync(string outcome)
        {
            var queueClient = new TestQueueClient();
            JobInfo jobInfo = (await queueClient.EnqueueAsync(0, ["job"], null, false, CancellationToken.None)).Single();
            var factory = new TestJobFactory(_ => new TestJob(_ => outcome switch
            {
                "success" => Task.FromResult("Done"),
                "failure" => throw new InvalidOperationException("Job failed."),
                "cancellation" => throw new OperationCanceledException("Job cancelled."),
                _ => throw new ArgumentOutOfRangeException(nameof(outcome)),
            }));
            var jobHosting = new JobHosting(queueClient, factory, new TestJobMetricFactory(), _logger, Substitute.For<IJobPartitionProvider>())
            {
                JobHeartbeatIntervalInSeconds = 60,
            };

            var executeJob = typeof(JobHosting).GetMethod("ExecuteJobWithActivityAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Task execution = Assert.IsAssignableFrom<Task>(executeJob.Invoke(jobHosting, new object[] { jobInfo }));
            await execution.WaitAsync(TimeSpan.FromSeconds(5));
        }

        private sealed class CountingJobFactory : IJobFactory
        {
            private readonly Func<CancellationToken, Task<string>> _execute;

            public CountingJobFactory(Func<CancellationToken, Task<string>> execute)
            {
                _execute = execute;
            }

            public CountingJobHandle Handle { get; private set; }

            public IScoped<IJob> Create(JobInfo jobInfo)
            {
                Handle = new CountingJobHandle(new TestJob(_execute));
                return Handle;
            }
        }

        private sealed class CountingJobHandle : IScoped<IJob>
        {
            private int _disposeCount;

            public CountingJobHandle(IJob value)
            {
                Value = value;
            }

            public IJob Value { get; }

            public int DisposeCount => Volatile.Read(ref _disposeCount);

            public void Dispose()
            {
                Interlocked.Increment(ref _disposeCount);
            }
        }

        private sealed class TestJobPartitionProvider(params string[] partitionIds) : IJobPartitionProvider
        {
            private readonly AsyncLocal<string> _current = new AsyncLocal<string>();

            public string Current => _current.Value;

            public IReadOnlyList<string> PartitionIds => partitionIds;

            public IDisposable BeginScope(string partitionId)
            {
                string previous = _current.Value;
                _current.Value = partitionId;
                return new PartitionScope(() => _current.Value = previous);
            }

            private sealed class PartitionScope(Action dispose) : IDisposable
            {
                public void Dispose() => dispose();
            }
        }
    }
}
