// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;

internal sealed record PageCursor(long SurrogateId, short? ResourceTypeId, DateTime? SortValue, string TextValue = null);
