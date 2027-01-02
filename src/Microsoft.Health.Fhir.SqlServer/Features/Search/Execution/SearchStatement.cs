// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Immutable;
using Microsoft.Data.SqlClient;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Execution;

internal sealed record SearchStatement(string Text, ImmutableArray<SqlParameter> Parameters, string ShapeHash, ResultShape Result);
