// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Generic;
using System.Collections.Immutable;
using Microsoft.Health.Fhir.Core.Features.Security;

namespace Microsoft.Health.Fhir.Core.Configs
{
    public class AuthorizationConfiguration
    {
        public string RolesClaim { get; set; } = "roles";

        public bool Enabled { get; set; }

        public IReadOnlyList<Role> Roles { get; internal set; } = ImmutableList<Role>.Empty;

        public IReadOnlyList<string> ScopesClaim { get; set; } = new List<string>() { "scp" };

        public string FhirUserClaim { get; set; } = "fhirUser";

        public string ExtensionFhirUserClaim { get; set; } = "extension_fhirUser";

        // Default is true: a missing or invalid fhirUser claim for user-context SMART scopes
        // results in a 400 Bad Request rather than silently omitting the user's compartment filter.
        // Patient scopes always require a valid patient context, independently of this setting.
        // Set to false only when a deployment explicitly needs legacy permissive user-scope behavior.
        public bool ErrorOnMissingFhirUserClaim { get; set; } = true;

        // Default is false: a patient-level SMART scope presented with a Practitioner fhirUser and no
        // patient claim is rejected, because the server cannot bind the scope to a single patient.
        // Set to true only when the identity provider cannot supply the patient launch context: the
        // request is then authorized as if the scopes were user-level, i.e. limited to the
        // practitioner's compartment and the scopes' resource type and search restrictions. This
        // grants more than the single patient the scope describes.
        public bool UsePractitionerCompartmentForPatientScopes { get; set; } = false;

        public bool EnableSmartWithoutAuth { get; set; } = false;
    }
}
