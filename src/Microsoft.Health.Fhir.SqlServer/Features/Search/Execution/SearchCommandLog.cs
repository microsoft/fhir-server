// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Data;
using System.Diagnostics;
using System.Text;
using System.Threading;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Execution;

internal static class SearchCommandLog
{
    /// <summary>
    /// Logs a command as a script that can be pasted into a query window. Debug builds only.
    /// </summary>
    /// <param name="command">The command, with its text and parameters set.</param>
    /// <param name="retry">The service that records the event in the database log.</param>
    /// <param name="logger">The logger.</param>
    [Conditional("DEBUG")]
    internal static void Write(SqlCommand command, ISqlRetryService retry, ILogger logger)
    {
        var sb = new StringBuilder();
        if (command.CommandType == CommandType.Text)
        {
            foreach (SqlParameter p in command.Parameters)
            {
                sb.Append("DECLARE ")
                    .Append(p)
                    .Append(' ')
                    .Append(p.SqlDbType.ToString().ToLowerInvariant())
                    .Append(p.Value is string ? (p.Size <= 0 ? "(max)" : $"({p.Size})") : p.Value is decimal ? $"({p.Precision},{p.Scale})" : null)
                    .Append(" = ")
                    .Append(p.SqlDbType == SqlDbType.NChar || p.SqlDbType == SqlDbType.NText || p.SqlDbType == SqlDbType.NVarChar ? "N" : null)
                    .AppendLine(p.Value is string || p.Value is DateTime ? $"'{p.Value:O}'" : (p.Value == null ? "NULL" : p.Value.ToString()));
            }

            sb.AppendLine();
            sb.AppendLine(command.CommandText);
        }
        else
        {
            sb.Append(command.CommandText);
            foreach (SqlParameter p in command.Parameters)
            {
                sb.Append(p.Value is string || p.Value is DateTime ? $"'{p.Value:O}'" : (p.Value == null ? "NULL" : $"'{p.Value}'"));
                if (command.Parameters.IndexOf(p) != command.Parameters.Count - 1)
                {
                    sb.Append(", ");
                }
            }

            sb.AppendLine();
        }

        // Recompiling makes the pasted script use the declared values.
        sb.AppendLine("OPTION (RECOMPILE)");
        sb.AppendLine($"-- execution timeout = {command.CommandTimeout} sec.");
        retry.TryLogEvent("Search", "Start", sb.ToString(), null, CancellationToken.None);
        logger.LogInformation("{SqlQuery}", sb.ToString());
    }
}
