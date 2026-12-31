// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;
using Hl7.Fhir.Model;
using Microsoft.Health.Fhir.Core.Exceptions;
using Microsoft.Health.Fhir.Core.Extensions;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.SearchValues;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.Scoping;

namespace Microsoft.Health.Fhir.Core.Features.Operations.Export
{
    /// <summary>
    /// Class to get member ids and types out of a group.
    /// </summary>
    public class GroupMemberExtractor : IGroupMemberExtractor
    {
        private readonly IScopeProvider<IFhirDataStore> _fhirDataStoreFactory;
        private readonly ResourceDeserializer _resourceDeserializer;
        private readonly IReferenceToElementResolver _referenceToElementResolver;

        public GroupMemberExtractor(
            IScopeProvider<IFhirDataStore> fhirDataStoreFactory,
            ResourceDeserializer resourceDeserializer,
            IReferenceToElementResolver referenceToElementResolver)
        {
            EnsureArg.IsNotNull(fhirDataStoreFactory, nameof(fhirDataStoreFactory));
            EnsureArg.IsNotNull(resourceDeserializer, nameof(resourceDeserializer));
            EnsureArg.IsNotNull(referenceToElementResolver, nameof(referenceToElementResolver));

            _fhirDataStoreFactory = fhirDataStoreFactory;
            _resourceDeserializer = resourceDeserializer;
            _referenceToElementResolver = referenceToElementResolver;
        }

        public async Task<HashSet<string>> GetGroupPatientIds(string groupId, DateTimeOffset groupMembershipTime, CancellationToken cancellationToken)
        {
            return await GetGroupPatientIdsHelper(groupId, groupMembershipTime, null, cancellationToken);
        }

        private async Task<HashSet<string>> GetGroupPatientIdsHelper(string groupId, DateTimeOffset groupMembershipTime, HashSet<string> groupsAlreadyChecked, CancellationToken cancellationToken)
        {
            if (groupsAlreadyChecked == null)
            {
                groupsAlreadyChecked = new HashSet<string>();
            }

            groupsAlreadyChecked.Add(groupId);

            var groupContents = await GetGroupMembers(groupId, groupMembershipTime, cancellationToken);

            var patientIds = new HashSet<string>();

            foreach (Tuple<string, string> entity in groupContents)
            {
                var resourceId = entity.Item1;
                var resourceType = entity.Item2;

                // Only Patient resources and their compartment resources are exported as part of a Group export. All other resource types are ignored.
                // Nested Group resources are checked to see if they contain other Patients.
                switch (resourceType)
                {
                    case KnownResourceTypes.Patient:
                        patientIds.Add(resourceId);
                        break;
                    case KnownResourceTypes.Group:
                        // need to check that loops aren't happening
                        if (!groupsAlreadyChecked.Contains(resourceId))
                        {
                            patientIds.UnionWith(await GetGroupPatientIdsHelper(resourceId, groupMembershipTime, groupsAlreadyChecked, cancellationToken));
                        }

                        break;
                }
            }

            return patientIds;
        }

        public async Task<List<Tuple<string, string>>> GetGroupMembers(string groupId, DateTimeOffset groupMembershipTime, CancellationToken cancellationToken)
        {
            ResourceWrapper groupResource;
            using (IScoped<IFhirDataStore> dataStore = _fhirDataStoreFactory.Invoke())
            {
                groupResource = await dataStore.Value.GetAsync(new ResourceKey(KnownResourceTypes.Group, groupId), cancellationToken);
            }

            if (groupResource == null)
            {
                throw new ResourceNotFoundException($"Group {groupId} was not found.", new ResourceKey(KnownResourceTypes.Group, groupId));
            }

            var group = _resourceDeserializer.Deserialize(groupResource);
            var groupContents = group.ToPoco<Group>().Member;

            var members = new List<Tuple<string, string>>();

            foreach (Group.MemberComponent member in groupContents)
            {
                if (member.Inactive != true && IsInPeriod(member.Period, groupMembershipTime))
                {
                    var element = _referenceToElementResolver.Resolve(member.Entity.Reference);
                    string id = (string)element.Children("id").First().Value;
                    string resourceType = element.InstanceType;

                    members.Add(Tuple.Create(id, resourceType));
                }
            }

            return members;
        }

        /// <summary>
        /// Determines whether a point in time falls within a FHIR Period.
        /// </summary>
        /// <remarks>
        /// FHIR dateTime values may be partial (year, year-month or date). A partial value covers its whole range,
        /// so it is expanded with <see cref="DateTimeSearchValue"/>: the period starts at the beginning of the start
        /// value's range and ends at the end of the end value's range. Both boundaries are inclusive, as defined for Period.
        /// The Firely FhirDateTime comparison operators are not used because they throw when operands of different
        /// precision are equal at the coarser precision (for example 2026-12-01 compared with 2026-12-01T22:07:04Z).
        /// </remarks>
        /// <param name="period">The period. A null period, start or end is unbounded.</param>
        /// <param name="time">The point in time to check.</param>
        /// <returns>True if the time is within the period.</returns>
        private static bool IsInPeriod(Period period, DateTimeOffset time)
        {
            if (period == null)
            {
                return true;
            }

            if (!string.IsNullOrWhiteSpace(period.Start) && DateTimeSearchValue.Parse(period.Start).Start > time)
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(period.End) && DateTimeSearchValue.Parse(period.End).End < time)
            {
                return false;
            }

            return true;
        }
    }
}
