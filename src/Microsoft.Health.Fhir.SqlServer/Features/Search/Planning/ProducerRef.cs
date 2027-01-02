// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;

internal abstract record ProducerRef
{
    private ProducerRef()
    {
    }

    internal sealed record Matches : ProducerRef;

    internal sealed record Edge(int Id) : ProducerRef;
}
