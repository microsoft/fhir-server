// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using EnsureThat;
using Hl7.Fhir.Utility;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Features.Definition.BundleWrappers;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Registry;
using Microsoft.Health.Fhir.ValueSets;

namespace Microsoft.Health.Fhir.Core.Models
{
    [DebuggerDisplay("{Name}, Type: {Type}")]
    public class SearchParameterInfo : IEquatable<SearchParameterInfo>
    {
        /// <summary>
        /// A <c>_type</c> search parameter for building search expressions. It isn't registered in any
        /// <see cref="SearchParameterDefinitionManager"/>, as each one has its own (see <see cref="CreateResourceTypeSearchParameter"/>), so no status is set on it.
        /// </summary>
        public static readonly SearchParameterInfo ResourceTypeSearchParameter = CreateResourceTypeSearchParameter();

        public SearchParameterInfo(
            string name,
            string code,
            SearchParamType searchParamType,
            Uri url = null,
            IReadOnlyList<SearchParameterComponentInfo> components = null,
            string expression = null,
            IReadOnlyList<string> targetResourceTypes = null,
            IReadOnlyList<string> baseResourceTypes = null,
            string description = null)
            : this(name, code)
        {
            Url = url;
            Type = searchParamType;
            Component = components;
            Expression = expression;
            TargetResourceTypes = targetResourceTypes;
            BaseResourceTypes = baseResourceTypes;
            Description = description;
        }

        public SearchParameterInfo(string name, string code)
        {
            EnsureArg.IsNotNullOrWhiteSpace(name, nameof(name));
            EnsureArg.IsNotNullOrWhiteSpace(code, nameof(code));

            Name = name;
            Code = code;
        }

        internal SearchParameterInfo(SearchParameterWrapper wrapper)
            : this(SearchParameterDefinition.Create(wrapper))
        {
        }

        internal SearchParameterInfo(SearchParameterDefinition definition)
        {
            var components = definition.Component
                .Select(x => new SearchParameterComponentInfo(new Uri(x.Definition), x.Expression))
                .ToArray();

            SearchParamType searchParamType = EnumUtility.ParseLiteral<SearchParamType>(definition.Type)
                .GetValueOrDefault();

            Name = definition.Name;
            Code = definition.Code;
            Type = searchParamType;
            Url = new Uri(definition.Url);
            IsLegacyVectorParameter = Type == SearchParamType.Special && definition.HasVectorSearchConfig;
            if (IsLegacyVectorParameter)
            {
                // A definition can be visible between materialization and applying its persisted status.
                IsSupported = false;
                IsSearchable = false;
            }

            Expression = definition.Expression;
            Description = definition.Description;
            Component = components;
            TargetResourceTypes = definition.Target;
            BaseResourceTypes = definition.Base;
        }

        internal SearchParameterInfo(SearchParameterDefinition definition, IModelInfoProvider modelInfoProvider)
            : this(definition)
        {
            EnsureArg.IsNotNull(modelInfoProvider, nameof(modelInfoProvider));
            TemporalType = SearchParameterTemporalTypeClassifier.Classify(this, modelInfoProvider);
        }

        public string Name { get; }

        public string Code { get; }

        public string Description { get; set; }

        public string Expression { get; }

        public IReadOnlyList<string> TargetResourceTypes { get; } = Array.Empty<string>();

        public IReadOnlyList<string> BaseResourceTypes { get; } = Array.Empty<string>();

        public Uri Url { get; }

        public SearchParamType Type { get; set; }

        internal bool IsLegacyVectorParameter { get; }

        /// <summary>
        /// Gets the temporal leaf type derived from the active model during definition loading.
        /// Unknown means the complete expression has not been proven.
        /// </summary>
        [Newtonsoft.Json.JsonIgnore]
        [System.Text.Json.Serialization.JsonIgnore]
        public TemporalType TemporalType { get; internal set; }

        /// <summary>
        /// Returns true if this parameter is enabled for searches
        /// </summary>
        public bool IsSearchable { get; set; } = true;

        /// <summary>
        /// Returns true if the system has the capability for indexing and searching for this parameter
        /// </summary>
        public bool IsSupported { get; set; } = true;

        /// <summary>
        /// Returns true if the search parameter resolves to more than one type (FhirString, FhirUri, etc...)
        /// but not all types are able to be indexed / searched
        /// </summary>
        public bool IsPartiallySupported { get; set; }

        /// <summary>
        /// The status of the search parameters use for sorting
        /// </summary>
        public SortParameterStatus SortStatus { get; set; }

        /// <summary>
        /// The component definitions if this is a composite search parameter (<see cref="Type"/> is <see cref="SearchParamType.Composite"/>)
        /// </summary>
        public IReadOnlyList<SearchParameterComponentInfo> Component { get; }

        /// <summary>
        /// Current state of the search parameter in the search parameter registry
        /// </summary>
        public SearchParameterStatus SearchParameterStatus { get; set; }

        /// <summary>
        /// Returns true if this parameter is defined by the FHIR specification (out-of-the-box) and should not be modified or deleted by users
        /// </summary>
        public bool IsSystemDefined { get; set; }

        /// <summary>
        /// Creates the <c>_type</c> search parameter, which the built-in definition files lack or define with another type.
        /// </summary>
        /// <remarks>
        /// It's always system-defined, so <see cref="SearchParameterStatusManager"/> never makes it unsearchable (which would
        /// throw <c>SearchParameterNotSupportedException</c> in background tasks that have no HTTP request context).
        /// </remarks>
        /// <returns>A new <c>_type</c> search parameter.</returns>
        internal static SearchParameterInfo CreateResourceTypeSearchParameter() =>
            new(SearchParameterNames.ResourceType, SearchParameterNames.ResourceType, SearchParamType.Token, SearchParameterNames.ResourceTypeUri, null, "Resource.type().name", null)
            {
                IsSystemDefined = true,
            };

        internal SearchParameterStatus GetEffectiveStatus(SearchParameterStatus storedStatus) =>
            IsLegacyVectorParameter && storedStatus is SearchParameterStatus.Supported or SearchParameterStatus.Enabled
                ? SearchParameterStatus.Unsupported
                : storedStatus;

        public bool Equals([AllowNull] SearchParameterInfo other)
        {
            if (other == null)
            {
                return false;
            }

            if (Url != other.Url)
            {
                return false;
            }

            if (Url == null)
            {
                if (!Code.Equals(other.Code, StringComparison.OrdinalIgnoreCase) ||
                    Type != other.Type ||
                    Expression != other.Expression)
                {
                    return false;
                }
            }

            return true;
        }

        public override bool Equals(object obj)
        {
            return Equals(obj as SearchParameterInfo);
        }

        public override int GetHashCode()
        {
            // When Url is non-null, Equals compares only by Url.
            // GetHashCode must be consistent: include only fields used by Equals.
            if (Url != null)
            {
                return Url.GetHashCode();
            }

            return HashCode.Combine(
                Code?.GetHashCode(StringComparison.OrdinalIgnoreCase),
                Type.GetHashCode(),
                Expression?.GetHashCode(StringComparison.OrdinalIgnoreCase));
        }
    }
}
