// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Fhir.Tests.Common.FixtureParameters;
using Microsoft.Health.Fhir.Tests.E2E.Common;
using Microsoft.Health.Test.Utilities;
using Xunit;

namespace Microsoft.Health.Fhir.Tests.E2E.Rest.ForwardedHeaders
{
    /// <summary>
    /// Validates that the absolute URLs in Bundle links only use an X-Forwarded-Host value that matches
    /// FhirServer:ForwardedHeaders:AllowedHosts. Any other value, including a malformed one, is ignored and the
    /// request keeps its original host.
    /// </summary>
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Security)]
    [HttpIntegrationFixtureArgumentSets(DataStore.SqlServer, Format.Json)]
    public class ForwardedHeadersAllowedHostsTests : IClassFixture<AllowedForwardedHostsTestFixture>
    {
        private readonly AllowedForwardedHostsTestFixture _fixture;

        public ForwardedHeadersAllowedHostsTests(AllowedForwardedHostsTestFixture fixture)
        {
            _fixture = fixture;
        }

        [Theory]
        [InlineData(RequiresAllowedForwardedHostsAttribute.AllowedHost, RequiresAllowedForwardedHostsAttribute.AllowedHost)]
        [InlineData("ALLOWED.EXAMPLE", RequiresAllowedForwardedHostsAttribute.AllowedHost)]
        [InlineData("evil.example", "localhost")]
        [InlineData("allowed.example.evil.example", "localhost")]
        [InlineData("typo.example", "localhost")]
        [InlineData("evil.example/path", "localhost")]
        [InlineData("bad host", "localhost")]
        [InlineData(":8080", "localhost")]
        [InlineData("", "localhost")]
        [InlineData(null, "localhost")]
        public async Task GivenAllowedHostsConfigured_WhenSearchingWithForwardedHost_ThenBundleLinksUseForwardedHostOnlyWhenAllowed(string forwardedHost, string expectedHost)
        {
            Assert.SkipWhen(!_fixture.IsUsingInProcTestServer, "Requires the in-proc server configured with AllowedHosts.");
            TestFhirClient client = _fixture.TestFhirClient.CreateClientForClientApplication(TestApplications.GlobalAdminServicePrincipal);

            using var request = new HttpRequestMessage(HttpMethod.Get, "Patient?_count=1");
            if (forwardedHost != null)
            {
                request.Headers.TryAddWithoutValidation("X-Forwarded-Host", forwardedHost);
            }

            using HttpResponseMessage response = await client.HttpClient.SendAsync(request);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(expectedHost, GetSelfLinkHost(await response.Content.ReadAsStringAsync()));
        }

        private static string GetSelfLinkHost(string bundleJson)
        {
            using JsonDocument bundle = JsonDocument.Parse(bundleJson);
            string selfLink = bundle.RootElement
                .GetProperty("link")
                .EnumerateArray()
                .Single(l => l.GetProperty("relation").GetString() == "self")
                .GetProperty("url")
                .GetString();

            return new Uri(selfLink).Host;
        }
    }
}
