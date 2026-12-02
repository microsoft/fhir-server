// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using EnsureThat;
using Microsoft.Health.Fhir.Core.Features.Persistence;

namespace Microsoft.Health.Fhir.Core.Models
{
    public class RawResourceElement : IResourceElement
    {
        public RawResourceElement(ResourceWrapper wrapper)
        {
            EnsureArg.IsNotNull(wrapper, nameof(wrapper));
            EnsureArg.IsNotNull(wrapper.RawResource, nameof(wrapper.RawResource));

            RawResource = wrapper.RawResource;

            Format = wrapper.RawResource.Format;
            Id = wrapper.ResourceId;
            VersionId = wrapper.Version;
            InstanceType = wrapper.ResourceTypeName;
            LastUpdated = wrapper.LastModified;
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="RawResourceElement"/> class from raw JSON and its known metadata.
        /// </summary>
        /// <param name="rawResource">The raw resource.</param>
        /// <param name="instanceType">The FHIR resource type.</param>
        /// <param name="id">The resource id.</param>
        /// <param name="versionId">The resource version.</param>
        /// <param name="lastUpdated">The resource last updated time.</param>
        public RawResourceElement(RawResource rawResource, string instanceType, string id, string versionId, DateTimeOffset? lastUpdated)
        {
            EnsureArg.IsNotNull(rawResource, nameof(rawResource));
            EnsureArg.IsNotNullOrWhiteSpace(instanceType, nameof(instanceType));

            RawResource = rawResource;
            Format = rawResource.Format;
            InstanceType = instanceType;
            Id = id;
            VersionId = versionId;
            LastUpdated = lastUpdated;
        }

        public RawResource RawResource { get; protected set; }

        public FhirResourceFormat Format { get; protected set; }

        public string Id { get; protected set; }

        public string VersionId { get; protected set; }

        public string InstanceType { get; protected set; }

        public DateTimeOffset? LastUpdated { get; protected set; }
    }
}
