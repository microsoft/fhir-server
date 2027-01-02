// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Emission;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Execution;

internal interface ISearchStatementExecutor
{
    Task<T> ExecuteAsync<T>(
        Func<PhysicalShape, SearchStatement> compile,
        Func<DbDataReader, ResultShape, CancellationToken, Task<T>> read,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        Func<SqlException, bool> shouldNotRetry = null);
}
