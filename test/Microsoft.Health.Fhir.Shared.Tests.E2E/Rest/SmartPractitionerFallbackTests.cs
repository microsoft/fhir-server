// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Hl7.Fhir.Model;
using Hl7.Fhir.Serialization;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Fhir.Tests.Common.FixtureParameters;
using Microsoft.Health.Fhir.Tests.E2E.Common;
using Microsoft.Health.Test.Utilities;
using Xunit;
using Task = System.Threading.Tasks.Task;

namespace Microsoft.Health.Fhir.Tests.E2E.Rest
{
    /// <summary>
    /// Verifies resource access over HTTP when patient scopes are authorized against the Practitioner
    /// compartment (CoreFeatures:EnableSmartPatientScopePractitionerFallback).
    /// </summary>
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.SmartOnFhir)]
    [HttpIntegrationFixtureArgumentSets(DataStore.SqlServer, Format.Json)]
    public class SmartPractitionerFallbackTests : IClassFixture<SmartPractitionerFallbackTestFixture>
    {
        private readonly SmartPractitionerFallbackTestFixture _fixture;

        public SmartPractitionerFallbackTests(SmartPractitionerFallbackTestFixture fixture)
        {
            _fixture = fixture;
        }

        [Fact]
        public async Task GivenPatientScopeAndPractitionerIdentity_WhenReadingAndSearching_ThenOnlyThePractitionerCompartmentIsAccessible()
        {
            SkipUnlessInProc();
            string inCompartment = _fixture.PatientInCompartment.Id;
            string outsideCompartment = _fixture.PatientOutsideCompartment.Id;
            using HttpClient client = await CreateSmartClientAsync("patient/Patient.read");

            using HttpResponseMessage allowedRead = await client.GetAsync($"Patient/{inCompartment}");
            using HttpResponseMessage deniedRead = await client.GetAsync($"Patient/{outsideCompartment}");
            IReadOnlyCollection<string> found = await SearchIdsAsync(client, $"Patient?_id={inCompartment},{outsideCompartment}");

            Assert.Equal(HttpStatusCode.OK, allowedRead.StatusCode);
            Assert.Equal(inCompartment, new FhirJsonParser().Parse<Patient>(await allowedRead.Content.ReadAsStringAsync()).Id);
            Assert.Equal(HttpStatusCode.NotFound, deniedRead.StatusCode);
            Assert.Equal(new[] { inCompartment }, found);
        }

        [Fact]
        public async Task GivenPatientScopeForOneResourceType_WhenUsingAnotherTypeOrWriting_ThenRequestIsForbidden()
        {
            SkipUnlessInProc();
            string observation = _fixture.FinalObservationInCompartment.Id;
            using HttpClient client = await CreateSmartClientAsync("patient/Patient.read");
            using var update = new StringContent(
                new FhirJsonSerializer().SerializeToString(_fixture.PatientInCompartment),
                Encoding.UTF8,
                "application/fhir+json");

            using HttpResponseMessage otherTypeRead = await client.GetAsync($"Observation/{observation}");
            using HttpResponseMessage otherTypeSearch = await client.GetAsync($"Observation?_id={observation}");
            using HttpResponseMessage write = await client.PutAsync($"Patient/{_fixture.PatientInCompartment.Id}", update);

            Assert.Equal(HttpStatusCode.Forbidden, otherTypeRead.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, otherTypeSearch.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, write.StatusCode);
        }

        [Fact]
        public async Task GivenPatientScopeWithSearchRestriction_WhenReadingAndSearching_ThenTheRestrictionIsEnforced()
        {
            SkipUnlessInProc();
            string final = _fixture.FinalObservationInCompartment.Id;
            string preliminary = _fixture.PreliminaryObservationInCompartment.Id;
            string outsideCompartment = _fixture.FinalObservationOutsideCompartment.Id;
            using HttpClient client = await CreateSmartClientAsync("patient/Observation.rs?status=final");

            using HttpResponseMessage allowedRead = await client.GetAsync($"Observation/{final}");
            using HttpResponseMessage restrictedRead = await client.GetAsync($"Observation/{preliminary}");
            using HttpResponseMessage outsideRead = await client.GetAsync($"Observation/{outsideCompartment}");
            IReadOnlyCollection<string> found = await SearchIdsAsync(client, $"Observation?_id={final},{preliminary},{outsideCompartment}");

            Assert.Equal(HttpStatusCode.OK, allowedRead.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, restrictedRead.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, outsideRead.StatusCode);
            Assert.Equal(new[] { final }, found);
        }

        private void SkipUnlessInProc()
        {
            Assert.SkipWhen(!_fixture.IsUsingInProcTestServer, "Requires the in-proc server: it enables the fallback and issues SMART scopes.");
        }

        private static async Task<IReadOnlyCollection<string>> SearchIdsAsync(HttpClient client, string query)
        {
            using HttpResponseMessage response = await client.GetAsync(query);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var bundle = new FhirJsonParser().Parse<Bundle>(await response.Content.ReadAsStringAsync());
            Assert.Null(bundle.NextLink);

            return bundle.Entry.Select(entry => entry.Resource.Id).ToList();
        }

        private async Task<HttpClient> CreateSmartClientAsync(string scope)
        {
            TestApplication application = TestApplications.SmartPractitionerA;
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
