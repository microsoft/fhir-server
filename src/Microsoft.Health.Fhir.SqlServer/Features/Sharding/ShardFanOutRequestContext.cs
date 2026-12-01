// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Security.Claims;
using EnsureThat;
using Microsoft.Extensions.Primitives;
using Microsoft.Health.Core;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Models;

namespace Microsoft.Health.Fhir.SqlServer.Features.Sharding
{
    /// <summary>
    /// The request context of one shard query of a fan-out search. It shares everything with the request except the bundle
    /// issues, which the shard search services add to concurrently and the coordinator merges afterwards.
    /// </summary>
    internal sealed class ShardFanOutRequestContext : IFhirRequestContext
    {
        private readonly IFhirRequestContext _parent;

        public ShardFanOutRequestContext(IFhirRequestContext parent)
        {
            _parent = EnsureArg.IsNotNull(parent, nameof(parent));
        }

        public string Method => _parent.Method;

        public Uri BaseUri => _parent.BaseUri;

        public Uri Uri => _parent.Uri;

        public string CorrelationId => _parent.CorrelationId;

        public string RouteName
        {
            get => _parent.RouteName;
            set => _parent.RouteName = value;
        }

        public string AuditEventType
        {
            get => _parent.AuditEventType;
            set => _parent.AuditEventType = value;
        }

        public ClaimsPrincipal Principal
        {
            get => _parent.Principal;
            set => _parent.Principal = value;
        }

        public IDictionary<string, StringValues> RequestHeaders => _parent.RequestHeaders;

        public IDictionary<string, StringValues> ResponseHeaders => _parent.ResponseHeaders;

        public string ResourceType
        {
            get => _parent.ResourceType;
            set => _parent.ResourceType = value;
        }

        public IList<OperationOutcomeIssue> BundleIssues { get; } = new List<OperationOutcomeIssue>();

        public bool IncludePartiallyIndexedSearchParams
        {
            get => _parent.IncludePartiallyIndexedSearchParams;
            set => _parent.IncludePartiallyIndexedSearchParams = value;
        }

        public bool ExecutingBatchOrTransaction
        {
            get => _parent.ExecutingBatchOrTransaction;
            set => _parent.ExecutingBatchOrTransaction = value;
        }

        public bool IsBackgroundTask
        {
            get => _parent.IsBackgroundTask;
            set => _parent.IsBackgroundTask = value;
        }

        public IDictionary<string, object> Properties => _parent.Properties;

        public AccessControlContext AccessControlContext => _parent.AccessControlContext;

        public ActionTimer RequestTimer
        {
            get => _parent.RequestTimer;
            set => _parent.RequestTimer = value;
        }

        public object Clone() => _parent.Clone();

        /// <summary>
        /// Adds the bundle issues of shard queries to a request context once, skipping issues it already has.
        /// </summary>
        /// <param name="target">The request context.</param>
        /// <param name="contexts">The shard query contexts.</param>
        public static void MergeBundleIssues(IFhirRequestContext target, IEnumerable<ShardFanOutRequestContext> contexts)
        {
            if (target == null)
            {
                return;
            }

            var seen = new HashSet<(string, string, string)>();
            foreach (OperationOutcomeIssue issue in target.BundleIssues)
            {
                seen.Add((issue.Severity, issue.Code, issue.Diagnostics));
            }

            foreach (ShardFanOutRequestContext context in contexts)
            {
                if (context == null)
                {
                    continue;
                }

                foreach (OperationOutcomeIssue issue in context.BundleIssues)
                {
                    if (seen.Add((issue.Severity, issue.Code, issue.Diagnostics)))
                    {
                        target.BundleIssues.Add(issue);
                    }
                }
            }
        }
    }
}
