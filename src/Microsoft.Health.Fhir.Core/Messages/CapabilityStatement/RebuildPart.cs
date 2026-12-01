// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

namespace Microsoft.Health.Fhir.Core.Messages.CapabilityStatement
{
    public enum RebuildPart
    {
        SearchParameter,
        Profiles,

        /// <summary>
        /// Profiles and the implementation guides the server instantiates (e.g. US Core), which are read from stored StructureDefinitions.
        /// Used when a statement may have been built before storage could be searched.
        /// </summary>
        Instantiates,
    }
}
