// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;

namespace Microsoft.Health.Fhir.Core.Features.Context
{
    public class AccessControlContext : ICloneable
    {
        /// <summary>
        /// Value indicated whether or not fine grained access control policies should be applied
        /// </summary>
        public bool ApplyFineGrainedAccessControl { get; set; } = false;

        /// <summary>
        /// Value indicates whether or not fine grained access control with Search Parameters policies should be applied
        /// </summary>
        public bool ApplyFineGrainedAccessControlWithSearchParameters { get; set; } = false;

        /// <summary>
        /// the string values that were passed in as scopes
        /// </summary>
        public ICollection<string> ClinicalScopes { get; } = new List<string>();

        /// <summary>
        /// A collection of the allowed resource types and which action is allowed on that type
        /// </summary>
        public ICollection<ScopeRestriction> AllowedResourceActions { get; } = new List<ScopeRestriction>();

        /// <summary>
        /// A uri which points to a specific fhir resource in this Fhir server, and is associated with the current user
        /// </summary>
        public Uri FhirUserClaim { get; set; } = null;

        /// <summary>
        /// For a SMART on FHIR request, this is the resource type of the authorized compartment.
        /// Patient scopes use the selected Patient context; user scopes use the user's compartment.
        /// When CoreFeatureConfiguration.EnableSmartPatientScopePractitionerFallback is enabled, a patient
        /// scope with a Practitioner fhirUser and no patient claim uses the Practitioner compartment instead.
        /// </summary>
        public string CompartmentResourceType { get; set; } = null;

        /// <summary>
        /// For a SMART on FHIR request, this identifies the authorized compartment.
        /// Patient scopes use the selected patient id; user scopes use the user's resource id.
        /// When CoreFeatureConfiguration.EnableSmartPatientScopePractitionerFallback is enabled, a patient
        /// scope with a Practitioner fhirUser and no patient claim uses the practitioner's resource id instead.
        /// </summary>
        public string CompartmentId { get; set; } = null;

        public object Clone()
        {
            AccessControlContext clone = new AccessControlContext()
            {
                ApplyFineGrainedAccessControl = ApplyFineGrainedAccessControl,
                ApplyFineGrainedAccessControlWithSearchParameters = ApplyFineGrainedAccessControlWithSearchParameters,
                FhirUserClaim = FhirUserClaim,
                CompartmentResourceType = CompartmentResourceType,
                CompartmentId = CompartmentId,
            };

            foreach (string clinicalScope in ClinicalScopes)
            {
                clone.ClinicalScopes.Add(clinicalScope);
            }

            foreach (ScopeRestriction scopeRestriction in AllowedResourceActions)
            {
                clone.AllowedResourceActions.Add(scopeRestriction);
            }

            return clone;
        }
    }
}
