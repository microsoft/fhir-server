// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Hl7.Fhir.Model;
using Hl7.Fhir.Serialization;
using Microsoft.Health.Fhir.Client;
using Microsoft.Health.Fhir.Core.Features;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Fhir.Tests.Common.FixtureParameters;
using Microsoft.Health.Fhir.Tests.E2E.Common;
using Microsoft.Health.Fhir.Tests.E2E.Extensions;
using Microsoft.Health.Test.Utilities;
using Xunit;
using Task = System.Threading.Tasks.Task;

namespace Microsoft.Health.Fhir.Tests.E2E.Rest
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.SmartOnFhir)]
    [HttpIntegrationFixtureArgumentSets(DataStore.All, Format.Json)]
    public class SmartPatientScopeTests : IClassFixture<HttpIntegrationTestFixture>
    {
        private readonly HttpIntegrationTestFixture _fixture;

        public SmartPatientScopeTests(HttpIntegrationTestFixture fixture)
        {
            _fixture = fixture;
        }

        [Theory]
        [InlineData("patient/*.read", "Patient")]
        [InlineData("patient/*.rs", "Observation")]
        [InlineData("patient/*.rs", "MedicationRequest")]
        [InlineData("patient/*.read", "Patient/other-patient")]
        [InlineData("patient/*.rs", "Observation/other-observation")]
        public async Task GivenPractitionerIdentityWithoutPatientContext_WhenUsingPatientScope_ThenRequestIsRejected(string scope, string path)
        {
            Assert.SkipWhen(!_fixture.IsUsingInProcTestServer, "Requires in-proc development identity provider to issue SMART scopes.");
            using HttpClient client = await CreateSmartClientAsync(TestApplications.SmartPractitionerA, scope);

            using HttpResponseMessage response = await client.GetAsync(path);
            var outcome = new FhirJsonParser().Parse<OperationOutcome>(await response.Content.ReadAsStringAsync());

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var issue = Assert.Single(outcome.Issue);
            Assert.Equal(OperationOutcome.IssueType.Invalid, issue.Code);
            Assert.Contains("Patient-level SMART scopes require", issue.Diagnostics);
        }

        [Theory]
        [InlineData("patient/Patient.read", true)]
        [InlineData("patient/Patient.rs", true)]
        [InlineData("user/Patient.read", false)]
        public async Task GivenExistingSmartIdentity_WhenSearching_ThenCompatibleScopesRemainSupported(string scope, bool patientIdentity)
        {
            Assert.SkipWhen(!_fixture.IsUsingInProcTestServer, "Requires in-proc development identity provider to issue SMART scopes.");
            using HttpClient client = await CreateSmartClientAsync(
                patientIdentity ? TestApplications.SmartPatientA : TestApplications.SmartPractitionerA, scope);

            using HttpResponseMessage response = await client.GetAsync("Patient");

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        [Fact]
        [HttpIntegrationFixtureArgumentSets(DataStore.SqlServer, Format.Json)]
        public async Task GivenReferenceScopedObservation_WhenReadingWithForwardedPrefix_ThenPrivateLocalObservationIsDisclosed()
        {
            Assert.SkipWhen(!_fixture.IsUsingInProcTestServer, "Requires in-proc development identity provider to issue SMART scopes.");
            var writer = _fixture.TestFhirClient.CreateClientForClientApplication(TestApplications.AdminUser);
            var resources = new List<Resource>();

            try
            {
                string absoluteSubject = new Uri(_fixture.TestFhirServer.BaseAddress, "injected/Patient/fwpatient19").AbsoluteUri;

                using var allowed = await writer.CreateAsync(new Observation
                {
                    Status = ObservationStatus.Final,
                    Code = new CodeableConcept("http://loinc.org", "1234-5"),
                    Subject = new ResourceReference(absoluteSubject),
                    Value = new FhirString("SYNTH_ALLOWED_FWREF_19"),
                });
                resources.Add(allowed.Resource);

                using var localPrivate = await writer.CreateAsync(new Observation
                {
                    Status = ObservationStatus.Final,
                    Code = new CodeableConcept("http://loinc.org", "1234-5"),
                    Subject = new ResourceReference("Patient/fwpatient19"),
                    Value = new FhirString("SYNTH_PRIVATE_FWREF_19"),
                });
                resources.Add(localPrivate.Resource);

                using var localOther = await writer.CreateAsync(new Observation
                {
                    Status = ObservationStatus.Final,
                    Code = new CodeableConcept("http://loinc.org", "1234-5"),
                    Subject = new ResourceReference("Patient/fwother19"),
                    Value = new FhirString("SYNTH_OTHER_FWPRE_19"),
                });
                resources.Add(localOther.Resource);

                using HttpClient reader = await CreateSmartClientAsync(
                    TestApplications.SmartUserClient,
                    $"system/Observation.rs?subject={Uri.EscapeDataString(absoluteSubject)}");
                var parser = new FhirJsonParser();

                using HttpResponseMessage allowedRead = await reader.GetAsync($"Observation/{allowed.Resource.Id}");
                using HttpResponseMessage privateRead = await reader.GetAsync($"Observation/{localPrivate.Resource.Id}");
                using HttpResponseMessage otherRead = await reader.GetAsync($"Observation/{localOther.Resource.Id}");

                Assert.Equal(HttpStatusCode.OK, allowedRead.StatusCode);
                Assert.Equal(HttpStatusCode.NotFound, privateRead.StatusCode);
                Assert.Equal(HttpStatusCode.NotFound, otherRead.StatusCode);
                Assert.Equal("SYNTH_ALLOWED_FWREF_19", Assert.IsType<FhirString>(parser.Parse<Observation>(await allowedRead.Content.ReadAsStringAsync()).Value).Value);

                using var anonymous = new HttpClient(_fixture.TestFhirServer.CreateMessageHandler())
                {
                    BaseAddress = _fixture.TestFhirServer.BaseAddress,
                };
                using HttpResponseMessage anonymousRead = await anonymous.GetAsync($"Observation/{localPrivate.Resource.Id}");
                Assert.Equal(HttpStatusCode.Unauthorized, anonymousRead.StatusCode);

                reader.DefaultRequestHeaders.Add("X-Forwarded-Prefix", "/injected");
                using HttpResponseMessage privateReadWithPrefix = await reader.GetAsync($"Observation/{localPrivate.Resource.Id}");
                using HttpResponseMessage otherReadWithPrefix = await reader.GetAsync($"Observation/{localOther.Resource.Id}");
                using HttpResponseMessage allowedReadWithPrefix = await reader.GetAsync($"Observation/{allowed.Resource.Id}");

                Assert.Equal(HttpStatusCode.OK, privateReadWithPrefix.StatusCode);
                Assert.Equal(HttpStatusCode.NotFound, otherReadWithPrefix.StatusCode);
                Assert.Equal(HttpStatusCode.NotFound, allowedReadWithPrefix.StatusCode);
                Assert.Equal("SYNTH_PRIVATE_FWREF_19", Assert.IsType<FhirString>(parser.Parse<Observation>(await privateReadWithPrefix.Content.ReadAsStringAsync()).Value).Value);
            }
            finally
            {
                foreach (Resource resource in resources.AsEnumerable().Reverse())
                {
                    await writer.HardDeleteAsync(resource);
                }
            }
        }

        [Fact]
        [HttpIntegrationFixtureArgumentSets(DataStore.SqlServer, Format.Json)]
        public async Task GivenReferenceScopedObservation_WhenSearchingWithForwardedPrefix_ThenUnfilteredSearchDisclosesPrivateObservation()
        {
            Assert.SkipWhen(!_fixture.IsUsingInProcTestServer, "Requires in-proc development identity provider to issue SMART scopes.");
            var writer = _fixture.TestFhirClient.CreateClientForClientApplication(TestApplications.AdminUser);
            var resources = new List<Resource>();

            try
            {
                string absoluteSubject = new Uri(_fixture.TestFhirServer.BaseAddress, "injected/Patient/fwpatient19").AbsoluteUri;

                using var allowed = await writer.CreateAsync(new Observation
                {
                    Status = ObservationStatus.Final,
                    Code = new CodeableConcept("http://loinc.org", "1234-5"),
                    Subject = new ResourceReference(absoluteSubject),
                    Value = new FhirString("SYNTH_ALLOWED_FWREF_19"),
                });
                resources.Add(allowed.Resource);

                using var localPrivate = await writer.CreateAsync(new Observation
                {
                    Status = ObservationStatus.Final,
                    Code = new CodeableConcept("http://loinc.org", "1234-5"),
                    Subject = new ResourceReference("Patient/fwpatient19"),
                    Value = new FhirString("SYNTH_PRIVATE_FWREF_19"),
                });
                resources.Add(localPrivate.Resource);

                using var localOther = await writer.CreateAsync(new Observation
                {
                    Status = ObservationStatus.Final,
                    Code = new CodeableConcept("http://loinc.org", "1234-5"),
                    Subject = new ResourceReference("Patient/fwother19"),
                    Value = new FhirString("SYNTH_OTHER_FWPRE_19"),
                });
                resources.Add(localOther.Resource);

                using HttpClient reader = await CreateSmartClientAsync(
                    TestApplications.SmartUserClient,
                    $"system/Observation.rs?subject={Uri.EscapeDataString(absoluteSubject)}");

                using HttpResponseMessage search = await reader.GetAsync("Observation?_count=10");
                Assert.Equal(HttpStatusCode.OK, search.StatusCode);
                string searchBody = await search.Content.ReadAsStringAsync();
                Assert.Contains("SYNTH_ALLOWED_FWREF_19", searchBody);
                Assert.DoesNotContain("SYNTH_PRIVATE_FWREF_19", searchBody);
                Assert.DoesNotContain("SYNTH_OTHER_FWPRE_19", searchBody);

                reader.DefaultRequestHeaders.Add("X-Forwarded-Prefix", "/injected");
                using HttpResponseMessage searchWithPrefix = await reader.GetAsync("Observation?_count=10");
                Assert.Equal(HttpStatusCode.OK, searchWithPrefix.StatusCode);
                string searchBodyWithPrefix = await searchWithPrefix.Content.ReadAsStringAsync();
                Assert.Contains("SYNTH_PRIVATE_FWREF_19", searchBodyWithPrefix);
                Assert.DoesNotContain("SYNTH_OTHER_FWPRE_19", searchBodyWithPrefix);
            }
            finally
            {
                foreach (Resource resource in resources.AsEnumerable().Reverse())
                {
                    await writer.HardDeleteAsync(resource);
                }
            }
        }

        [Fact]
        [HttpIntegrationFixtureArgumentSets(DataStore.SqlServer, Format.Json)]
        public async Task GivenPerformerScopedObservationWithDotSegmentReference_WhenReading_ThenOtherPatientsObservationIsNotDisclosed()
        {
            Assert.SkipWhen(!_fixture.IsUsingInProcTestServer, "Requires in-proc development identity provider to issue SMART scopes.");
            var writer = _fixture.TestFhirClient.CreateClientForClientApplication(TestApplications.AdminUser);
            var resources = new List<Resource>();

            try
            {
                await SeedDotSegmentObservationsAsync(writer, resources);

                using HttpClient reader = await CreateSmartClientAsync(
                    TestApplications.SmartUserClient,
                    $"system/Observation.rs?performer={Uri.EscapeDataString("Patient/refdot-a")}");
                var parser = new FhirJsonParser();

                using HttpResponseMessage allowedRead = await reader.GetAsync("Observation/refdot-allowed");
                using HttpResponseMessage privateRead = await reader.GetAsync("Observation/refdot-private");
                using HttpResponseMessage unrelatedRead = await reader.GetAsync("Observation/refdot-unrelated");
                using HttpResponseMessage patientBRead = await reader.GetAsync("Patient/refdot-b");

                Assert.Equal(HttpStatusCode.OK, allowedRead.StatusCode);
                Assert.Equal("SYNTH_REFDOT_ALLOWED", Assert.IsType<FhirString>(parser.Parse<Observation>(await allowedRead.Content.ReadAsStringAsync()).Value).Value);
                Assert.Equal(HttpStatusCode.NotFound, unrelatedRead.StatusCode);
                Assert.Equal(HttpStatusCode.Forbidden, patientBRead.StatusCode);

                // The performer reference resolves to Patient B, so it must not satisfy the Patient A scope.
                Assert.Equal(HttpStatusCode.NotFound, privateRead.StatusCode);
                Assert.DoesNotContain("SYNTH_REFDOT_PRIVATE", await privateRead.Content.ReadAsStringAsync());

                using var anonymous = new HttpClient(_fixture.TestFhirServer.CreateMessageHandler())
                {
                    BaseAddress = _fixture.TestFhirServer.BaseAddress,
                };
                using HttpResponseMessage anonymousRead = await anonymous.GetAsync("Observation/refdot-private");
                Assert.Equal(HttpStatusCode.Unauthorized, anonymousRead.StatusCode);
            }
            finally
            {
                foreach (Resource resource in resources.AsEnumerable().Reverse())
                {
                    await writer.HardDeleteAsync(resource);
                }
            }
        }

        [Fact]
        [HttpIntegrationFixtureArgumentSets(DataStore.SqlServer, Format.Json)]
        public async Task GivenPerformerScopedObservationWithDotSegmentReference_WhenSearching_ThenUnfilteredSearchDoesNotDiscloseOtherPatientsObservation()
        {
            Assert.SkipWhen(!_fixture.IsUsingInProcTestServer, "Requires in-proc development identity provider to issue SMART scopes.");
            var writer = _fixture.TestFhirClient.CreateClientForClientApplication(TestApplications.AdminUser);
            var resources = new List<Resource>();

            try
            {
                await SeedDotSegmentObservationsAsync(writer, resources);

                using HttpClient reader = await CreateSmartClientAsync(
                    TestApplications.SmartUserClient,
                    $"system/Observation.rs?performer={Uri.EscapeDataString("Patient/refdot-a")}");

                using HttpResponseMessage search = await reader.GetAsync("Observation?_count=10");

                Assert.Equal(HttpStatusCode.OK, search.StatusCode);
                string searchBody = await search.Content.ReadAsStringAsync();
                Assert.Contains("SYNTH_REFDOT_ALLOWED", searchBody);
                Assert.DoesNotContain("SYNTH_REFDOT_UNRELATED", searchBody);
                Assert.DoesNotContain("SYNTH_REFDOT_PRIVATE", searchBody);
            }
            finally
            {
                foreach (Resource resource in resources.AsEnumerable().Reverse())
                {
                    await writer.HardDeleteAsync(resource);
                }
            }
        }

        [Fact]
        [HttpIntegrationFixtureArgumentSets(DataStore.SqlServer, Format.Json)]
        public async Task GivenPerformerScopedObservationWithDotSegmentReference_WhenReadingAsTheResolvedPatientsReader_ThenObservationIsReturned()
        {
            Assert.SkipWhen(!_fixture.IsUsingInProcTestServer, "Requires in-proc development identity provider to issue SMART scopes.");
            var writer = _fixture.TestFhirClient.CreateClientForClientApplication(TestApplications.AdminUser);
            var resources = new List<Resource>();

            try
            {
                await SeedDotSegmentObservationsAsync(writer, resources);

                using HttpClient reader = await CreateSmartClientAsync(
                    TestApplications.SmartUserClient,
                    $"system/Observation.rs?performer={Uri.EscapeDataString("Patient/refdot-b")}");

                using HttpResponseMessage allowedRead = await reader.GetAsync("Observation/refdot-allowed");
                using HttpResponseMessage privateRead = await reader.GetAsync("Observation/refdot-private");
                using HttpResponseMessage unrelatedRead = await reader.GetAsync("Observation/refdot-unrelated");

                Assert.Equal(HttpStatusCode.NotFound, allowedRead.StatusCode);
                Assert.Equal(HttpStatusCode.OK, privateRead.StatusCode);
                Assert.Equal(HttpStatusCode.OK, unrelatedRead.StatusCode);
            }
            finally
            {
                foreach (Resource resource in resources.AsEnumerable().Reverse())
                {
                    await writer.HardDeleteAsync(resource);
                }
            }
        }

        [Fact]
        [HttpIntegrationFixtureArgumentSets(DataStore.SqlServer, Format.Json)]
        public async Task GivenObservationWithDotSegmentReferenceEscapingItsStart_WhenSearchingOrReading_ThenItIsNotIndexedAsALocalPatient()
        {
            Assert.SkipWhen(!_fixture.IsUsingInProcTestServer, "Requires in-proc development identity provider to issue SMART scopes.");
            var writer = _fixture.TestFhirClient.CreateClientForClientApplication(TestApplications.AdminUser);
            var resources = new List<Resource>();

            try
            {
                await SeedDotSegmentObservationsAsync(writer, resources);

                using var escaping = await writer.UpdateAsync(new Observation
                {
                    Id = "refdot-escaping",
                    Status = ObservationStatus.Final,
                    Code = new CodeableConcept("http://loinc.org", "1234-5"),
                    Subject = new ResourceReference("Patient/refdot-b"),
                    Performer = new List<ResourceReference> { new ResourceReference("../Patient/refdot-b") },
                    Value = new FhirString("SYNTH_REFDOT_ESCAPING"),
                });
                resources.Add(escaping.Resource);

                using var forB = await writer.SearchAsync("Observation?performer=Patient%2Frefdot-b");

                Assert.DoesNotContain(forB.Resource.Entry, e => e.Resource.Id == "refdot-escaping");

                using HttpClient readerForB = await CreateSmartClientAsync(
                    TestApplications.SmartUserClient,
                    $"system/Observation.rs?performer={Uri.EscapeDataString("Patient/refdot-b")}");
                using HttpResponseMessage escapingRead = await readerForB.GetAsync("Observation/refdot-escaping");

                Assert.Equal(HttpStatusCode.NotFound, escapingRead.StatusCode);
            }
            finally
            {
                foreach (Resource resource in resources.AsEnumerable().Reverse())
                {
                    await writer.HardDeleteAsync(resource);
                }
            }
        }

        [Fact]
        [HttpIntegrationFixtureArgumentSets(DataStore.SqlServer, Format.Json)]
        public async Task GivenObservationWithDotSegmentPerformerReference_WhenSearchingWithoutSmartScopes_ThenItIsFoundByTheResolvedPatient()
        {
            var writer = _fixture.TestFhirClient.CreateClientForClientApplication(TestApplications.AdminUser);
            var resources = new List<Resource>();

            try
            {
                await SeedDotSegmentObservationsAsync(writer, resources);

                using var forB = await writer.SearchAsync("Observation?performer=Patient%2Frefdot-b");
                using var forA = await writer.SearchAsync("Observation?performer=Patient%2Frefdot-a");

                Assert.Equal(
                    new[] { "refdot-private", "refdot-unrelated" },
                    forB.Resource.Entry.Select(e => e.Resource.Id).OrderBy(id => id));
                Assert.Equal(
                    new[] { "refdot-allowed" },
                    forA.Resource.Entry.Select(e => e.Resource.Id).OrderBy(id => id));
            }
            finally
            {
                foreach (Resource resource in resources.AsEnumerable().Reverse())
                {
                    await writer.HardDeleteAsync(resource);
                }
            }
        }

        [Theory]
        [InlineData(false, false, false, false)]
        [InlineData(false, true, false, false)]
        [InlineData(true, false, false, false)]
        [InlineData(true, true, false, false)]
        [InlineData(false, false, true, false)]
        [InlineData(false, true, true, false)]
        [InlineData(true, false, true, false)]
        [InlineData(true, true, true, false)]
        [InlineData(false, false, false, true)]
        [InlineData(false, true, false, true)]
        [InlineData(true, false, false, true)]
        [InlineData(true, true, false, true)]
        [InlineData(false, false, true, true)]
        [InlineData(false, true, true, true)]
        [InlineData(true, false, true, true)]
        [InlineData(true, true, true, true)]
        [HttpIntegrationFixtureArgumentSets(DataStore.SqlServer, Format.Json)]
        public async Task GivenReferenceFilteredSystemScopes_WhenIncludingResources_ThenEachCandidateMustSatisfyItsOwnScope(
            bool typedObservationScope,
            bool typedPatientScope,
            bool reversed,
            bool wildcard)
        {
            // Arrange
            Assert.SkipWhen(!_fixture.IsUsingInProcTestServer, "Requires in-proc development identity provider to issue SMART scopes.");
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B.");
            var adminClient = _fixture.TestFhirClient.CreateClientForClientApplication(TestApplications.AdminUser);
            var resources = new List<Resource>();
            async Task<T> CreateResourceAsync<T>(T resource)
                where T : Resource
            {
                using var response = await adminClient.CreateAsync(resource);
                resources.Add(response.Resource);
                return response.Resource;
            }

            var failures = new List<Exception>();
            Exception testFailure = await Record.ExceptionAsync(async () =>
            {
                Practitioner practitionerA = await CreateResourceAsync(new Practitioner());
                Practitioner practitionerB = await CreateResourceAsync(new Practitioner());
                Patient patientA = await CreateResourceAsync(new Patient
                {
                    GeneralPractitioner = new List<ResourceReference> { new ResourceReference($"Practitioner/{practitionerA.Id}") },
                });
                Patient patientB = await CreateResourceAsync(new Patient
                {
                    GeneralPractitioner = new List<ResourceReference> { new ResourceReference($"Practitioner/{practitionerB.Id}") },
                    Name = new List<HumanName> { new HumanName { Family = "SYNTHETIC_RESTRICTED_PATIENT" } },
                });
                Observation allowedObservation = await CreateResourceAsync(new Observation
                {
                    Status = ObservationStatus.Final,
                    Code = new CodeableConcept("http://loinc.org", "1234-5"),
                    Subject = new ResourceReference($"Patient/{patientA.Id}"),
                    Performer = new List<ResourceReference> { new ResourceReference($"Practitioner/{practitionerA.Id}") },
                });
                Observation outsidePatientObservation = await CreateResourceAsync(new Observation
                {
                    Status = ObservationStatus.Final,
                    Code = new CodeableConcept("http://loinc.org", "1234-5"),
                    Subject = new ResourceReference($"Patient/{patientB.Id}"),
                    Performer = new List<ResourceReference> { new ResourceReference($"Practitioner/{practitionerA.Id}") },
                });
                Observation restrictedObservation = await CreateResourceAsync(new Observation
                {
                    Status = ObservationStatus.Final,
                    Code = new CodeableConcept("http://loinc.org", "1234-5"),
                    Subject = new ResourceReference($"Patient/{patientA.Id}"),
                    Performer = new List<ResourceReference> { new ResourceReference($"Practitioner/{practitionerB.Id}") },
                });
                string observationScopeValue = typedObservationScope ? $"Practitioner/{practitionerA.Id}" : practitionerA.Id;
                string patientScopeValue = typedPatientScope ? $"Practitioner/{practitionerA.Id}" : practitionerA.Id;
                using HttpClient client = await CreateSmartClientAsync(
                    TestApplications.SmartUserClient,
                    $"system/Observation.rs?performer={observationScopeValue} system/Patient.rs?general-practitioner={patientScopeValue}");
                string resourceType = reversed ? "Patient" : "Observation";
                string parameter = reversed ? "_revinclude" : "_include";
                string relationship = wildcard ? "*:*" : "Observation:subject";

                // Act
                using HttpResponseMessage response = await client.GetAsync($"{resourceType}?{parameter}={relationship}&_count=100");

                // Assert
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                var parser = new FhirJsonParser();
                var bundle = parser.Parse<Bundle>(await response.Content.ReadAsStringAsync());
                Assert.Null(bundle.NextLink);
                Assert.DoesNotContain(bundle.Link, link => link.Relation == "related");
                Assert.DoesNotContain(bundle.Entry, entry => entry.Resource is Patient patient && patient.Id == patientB.Id);
                Assert.DoesNotContain(bundle.Entry, entry => entry.Resource is Observation observation && observation.Id == restrictedObservation.Id);
                Assert.Equal(reversed ? 2 : 3, bundle.Entry.Count);
                Assert.Contains(bundle.Entry, entry =>
                    entry.Resource is Patient patient && patient.Id == patientA.Id &&
                    entry.Search.Mode == (reversed ? Bundle.SearchEntryMode.Match : Bundle.SearchEntryMode.Include));
                Assert.Contains(bundle.Entry, entry =>
                    entry.Resource is Observation observation && observation.Id == allowedObservation.Id &&
                    entry.Search.Mode == (reversed ? Bundle.SearchEntryMode.Include : Bundle.SearchEntryMode.Match));
                if (!reversed)
                {
                    Assert.Contains(bundle.Entry, entry =>
                        entry.Resource is Observation observation && observation.Id == outsidePatientObservation.Id &&
                        entry.Search.Mode == Bundle.SearchEntryMode.Match);
                }

                using HttpResponseMessage patientRead = await client.GetAsync($"Patient/{patientB.Id}");
                Assert.Equal(HttpStatusCode.NotFound, patientRead.StatusCode);
                using HttpResponseMessage patientSearch = await client.GetAsync($"Patient?_id={patientB.Id}");
                Assert.Equal(HttpStatusCode.OK, patientSearch.StatusCode);
                Assert.Empty(parser.Parse<Bundle>(await patientSearch.Content.ReadAsStringAsync()).Entry);
                using HttpResponseMessage observationRead = await client.GetAsync($"Observation/{outsidePatientObservation.Id}");
                Assert.Equal(HttpStatusCode.OK, observationRead.StatusCode);
                Assert.Equal(outsidePatientObservation.Id, parser.Parse<Observation>(await observationRead.Content.ReadAsStringAsync()).Id);
            });

            if (testFailure != null)
            {
                failures.Add(testFailure);
            }

            foreach (Resource resource in resources.AsEnumerable().Reverse())
            {
                Exception cleanupFailure = await Record.ExceptionAsync(
                    () => adminClient.HardDeleteAsync(resource));

                if (cleanupFailure != null)
                {
                    failures.Add(cleanupFailure);
                }
            }

            if (failures.Count == 1)
            {
                ExceptionDispatchInfo.Capture(failures[0]).Throw();
            }

            if (failures.Count > 1)
            {
                throw new AggregateException("Test and/or resource cleanup failed.", failures);
            }
        }

        // Patient $everything must not disclose a seealso target when the caller cannot read the patient in the URL.
        [Fact]
        [Trait(Traits.Category, Categories.PatientEverything)]
        [HttpIntegrationFixtureArgumentSets(DataStore.SqlServer, Format.Json)]
        public async Task GivenPractitionerCannotReadAlias_WhenPatientEverythingFollowsSeeAlso_ThenLinkedPatientIsNotDisclosed()
        {
            Assert.SkipWhen(!_fixture.IsUsingInProcTestServer, "Requires in-proc development identity provider to issue SMART scopes.");
            TestFhirClient admin = _fixture.TestFhirClient.CreateClientForClientApplication(TestApplications.AdminUser);
            var created = new List<Resource>();
            string marker = NewMarker();

            await RunAndCleanupAsync(
                async () =>
                {
                    string practitioner = $"Practitioner/{TestApplications.SmartPractitionerA.ClientId}";
                    Patient robin = await PutPatientAsync(
                        admin,
                        created,
                        patient =>
                        {
                            patient.Name = new List<HumanName> { new HumanName { Text = marker + "-robin" } };
                            patient.BirthDate = "1980-01-01";
                            patient.GeneralPractitioner = new List<ResourceReference> { new ResourceReference(practitioner) };
                        });
                    Patient alias = await PutPatientAsync(
                        admin,
                        created,
                        patient =>
                        {
                            patient.Name = new List<HumanName>
                            {
                                new HumanName { Use = HumanName.NameUse.Anonymous, Text = marker + "-alias" },
                            };
                            patient.Link = SeeAlso(robin.Id);
                        });
                    Patient hidden = await PutPatientAsync(
                        admin,
                        created,
                        patient => patient.Name = new List<HumanName> { new HumanName { Text = marker + "-hidden" } });
                    Patient control = await PutPatientAsync(
                        admin,
                        created,
                        patient => patient.Link = SeeAlso(hidden.Id));

                    using HttpClient client = await CreateSmartClientAsync(TestApplications.SmartPractitionerA, "user/*.read");
                    (HttpStatusCode aliasStatus, _) = await GetAsync(client, $"Patient/{alias.Id}");
                    (HttpStatusCode robinStatus, _) = await GetAsync(client, $"Patient/{robin.Id}");
                    Assert.Equal(HttpStatusCode.NotFound, aliasStatus);
                    Assert.Equal(HttpStatusCode.OK, robinStatus);

                    (HttpStatusCode everythingStatus, string everythingBody) = await GetAsync(client, $"Patient/{alias.Id}/$everything?_type=Patient");
                    Assert.Equal(HttpStatusCode.OK, everythingStatus);
                    AssertNotDisclosed(everythingBody, robin.Id, marker + "-robin");

                    (HttpStatusCode controlStatus, string controlBody) = await GetAsync(client, $"Patient/{control.Id}/$everything?_type=Patient");
                    Assert.Equal(HttpStatusCode.OK, controlStatus);
                    AssertNotDisclosed(controlBody, hidden.Id, marker + "-hidden");
                },
                admin,
                created);
        }

        [Fact]
        [Trait(Traits.Category, Categories.PatientEverything)]
        [HttpIntegrationFixtureArgumentSets(DataStore.SqlServer, Format.Json)]
        public async Task GivenPatientCannotReadRecord_WhenPatientEverythingFollowsSeeAlso_ThenSharedResourceIsNotDisclosed()
        {
            Assert.SkipWhen(!_fixture.IsUsingInProcTestServer, "Requires in-proc development identity provider to issue SMART scopes.");
            TestFhirClient admin = _fixture.TestFhirClient.CreateClientForClientApplication(TestApplications.AdminUser);
            var created = new List<Resource>();
            string marker = NewMarker();
            string patientA = TestApplications.SmartPatientA.ClientId;

            await RunAndCleanupAsync(
                async () =>
                {
                    Patient alias = await PutPatientAsync(
                        admin,
                        created,
                        patient => patient.Name = new List<HumanName>
                        {
                            new HumanName { Use = HumanName.NameUse.Anonymous, Text = marker + "-alias" },
                        });
                    Patient bo = await PutPatientAsync(
                        admin,
                        created,
                        patient =>
                        {
                            patient.Name = new List<HumanName> { new HumanName { Text = marker + "-bo" } };
                            patient.Link = SeeAlso(alias.Id);
                        });
                    using FhirResponse<Communication> notice = await admin.UpdateAsync(new Communication
                    {
                        Id = NewId(),
                        Status = EventStatus.Completed,
                        Subject = new ResourceReference($"Patient/{alias.Id}"),
                        Recipient = new List<ResourceReference> { new ResourceReference($"Patient/{patientA}") },
                        Payload = new List<Communication.PayloadComponent>
                        {
                            new Communication.PayloadComponent { Content = new FhirString(marker + "-notice") },
                        },
                    });
                    created.Add(notice.Resource);

                    using HttpClient client = await CreateSmartClientAsync(TestApplications.SmartPatientA, "patient/*.read");
                    (HttpStatusCode boStatus, _) = await GetAsync(client, $"Patient/{bo.Id}");
                    (HttpStatusCode noticeStatus, string noticeBody) = await GetAsync(client, $"Communication/{notice.Resource.Id}");
                    Assert.Equal(HttpStatusCode.NotFound, boStatus);
                    Assert.Equal(HttpStatusCode.OK, noticeStatus);
                    Assert.Contains(marker + "-notice", noticeBody, StringComparison.Ordinal);

                    (HttpStatusCode everythingStatus, string everythingBody) = await GetAsync(
                        client,
                        $"Patient/{bo.Id}/$everything?_type=Communication");
                    Assert.Equal(HttpStatusCode.OK, everythingStatus);
                    AssertNotDisclosed(everythingBody, alias.Id, notice.Resource.Id, marker + "-notice", marker + "-alias");
                },
                admin,
                created);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        [Trait(Traits.Category, Categories.PatientEverything)]
        [HttpIntegrationFixtureArgumentSets(DataStore.SqlServer, Format.Json)]
        public async Task GivenTamperedContinuationToken_WhenParentCannotBeRead_ThenSeeAlsoTargetIsNotDisclosed(bool deletedParent)
        {
            Assert.SkipWhen(!_fixture.IsUsingInProcTestServer, "Requires in-proc development identity provider to issue SMART scopes.");
            TestFhirClient admin = _fixture.TestFhirClient.CreateClientForClientApplication(TestApplications.AdminUser);
            var created = new List<Resource>();
            string marker = NewMarker();
            string patientA = TestApplications.SmartPatientA.ClientId;

            await RunAndCleanupAsync(
                async () =>
                {
                    Patient secret = await PutPatientAsync(
                        admin,
                        created,
                        patient => patient.Name = new List<HumanName> { new HumanName { Text = marker + "-secret" } });
                    Patient refused = await PutPatientAsync(
                        admin,
                        created,
                        patient => patient.Link = SeeAlso(secret.Id));
                    string parentVersionId = refused.Meta.VersionId;

                    // The last phase must return something the caller can already see, or the server follows the link
                    // internally and never puts the target id in a client-visible token. Before R5 that phase is the
                    // Device revinclude. In R5 it is the non-date compartment search.
                    string baitId;
                    string scope;
                    int phase;
#if Stu3 || R4 || R4B
                    var device = new Device { Id = NewId() }.AssignPatient(new ResourceReference($"Patient/{patientA}"));
                    using (FhirResponse<Device> deviceResponse = await admin.UpdateAsync(device))
                    {
                        created.Add(deviceResponse.Resource);
                        baitId = deviceResponse.Resource.Id;
                    }

                    scope = "patient/Device.read";
                    phase = 3;
#else
                    using (FhirResponse<Communication> bait = await admin.UpdateAsync(new Communication
                    {
                        Id = NewId(),
                        Status = EventStatus.Completed,
                        Recipient = new List<ResourceReference> { new ResourceReference($"Patient/{patientA}") },
                    }))
                    {
                        created.Add(bait.Resource);
                        baitId = bait.Resource.Id;
                    }

                    scope = "patient/*.read";
                    phase = 2;
#endif
                    if (deletedParent)
                    {
                        await admin.DeleteAsync(refused);
                    }

                    using HttpClient client = await CreateSmartClientAsync(TestApplications.SmartPatientA, scope);
                    (HttpStatusCode baitStatus, _) = await GetAsync(client, $"{(phase == 3 ? "Device" : "Communication")}/{baitId}");
                    Assert.Equal(HttpStatusCode.OK, baitStatus);

                    string token = EncodeEverythingToken(phase, patientA, parentVersionId);
                    (HttpStatusCode everythingStatus, string everythingBody) = await GetAsync(
                        client,
                        $"Patient/{refused.Id}/$everything?ct={Uri.EscapeDataString(token)}");
                    Assert.Equal(HttpStatusCode.OK, everythingStatus);
                    AssertNotDisclosed(everythingBody, secret.Id, marker + "-secret");
                    Assert.DoesNotContain(baitId, everythingBody, StringComparison.Ordinal);
                },
                admin,
                created);
        }

        [Fact]
        [Trait(Traits.Category, Categories.PatientEverything)]
        [HttpIntegrationFixtureArgumentSets(DataStore.SqlServer, Format.Json)]
        public async Task GivenCallerCanReadParent_WhenParentHasSeeAlso_ThenLinkedPatientIsReturned()
        {
            Assert.SkipWhen(!_fixture.IsUsingInProcTestServer, "Requires in-proc development identity provider to issue SMART scopes.");
            TestFhirClient admin = _fixture.TestFhirClient.CreateClientForClientApplication(TestApplications.AdminUser);
            var created = new List<Resource>();
            string marker = NewMarker();

            await RunAndCleanupAsync(
                async () =>
                {
                    string practitioner = $"Practitioner/{TestApplications.SmartPractitionerA.ClientId}";
                    Patient linked = await PutPatientAsync(
                        admin,
                        created,
                        patient =>
                        {
                            patient.Name = new List<HumanName> { new HumanName { Text = marker + "-linked" } };
                            patient.GeneralPractitioner = new List<ResourceReference> { new ResourceReference(practitioner) };
                        });
                    Patient parent = await PutPatientAsync(
                        admin,
                        created,
                        patient =>
                        {
                            patient.Name = new List<HumanName> { new HumanName { Text = marker + "-parent" } };
                            patient.GeneralPractitioner = new List<ResourceReference> { new ResourceReference(practitioner) };
                            patient.Link = SeeAlso(linked.Id);
                        });

                    using HttpClient client = await CreateSmartClientAsync(TestApplications.SmartPractitionerA, "user/*.read");
                    var returnedPatientIds = new List<string>();
                    string url = $"Patient/{parent.Id}/$everything?_type=Patient";
                    for (int page = 0; page < 8 && !string.IsNullOrEmpty(url); page++)
                    {
                        (HttpStatusCode status, string body) = await GetAsync(client, url);
                        Assert.Equal(HttpStatusCode.OK, status);
                        Bundle bundle = new FhirJsonParser().Parse<Bundle>(body);
                        returnedPatientIds.AddRange(
                            bundle.Entry?
                                .Select(entry => entry.Resource)
                                .OfType<Patient>()
                                .Select(patient => patient.Id)
                            ?? Enumerable.Empty<string>());
                        url = bundle.NextLink?.ToString();
                    }

                    // The parent's link.other.reference also contains this id. Require the linked Patient entry.
                    Assert.Contains(linked.Id, returnedPatientIds);
                },
                admin,
                created);
        }

        private static async Task SeedDotSegmentObservationsAsync(TestFhirClient writer, List<Resource> resources)
        {
            foreach (string patientId in new[] { "refdot-a", "refdot-b" })
            {
                using var patient = await writer.UpdateAsync(new Patient { Id = patientId });
                resources.Add(patient.Resource);
            }

            (string Id, string Subject, string Performer, string Marker)[] observations =
            [
                ("refdot-allowed", "Patient/refdot-a", "Patient/refdot-a", "SYNTH_REFDOT_ALLOWED"),
                ("refdot-private", "Patient/refdot-b", "Patient/refdot-a/../refdot-b", "SYNTH_REFDOT_PRIVATE"),
                ("refdot-unrelated", "Patient/refdot-b", "Patient/refdot-b", "SYNTH_REFDOT_UNRELATED"),
            ];

            foreach (var (id, subject, performer, marker) in observations)
            {
                using var observation = await writer.UpdateAsync(new Observation
                {
                    Id = id,
                    Status = ObservationStatus.Final,
                    Code = new CodeableConcept("http://loinc.org", "1234-5"),
                    Subject = new ResourceReference(subject),
                    Performer = new List<ResourceReference> { new ResourceReference(performer) },
                    Value = new FhirString(marker),
                });
                resources.Add(observation.Resource);
            }
        }

        private async Task<HttpClient> CreateSmartClientAsync(TestApplication application, string scope)
        {
            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                { "grant_type", application.GrantType },
                { "client_id", application.ClientId },
                { "client_secret", application.ClientSecret },
                { "scope", scope },
                { "resource", AuthenticationSettings.Resource },
            });
            using var authClient = new HttpClient(_fixture.TestFhirServer.CreateMessageHandler());
            using HttpResponseMessage tokenResponse = await authClient.PostAsync(_fixture.TestFhirServer.TokenUri, content);
            tokenResponse.EnsureSuccessStatusCode();
            using JsonDocument token = JsonDocument.Parse(await tokenResponse.Content.ReadAsStringAsync());

            var client = new HttpClient(_fixture.TestFhirServer.CreateMessageHandler())
            {
                BaseAddress = _fixture.TestFhirServer.BaseAddress,
            };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.RootElement.GetProperty("access_token").GetString());
            return client;
        }

        private static async Task<Patient> PutPatientAsync(TestFhirClient admin, List<Resource> created, Action<Patient> configure)
        {
            var patient = new Patient { Id = NewId() };
            configure(patient);
            using FhirResponse<Patient> response = await admin.UpdateAsync(patient);
            created.Add(response.Resource);
            return response.Resource;
        }

        private static List<Patient.LinkComponent> SeeAlso(string patientId)
        {
            return new List<Patient.LinkComponent>
            {
                new Patient.LinkComponent
                {
                    Other = new ResourceReference($"Patient/{patientId}"),
                    Type = Patient.LinkType.Seealso,
                },
            };
        }

        private static string EncodeEverythingToken(int phase, string seeAlsoLinkId, string parentVersionId)
        {
            string json = $"{{\"Phase\":{phase},\"InternalContinuationToken\":null,\"CurrentSeeAlsoLinkId\":{JsonString(seeAlsoLinkId)},\"ParentPatientVersionId\":{JsonString(parentVersionId)}}}";
            return ContinuationTokenEncoder.Encode(json);
        }

        private static string JsonString(string value)
        {
            if (value == null)
            {
                return "null";
            }

            return "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
        }

        private static async Task<(HttpStatusCode StatusCode, string Body)> GetAsync(HttpClient client, string url)
        {
            using HttpResponseMessage response = await client.GetAsync(url);
            return (response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        private static void AssertNotDisclosed(string body, params string[] secrets)
        {
            var haystack = new StringBuilder(body);
            Bundle bundle = new FhirJsonParser().Parse<Bundle>(body);
            if (bundle.Link != null)
            {
                foreach (Bundle.LinkComponent link in bundle.Link)
                {
                    AppendDecodedToken(haystack, link.Url);
                }
            }

            string text = haystack.ToString();
            foreach (string secret in secrets)
            {
                Assert.False(text.Contains(secret, StringComparison.Ordinal), $"$everything disclosed '{secret}'.");
            }
        }

        private static void AppendDecodedToken(StringBuilder haystack, string url)
        {
            string token = QueryParameter(url, KnownQueryParameterNames.ContinuationToken);
            if (string.IsNullOrEmpty(token))
            {
                return;
            }

            haystack.Append(ContinuationTokenEncoder.Decode(token));
        }

        private static string QueryParameter(string url, string name)
        {
            if (string.IsNullOrEmpty(url))
            {
                return null;
            }

            int queryIndex = url.IndexOf('?', StringComparison.Ordinal);
            if (queryIndex < 0 || queryIndex == url.Length - 1)
            {
                return null;
            }

            foreach (string pair in url[(queryIndex + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                string[] parts = pair.Split('=', 2);
                if (parts.Length == 2 && string.Equals(Uri.UnescapeDataString(parts[0]), name, StringComparison.Ordinal))
                {
                    return Uri.UnescapeDataString(parts[1]);
                }
            }

            return null;
        }

        private static async Task RunAndCleanupAsync(Func<Task> test, TestFhirClient admin, List<Resource> created)
        {
            var failures = new List<Exception>();
            Exception testFailure = await Record.ExceptionAsync(test);
            if (testFailure != null)
            {
                failures.Add(testFailure);
            }

            foreach (Resource resource in created.AsEnumerable().Reverse())
            {
                Exception cleanupFailure = await Record.ExceptionAsync(() => admin.HardDeleteAsync(resource));
                if (cleanupFailure != null)
                {
                    failures.Add(cleanupFailure);
                }
            }

            if (failures.Count == 1)
            {
                ExceptionDispatchInfo.Capture(failures[0]).Throw();
            }

            if (failures.Count > 1)
            {
                throw new AggregateException("Test and/or resource cleanup failed.", failures);
            }
        }

        private static string NewId()
        {
            return NewMarker();
        }

        private static string NewMarker()
        {
            return "seealsobug" + Guid.NewGuid().ToString("N");
        }
    }
}
