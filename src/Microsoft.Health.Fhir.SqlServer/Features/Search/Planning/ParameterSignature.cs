// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Data;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;

internal readonly record struct ParameterSignature(string Name, SqlDbType Type, int Size, byte Precision = 0, byte Scale = 0);
