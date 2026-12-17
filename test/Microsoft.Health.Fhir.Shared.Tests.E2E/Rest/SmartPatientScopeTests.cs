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
using System.Text.Json;
using System.Threading.Tasks;
using Hl7.Fhir.Model;
using Hl7.Fhir.Serialization;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Fhir.Tests.Common.FixtureParameters;
using Microsoft.Health.Fhir.Tests.E2E.Common;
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
            Assert.SkipWhen(!_fixture.IsUsingInProcTestServer, "Requires in-proc development identity provider to issue SMART scopes.");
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
    }
}
