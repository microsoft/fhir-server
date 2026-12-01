// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

#if R4
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Hl7.Fhir.Model;
using Microsoft.Health.Fhir.Client;
using Microsoft.Health.Fhir.SqlServer.Features.Sharding;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Fhir.Tests.Common.FixtureParameters;
using Microsoft.Health.Fhir.Tests.E2E.Common;
using Microsoft.Health.Test.Utilities;
using Xunit;
using Task = System.Threading.Tasks.Task;

namespace Microsoft.Health.Fhir.Tests.E2E.Rest
{
    /// <summary>
    /// Scenarios that stress patient-centric placement: multi-patient resources, arbitrary write order, resources with no clear
    /// patient, resolved bundle references, subject changes, and chains whose hops cross shards. Every assertion is a plain FHIR
    /// result, so the tests pass unchanged against an unsharded server; against a sharded server the ids are chosen so the patients
    /// land on the first and last shard for any shard count from 2 to 4 under the default bucket map.
    /// </summary>
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Sharding)]
    [HttpIntegrationFixtureArgumentSets(DataStore.SqlServer, Format.Json)]
    public class ShardingScenarioTests : IClassFixture<HttpIntegrationTestFixture>
    {
        private const string CodeSystem = "http://example.org/sharding-tests";
        private const int LowBucketLimit = ShardPlacementHash.DefaultBucketCount / 4;
        private const int HighBucketStart = ShardPlacementHash.DefaultBucketCount * 3 / 4;

        private readonly TestFhirClient _client;

        public ShardingScenarioTests(HttpIntegrationTestFixture fixture)
        {
            _client = fixture.TestFhirClient;
        }

        [Fact]
        public async Task GivenACoverageWithSeveralPatients_WhenSearchedByEachPatient_ThenItIsFound()
        {
            string tag = NewTag();
            string beneficiary = await CreatePatientAsync(low: true, tag);
            string subscriber = await CreatePatientAsync(low: false, tag);
            string policyHolder = await CreatePatientAsync(low: false, tag);

            // policyHolder and subscriber precede beneficiary in document order, but beneficiary is the primary patient.
            Coverage coverage = await UpsertAsync(new Coverage
            {
                Id = Guid.NewGuid().ToString(),
                Meta = Tagged(tag),
                Status = FinancialResourceStatusCodes.Active,
                PolicyHolder = PatientRef(policyHolder),
                Subscriber = PatientRef(subscriber),
                Beneficiary = PatientRef(beneficiary),
                Payor = new List<ResourceReference> { new ResourceReference("Organization/" + Guid.NewGuid()) },
            });

            await AssertMatchesAsync($"Coverage?beneficiary=Patient/{beneficiary}&_tag={tag}", coverage.Id);
            await AssertMatchesAsync($"Coverage?subscriber=Patient/{subscriber}&_tag={tag}", coverage.Id);
            await AssertMatchesAsync($"Coverage?policy-holder=Patient/{policyHolder}&_tag={tag}", coverage.Id);
            await AssertMatchesAsync($"Patient/{subscriber}/Coverage?_tag={tag}", coverage.Id);
            await AssertMatchesAsync($"Patient/{policyHolder}/Coverage?_tag={tag}", coverage.Id);
            await AssertMatchesAsync($"Patient/{beneficiary}/Coverage?_tag={tag}", coverage.Id);
            await AssertMatchesAsync($"Coverage?_tag={tag}", coverage.Id);
        }

        [Fact]
        public async Task GivenAnObservationWithAPatientPerformer_WhenSearchedByThePerformer_ThenItIsFound()
        {
            string tag = NewTag();
            string subject = await CreatePatientAsync(low: true, tag);
            string performer = await CreatePatientAsync(low: false, tag);
            Observation observation = await UpsertAsync(NewObservation(tag, subject, performer));

            await AssertMatchesAsync($"Observation?performer=Patient/{performer}&_tag={tag}", observation.Id);
            await AssertMatchesAsync($"Patient/{performer}/Observation?_tag={tag}", observation.Id);
            await AssertMatchesAsync($"Patient/{performer}/*?_tag={tag}", observation.Id);
            await AssertMatchesAsync($"Patient?_id={performer}&_revinclude=Observation:performer", performer, observation.Id);

            List<string> everything = await SearchAllPagesAsync($"Patient/{performer}/$everything");
            Assert.Contains(observation.Id, everything);
        }

        [Fact]
        public async Task GivenACareTeamUpdateThatChangesParticipants_WhenSearched_ThenPointersFollowTheUpdate()
        {
            string tag = NewTag();
            string subject = await CreatePatientAsync(low: true, tag);
            string removed = await CreatePatientAsync(low: false, tag);
            string added = await CreatePatientAsync(low: false, tag);

            CareTeam careTeam = NewCareTeam(tag, subject, removed);
            careTeam = await UpsertAsync(careTeam);
            await AssertMatchesAsync($"Patient/{removed}/CareTeam?_tag={tag}", careTeam.Id);
            await AssertMatchesAsync($"Patient/{added}/CareTeam?_tag={tag}");

            careTeam.Participant = new List<CareTeam.ParticipantComponent> { new CareTeam.ParticipantComponent { Member = PatientRef(added) } };
            careTeam = await UpsertAsync(careTeam);

            await AssertMatchesAsync($"Patient/{removed}/CareTeam?_tag={tag}");
            await AssertMatchesAsync($"CareTeam?participant=Patient/{removed}&_tag={tag}");
            await AssertMatchesAsync($"Patient/{added}/CareTeam?_tag={tag}", careTeam.Id);
            await AssertMatchesAsync($"CareTeam?participant=Patient/{added}&_tag={tag}", careTeam.Id);
            await AssertMatchesAsync($"Patient/{subject}/CareTeam?_tag={tag}", careTeam.Id);
        }

        [Fact]
        public async Task GivenALargeGroup_WhenSearchedByMemberAndMembersChange_ThenResultsFollowTheMembership()
        {
            string tag = NewTag();
            string kept = await CreatePatientAsync(low: true, tag);
            string dropped = await CreatePatientAsync(low: false, tag);
            List<string> others = Enumerable.Range(0, 1000).Select(_ => Guid.NewGuid().ToString()).ToList();

            var group = new Group
            {
                Id = Guid.NewGuid().ToString(),
                Meta = Tagged(tag),
                Type = Group.GroupType.Person,
                Actual = true,
                Member = new[] { kept, dropped }.Concat(others).Select(id => new Group.MemberComponent { Entity = PatientRef(id) }).ToList(),
            };
            group = await UpsertAsync(group);

            await AssertMatchesAsync($"Group?member=Patient/{kept}&_tag={tag}", group.Id);
            await AssertMatchesAsync($"Group?member=Patient/{dropped}&_tag={tag}", group.Id);
            await AssertMatchesAsync($"Group?member=Patient/{others[^1]}&_tag={tag}", group.Id);

            group.Member = group.Member.Where(m => m.Entity.Reference != "Patient/" + dropped).Take(500).ToList();
            group = await UpsertAsync(group);

            await AssertMatchesAsync($"Group?member=Patient/{kept}&_tag={tag}", group.Id);
            await AssertMatchesAsync($"Group?member=Patient/{dropped}&_tag={tag}");
            await AssertMatchesAsync($"Group?member=Patient/{others[^1]}&_tag={tag}");
        }

        [Fact]
        public async Task GivenChildrenWrittenBeforeTheirPatient_WhenThePatientIsCreated_ThenCompartmentSearchFindsThem()
        {
            string tag = NewTag();
            string patientId = NewId(low: true);
            Observation observation = await UpsertAsync(NewObservation(tag, patientId));
            Condition condition = await UpsertAsync(new Condition { Id = Guid.NewGuid().ToString(), Meta = Tagged(tag), Subject = PatientRef(patientId) });

            await UpsertAsync(new Patient { Id = patientId, Meta = Tagged(tag) });

            await AssertMatchesAsync($"Patient/{patientId}/*?_tag={tag}", observation.Id, condition.Id);
            await AssertMatchesAsync($"Observation?subject=Patient/{patientId}&_tag={tag}", observation.Id);

            List<string> everything = await SearchAllPagesAsync($"Patient/{patientId}/$everything");
            Assert.Contains(observation.Id, everything);
            Assert.Contains(condition.Id, everything);
        }

        [Fact]
        public async Task GivenResourcesWithNoLocalPatientReference_WhenSearched_ThenTheyAreFoundButNotInACompartment()
        {
            string tag = NewTag();
            string patientId = await CreatePatientAsync(low: true, tag);
            string encounterId = Guid.NewGuid().ToString();

            Observation encounterOnly = NewObservation(tag, subject: null);
            encounterOnly.Encounter = new ResourceReference("Encounter/" + encounterId);
            encounterOnly = await UpsertAsync(encounterOnly);

            Observation foreignSubject = NewObservation(tag, subject: null);
            foreignSubject.Subject = new ResourceReference($"http://other.example.org/fhir/Patient/{patientId}");
            foreignSubject = await UpsertAsync(foreignSubject);

            Observation containedSubject = NewObservation(tag, subject: null);
            containedSubject.Contained = new List<Resource> { new Patient { Id = "p1" } };
            containedSubject.Subject = new ResourceReference("#p1");
            containedSubject = await UpsertAsync(containedSubject);

            await AssertMatchesAsync($"Observation?_tag={tag}", encounterOnly.Id, foreignSubject.Id, containedSubject.Id);
            await AssertMatchesAsync($"Observation?encounter=Encounter/{encounterId}&_tag={tag}", encounterOnly.Id);
            await AssertMatchesAsync($"Observation?subject=Patient/{patientId}&_tag={tag}", foreignSubject.Id);
            await AssertMatchesAsync($"Patient/{patientId}/Observation?_tag={tag}");

            Observation read = await _client.ReadAsync<Observation>(ResourceType.Observation, containedSubject.Id);
            Assert.Equal(containedSubject.Id, read.Id);
        }

        [Fact]
        public async Task GivenATransactionWithAUrnUuidPatientReference_WhenCommitted_ThenTheObservationIsInTheResolvedCompartment()
        {
            string tag = NewTag();
            string patientUrn = "urn:uuid:" + Guid.NewGuid();
            var bundle = new Bundle
            {
                Type = Bundle.BundleType.Transaction,
                Entry = new List<Bundle.EntryComponent>
                {
                    new Bundle.EntryComponent
                    {
                        FullUrl = patientUrn,
                        Resource = new Patient { Meta = Tagged(tag) },
                        Request = new Bundle.RequestComponent { Method = Bundle.HTTPVerb.POST, Url = "Patient" },
                    },
                    new Bundle.EntryComponent
                    {
                        Resource = NewObservation(tag, subject: null, subjectReference: patientUrn, assignId: false),
                        Request = new Bundle.RequestComponent { Method = Bundle.HTTPVerb.POST, Url = "Observation" },
                    },
                },
            };

            Bundle response = await _client.PostBundleAsync(bundle);
            string patientId = IdFromLocation(response.Entry[0].Response.Location);
            string observationId = IdFromLocation(response.Entry[1].Response.Location);

            await AssertMatchesAsync($"Patient/{patientId}/Observation?_tag={tag}", observationId);
            await AssertMatchesAsync($"Observation?subject=Patient/{patientId}&_tag={tag}", observationId);
        }

        [Fact]
        public async Task GivenATransactionWithAConditionalPatientReference_WhenCommitted_ThenTheObservationIsInTheResolvedCompartment()
        {
            string tag = NewTag();
            string identifier = Guid.NewGuid().ToString();
            Patient patient = await UpsertAsync(new Patient
            {
                Id = NewId(low: false),
                Meta = Tagged(tag),
                Identifier = new List<Identifier> { new Identifier(CodeSystem, identifier) },
            });

            var bundle = new Bundle
            {
                Type = Bundle.BundleType.Transaction,
                Entry = new List<Bundle.EntryComponent>
                {
                    new Bundle.EntryComponent
                    {
                        Resource = NewObservation(tag, subject: null, subjectReference: $"Patient?identifier={CodeSystem}|{identifier}", assignId: false),
                        Request = new Bundle.RequestComponent { Method = Bundle.HTTPVerb.POST, Url = "Observation" },
                    },
                },
            };

            Bundle response = await _client.PostBundleAsync(bundle);
            string observationId = IdFromLocation(response.Entry[0].Response.Location);

            Observation stored = await _client.ReadAsync<Observation>(ResourceType.Observation, observationId);
            Assert.Equal("Patient/" + patient.Id, stored.Subject.Reference);
            await AssertMatchesAsync($"Patient/{patient.Id}/Observation?_tag={tag}", observationId);
        }

        [Fact]
        public async Task GivenAnUpdateThatChangesTheSubject_WhenSearched_ThenTheNewSubjectFindsItAndTheOldDoesNot()
        {
            string tag = NewTag();
            string original = await CreatePatientAsync(low: true, tag);
            string replacement = await CreatePatientAsync(low: false, tag);
            Observation observation = await UpsertAsync(NewObservation(tag, original));

            observation.Subject = PatientRef(replacement);
            observation = await UpsertAsync(observation);

            await AssertMatchesAsync($"Observation?subject=Patient/{replacement}&_tag={tag}", observation.Id);
            await AssertMatchesAsync($"Patient/{replacement}/Observation?_tag={tag}", observation.Id);
            await AssertMatchesAsync($"Observation?subject=Patient/{original}&_tag={tag}");
            await AssertMatchesAsync($"Patient/{original}/Observation?_tag={tag}");

            Observation read = await _client.ReadAsync<Observation>(ResourceType.Observation, observation.Id);
            Assert.Equal("Patient/" + replacement, read.Subject.Reference);
        }

        [Fact]
        public async Task GivenThePrimaryPatientIsDeleted_WhenTheResourceIsReadAndSearched_ThenItIsStillFound()
        {
            string tag = NewTag();
            string primary = await CreatePatientAsync(low: true, tag);
            string performer = await CreatePatientAsync(low: false, tag);
            Observation observation = await UpsertAsync(NewObservation(tag, primary, performer));

            await _client.DeleteAsync($"Patient/{primary}");

            Observation read = await _client.ReadAsync<Observation>(ResourceType.Observation, observation.Id);
            Assert.Equal(observation.Id, read.Id);
            await AssertMatchesAsync($"Observation?subject=Patient/{primary}&_tag={tag}", observation.Id);
            await AssertMatchesAsync($"Observation?performer=Patient/{performer}&_tag={tag}", observation.Id);
            await AssertMatchesAsync($"Patient/{performer}/Observation?_tag={tag}", observation.Id);
        }

        [Fact]
        public async Task GivenChainsWhoseHopsCrossShards_WhenSearched_ThenResultsAreComplete()
        {
            string tag = NewTag();
            string code = Guid.NewGuid().ToString("N");
            string specimenPatient = await CreatePatientAsync(low: true, tag);
            string observationPatient = await CreatePatientAsync(low: false, tag);

            Specimen specimen = await UpsertAsync(new Specimen { Id = Guid.NewGuid().ToString(), Meta = Tagged(tag), Subject = PatientRef(specimenPatient) });
            Observation observation = NewObservation(tag, observationPatient, code: code);
            observation.Specimen = new ResourceReference("Specimen/" + specimen.Id);
            observation = await UpsertAsync(observation);

            await AssertMatchesAsync($"Observation?specimen.subject=Patient/{specimenPatient}&_tag={tag}", observation.Id);
            await AssertMatchesAsync($"Observation?specimen:Specimen.subject:Patient._id={specimenPatient}&_tag={tag}", observation.Id);
            await AssertMatchesAsync($"Patient?_has:Observation:subject:code={CodeSystem}|{code}&_tag={tag}", observationPatient);
            await AssertMatchesAsync($"Patient?_has:Specimen:subject:_id={specimen.Id}&_tag={tag}", specimenPatient);
            await AssertMatchesAsync($"Observation?_id={observation.Id}&_include=Observation:specimen", observation.Id, specimen.Id);
            await AssertMatchesAsync($"Specimen?_id={specimen.Id}&_revinclude=Observation:specimen", specimen.Id, observation.Id);
        }

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        public async Task GivenPatientsWithAndWithoutBirthDatesOnSeveralShards_WhenSortedByBirthDateAndPaged_ThenEveryPageFollowsTheSortOrder(int count)
        {
            string tag = NewTag();
            var dated = new List<string>();
            string[] birthDates = { "1950-03-01", "1961-07-15", "1975-01-31", "1988-11-02", "1999-05-20" };
            for (int i = 0; i < birthDates.Length; i++)
            {
                Patient patient = await UpsertAsync(new Patient { Id = NewId(low: i % 2 == 0), Meta = Tagged(tag), BirthDate = birthDates[i] });
                dated.Add(patient.Id);
            }

            var undated = new List<string> { await CreatePatientAsync(low: true, tag), await CreatePatientAsync(low: false, tag) };

            List<string> ascending = await SearchAllPagesAsync($"Patient?_tag={tag}&_sort=birthdate&_count={count}");
            List<string> descending = await SearchAllPagesAsync($"Patient?_tag={tag}&_sort=-birthdate&_count={count}");

            // Resources missing the value sort first ascending and last descending, as in a single database.
            Assert.Equal(undated.OrderBy(x => x, StringComparer.Ordinal), ascending.Take(undated.Count).OrderBy(x => x, StringComparer.Ordinal));
            Assert.Equal(dated, ascending.Skip(undated.Count));
            Assert.Equal(Enumerable.Reverse(dated), descending.Take(dated.Count));
            Assert.Equal(undated.OrderBy(x => x, StringComparer.Ordinal), descending.Skip(dated.Count).OrderBy(x => x, StringComparer.Ordinal));
        }

        [Theory]
        [InlineData(2)]
        [InlineData(5)]
        public async Task GivenFamilyNamesWithPunctuationSpacesAndAccentsOnSeveralShards_WhenSortedByFamilyAndPaged_ThenTheOrderFollowsTheSqlCollation(int count)
        {
            // The order of Latin1_General_100_CI_AI_SC, the collation of string search values: its word sort gives apostrophes and
            // hyphens minimal weight but still uses them to break ties, so D'Amore sorts after Dach and Damore.
            string[] families =
            {
                "co op", "coop", "co-op", "Cummings", "D Amore", "Dab", "D'Ab", "Dach", "Damore", "D'Amore", "D-Amore", "Daniel",
                "Dávila", "Davila Smith", "DavilaSmith", "Davila-Smith", "O Connell", "Oconnell", "O'Connell", "O-Connell", "O'Keefe", "Okon", "O'Kon",
            };
            string tag = NewTag();
            var ids = new Dictionary<string, string>();
            for (int i = 0; i < families.Length; i++)
            {
                // Creating out of order keeps surrogate ids from matching the sort order.
                int index = (i * 7) % families.Length;
                Patient patient = await UpsertAsync(new Patient
                {
                    Id = NewId(low: i % 2 == 0),
                    Meta = Tagged(tag),
                    Name = new List<HumanName> { new HumanName { Family = families[index] } },
                });
                ids[patient.Id] = families[index];
            }

            List<string> ascending = await SearchAllPagesAsync($"Patient?_tag={tag}&_sort=family&_count={count}");
            List<string> descending = await SearchAllPagesAsync($"Patient?_tag={tag}&_sort=-family&_count={count}");

            Assert.Equal(families, ascending.Select(id => ids[id]));
            Assert.Equal(Enumerable.Reverse(families), descending.Select(id => ids[id]));
        }

        [Fact]
        public async Task GivenAbsoluteReferencesToTheServersOwnBase_WhenWritten_ThenTheyBehaveLikeRelativeReferences()
        {
            // The server resolves an absolute reference whose base equals its own as local, so it places the resource,
            // puts it in the Patient compartment and gets pointers exactly as Patient/{id} would.
            string tag = NewTag();
            string subject = await CreatePatientAsync(low: true, tag);
            string performer = await CreatePatientAsync(low: false, tag);
            Uri serverBase = _client.HttpClient.BaseAddress;
            Assert.EndsWith("/", serverBase.AbsoluteUri, StringComparison.Ordinal);

            Observation updated = NewObservation(tag, subject: null, subjectReference: new Uri(serverBase, $"Patient/{subject}").AbsoluteUri);
            updated.Performer = new List<ResourceReference> { new ResourceReference(new Uri(serverBase, $"Patient/{performer}").AbsoluteUri) };
            updated = await UpsertAsync(updated);

            Observation posted = NewObservation(tag, subject: null, subjectReference: new Uri(serverBase, $"Patient/{performer}").AbsoluteUri, assignId: false);
            var bundle = new Bundle
            {
                Type = Bundle.BundleType.Transaction,
                Entry = new List<Bundle.EntryComponent>
                {
                    new Bundle.EntryComponent { Resource = posted, Request = new Bundle.RequestComponent { Method = Bundle.HTTPVerb.POST, Url = "Observation" } },
                },
            };
            Bundle response = await _client.PostBundleAsync(bundle);
            string postedId = IdFromLocation(response.Entry[0].Response.Location);

            await AssertMatchesAsync($"Observation?subject=Patient/{subject}&_tag={tag}", updated.Id);
            await AssertMatchesAsync($"Observation?subject={new Uri(serverBase, $"Patient/{subject}").AbsoluteUri}&_tag={tag}", updated.Id);
            await AssertMatchesAsync($"Observation?performer=Patient/{performer}&_tag={tag}", updated.Id);
            await AssertMatchesAsync($"Patient/{subject}/Observation?_tag={tag}", updated.Id);
            await AssertMatchesAsync($"Patient/{subject}/*?_tag={tag}", updated.Id);
            await AssertMatchesAsync($"Patient/{performer}/Observation?_tag={tag}", updated.Id, postedId);
            await AssertMatchesAsync($"Patient?_id={subject}&_revinclude=Observation:subject", subject, updated.Id);
            await AssertMatchesAsync($"Patient?_id={performer}&_revinclude=Observation:performer", performer, updated.Id);

            List<string> everything = await SearchAllPagesAsync($"Patient/{performer}/$everything");
            Assert.Contains(updated.Id, everything);
            Assert.Contains(postedId, everything);
        }

        private static string NewTag() => Guid.NewGuid().ToString("N");

        private static Meta Tagged(string tag) => new Meta { Tag = new List<Coding> { new Coding("testTag", tag) } };

        private static ResourceReference PatientRef(string id) => new ResourceReference("Patient/" + id);

        private static string IdFromLocation(string location)
        {
            // The location is absolute: {base}/{type}/{id}/_history/{version}.
            string[] parts = location.Split('/');
            return parts[Array.IndexOf(parts, "_history") - 1];
        }

        // Picks an id whose bucket is in the first or last quarter of the bucket space, so with the default contiguous map
        // the two sides land on different shards for any shard count from 2 to 4.
        private static string NewId(bool low)
        {
            while (true)
            {
                string id = Guid.NewGuid().ToString();
                short bucket = ShardPlacementHash.GetPatientBucket(id);
                if (low ? bucket < LowBucketLimit : bucket >= HighBucketStart)
                {
                    return id;
                }
            }
        }

        private static Observation NewObservation(string tag, string subject, string performer = null, string code = null, string subjectReference = null, bool assignId = true)
        {
            var observation = new Observation
            {
                Id = assignId ? Guid.NewGuid().ToString() : null,
                Meta = Tagged(tag),
                Status = ObservationStatus.Final,
                Code = new CodeableConcept(CodeSystem, code ?? "default"),
            };

            if (subjectReference != null)
            {
                observation.Subject = new ResourceReference(subjectReference);
            }
            else if (subject != null)
            {
                observation.Subject = PatientRef(subject);
            }

            if (performer != null)
            {
                observation.Performer = new List<ResourceReference> { PatientRef(performer) };
            }

            return observation;
        }

        private static CareTeam NewCareTeam(string tag, string subject, string participant)
        {
            return new CareTeam
            {
                Id = Guid.NewGuid().ToString(),
                Meta = Tagged(tag),
                Subject = PatientRef(subject),
                Participant = new List<CareTeam.ParticipantComponent> { new CareTeam.ParticipantComponent { Member = PatientRef(participant) } },
            };
        }

        private async Task<string> CreatePatientAsync(bool low, string tag)
        {
            Patient patient = await UpsertAsync(new Patient { Id = NewId(low), Meta = Tagged(tag) });
            return patient.Id;
        }

        private async Task<T> UpsertAsync<T>(T resource)
            where T : Resource
        {
            FhirResponse<T> response = await _client.UpdateAsync(resource);
            return response.Resource;
        }

        private async Task AssertMatchesAsync(string url, params string[] expectedIds)
        {
            List<string> ids = await SearchAllPagesAsync(url);

            Assert.Equal(expectedIds.OrderBy(x => x, StringComparer.Ordinal), ids.OrderBy(x => x, StringComparer.Ordinal));
        }

        private async Task<List<string>> SearchAllPagesAsync(string url)
        {
            var ids = new List<string>();
            string next = url;
            while (next != null)
            {
                Bundle bundle = await _client.SearchAsync(next);
                ids.AddRange(bundle.Entry.Where(e => e.Resource != null && e.Resource is not OperationOutcome).Select(e => e.Resource.Id));
                next = bundle.NextLink?.ToString();
            }

            return ids;
        }
    }
}
#endif
