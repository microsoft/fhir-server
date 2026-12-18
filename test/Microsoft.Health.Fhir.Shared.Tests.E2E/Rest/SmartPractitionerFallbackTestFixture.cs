// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Generic;
using Hl7.Fhir.Model;
using Microsoft.Health.Fhir.Tests.Common.FixtureParameters;
using Microsoft.Health.Fhir.Tests.E2E.Common;
using Task = System.Threading.Tasks.Task;

namespace Microsoft.Health.Fhir.Tests.E2E.Rest
{
    /// <summary>
    /// Creates resources inside and outside the compartment of the practitioner the SMART test client signs in as.
    /// </summary>
    public sealed class SmartPractitionerFallbackTestFixture : HttpIntegrationTestFixture<StartupWithSmartPractitionerFallback>
    {
        private const string OtherPractitioner = "Practitioner/smart-practitioner-B";

        public SmartPractitionerFallbackTestFixture(DataStore dataStore, Format format, TestFhirServerFactory testFhirServerFactory)
            : base(dataStore, format, testFhirServerFactory)
        {
        }

        public Patient PatientInCompartment { get; private set; }

        public Patient PatientOutsideCompartment { get; private set; }

        public Observation FinalObservationInCompartment { get; private set; }

        public Observation PreliminaryObservationInCompartment { get; private set; }

        public Observation FinalObservationOutsideCompartment { get; private set; }

        protected override async Task OnInitializedAsync()
        {
            // The fallback is enabled by the startup type, which only applies to the in-proc server.
            if (!IsUsingInProcTestServer)
            {
                return;
            }

            string practitioner = $"Practitioner/{TestApplications.SmartPractitionerA.ClientId}";
            TestFhirClient adminClient = TestFhirClient.CreateClientForClientApplication(TestApplications.AdminUser);

            PatientInCompartment = await adminClient.CreateAsync(CreatePatient(practitioner));
            PatientOutsideCompartment = await adminClient.CreateAsync(CreatePatient(OtherPractitioner));
            FinalObservationInCompartment = await adminClient.CreateAsync(CreateObservation(practitioner, ObservationStatus.Final));
            PreliminaryObservationInCompartment = await adminClient.CreateAsync(CreateObservation(practitioner, ObservationStatus.Preliminary));
            FinalObservationOutsideCompartment = await adminClient.CreateAsync(CreateObservation(OtherPractitioner, ObservationStatus.Final));
        }

        private static Patient CreatePatient(string generalPractitioner)
        {
            return new Patient
            {
                GeneralPractitioner = new List<ResourceReference> { new ResourceReference(generalPractitioner) },
            };
        }

        private static Observation CreateObservation(string performer, ObservationStatus status)
        {
            return new Observation
            {
                Status = status,
                Code = new CodeableConcept("http://loinc.org", "1234-5"),
                Performer = new List<ResourceReference> { new ResourceReference(performer) },
            };
        }
    }
}
