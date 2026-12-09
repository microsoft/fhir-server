// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using Hl7.Fhir.Model;
using Hl7.Fhir.Serialization;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Fhir.Tests.Common.FixtureParameters;
using Microsoft.Health.Fhir.Tests.E2E.Common;
using Microsoft.Health.Test.Utilities;
using Xunit;
using Task = System.Threading.Tasks.Task;

namespace Microsoft.Health.Fhir.Tests.E2E.Rest.Search
{
    /// <summary>
    /// SQL Server stores token codes in Windows-1252 columns, so SMART scope restrictions with token codes
    /// outside that character set must be rejected rather than reaching the database. Normal searches are unaffected.
    /// </summary>
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Search)]
    [HttpIntegrationFixtureArgumentSets(DataStore.SqlServer, Format.Json)]
    public class TokenCodeCharacterValidationTests : IClassFixture<HttpIntegrationTestFixture>
    {
        private const string CodeSystem = "http://example.org/token-code-validation";
        private const string UnsupportedCode = "\u60a3\u8005";
        private const string Windows1252Code = "caf\u00e9\u20ac";

        private readonly HttpIntegrationTestFixture _fixture;

        public TokenCodeCharacterValidationTests(HttpIntegrationTestFixture fixture)
        {
            _fixture = fixture;
        }

        [Theory]
        [InlineData("Observation?code={0}&_count=10")]
        [InlineData("Observation?code={1}|{0}")]
        [InlineData("Observation?code={1}|{0}&status=final")]
        [InlineData("Observation?code:not={0}")]
        public async Task GivenTokenCodeOutsideWindows1252_WhenSearchingWithoutSmartScope_ThenSearchIsNotRejected(string queryFormat)
        {
            string query = string.Format(queryFormat, Uri.EscapeDataString(UnsupportedCode), Uri.EscapeDataString(CodeSystem));

            using HttpResponseMessage response = await _fixture.TestFhirClient.HttpClient.GetAsync(query);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        [Fact]
        public async Task GivenTokenCodeWithinWindows1252_WhenSearching_ThenMatchingResourceIsReturned()
        {
            var writer = _fixture.TestFhirClient;
            using var created = await writer.CreateAsync(new Observation
            {
                Status = ObservationStatus.Final,
                Code = new CodeableConcept(CodeSystem, Windows1252Code),
            });

            try
            {
                string query = $"Observation?code={Uri.EscapeDataString(CodeSystem)}|{Uri.EscapeDataString(Windows1252Code)}";
                using var bundle = await writer.SearchAsync(query);

                Bundle.EntryComponent entry = Assert.Single(bundle.Resource.Entry);
                Assert.Equal(created.Resource.Id, entry.Resource.Id);
            }
            finally
            {
                await writer.HardDeleteAsync(created.Resource);
            }
        }

        [Fact]
        public async Task GivenSmartScopeWithTokenCodeOutsideWindows1252_WhenSearching_ThenBadRequestIsReturned()
        {
            Assert.SkipWhen(!_fixture.IsUsingInProcTestServer, "Requires in-proc development identity provider to issue SMART scopes.");
            using HttpClient client = await CreateSmartClientAsync(
                TestApplications.SmartUserClient,
                $"system/Observation.rs?code={CodeSystem}|{UnsupportedCode}");

            using HttpResponseMessage response = await client.GetAsync("Observation?_count=10");

            await AssertUnsupportedTokenCodeAsync(response, "code");
        }

        [Fact]
        public async Task GivenSmartScopeWithTokenCodeWithinWindows1252_WhenSearching_ThenOnlyMatchingResourceIsReturned()
        {
            Assert.SkipWhen(!_fixture.IsUsingInProcTestServer, "Requires in-proc development identity provider to issue SMART scopes.");
            var writer = _fixture.TestFhirClient;
            var resources = new List<Resource>();

            try
            {
                using var allowed = await writer.CreateAsync(new Observation
                {
                    Status = ObservationStatus.Final,
                    Code = new CodeableConcept(CodeSystem, Windows1252Code),
                });
                resources.Add(allowed.Resource);

                using var other = await writer.CreateAsync(new Observation
                {
                    Status = ObservationStatus.Final,
                    Code = new CodeableConcept(CodeSystem, "cafe"),
                });
                resources.Add(other.Resource);

                using HttpClient client = await CreateSmartClientAsync(
                    TestApplications.SmartUserClient,
                    $"system/Observation.rs?code={CodeSystem}|{Windows1252Code}");

                using HttpResponseMessage response = await client.GetAsync($"Observation?code={Uri.EscapeDataString(CodeSystem)}|");

                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Bundle bundle = new FhirJsonParser().Parse<Bundle>(await response.Content.ReadAsStringAsync());
                Bundle.EntryComponent entry = Assert.Single(bundle.Entry);
                Assert.Equal(allowed.Resource.Id, entry.Resource.Id);
            }
            finally
            {
                foreach (Resource resource in resources)
                {
                    await writer.HardDeleteAsync(resource);
                }
            }
        }

        private static async Task AssertUnsupportedTokenCodeAsync(HttpResponseMessage response, string parameterName)
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var outcome = new FhirJsonParser().Parse<OperationOutcome>(await response.Content.ReadAsStringAsync());
            OperationOutcome.IssueComponent issue = Assert.Single(outcome.Issue);
            Assert.Equal(OperationOutcome.IssueType.Invalid, issue.Code);
            Assert.Contains($"'{parameterName}'", issue.Diagnostics, StringComparison.Ordinal);
            Assert.Contains("Windows-1252", issue.Diagnostics, StringComparison.Ordinal);
        }

        private async System.Threading.Tasks.Task<HttpClient> CreateSmartClientAsync(TestApplication application, string scope)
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
