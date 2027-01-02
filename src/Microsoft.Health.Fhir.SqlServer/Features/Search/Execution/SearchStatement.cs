// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Immutable;
using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Execution;

/// <summary>A command ready to run. <paramref name="ShapeHash"/> is null for a stored procedure, which has no compiled shape to override.</summary>
internal sealed record SearchStatement(
    string Text,
    ImmutableArray<SqlParameter> Parameters,
    string ShapeHash,
    ResultShape Result,
    CommandType CommandType = CommandType.Text,
    ImmutableArray<short> SearchParamIds = default,
    SqlSearchPlan Plan = null);
