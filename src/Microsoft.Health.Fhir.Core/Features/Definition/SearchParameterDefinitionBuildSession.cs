// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using EnsureThat;
using Hl7.Fhir.ElementModel;
using Microsoft.Extensions.Logging;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Parameters;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.ValueSets;

namespace Microsoft.Health.Fhir.Core.Features.Definition
{
    /// <summary>
    /// Stages search parameter definitions across one or more <see cref="Apply"/> calls, then writes all staged
    /// changes to the lookups in <see cref="Publish"/> (urls before buckets).
    /// </summary>
    /// <remarks>
    /// Each <see cref="Apply"/> produces the same lookups a full rebuild would, but only recomputes the
    /// (resource type, code) buckets the applied definitions can change. A bucket's content depends only on
    /// the ordered definitions with that code that flow into it: the resource type's live urls with that code,
    /// then everything that flowed into its base type, then the definitions declared directly on it.
    /// An <see cref="Apply"/> that fails validation discards its pending url and bucket changes and leaves
    /// existing <see cref="SearchParameterInfo"/> definitions untouched. Callers must ensure the underlying
    /// lookups are not modified concurrently while a session is active.
    /// </remarks>
    internal sealed partial class SearchParameterDefinitionBuildSession
    {
        private readonly IModelInfoProvider _modelInfoProvider;
        private readonly ISearchParameterComparer<SearchParameterInfo> _searchParameterComparer;
        private readonly ILogger _logger;
        private readonly ModelInheritance _inheritance;
        private readonly UrlScope _urls;
        private readonly BucketScope _buckets;
        private HashSet<SearchParameterInfo> _stagedSystemDefined;
        private List<SearchParameterInfo> _stagedProfileTypeFixes;
        private List<(SearchParameterComponentInfo Component, SearchParameterInfo Resolved)> _stagedComponentResolutions;
        private bool _staleEntriesPurged;
        private bool _published;

        internal SearchParameterDefinitionBuildSession(
            ConcurrentDictionary<string, SearchParameterInfo> uriDictionary,
            ConcurrentDictionary<string, ConcurrentDictionary<string, ConcurrentQueue<string>>> resourceTypeDictionary,
            IModelInfoProvider modelInfoProvider,
            ISearchParameterComparer<SearchParameterInfo> searchParameterComparer,
            ILogger logger)
        {
            EnsureArg.IsNotNull(uriDictionary, nameof(uriDictionary));
            EnsureArg.IsNotNull(resourceTypeDictionary, nameof(resourceTypeDictionary));
            EnsureArg.IsNotNull(modelInfoProvider, nameof(modelInfoProvider));
            EnsureArg.IsNotNull(searchParameterComparer, nameof(searchParameterComparer));
            EnsureArg.IsNotNull(logger, nameof(logger));

            _modelInfoProvider = modelInfoProvider;
            _searchParameterComparer = searchParameterComparer;
            _logger = logger;
            _inheritance = ModelInheritance.For(modelInfoProvider);
            _urls = new UrlScope(uriDictionary);
            _buckets = new BucketScope(resourceTypeDictionary);
        }

        /// <summary>
        /// Validates <paramref name="searchParameters"/> against the published and staged definitions and stages them.
        /// </summary>
        /// <exception cref="Exceptions.InvalidDefinitionException">A definition is invalid. Nothing from this call is staged.</exception>
        public void Apply(IReadOnlyCollection<ITypedElement> searchParameters, bool isSystemDefined = false, bool enableTemporalClassification = false)
        {
            EnsureArg.IsNotNull(searchParameters, nameof(searchParameters));
            EnsureNotPublished();

            bool staged = false;
            try
            {
                SearchParameterDefinitionBuilder.ValidationResult validation = SearchParameterDefinitionBuilder.ValidateAndGetFlattenedList(
                    searchParameters,
                    _urls,
                    _stagedSystemDefined,
                    _modelInfoProvider,
                    isSystemDefined,
                    enableTemporalClassification,
                    _logger);

                new Propagation(this, validation.Declared).Run();

                StageDeferredMutations(validation);
                _urls.Commit();
                _buckets.Commit();
                _staleEntriesPurged = true;
                staged = true;
            }
            finally
            {
                if (!staged)
                {
                    _urls.Discard();
                    _buckets.Discard();
                }
            }
        }

        /// <summary>
        /// Writes every staged definition into the lookups. Urls are written before the buckets that reference them.
        /// </summary>
        public void Publish()
        {
            EnsureNotPublished();

            CommitDeferredMutations();
            _urls.Publish();
            _buckets.Publish();
            _published = true;
        }

        private void StageDeferredMutations(SearchParameterDefinitionBuilder.ValidationResult validation)
        {
            if (validation.DeferredSystemDefined != null)
            {
                _stagedSystemDefined ??= new HashSet<SearchParameterInfo>();
                foreach (SearchParameterInfo searchParameterInfo in validation.DeferredSystemDefined)
                {
                    _stagedSystemDefined.Add(searchParameterInfo);
                }
            }

            if (validation.DeferredProfileTypeFixes != null)
            {
                _stagedProfileTypeFixes ??= new List<SearchParameterInfo>();
                _stagedProfileTypeFixes.AddRange(validation.DeferredProfileTypeFixes);
            }

            if (validation.DeferredComponentResolutions != null)
            {
                _stagedComponentResolutions ??= new List<(SearchParameterComponentInfo, SearchParameterInfo)>();
                _stagedComponentResolutions.AddRange(validation.DeferredComponentResolutions);
            }
        }

        private void CommitDeferredMutations()
        {
            if (_stagedSystemDefined != null)
            {
                foreach (SearchParameterInfo searchParameterInfo in _stagedSystemDefined)
                {
                    if (!searchParameterInfo.IsSystemDefined)
                    {
                        searchParameterInfo.IsSystemDefined = true;
                        if (_logger.IsEnabled(LogLevel.Debug))
                        {
                            _logger.LogDebug(
                                "SearchParameter IsSystemDefined enabled: Url={Url}, Code={Code}, BuildIsSystemDefined={BuildIsSystemDefined}",
                                searchParameterInfo.Url?.OriginalString,
                                searchParameterInfo.Code,
                                true);
                        }
                    }
                }
            }

            if (_stagedProfileTypeFixes != null)
            {
                foreach (SearchParameterInfo searchParameterInfo in _stagedProfileTypeFixes)
                {
                    searchParameterInfo.Type = SearchParamType.Uri;
                }
            }

            if (_stagedComponentResolutions != null)
            {
                foreach ((SearchParameterComponentInfo component, SearchParameterInfo resolved) in _stagedComponentResolutions)
                {
                    component.ResolvedSearchParameter = resolved;
                }
            }
        }

        private void EnsureNotPublished()
        {
            if (_published)
            {
                throw new InvalidOperationException("The search parameter build session has already been published.");
            }
        }

        private ConcurrentQueue<string> Merge(string resourceType, IReadOnlyList<SearchParameterInfo> results)
        {
            ConcurrentQueue<string> merged = null;
            foreach (SearchParameterInfo searchParam in results)
            {
                string searchParamUrl = searchParam?.Url?.OriginalString;
                if (string.IsNullOrWhiteSpace(searchParamUrl))
                {
                    _logger.LogError(
                        "Search parameter has no URL. ResourceType={ResourceType}, Code={Code}, Type={Type}",
                        resourceType,
                        searchParam?.Code,
                        searchParam?.Type);

                    throw new InvalidOperationException(
                        $"Search parameter '{searchParam?.Code ?? "<null>"}' on resource type '{resourceType}' has no URL.");
                }

                merged = merged == null
                    ? new ConcurrentQueue<string>(new[] { searchParamUrl })
                    : Merge(merged, searchParam, searchParamUrl);
            }

            return merged;
        }

        private ConcurrentQueue<string> Merge(ConcurrentQueue<string> existing, SearchParameterInfo searchParam, string searchParamUrl)
        {
            var isBaseTypeSearchParameter = searchParam.IsBaseTypeSearchParameter();
            if (existing.TryPeek(out var existingUrl) &&
                !string.IsNullOrWhiteSpace(existingUrl) &&
                _urls.TryGetValue(existingUrl, out var sp) &&
                sp != null)
            {
                if (searchParam.Type != sp.Type)
                {
                    _logger.LogWarning("The types of the incoming and existing search parameter are different.");
                    return existing;
                }

                isBaseTypeSearchParameter |= sp.IsBaseTypeSearchParameter();
                if (_searchParameterComparer.CompareExpression(searchParam.Expression, sp.Expression, isBaseTypeSearchParameter) == int.MinValue)
                {
                    _logger.LogWarning("The expressions of the incoming and existing search parameter are different.");
                    return existing;
                }

                if (searchParam.Type == SearchParamType.Composite)
                {
                    var incomingComponent = searchParam.Component?.Select<SearchParameterComponentInfo, (string, string)>(x => new(x.DefinitionUrl.OriginalString, x.Expression)).ToList() ?? new List<(string, string)>();
                    var existingComponent = sp.Component?.Select<SearchParameterComponentInfo, (string, string)>(x => new(x.DefinitionUrl.OriginalString, x.Expression)).ToList() ?? new List<(string, string)>();
                    if (_searchParameterComparer.CompareComponent(incomingComponent, existingComponent) != 0)
                    {
                        _logger.LogWarning("The components of the incoming and existing search parameter are different.");
                        return existing;
                    }
                }
            }

            var list = new List<SearchParameterInfo>();
            bool containsIncoming = false;
            foreach (string url in existing)
            {
                if (!string.IsNullOrWhiteSpace(url) && _urls.TryGetValue(url, out SearchParameterInfo existingParam))
                {
                    list.Add(existingParam);
                    if (string.Equals(url, searchParamUrl, StringComparison.Ordinal))
                    {
                        containsIncoming = true;
                    }
                }
            }

            if (!containsIncoming)
            {
                list.Add(searchParam);
            }

            if (isBaseTypeSearchParameter)
            {
                list.Sort((x, y) => _searchParameterComparer.CompareExpression(x.Expression, y.Expression, isBaseTypeSearchParameter));
            }
            else
            {
                list.Sort((x, y) => _searchParameterComparer.CompareExpression(y.Expression, x.Expression));
            }

            return new ConcurrentQueue<string>(
                list.Select(x => x.Url?.OriginalString)
                    .Where(url => !string.IsNullOrWhiteSpace(url)));
        }
    }
}
