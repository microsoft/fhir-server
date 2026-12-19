// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;
using Hl7.Fhir.ElementModel;
using Hl7.Fhir.Serialization;
using Hl7.Fhir.Utility;
using Microsoft.Extensions.Logging;
using Microsoft.Health.Fhir.Core.Data;
using Microsoft.Health.Fhir.Core.Exceptions;
using Microsoft.Health.Fhir.Core.Extensions;
using Microsoft.Health.Fhir.Core.Features.Caching;
using Microsoft.Health.Fhir.Core.Features.Definition.BundleWrappers;
using Microsoft.Health.Fhir.Core.Features.FhirPath;
using Microsoft.Health.Fhir.Core.Models;
using Newtonsoft.Json;
using CompartmentType = Microsoft.Health.Fhir.ValueSets.CompartmentType;

namespace Microsoft.Health.Fhir.Core.Features.Definition
{
    /// <summary>
    /// The compartment definitions from the embedded compartment.json, which are the same for every partition.
    /// Loaded once while the app starts; they never change at runtime.
    /// </summary>
    /// <remarks>
    /// Registered as a required cache, so an invalid compartment.json stops the app from starting.
    /// </remarks>
    public sealed class CompartmentDefinitionManager : GlobalCache<CompartmentLookups>, ICompartmentDefinitionManager
    {
        private readonly IModelInfoProvider _modelInfoProvider;

        /// <summary>
        /// Initializes a new instance of the <see cref="CompartmentDefinitionManager"/> class.
        /// </summary>
        /// <param name="modelInfoProvider">The model info provider for the FHIR version whose compartment.json is loaded.</param>
        /// <param name="logger">The logger.</param>
        public CompartmentDefinitionManager(IModelInfoProvider modelInfoProvider, ILogger<CompartmentDefinitionManager> logger)
            : base(logger)
        {
            _modelInfoProvider = EnsureArg.IsNotNull(modelInfoProvider, nameof(modelInfoProvider));
        }

        public static Dictionary<string, CompartmentType> ResourceTypeToCompartmentType { get; } = new Dictionary<string, CompartmentType>
        {
            { KnownResourceTypes.Device, CompartmentType.Device },
            { KnownResourceTypes.Encounter, CompartmentType.Encounter },
            { KnownResourceTypes.Patient, CompartmentType.Patient },
            { KnownResourceTypes.Practitioner, CompartmentType.Practitioner },
            { KnownResourceTypes.RelatedPerson, CompartmentType.RelatedPerson },
        };

        public bool TryGetSearchParams(string resourceType, CompartmentType compartmentType, out HashSet<string> searchParams)
        {
            if (Get().SearchParams.TryGetValue(resourceType, out FrozenDictionary<CompartmentType, HashSet<string>> compartmentSearchParams)
                && compartmentSearchParams.TryGetValue(compartmentType, out searchParams))
            {
                return true;
            }

            searchParams = null;
            return false;
        }

        public bool TryGetResourceTypes(CompartmentType compartmentType, out HashSet<string> resourceTypes) =>
            Get().ResourceTypes.TryGetValue(compartmentType, out resourceTypes);

        public static string CompartmentTypeToResourceType(string compartmentType)
        {
            EnsureArg.IsTrue(Enum.IsDefined(typeof(CompartmentType), compartmentType), nameof(compartmentType));
            return compartmentType;
        }

        /// <inheritdoc />
        /// <exception cref="InvalidDefinitionException">compartment.json contains invalid entries.</exception>
        [SuppressMessage("Performance", "CA1849:Call async methods when in an async method", Justification = "The async: false branch must run synchronously.")]
        protected override async ValueTask<CompartmentLookups> GetRemoteDataAsync(bool async, CancellationToken cancellationToken)
        {
            // The json file is a bundle compiled from the compartment definitions currently defined by HL7.
            // The definitions are available at https://www.hl7.org/fhir/compartmentdefinition.html.
            using Stream stream = _modelInfoProvider.OpenVersionedFileStream("compartment.json");
            using TextReader reader = new StreamReader(stream);
            using JsonReader jsonReader = new JsonTextReader(reader);
            ISourceNode content = async ? await FhirJsonNode.ReadAsync(jsonReader) : FhirJsonNode.Read(jsonReader);
            return Build(new BundleWrapper(content.ToTypedElement(_modelInfoProvider.StructureDefinitionSummaryProvider)));
        }

        internal static CompartmentLookups Build(BundleWrapper bundle)
        {
            var compartmentLookup = ValidateAndGetCompartmentDict(bundle);
            var resourceTypesLookup = new Dictionary<CompartmentType, HashSet<string>>();
            foreach ((CompartmentType key, (CompartmentType Code, Uri Url, IList<(string Resource, IList<string> Params)> Resources) value) in compartmentLookup)
            {
                resourceTypesLookup[key] = value.Resources.Where(x => x.Params.Any()).Select(x => x.Resource).ToHashSet();
            }

            return new CompartmentLookups(
                BuildResourceTypeLookup(compartmentLookup.Values).ToFrozenDictionary(x => x.Key, x => x.Value.ToFrozenDictionary()),
                resourceTypesLookup.ToFrozenDictionary());
        }

        private static Dictionary<CompartmentType, (CompartmentType Code, Uri Url, IList<(string Resource, IList<string> Params)> Resources)> ValidateAndGetCompartmentDict(BundleWrapper bundle)
        {
            EnsureArg.IsNotNull(bundle, nameof(bundle));

            var issues = new List<OperationOutcomeIssue>();
            var validatedCompartments = new Dictionary<CompartmentType, (CompartmentType, Uri, IList<(string, IList<string>)>)>();

            IReadOnlyList<BundleEntryWrapper> entries = bundle.Entries;

            for (int entryIndex = 0; entryIndex < entries.Count; entryIndex++)
            {
                // Make sure resources are not null and they are Compartment.
                BundleEntryWrapper entry = entries[entryIndex];

                var compartment = entry.Resource;

                if (compartment == null || !string.Equals(KnownResourceTypes.CompartmentDefinition, compartment.InstanceType, StringComparison.Ordinal))
                {
                    AddIssue(Core.Resources.CompartmentDefinitionInvalidResource, entryIndex);
                    continue;
                }

                string code = compartment.Scalar("code")?.ToString();
                string url = compartment.Scalar("url")?.ToString();

                if (code == null)
                {
                    AddIssue(Core.Resources.CompartmentDefinitionInvalidCompartmentType, entryIndex);
                    continue;
                }

                CompartmentType typeCode = EnumUtility.ParseLiteral<CompartmentType>(code).GetValueOrDefault();

                if (validatedCompartments.ContainsKey(typeCode))
                {
                    AddIssue(Core.Resources.CompartmentDefinitionIsDupe, entryIndex);
                    continue;
                }

                if (string.IsNullOrWhiteSpace(url) || !Uri.IsWellFormedUriString(url, UriKind.Absolute))
                {
                    AddIssue(Core.Resources.CompartmentDefinitionInvalidUrl, entryIndex);
                    continue;
                }

                var resources = compartment.Select("resource")
                    .Select(x => (x.Scalar("code")?.ToString(), (IList<string>)x.Select("param").AsStringValues().ToList()))
                    .ToList();

                var resourceNames = resources.Select(x => x.Item1).ToArray();

                if (resourceNames.Length != resourceNames.Distinct().Count())
                {
                    AddIssue(Core.Resources.CompartmentDefinitionDupeResource, entryIndex);
                    continue;
                }

                validatedCompartments.Add(
                    typeCode,
                    (typeCode, new Uri(url), new List<(string, IList<string>)>(resources)));
            }

            if (issues.Count != 0)
            {
                throw new InvalidDefinitionException(
                    Core.Resources.CompartmentDefinitionContainsInvalidEntry,
                    issues.ToArray());
            }

            return validatedCompartments;

            void AddIssue(string format, params object[] args)
            {
                issues.Add(new OperationOutcomeIssue(
                    OperationOutcomeConstants.IssueSeverity.Fatal,
                    OperationOutcomeConstants.IssueType.Invalid,
                    string.Format(CultureInfo.InvariantCulture, format, args)));
            }
        }

        private static Dictionary<string, Dictionary<CompartmentType, HashSet<string>>> BuildResourceTypeLookup(ICollection<(CompartmentType Code, Uri Url, IList<(string Resource, IList<string> Params)> Resources)> compartmentDefinitions)
        {
            var resourceTypeParamsByCompartmentDictionary = new Dictionary<string, Dictionary<CompartmentType, HashSet<string>>>();

            foreach (var compartment in compartmentDefinitions)
            {
                foreach (var resource in compartment.Resources)
                {
                    if (!resourceTypeParamsByCompartmentDictionary.TryGetValue(resource.Resource, out Dictionary<CompartmentType, HashSet<string>> resourceTypeDict))
                    {
                        resourceTypeDict = new Dictionary<CompartmentType, HashSet<string>>();
                        resourceTypeParamsByCompartmentDictionary.Add(resource.Resource, resourceTypeDict);
                    }

                    resourceTypeDict[compartment.Code] = resource.Params?.ToHashSet(StringComparer.OrdinalIgnoreCase);
                }
            }

            return resourceTypeParamsByCompartmentDictionary;
        }
    }
}
