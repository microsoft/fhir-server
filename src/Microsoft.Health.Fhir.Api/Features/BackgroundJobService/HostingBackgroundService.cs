// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;
using Medino;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Health.Extensions.DependencyInjection;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Features.Operations;
using Microsoft.Health.Fhir.Core.Messages.Search;
using Microsoft.Health.Fhir.Core.Messages.Storage;
using Microsoft.Health.JobManagement;

namespace Microsoft.Health.Fhir.Api.Features.BackgroundJobService
{
    /// <summary>
    /// The background service used to host the <see cref="JobHosting"/>.
    /// </summary>
    public class HostingBackgroundService : BackgroundService, INotificationHandler<SearchParametersInitializedNotification>
    {
        private readonly IScopeProvider<JobHosting> _jobHostingFactory;
        private readonly OperationsConfiguration _operationsConfiguration;
        private readonly TaskHostingConfiguration _hostingConfiguration;
        private readonly ILogger<HostingBackgroundService> _logger;
        private bool _storageReady;

        public HostingBackgroundService(
            IScopeProvider<JobHosting> jobHostingFactory,
            IOptions<TaskHostingConfiguration> hostingConfiguration,
            IOptions<OperationsConfiguration> operationsConfiguration,
            ILogger<HostingBackgroundService> logger)
        {
            EnsureArg.IsNotNull(jobHostingFactory, nameof(jobHostingFactory));
            EnsureArg.IsNotNull(hostingConfiguration?.Value, nameof(hostingConfiguration));
            EnsureArg.IsNotNull(operationsConfiguration?.Value, nameof(operationsConfiguration));
            EnsureArg.IsNotNull(logger, nameof(logger));

            _jobHostingFactory = jobHostingFactory;
            _operationsConfiguration = operationsConfiguration.Value;
            _hostingConfiguration = hostingConfiguration.Value;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            _logger.LogInformation("HostingBackgroundService begin.");

            try
            {
                using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                var jobQueues = new List<Task>();

                while (!_storageReady)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), cancellationTokenSource.Token);
                }

                var enabledQueueConfigs = GetEnabledQueueConfigs();

                foreach (var queueConfig in enabledQueueConfigs)
                {
                    short runningJobCount = queueConfig.MaxRunningTaskCount ?? _hostingConfiguration?.MaxRunningTaskCount ?? Constants.DefaultMaxRunningJobCount;
                    jobQueues.Add(RunQueueAsync(queueConfig, runningJobCount, cancellationTokenSource));
                }

                await Task.WhenAll(jobQueues);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "HostingBackgroundService crash.");
            }
            finally
            {
                _logger.LogInformation("HostingBackgroundService end.");
            }
        }

        public Task HandleAsync(SearchParametersInitializedNotification notification, CancellationToken cancellationToken)
        {
            _storageReady = true;
            return Task.CompletedTask;
        }

        internal virtual IEnumerable<HostingBackgroundServiceQueueItem> GetEnabledQueueConfigs()
        {
            return _operationsConfiguration.GetType()
                .GetProperties(BindingFlags.Instance | BindingFlags.Public)
                .Where(p => typeof(HostingBackgroundServiceQueueItem).IsAssignableFrom(p.PropertyType))
                .Select(p => p.GetValue(_operationsConfiguration) as HostingBackgroundServiceQueueItem)
                .Where(q => q != null && q.Enabled);
        }

        private async Task RunQueueAsync(HostingBackgroundServiceQueueItem queueConfig, short runningJobCount, CancellationTokenSource cancellationTokenSource)
        {
            using IScoped<JobHosting> jobHosting = _jobHostingFactory.Invoke();
            JobHosting host = jobHosting.Value;
            host.PollingFrequencyInSeconds = _hostingConfiguration.PollingFrequencyInSeconds ?? host.PollingFrequencyInSeconds;
            host.JobHeartbeatIntervalInSeconds = _hostingConfiguration.TaskHeartbeatIntervalInSeconds ?? host.JobHeartbeatIntervalInSeconds;
            host.JobHeartbeatTimeoutThresholdInSeconds = _hostingConfiguration.TaskHeartbeatTimeoutThresholdInSeconds ?? host.JobHeartbeatTimeoutThresholdInSeconds;
            if (queueConfig.Queue == QueueType.Reindex)
            {
                host.IsSlotExempt = job => job.GetJobTypeId() == (int)JobType.ReindexOrchestrator;
            }

            await host.ExecuteAsync((byte)queueConfig.Queue, runningJobCount, Environment.MachineName, cancellationTokenSource);
        }
    }
}
