// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Web;
using Hl7.Fhir.Model;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Health.Fhir.Client;
using Microsoft.Health.Fhir.Core.Features;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Fhir.Tests.Common.Extensions;
using Microsoft.Health.Fhir.Tests.Common.FixtureParameters;
using Microsoft.Health.Test.Utilities;
using Xunit;
using Task = System.Threading.Tasks.Task;

namespace Microsoft.Health.Fhir.Tests.E2E.Rest.Search
{
    /// <summary>
    /// SQL Server indexes only a prefix of token systems (255 characters) and reference base URIs (128 bytes), and only 18
    /// decimal places of number and quantity values. These tests pin the documented behavior: searches that use values
    /// beyond those limits still run and return a warning that names the search parameter but not the value.
    /// </summary>
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Search)]
    [HttpIntegrationFixtureArgumentSets(DataStore.SqlServer, Format.Json)]
    public class TruncatedSearchValueSearchTests : SearchTestsBase<HttpIntegrationTestFixture>
    {
        private const string Code = "TRUNCATED-SEARCH-CODE";

        public TruncatedSearchValueSearchTests(HttpIntegrationTestFixture fixture)
            : base(fixture)
        {
        }

        [Theory]
        [InlineData(254, false)]
        [InlineData(255, true)]
        [InlineData(300, true)]
        public async Task GivenATokenSystemOfAGivenLength_WhenSearched_ThenAWarningIsReturnedExactlyWhenItReachesTheIndexedLength(int length, bool expectWarning)
        {
            string tag = Guid.NewGuid().ToString();
            string system = SystemOfLength(length);

            Bundle bundle = await Client.SearchAsync(ResourceType.Observation, $"identifier={HttpUtility.UrlEncode(system + "|" + Code)}&_tag={tag}");

            if (expectWarning)
            {
                AssertTruncatedSearchValueWarning(GetAndValidateOperationOutcome(bundle), "identifier", system);
            }
            else
            {
                Assert.DoesNotContain(bundle.Entry, e => e.Resource is OperationOutcome);
            }
        }

        [Fact]
        public async Task GivenAReferenceBaseUriOfTheIndexedLength_WhenSearched_ThenAWarningIsReturned()
        {
            string tag = Guid.NewGuid().ToString();
            const string prefix = "https://refbase.example.invalid/";
            string baseUri = prefix + new string('a', 127 - prefix.Length) + "/";
            Assert.Equal(128, baseUri.Length);

            Bundle bundle = await Client.SearchAsync(ResourceType.Observation, $"performer={HttpUtility.UrlEncode(baseUri + "Patient/p1")}&_tag={tag}");

            AssertTruncatedSearchValueWarning(GetAndValidateOperationOutcome(bundle), "performer", baseUri);
        }

        [Theory]
        [InlineData("1.5", false)]
        [InlineData("1.0000000000000000000", true)]
        [InlineData("gt1.0000000000000000003", true)]
        public async Task GivenAQuantityValue_WhenSearched_ThenAWarningIsReturnedExactlyWhenItNeedsMoreDecimalPlacesThanTheIndex(string value, bool expectWarning)
        {
            // "eq" searches the range implied by the value's precision, so 19 decimal places need bounds with 20.
            string tag = Guid.NewGuid().ToString();

            Bundle bundle = await Client.SearchAsync(ResourceType.Observation, $"value-quantity={HttpUtility.UrlEncode(value)}&_tag={tag}");

            if (expectWarning)
            {
                AssertTruncatedSearchValueWarning(GetAndValidateOperationOutcome(bundle), "value-quantity", value);
            }
            else
            {
                Assert.DoesNotContain(bundle.Entry, e => e.Resource is OperationOutcome);
            }
        }

        [Fact]
        public async Task GivenABulkDeleteFilteredByALongTokenSystem_WhenRequested_ThenTheJobIsAcceptedAndReportsTheWarning()
        {
            Assert.SkipUnless(Fixture.TestFhirServer.Metadata.SupportsOperation("bulk-delete"), "$bulk-delete not enabled on this server");

            // 255 characters reaches the indexed length but is stored intact. A longer system is stored truncated, so the job
            // finds the resource only on the instance whose cache still holds the full value.
            string tag = Guid.NewGuid().ToString();
            string system = SystemOfLength(255);
            var observation = new Observation
            {
                Meta = new Meta { Tag = new List<Coding> { new Coding("testTag", tag) } },
                Status = ObservationStatus.Final,
                Code = new CodeableConcept("http://loinc.org", "1234-5"),
                Identifier = new List<Identifier> { new Identifier(system, Code) },
            };
            using FhirResponse<Observation> created = await Client.CreateAsync(observation);

            string path = QueryHelpers.AddQueryString("Observation/$bulk-delete", new Dictionary<string, string> { { "identifier", system + "|" + Code }, { "_tag", tag } });
            using var request = new HttpRequestMessage(HttpMethod.Delete, new Uri(Fixture.HttpClient.BaseAddress, path));
            request.Headers.Add(KnownHeaders.Prefer, "respond-async");

            using HttpResponseMessage response = await Fixture.HttpClient.SendAsync(request);

            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            using FhirResponse<Parameters> status = await Client.WaitForBulkJobStatus("Bulk delete", response.Content.Headers.ContentLocation);

            var issues = (OperationOutcome)status.Resource.Parameter.Single(p => p.Name == "Issues").Resource;
            OperationOutcome.IssueComponent issue = Assert.Single(issues.Issue, i => i.Diagnostics?.StartsWith("Truncated search value for parameter 'identifier'", StringComparison.Ordinal) == true);
            Assert.DoesNotContain(system, issue.Diagnostics, StringComparison.Ordinal);

            Bundle remaining = await Client.SearchAsync(ResourceType.Observation, $"_tag={tag}");
            Assert.DoesNotContain(remaining.Entry, e => e.Resource is Observation);
        }

        private static string SystemOfLength(int length) => "urn:truncated-search:" + new string('s', length - "urn:truncated-search:".Length);

        private static void AssertTruncatedSearchValueWarning(OperationOutcome outcome, string parameterCode, string value)
        {
            OperationOutcome.IssueComponent issue = Assert.Single(outcome.Issue);
            Assert.Equal(OperationOutcome.IssueSeverity.Warning, issue.Severity);
            Assert.Equal(OperationOutcome.IssueType.Informational, issue.Code);
            Assert.StartsWith($"Truncated search value for parameter '{parameterCode}'", issue.Diagnostics, StringComparison.Ordinal);
            Assert.DoesNotContain(value, issue.Diagnostics, StringComparison.Ordinal);
        }
    }
}
