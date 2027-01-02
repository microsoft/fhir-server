// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Health.Core;
using Microsoft.Health.Fhir.Core.Extensions;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search
{
    internal static class CustomQueries
    {
        private static DateTimeOffset _lastUpdatedQueryCache = DateTimeOffset.MinValue;
        private static object lockObject = new object();

        /// <summary>
        /// Prefix of the hash in the name of a custom query for the current compiler, as in <c>CustomQuery_v2&lt;hash&gt;</c>.
        /// The hash identifies the shape of the compiled plan, so procedures named after the text of an older query no longer match.
        /// </summary>
        internal const string HashVersion = "v2";

        public static Dictionary<string, string> QueryStore { get; set; } = new Dictionary<string, string>();

        public static int WaitTime { get; set; } = 60;

        internal static void ResetForTests()
        {
            lock (lockObject)
            {
                _lastUpdatedQueryCache = DateTimeOffset.MinValue;
                QueryStore = new Dictionary<string, string>();
                WaitTime = 60;
            }
        }

        public static string CheckQueryHash(IDbConnection connection, string hash, ILogger logger)
        {
            DateTimeOffset now = Clock.UtcNow;
            if (now > _lastUpdatedQueryCache.AddSeconds(WaitTime))
            {
                lock (lockObject)
                {
                    if (now > _lastUpdatedQueryCache.AddSeconds(WaitTime))
                    {
                        using (IDbCommand sqlCommand = connection.CreateCommand())
                        {
                            try
                            {
                                var tempQueryStore = new Dictionary<string, string>();
                                var supersededProcedures = new List<string>();
                                sqlCommand.CommandText = "SELECT name FROM sys.objects WHERE type = 'p' AND name LIKE 'CustomQuery[_]%'";
                                using (IDataReader reader = sqlCommand.ExecuteReader())
                                {
                                    while (reader.Read())
                                    {
                                        string sprocName = reader.GetString(0);
                                        var tokens = sprocName.Split('_');
                                        if (tokens.Length == 2)
                                        {
                                            tempQueryStore.TryAdd(tokens[1], sprocName);
                                            if (!tokens[1].StartsWith(HashVersion, StringComparison.Ordinal))
                                            {
                                                supersededProcedures.Add(sprocName);
                                            }
                                        }
                                    }
                                }

                                if (supersededProcedures.Count > 0)
                                {
                                    logger.LogWarning(
                                        "Custom query procedures {CustomQueries} are named after the hash of a previous search compiler and are never used. Recreate each one as CustomQuery_{HashVersion}<hash>, with the hash the search logs for its query.",
                                        string.Join(", ", supersededProcedures),
                                        HashVersion);
                                }

                                QueryStore = tempQueryStore;

                                _lastUpdatedQueryCache = now;
                            }
                            catch (Exception ex)
                            {
                                logger.LogWarning(ex, "Error refreshing CustomQuery cache.  This will try again on next search execution.  Error: {ExceptionMessage}", ex.Message);
                            }
                        }
                    }
                }
            }

            QueryStore.TryGetValue(hash, out var storedProcName);
            return storedProcName;
        }
    }
}
