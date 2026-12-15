// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using Microsoft.Health.Core.Features.Audit;
using Microsoft.Health.Fhir.Core.Features.Audit;

namespace Microsoft.Health.Fhir.Tests.E2E.Rest.Audit
{
    public class TraceAuditLogger : IAuditLogger
    {
        private BlockingCollection<AuditEntry> _auditEntries = new BlockingCollection<AuditEntry>();

        public void LogAudit(
            AuditAction auditAction,
            string operation,
            string resourceType,
            Uri requestUri,
            HttpStatusCode? statusCode,
            string correlationId,
            string callerIpAddress,
            IReadOnlyCollection<KeyValuePair<string, string>> callerClaims,
            IReadOnlyDictionary<string, string> customHeaders,
            string operationType,
            string callerAgent,
            IReadOnlyDictionary<string, string> additionalProperties)
        {
            _auditEntries.Add(new AuditEntry(
                auditAction,
                operation,
                resourceType,
                requestUri,
                statusCode,
                correlationId,
                callerIpAddress,
                callerClaims,
                customHeaders,
                operationType,
                callerAgent));
        }

        public IReadOnlyList<AuditEntry> GetAuditEntriesByCorrelationId(string correlationId)
        {
            return _auditEntries.Where(ae => ae.CorrelationId == correlationId).ToList();
        }
    }
}
