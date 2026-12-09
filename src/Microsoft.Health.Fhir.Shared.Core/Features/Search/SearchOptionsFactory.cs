// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using EnsureThat;
using Hl7.Fhir.Model;
using Hl7.Fhir.Rest;
using Hl7.Fhir.Utility;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Health.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Exceptions;
using Microsoft.Health.Fhir.Core.Extensions;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Search.Access;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions.Parsers;
using Microsoft.Health.Fhir.Core.Features.Security;
using Microsoft.Health.Fhir.Core.Models;
using Expression = Microsoft.Health.Fhir.Core.Features.Search.Expressions.Expression;

namespace Microsoft.Health.Fhir.Core.Features.Search
{
    /// <summary>
    /// Creates <see cref="SearchOptions"/> from search request parameters.
    /// </summary>
    public class SearchOptionsFactory : ISearchOptionsFactory
    {
        private static readonly string SupportedTotalTypes = $"'{TotalType.Accurate}', '{TotalType.None}'".ToLower(CultureInfo.CurrentCulture);
        private const DataActions SearchScopeDataActions = DataActions.Read | DataActions.Search;

        // Surrogate id range hints switch the SQL data store to a raw range read that applies no search or SMART
        // scope predicates, so only server-owned background jobs may supply them.
        private static readonly HashSet<string> SurrogateIdRangeParameterNames = new(StringComparer.OrdinalIgnoreCase) { KnownQueryParameterNames.GlobalEndSurrogateId, KnownQueryParameterNames.EndSurrogateId, KnownQueryParameterNames.StartSurrogateId };

        private readonly IExpressionParser _expressionParser;
        private readonly RequestContextAccessor<IFhirRequestContext> _contextAccessor;
        private readonly ISortingValidator _sortingValidator;
        private readonly ExpressionAccessControl _expressionAccess;
        private readonly ISearchParameterDefinitionManager _searchParameterDefinitionManager;
        private readonly ILogger _logger;
        private readonly CoreFeatureConfiguration _featureConfiguration;
        private SearchParameterInfo _resourceTypeSearchParameter;
        private readonly HashSet<string> _queryHintParameterNames = new() { KnownQueryParameterNames.GlobalEndSurrogateId, KnownQueryParameterNames.EndSurrogateId, KnownQueryParameterNames.StartSurrogateId, KnownQueryParameterNames.IgnoreSearchParamHash };

        public SearchOptionsFactory(
            IExpressionParser expressionParser,
            ISearchParameterDefinitionManager.SearchableSearchParameterDefinitionManagerResolver searchParameterDefinitionManagerResolver,
            IOptions<CoreFeatureConfiguration> featureConfiguration,
            RequestContextAccessor<IFhirRequestContext> contextAccessor,
            ISortingValidator sortingValidator,
            ExpressionAccessControl expressionAccess,
            ILogger<SearchOptionsFactory> logger)
        {
            EnsureArg.IsNotNull(expressionParser, nameof(expressionParser));
            EnsureArg.IsNotNull(searchParameterDefinitionManagerResolver, nameof(searchParameterDefinitionManagerResolver));
            EnsureArg.IsNotNull(featureConfiguration?.Value, nameof(featureConfiguration));
            EnsureArg.IsNotNull(contextAccessor, nameof(contextAccessor));
            EnsureArg.IsNotNull(sortingValidator, nameof(sortingValidator));
            EnsureArg.IsNotNull(expressionAccess, nameof(expressionAccess));
            EnsureArg.IsNotNull(logger, nameof(logger));

            _expressionParser = expressionParser;
            _contextAccessor = contextAccessor;
            _sortingValidator = sortingValidator;
            _expressionAccess = expressionAccess;
            _searchParameterDefinitionManager = searchParameterDefinitionManagerResolver();
            _logger = logger;
            _featureConfiguration = featureConfiguration.Value;
        }

        private SearchParameterInfo ResourceTypeSearchParameter
        {
            get
            {
                if (_resourceTypeSearchParameter == null)
                {
#if Stu3 || R4 || R4B
                    _resourceTypeSearchParameter = _searchParameterDefinitionManager.GetSearchParameter(ResourceType.Resource.ToString(), SearchParameterNames.ResourceType);
#else
                    _resourceTypeSearchParameter = _searchParameterDefinitionManager.GetSearchParameter(KnownResourceTypes.Resource, SearchParameterNames.ResourceType);
#endif
                }

                return _resourceTypeSearchParameter;
            }
        }

        public SearchOptions Create(
            string resourceType,
            IReadOnlyList<Tuple<string, string>> queryParameters,
            bool isAsyncOperation = false,
            ResourceVersionType resourceVersionTypes = ResourceVersionType.Latest,
            bool onlyIds = false,
            bool isIncludesOperation = false,
            DataActions scopeDataActions = SearchScopeDataActions)
        {
            return Create(
                null,
                null,
                resourceType,
                queryParameters,
                scopeDataActions,
                isAsyncOperation,
                resourceVersionTypes: resourceVersionTypes,
                onlyIds: onlyIds,
                isIncludesOperation: isIncludesOperation);
        }

        public SearchOptions Create(
            string compartmentType,
            string compartmentId,
            string resourceType,
            IReadOnlyList<Tuple<string, string>> queryParameters,
            bool isAsyncOperation = false,
            bool useSmartCompartmentDefinition = false,
            ResourceVersionType resourceVersionTypes = ResourceVersionType.Latest,
            bool onlyIds = false,
            bool isIncludesOperation = false)
        {
            return Create(
                compartmentType,
                compartmentId,
                resourceType,
                queryParameters,
                SearchScopeDataActions,
                isAsyncOperation,
                useSmartCompartmentDefinition,
                resourceVersionTypes,
                onlyIds,
                isIncludesOperation);
        }

        private SearchOptions Create(
            string compartmentType,
            string compartmentId,
            string resourceType,
            IReadOnlyList<Tuple<string, string>> queryParameters,
            DataActions scopeDataActions,
            bool isAsyncOperation = false,
            bool useSmartCompartmentDefinition = false,
            ResourceVersionType resourceVersionTypes = ResourceVersionType.Latest,
            bool onlyIds = false,
            bool isIncludesOperation = false)
        {
            var searchOptions = new SearchOptions
            {
                ScopeDataActions = scopeDataActions,
            };

            if (_contextAccessor.RequestContext?.IsBackgroundTask != true)
            {
                string rangeParameterName = queryParameters?.FirstOrDefault(p => SurrogateIdRangeParameterNames.Contains(p.Item1))?.Item1;

                if (rangeParameterName != null)
                {
                    _logger.LogWarning("Rejected internal surrogate id range parameter {ParameterName} outside a background task.", rangeParameterName);
                    throw new InvalidSearchOperationException(
                        string.Format(CultureInfo.InvariantCulture, Core.Resources.SearchParameterNotSupported, rangeParameterName, resourceType ?? KnownResourceTypes.Resource));
                }
            }

            if (queryParameters != null && queryParameters.Any(_ => _.Item1 == KnownQueryParameterNames.StartSurrogateId && _.Item2 != null))
            {
                var queryHint = new List<(string param, string value)>();

                foreach (var par in queryParameters.Where(x => x.Item1 == KnownQueryParameterNames.Type || _queryHintParameterNames.Contains(x.Item1)))
                {
                    queryHint.Add((par.Item1, par.Item2));
                }

                searchOptions.QueryHints = queryHint;
            }

            searchOptions.IgnoreSearchParamHash = queryParameters != null && queryParameters.Any(_ => _.Item1 == KnownQueryParameterNames.IgnoreSearchParamHash && _.Item2 != null);

            string continuationToken = null;
            string feedRange = null;

            // $includes related parameters
            string includesContinuationToken = null;
            int? includesCount = null;

            var searchParams = new SearchParams();
            var unsupportedSearchParameters = new List<Tuple<string, string>>();
            bool setDefaultBundleTotal = true;
            var notReferencedSearches = new List<string>();

            // Extract the continuation token, filter out the other known query parameters that's not search related.
            // Exclude time travel parameters from evaluation to avoid warnings about unsupported parameters
            foreach (Tuple<string, string> query in queryParameters?.Where(_ => !_queryHintParameterNames.Contains(_.Item1)) ?? Enumerable.Empty<Tuple<string, string>>())
            {
                if (query.Item1 == KnownQueryParameterNames.ContinuationToken)
                {
                    // This is an unreachable case. The mapping of the query parameters makes it so only one continuation token can exist.
                    if (continuationToken != null)
                    {
                        throw new InvalidSearchOperationException(
                            string.Format(Core.Resources.MultipleQueryParametersNotAllowed, KnownQueryParameterNames.ContinuationToken));
                    }

                    continuationToken = ContinuationTokenEncoder.Decode(query.Item2);
                    setDefaultBundleTotal = false;
                }
                else if (string.Equals(query.Item1, KnownQueryParameterNames.FeedRange, StringComparison.OrdinalIgnoreCase))
                {
                    feedRange = query.Item2;
                }
                else if (query.Item1 == KnownQueryParameterNames.Format || query.Item1 == KnownQueryParameterNames.Pretty)
                {
                    // _format and _pretty are not search parameters, so we can ignore them.
                }
                else if (string.Equals(query.Item1, KnownQueryParameterNames.Type, StringComparison.OrdinalIgnoreCase))
                {
                    if (string.IsNullOrWhiteSpace(query.Item2))
                    {
                        throw new BadRequestException(string.Format(Core.Resources.InvalidTypeParameter, query.Item2));
                    }

                    var types = query.Item2.SplitByOrSeparator();
                    var badTypes = types.Where(type => !ModelInfoProvider.IsKnownResource(type)).ToHashSet();

                    if (badTypes.Count != 0)
                    {
                        _contextAccessor.RequestContext?.BundleIssues.Add(
                            new OperationOutcomeIssue(
                                OperationOutcomeConstants.IssueSeverity.Warning,
                                OperationOutcomeConstants.IssueType.NotSupported,
                                string.Format(Core.Resources.InvalidTypeParameter, badTypes.OrderBy(x => x).Select(type => $"'{type}'").JoinByOrSeparator())));
                        if (badTypes.Count != types.Count)
                        {
                            // In case of we have acceptable types, we filter invalid types from search.
                            searchParams.Add(KnownQueryParameterNames.Type, types.Except(badTypes).JoinByOrSeparator());
                        }
                        else
                        {
                            // If all types are invalid, we add them to search params. If we remove them, we wouldn't filter by type, and return all types,
                            // which is incorrect behaviour. Optimally we should indicate in search options what it would yield nothing, and skip search,
                            // but there is no option for that right now.
                            searchParams.Add(KnownQueryParameterNames.Type, query.Item2);
                        }
                    }
                    else
                    {
                        searchParams.Add(KnownQueryParameterNames.Type, query.Item2);
                    }
                }
                else if (string.IsNullOrWhiteSpace(query.Item1) || string.IsNullOrWhiteSpace(query.Item2))
                {
                    // Query parameter with empty value is not supported.
                    unsupportedSearchParameters.Add(query);
                }
                else if (string.Equals(query.Item1, KnownQueryParameterNames.Text, StringComparison.OrdinalIgnoreCase))
                {
                    // Query parameter _text is not allowed for any resource.
                    unsupportedSearchParameters.Add(query);
                }
                else if (string.Equals(query.Item1, KnownQueryParameterNames.Total, StringComparison.OrdinalIgnoreCase))
                {
                    if (Enum.TryParse<TotalType>(query.Item2, true, out var totalType))
                    {
                        ValidateTotalType(totalType);

                        searchOptions.IncludeTotal = totalType;
                        setDefaultBundleTotal = false;
                    }
                    else
                    {
                        throw new BadRequestException(string.Format(Core.Resources.InvalidTotalParameter, query.Item2, SupportedTotalTypes));
                    }
                }
                else if (query.Item1 == KnownQueryParameterNames.Count && Convert.ToInt32(query.Item2) == 0)
                {
                    try
                    {
                        searchParams.Add(KnownQueryParameterNames.Summary, SummaryType.Count.ToString());
                    }
                    catch (Exception ex)
                    {
                        throw new BadRequestException(ex.Message);
                    }
                }
                else if (string.Equals(query.Item1, KnownQueryParameterNames.NotReferenced, StringComparison.OrdinalIgnoreCase))
                {
                    notReferencedSearches.Add(query.Item2);
                }
                else if (string.Equals(query.Item1, KnownQueryParameterNames.IncludesContinuationToken, StringComparison.OrdinalIgnoreCase))
                {
                    // This is an unreachable case. The mapping of the query parameters makes it so only one continuation token can exist.
                    if (includesContinuationToken != null)
                    {
                        throw new InvalidSearchOperationException(
                            string.Format(Core.Resources.MultipleQueryParametersNotAllowed, KnownQueryParameterNames.IncludesContinuationToken));
                    }

                    if (isIncludesOperation)
                    {
                        includesContinuationToken = ContinuationTokenEncoder.Decode(query.Item2);
                        setDefaultBundleTotal = false;
                    }
                    else
                    {
                        _contextAccessor.RequestContext?.BundleIssues.Add(
                            new OperationOutcomeIssue(
                                OperationOutcomeConstants.IssueSeverity.Information,
                                OperationOutcomeConstants.IssueType.Informational,
                                Core.Resources.IncludesContinuationTokenIgnored));
                    }
                }
                else if (string.Equals(query.Item1, KnownQueryParameterNames.IncludesCount, StringComparison.OrdinalIgnoreCase))
                {
                    if (int.TryParse(query.Item2, out int count) && count > 0)
                    {
                        includesCount = count;
                    }
                    else
                    {
                        throw new BadRequestException(Core.Resources.InvalidSearchIncludesCountSpecified);
                    }
                }
                else
                {
                    // Parse the search parameters.
                    try
                    {
                        // Basic format checking (e.g. integer value for _count key etc.).
                        searchParams.Add(query.Item1, query.Item2);
                    }
                    catch (Exception ex)
                    {
                        throw new BadRequestException(ex.Message);
                    }
                }
            }

            if (isIncludesOperation && string.IsNullOrEmpty(includesContinuationToken))
            {
                throw new BadRequestException(Core.Resources.MissingIncludesContinuationToken);
            }

            searchOptions.ContinuationToken = continuationToken;
            searchOptions.IncludesContinuationToken = includesContinuationToken;
            searchOptions.IncludesOperationSupported = _featureConfiguration.SupportsIncludes;
            searchOptions.FeedRange = feedRange;

            if (setDefaultBundleTotal)
            {
                ValidateTotalType(_featureConfiguration.IncludeTotalInBundle);
                searchOptions.IncludeTotal = _featureConfiguration.IncludeTotalInBundle;
            }

            // Check the item count.
            if (searchParams.Count != null)
            {
                searchOptions.MaxItemCountSpecifiedByClient = true;

                if (isAsyncOperation)
                {
                    searchOptions.IsAsyncOperation = true;
                    searchOptions.MaxItemCount = searchParams.Count.Value;
                }
                else if (searchParams.Count > _featureConfiguration.MaxItemCountPerSearch)
                {
                    searchOptions.MaxItemCount = _featureConfiguration.MaxItemCountPerSearch;

                    _contextAccessor.RequestContext?.BundleIssues.Add(
                        new OperationOutcomeIssue(
                            OperationOutcomeConstants.IssueSeverity.Information,
                            OperationOutcomeConstants.IssueType.Informational,
                            string.Format(Core.Resources.SearchParamaterCountExceedLimit, _featureConfiguration.MaxItemCountPerSearch, searchParams.Count)));
                }
                else
                {
                    searchOptions.MaxItemCount = searchParams.Count.Value;
                }
            }
            else
            {
                searchOptions.MaxItemCount = _featureConfiguration.DefaultItemCountPerSearch;
            }

            if (includesCount.HasValue && includesCount <= _featureConfiguration.MaxIncludeCountPerSearch)
            {
                searchOptions.IncludeCount = includesCount.Value;
            }
            else
            {
                if (includesCount.HasValue)
                {
                    searchOptions.IncludeCount = _featureConfiguration.MaxIncludeCountPerSearch;
                    _contextAccessor.RequestContext?.BundleIssues.Add(
                        new OperationOutcomeIssue(
                            OperationOutcomeConstants.IssueSeverity.Information,
                            OperationOutcomeConstants.IssueType.Informational,
                            string.Format(Core.Resources.SearchParamaterIncludesCountExceedLimit, _featureConfiguration.MaxIncludeCountPerSearch, includesCount)));
                }
                else
                {
                    searchOptions.IncludeCount = _featureConfiguration.DefaultIncludeCountPerSearch;
                }
            }

            if (searchParams.Elements?.Any() == true && searchParams.Summary != null && searchParams.Summary != SummaryType.False)
            {
                // The search parameters _elements and _summarize cannot be specified for the same request.
                throw new BadRequestException(string.Format(Core.Resources.ElementsAndSummaryParametersAreIncompatible, KnownQueryParameterNames.Summary, KnownQueryParameterNames.Elements));
            }

            searchOptions.OnlyIds = onlyIds;

            // Check to see if only the count should be returned
            searchOptions.CountOnly = searchParams.Summary == SummaryType.Count;

            // If the resource type is not specified, then the common
            // search parameters should be used.
            string[] parsedResourceTypes = new[] { KnownResourceTypes.DomainResource };

            var searchExpressions = new List<Expression>();
            if (string.IsNullOrWhiteSpace(resourceType))
            {
                // Try to parse resource types from _type Search Parameter
                // This will result in empty array if _type has any modifiers
                // Which is good, since :not modifier changes the meaning of the
                // search parameter and we can no longer use it to deduce types
                // (and should proceed with ResourceType.DomainResource in that case)
                var resourceTypes = searchParams.Parameters
                    .Where(q => q.Item1 == KnownQueryParameterNames.Type) // <-- Equality comparison to avoid modifiers
                    .SelectMany(q => q.Item2.SplitByOrSeparator())
                    .Where(q => ModelInfoProvider.IsKnownResource(q))
                    .Distinct().ToList();

                if (resourceTypes.Any())
                {
                    parsedResourceTypes = resourceTypes.ToArray();
                }
            }
            else
            {
                parsedResourceTypes[0] = resourceType;
                if (!ModelInfoProvider.IsKnownResource(resourceType))
                {
                    throw new ResourceNotSupportedException(resourceType);
                }

                searchExpressions.Add(Expression.SearchParameter(ResourceTypeSearchParameter, Expression.StringEquals(FieldName.TokenCode, null, resourceType, false)));
            }

            var resourceTypesString = parsedResourceTypes.Select(x => x.ToString()).ToArray();

            // SMART scopes that grant one of the requested data actions. Scopes granting only other actions
            // (e.g. read-by-id scopes during a search) do not authorize this request. Empty means nothing is granted.
            IReadOnlyCollection<ScopeRestriction> grantedScopes =
                _contextAccessor.RequestContext?.AccessControlContext?.AllowedResourceActions
                    ?.Where(restriction => restriction.AllowsAny(scopeDataActions))
                    .ToArray()
                ?? Array.Empty<ScopeRestriction>();

            // Form all the include revinclude expressions before for the Smart queries access control check
            // Collect all the resource types required by the include/revinclude expressions
            var includeRevincludeSearchExpressions = new List<IncludeExpression>();
            includeRevincludeSearchExpressions.AddRange(ParseIncludeIterateExpressions(searchParams.Include, resourceTypesString, false, grantedScopes).Where(e => e != null));
            includeRevincludeSearchExpressions.AddRange(ParseIncludeIterateExpressions(searchParams.RevInclude, resourceTypesString, true, grantedScopes).Where(e => e != null));
            var requiredResourceTypes = includeRevincludeSearchExpressions.SelectMany(x => x.Produces).ToList();

            // Add the parsed resource types to the required resource types for access control check
            // Now it contains all the resource types that are requested by the search,
            // including those from the search path, _type parameter, and resource types returned via include/revinclude expressions
            requiredResourceTypes.AddRange(parsedResourceTypes);

            HashSet<Tuple<string, string>> smartScopeInjectedParameters = CheckFineGrainedAccessControl(
                searchExpressions,
                searchParams,
                requiredResourceTypes,
                grantedScopes,
                includeRevincludeSearchExpressions.Any());

            var validSearchParameters = new List<SearchParameterInfo>();

            // In a SMART request a relative reference (for example subject=Patient/123) names a resource on this
            // server, whether it comes from the caller's query or from a wildcard scope merged into it.
            bool restrictRelativeReferencesToLocal = _contextAccessor.RequestContext?.AccessControlContext?.ApplyFineGrainedAccessControl == true;

            // Deduplicate exact (name, value) query parameter pairs before parsing. Repeated identical parameters produce
            // redundant database lookups (one per expression) without affecting query semantics. Per FHIR spec, repeated
            // parameters are AND semantics (set intersection), and AND of identical predicates is idempotent: X AND X ≡ X.
            searchExpressions.AddRange(searchParams.Parameters.Distinct().Select(
            q =>
            {
                try
                {
                    var parsed = _expressionParser.Parse(resourceTypesString, q.Item1, q.Item2);

                    // A semantic predicate ranks and thresholds rather than authorizes, so it cannot stand in for a
                    // mandatory SMART scope constraint that was merged into the query. Dropping it would widen the
                    // caller's access, so the request is denied independent of "Prefer: handling".
                    if (smartScopeInjectedParameters.Contains(q))
                    {
                        if (ContainsVectorSearch(parsed))
                        {
                            throw new InvalidSearchOperationException(
                                string.Format(CultureInfo.InvariantCulture, Core.Resources.SmartScopeSearchParameterNotEnforceable, q.Item1));
                        }

                        parsed = SmartScopeTokenCodeValidator.ValidateAndRequireBinaryMatch(parsed, q.Item1);
                    }

                    if (restrictRelativeReferencesToLocal)
                    {
                        parsed = parsed.AcceptVisitor(SmartScopeLocalReferenceRewriter.Instance, null);
                    }

                    foreach (var resourceTypeString in resourceTypesString)
                    {
                        if (_searchParameterDefinitionManager.TryGetSearchParameter(resourceTypeString, q.Item1, out var searchParameter))
                        {
                            validSearchParameters.Add(searchParameter);
                        }
                    }

                    return parsed;
                }
                catch (SearchParameterNotSupportedException)
                {
                    unsupportedSearchParameters.Add(q);

                    return null;
                }
            })
            .Where(item => item != null));

            // A SMART clinical scope constraint that was merged into the user's query above is a mandatory
            // authorization predicate, not an ordinary search filter. If its search parameter is unavailable the
            // predicate has just been dropped from the query, which would silently broaden the caller's scope, so
            // the request must be denied. This is deliberately independent of "Prefer: handling"; leniency may not
            // relax an authorization check. Unsupported parameters supplied by the caller keep their existing
            // lenient/strict behavior.
            EnsureSmartScopeConstraintsAreEnforceable(smartScopeInjectedParameters, unsupportedSearchParameters);

            searchOptions.SearchParameters = validSearchParameters;

            // Parse _include:iterate (_include:recurse) parameters.
            // _include:iterate (_include:recurse) expression may appear without a preceding _include parameter
            // when applied on a circular reference
            if (includeRevincludeSearchExpressions.Any())
            {
                searchExpressions.AddRange(includeRevincludeSearchExpressions);

                if (includeRevincludeSearchExpressions.Any(expression => expression.Iterate))
                {
                    searchOptions.ContainsIterativeInclude = true;
                }
            }

            if (!string.IsNullOrWhiteSpace(compartmentType))
            {
                if (Enum.TryParse(compartmentType, out CompartmentType parsedCompartmentType))
                {
                    if (string.IsNullOrWhiteSpace(compartmentId))
                    {
                        throw new InvalidSearchOperationException(Core.Resources.CompartmentIdIsInvalid);
                    }

                    if (useSmartCompartmentDefinition)
                    {
                        searchExpressions.Add(Expression.SmartCompartmentSearch(compartmentType, compartmentId, resourceTypesString));
                    }
                    else
                    {
                        searchExpressions.Add(Expression.CompartmentSearch(compartmentType, compartmentId, resourceTypesString));
                    }
                }
                else
                {
                    throw new InvalidSearchOperationException(string.Format(Core.Resources.CompartmentTypeIsInvalid, compartmentType));
                }
            }

            if (!string.IsNullOrWhiteSpace(_contextAccessor.RequestContext?.AccessControlContext?.CompartmentResourceType))
            {
                var smartCompartmentType = _contextAccessor.RequestContext?.AccessControlContext?.CompartmentResourceType;
                var smartCompartmentId = _contextAccessor.RequestContext?.AccessControlContext?.CompartmentId;

                if (Enum.TryParse(smartCompartmentType, out CompartmentType parsedCompartmentType))
                {
                    if (string.IsNullOrWhiteSpace(smartCompartmentId))
                    {
                        throw new InvalidSearchOperationException(
                            string.Format(Core.Resources.FhirUserClaimIsNotAValidResource, _contextAccessor.RequestContext?.AccessControlContext.FhirUserClaim));
                    }

                    // Don't add the smart compartment twice. this is a patch for bug number AB#152447.
                    if (!searchExpressions.Any(e => e.ValueInsensitiveEquals(Expression.SmartCompartmentSearch(smartCompartmentType, smartCompartmentId, null))))
                    {
                        searchExpressions.Add(Expression.SmartCompartmentSearch(smartCompartmentType, smartCompartmentId, resourceTypesString));
                    }
                }
                else
                {
                    throw new InvalidSearchOperationException(
                            string.Format(Core.Resources.FhirUserClaimIsNotAValidResource, _contextAccessor.RequestContext?.AccessControlContext.FhirUserClaim));
                }
            }

            var otherSearchErrors = new List<string>();
            var invalidSearchParameters = new List<Tuple<string, string>>();

            foreach (var notReferencedSearch in notReferencedSearches)
            {
                try
                {
                    var expression = _expressionParser.ParseNotReferenced(notReferencedSearch);

                    if (expression != null)
                    {
                        searchExpressions.Add(expression);
                    }
                }
                catch (FhirException e)
                {
                    otherSearchErrors.Add(e.Issues.First().Diagnostics);
                    invalidSearchParameters.Add(Tuple.Create(KnownQueryParameterNames.NotReferenced, notReferencedSearch));
                }
            }

            if (_contextAccessor.RequestContext?.AccessControlContext?.ApplyFineGrainedAccessControl == true)
            {
                SmartScopeChainFilter.Apply(searchExpressions, grantedScopes, _expressionParser, _searchParameterDefinitionManager);
            }

            if (searchExpressions.Count == 1)
            {
                searchOptions.Expression = searchExpressions[0];
            }
            else if (searchExpressions.Count > 1)
            {
                searchOptions.Expression = Expression.And(searchExpressions.ToArray());
            }

            invalidSearchParameters.AddRange(unsupportedSearchParameters);
            searchOptions.UnsupportedSearchParams = invalidSearchParameters;

            // Sort is not needed for summary count
            if (searchParams.Sort?.Count > 0 && searchParams.Summary != SummaryType.Count)
            {
                var sortings = new List<(SearchParameterInfo, SortOrder)>(searchParams.Sort.Count);
                bool sortingsValid = true;

                // Only parameters that are valid for searching can also be used as sort parameter values. Therefore first check if the sort parameter values are valid as search parameters.
                foreach ((string, Hl7.Fhir.Rest.SortOrder) sorting in searchParams.Sort)
                {
                    if (string.Equals(sorting.Item1, SearchParameterNames.Score, StringComparison.Ordinal))
                    {
                        // _score orders by relevance and cannot be combined with other sort keys, so it is only valid
                        // as the sole ascending sort of a semantic search.
                        if (searchParams.Sort.Count == 1 && sorting.Item2 == Hl7.Fhir.Rest.SortOrder.Ascending && ContainsVectorSearch(searchOptions.Expression))
                        {
                            sortings.Add((SearchParameterInfo.ScoreSearchParameter, SortOrder.Ascending));
                        }
                        else
                        {
                            sortingsValid = false;
                            otherSearchErrors.Add(string.Format(CultureInfo.InvariantCulture, Core.Resources.SearchSortParameterNotSupported, sorting.Item1));
                        }

                        continue;
                    }

                    try
                    {
                        SearchParameterInfo searchParameterInfo = resourceTypesString.Select(t => _searchParameterDefinitionManager.GetSearchParameter(t, sorting.Item1)).Distinct().First();
                        sortings.Add((searchParameterInfo, sorting.Item2.ToCoreSortOrder()));
                    }
                    catch (SearchParameterNotSupportedException)
                    {
                        sortingsValid = false;
                        otherSearchErrors.Add(string.Format(CultureInfo.InvariantCulture, Core.Resources.SortParameterValueIsNotValidSearchParameter, sorting.Item1, string.Join(", ", resourceTypesString)));
                    }
                }

                // Sort parameter values are valid search parameters. Now verify that sort parameter values are also valid for sorting.
                if (sortingsValid)
                {
                    if (!_sortingValidator.ValidateSorting(sortings, out IReadOnlyList<string> errorMessages))
                    {
                        // Sanity check, ValidateSorting must output errors if it returns false.
                        if (errorMessages == null || errorMessages.Count == 0)
                        {
                            throw new InvalidOperationException($"Expected {_sortingValidator.GetType().Name} to return error messages when {nameof(_sortingValidator.ValidateSorting)} returns false");
                        }

                        sortingsValid = false;

                        foreach (var errorMessage in errorMessages)
                        {
                            otherSearchErrors.Add(errorMessage);
                        }
                    }
                }

                if (sortingsValid)
                {
                    searchOptions.Sort = sortings;
                }
            }

            if (searchOptions.Sort == null)
            {
                searchOptions.Sort = Array.Empty<(SearchParameterInfo searchParameterInfo, SortOrder sortOrder)>();
            }

            searchOptions.ResourceVersionTypes = resourceVersionTypes;

            // Processing of parameters is finished. If any of the parameters are unsupported warning is put into the bundle or exception is thrown,
            // depending on the state of the "Prefer" header.
            if (unsupportedSearchParameters.Any() || otherSearchErrors.Any())
            {
                var allErrors = new List<string>();
                foreach (Tuple<string, string> unsupported in unsupportedSearchParameters)
                {
                    allErrors.Add(string.Format(CultureInfo.InvariantCulture, Core.Resources.SearchParameterNotSupported, unsupported.Item1, string.Join(",", resourceTypesString)));
                }

                allErrors.AddRange(otherSearchErrors);

                var allErrorMessages = string.Empty;
                foreach (string error in allErrors)
                {
                    allErrorMessages += error + ", ";
                }

                _logger.LogDebug("Search contained errors: {Errors}", allErrorMessages);

                if (_contextAccessor.GetIsStrictHandlingEnabled())
                {
                    throw new BadRequestException(allErrors);
                }

                // There is no "Prefer" header with handling value, or handling value is valid and not set to "Prefer: handling=strict".
                foreach (string error in allErrors)
                {
                    _contextAccessor.RequestContext?.BundleIssues.Add(new OperationOutcomeIssue(
                            OperationOutcomeConstants.IssueSeverity.Warning,
                            OperationOutcomeConstants.IssueType.NotSupported,
                            error));
                }
            }

            _expressionAccess.CheckAndRaiseAccessExceptions(searchOptions.Expression, grantedScopes);

            // The $includes operation cannot replay a semantic search, so a semantic search never hands out an includes
            // continuation token: included resources beyond the include count are truncated with a warning instead.
            if (ContainsVectorSearch(searchOptions.Expression))
            {
                if (isIncludesOperation)
                {
                    throw new BadRequestException("The $includes operation is not supported for semantic searches.");
                }

                searchOptions.IncludesOperationSupported = false;
            }

            try
            {
                LogExpresssionSearchParameters(searchOptions.Expression);
            }
            catch (Exception e)
            {
                _logger.LogWarning("Unable to log search parameters. Error: {Exception}", e.ToString());
            }

            searchOptions.NormalizedQueryShape = FhirQueryNormalizer.Normalize(
                resourceType,
                queryParameters?.Select(query => unsupportedSearchParameters.Contains(query) ? "_unsupported" : query.Item1),
                compartmentType,
                resourceVersionTypes.HasFlag(ResourceVersionType.History));

            return searchOptions;
        }

        private static bool ContainsVectorSearch(Expression expression)
        {
            return expression?.AcceptVisitor(VectorSearchPresenceVisitor.Instance, context: null) ?? false;
        }

        private IEnumerable<IncludeExpression> ParseIncludeIterateExpressions(
            IList<(string query, IncludeModifier modifier)> includes,
            string[] typesString,
            bool isReversed,
            IReadOnlyCollection<ScopeRestriction> grantedScopes)
        {
            return includes.Select(p =>
            {
                var includeResourceTypeList = typesString;
                var iterate = p.modifier == IncludeModifier.Iterate || p.modifier == IncludeModifier.Recurse;

                if (iterate)
                {
                    var includeResourceType = p.query?.Split(':')[0];
                    if (!ModelInfoProvider.IsKnownResource(includeResourceType))
                    {
                        throw new ResourceNotSupportedException(includeResourceType);
                    }

                    includeResourceTypeList = new[] { includeResourceType };
                }

                IReadOnlyCollection<string> allowedResourceTypesByScope = null;
                if (_contextAccessor.RequestContext?.AccessControlContext?.ApplyFineGrainedAccessControl == true)
                {
                    allowedResourceTypesByScope = grantedScopes.Select(s => s.Resource).ToList();

                    if (!allowedResourceTypesByScope.Contains(KnownResourceTypes.All))
                    {
                        string includeSourceResourceType = p.query?.Split(':')[0];
                        if (!string.Equals(includeSourceResourceType, "*", StringComparison.Ordinal) &&
                            !string.Equals(includeSourceResourceType, KnownResourceTypes.All, StringComparison.Ordinal) &&
                            !allowedResourceTypesByScope.Contains(includeSourceResourceType))
                        {
                            return null;
                        }

                        if (!(includeResourceTypeList.Length == 1 &&
                              string.Equals(includeResourceTypeList[0], KnownResourceTypes.DomainResource, StringComparison.OrdinalIgnoreCase)))
                        {
                            includeResourceTypeList = includeResourceTypeList.Intersect(allowedResourceTypesByScope).ToArray();
                            if (includeResourceTypeList.Length == 0)
                            {
                                return null;
                            }
                        }
                    }
                }

                var expression = _expressionParser.ParseInclude(includeResourceTypeList, p.query, isReversed, iterate, allowedResourceTypesByScope);

                // Reversed Iterate expressions (not wildcard) must specify target type if there is more than one possible target type
                if (expression.Reversed && expression.Iterate && expression.TargetResourceType == null &&
                    expression.ReferenceSearchParameter?.TargetResourceTypes?.Count > 1)
                {
                    throw new BadRequestException(
                        string.Format(Core.Resources.RevIncludeIterateTargetTypeNotSpecified, p.query));
                }

                if (expression.TargetResourceType != null &&
                   string.IsNullOrWhiteSpace(expression.TargetResourceType))
                {
                    throw new BadRequestException(
                        string.Format(Core.Resources.IncludeRevIncludeInvalidTargetResourceType, expression.TargetResourceType));
                }

                if (expression.TargetResourceType != null && !ModelInfoProvider.IsKnownResource(expression.TargetResourceType))
                {
                    throw new ResourceNotSupportedException(expression.TargetResourceType);
                }

                // For circular include iterate expressions, add an informational issue indicating that a single iteration is supported.
                // See https://www.hl7.org/fhir/search.html#revinclude.
                if (expression.Iterate && expression.CircularReference)
                {
                    var issueProperty = string.Concat(isReversed ? "_revinclude" : "_include", ":", p.modifier.ToString().ToLowerInvariant());
                    _contextAccessor.RequestContext?.BundleIssues.Add(
                        new OperationOutcomeIssue(
                            OperationOutcomeConstants.IssueSeverity.Information,
                            OperationOutcomeConstants.IssueType.Informational,
                            string.Format(Core.Resources.IncludeIterateCircularReferenceExecutedOnce, issueProperty, p.query)));
                }

                if (_contextAccessor.RequestContext?.AccessControlContext?.ApplyFineGrainedAccessControl == true && !allowedResourceTypesByScope.Contains(KnownResourceTypes.All))
                {
                    if (expression.TargetResourceType != null && !allowedResourceTypesByScope.Contains(expression.TargetResourceType))
                    {
                        _logger.LogTrace("Query restricted by clinical scopes.  Target resource type {ResourceType} not included in allowed resources.", expression.TargetResourceType);
                        return null;
                    }

                    if (!expression.Produces.Any())
                    {
                        return null;
                    }
                }

                return expression;
            });
        }

        private static void ValidateTotalType(TotalType totalType)
        {
            // Estimate is not yet supported.
            if (totalType == TotalType.Estimate)
            {
                throw new SearchOperationNotSupportedException(string.Format(Core.Resources.UnsupportedTotalParameter, totalType, SupportedTotalTypes));
            }
        }

        private void LogExpresssionSearchParameters(Expression expression)
        {
            if (expression == null)
            {
                return;
            }
            else if (expression is SearchParameterExpression baseSearchParameterExpression)
            {
                LogSearchParameterData(baseSearchParameterExpression.Parameter.Url);
                LogExpresssionSearchParameters(baseSearchParameterExpression.Expression);
            }
            else if (expression is SearchParameterExpressionBase baseExpression)
            {
                LogSearchParameterData(baseExpression.Parameter.Url);
            }
            else if (expression is MissingSearchParameterExpression missingSearchParameterExpression)
            {
                LogSearchParameterData(missingSearchParameterExpression.Parameter.Url, missingSearchParameterExpression.IsMissing);
            }
            else if (expression is ChainedExpression chainedExpression)
            {
                LogSearchParameterData(chainedExpression.ReferenceSearchParameter.Url);
                LogExpresssionSearchParameters(chainedExpression.Expression);
            }
            else if (expression is SearchParameterExpression searchParameterExpression)
            {
                LogSearchParameterData(searchParameterExpression.Parameter.Url);
                LogExpresssionSearchParameters(searchParameterExpression.Expression);
            }
            else if (expression is MultiaryExpression multiaryExpression)
            {
                foreach (var subExpression in multiaryExpression.Expressions)
                {
                    LogExpresssionSearchParameters(subExpression);
                }
            }
            else if (expression is UnionExpression unionExpression)
            {
                foreach (var subExpression in unionExpression.Expressions)
                {
                    LogExpresssionSearchParameters(subExpression);
                }
            }
            else if (expression is NotExpression notExpression)
            {
                LogExpresssionSearchParameters(notExpression.Expression);
            }
            else if (expression is SortExpression sortExpression)
            {
                LogSearchParameterData(sortExpression.Parameter.Url);
            }
            else if (expression is IncludeExpression includeExpression)
            {
                LogSearchParameterData(includeExpression.ReferenceSearchParameter?.Url);
            }
        }

        private void LogSearchParameterData(Uri url, bool isMissing = false)
        {
            string logOutput = string.Format("SearchParameters in search. Url: {0}.", url?.OriginalString);

            if (isMissing)
            {
                logOutput = logOutput + string.Format(" IsMissing: {0}.", isMissing);
            }

            _logger.LogInformation(logOutput);
        }

        /// <summary>
        /// Applies the resource-type and search-parameter restrictions carried by the caller's SMART clinical
        /// scopes. When <paramref name="hasIncludeOrRevInclude"/> is <see langword="false"/>, constraints from a
        /// wildcard (all-resource) scope are merged into <paramref name="searchParams"/> so they are parsed against
        /// the request's resource types alongside the caller's own query parameters and returned for a post-parse
        /// enforceability check (see <see cref="EnsureSmartScopeConstraintsAreEnforceable"/>). A wildcard scope
        /// constrained by a semantic predicate is not merged: it is withdrawn like any scope whose constraint cannot
        /// be enforced, so the other scopes still apply. When
        /// <paramref name="hasIncludeOrRevInclude"/> is <see langword="true"/>, wildcard scope constraints are
        /// parsed here—first against <see cref="KnownResourceTypes.DomainResource"/> with a fallback to each
        /// concrete type in <paramref name="requiredResourceTypes"/>—to build a SMART scope union expression that
        /// constrains both primary matches and included candidate resources. Any scope whose constraint cannot be
        /// enforced is withdrawn; the request is denied only when that leaves a requested resource type with no
        /// enforceable scope.
        /// </summary>
        /// <returns>The scope constraints that were merged into <paramref name="searchParams"/>.</returns>
        private HashSet<Tuple<string, string>> CheckFineGrainedAccessControl(
            List<Expression> searchExpressions,
            SearchParams searchParams,
            List<string> requiredResourceTypes,
            IReadOnlyCollection<ScopeRestriction> grantedScopes,
            bool hasIncludeOrRevInclude = false)
        {
            var injectedScopeParameters = new HashSet<Tuple<string, string>>();

            // check resource type restrictions from SMART clinical scopes
            if (_contextAccessor.RequestContext?.AccessControlContext?.ApplyFineGrainedAccessControl == true)
            {
                bool allowAllResourceTypes = false;
                bool hasConstrainedAllResourceTypesScope = false;
                var clinicalScopeResources = new List<ResourceType>();
                var finalSmartSearchExpressions = new List<Expression>();
                bool isFineGrainedAccessControlWithSearchParameters = false;
                var unenforceableScopeConstraints = new List<(string ResourceType, string Parameter)>();
                var negatedScopeLegs = new List<(Expression Leg, string ResourceType, ResourceType? ClinicalScopeResource, string Parameter)>();
                int constrainedAllResourceTypesScopeCount = 0;

                if (!hasIncludeOrRevInclude)
                {
                    allowAllResourceTypes = ApplyWildcardScopesToDirectSearch(
                        searchExpressions,
                        searchParams,
                        requiredResourceTypes,
                        grantedScopes,
                        injectedScopeParameters,
                        unenforceableScopeConstraints);
                }

                foreach (ScopeRestriction restriction in grantedScopes)
                {
                    if (allowAllResourceTypes)
                    {
                        break;
                    }

                    if (restriction.Resource == KnownResourceTypes.All)
                    {
                        if (!hasIncludeOrRevInclude)
                        {
                            // Already resolved by ApplyWildcardScopesToDirectSearch; only withdrawn scopes reach here.
                            continue;
                        }

                        if (!HasScopeSearchParameters(restriction))
                        {
                            allowAllResourceTypes = true;
                            break;
                        }

                        ThrowIfWildcardScopeHasComplexParameters(restriction);

                        // When _include or _revinclude is present, a wildcard scope with search parameters must not be
                        // treated as unconstrained ("all" only grants resources that satisfy the scope's search
                        // parameters). Build a SMART v2 scope union leg so both primary matches and included
                        // candidate resources are filtered by the scope constraints.
                        isFineGrainedAccessControlWithSearchParameters = true;
                        if (TryBuildSmartScopeExpression(
                            restriction,
                            KnownResourceTypes.DomainResource,
                            includeResourceTypePredicate: false,
                            out Expression wildcardAndExp,
                            out string wildcardUnenforceableParameter,
                            out string wildcardNegatedParameter))
                        {
                            finalSmartSearchExpressions.Add(wildcardAndExp);
                            hasConstrainedAllResourceTypesScope = true;
                            constrainedAllResourceTypesScopeCount++;
                            if (wildcardNegatedParameter != null)
                            {
                                negatedScopeLegs.Add((wildcardAndExp, KnownResourceTypes.All, null, wildcardNegatedParameter));
                            }
                        }
                        else if (requiredResourceTypes.Contains(KnownResourceTypes.DomainResource) || requiredResourceTypes.Contains("*"))
                        {
                            unenforceableScopeConstraints.Add((KnownResourceTypes.All, wildcardUnenforceableParameter));
                        }
                        else
                        {
                            foreach (string candidateResourceType in requiredResourceTypes.Distinct(StringComparer.Ordinal))
                            {
                                if (!Enum.TryParse<ResourceType>(candidateResourceType, out var parsedCandidateType))
                                {
                                    unenforceableScopeConstraints.Add((candidateResourceType, wildcardUnenforceableParameter));
                                    continue;
                                }

                                if (!TryBuildSmartScopeExpression(
                                    restriction,
                                    parsedCandidateType.ToString(),
                                    includeResourceTypePredicate: true,
                                    out Expression candidateAndExp,
                                    out string candidateUnenforceableParameter,
                                    out string candidateNegatedParameter))
                                {
                                    unenforceableScopeConstraints.Add((candidateResourceType, candidateUnenforceableParameter));
                                    continue;
                                }

                                if (candidateNegatedParameter != null)
                                {
                                    negatedScopeLegs.Add((candidateAndExp, candidateResourceType, parsedCandidateType, candidateNegatedParameter));
                                }

                                finalSmartSearchExpressions.Add(candidateAndExp);
                                clinicalScopeResources.Add(parsedCandidateType);
                            }
                        }

                        continue;
                    }

                    if (!Enum.TryParse<ResourceType>(restriction.Resource, out var clinicalScopeResourceType))
                    {
                        throw new ResourceNotSupportedException(restriction.Resource);
                    }

                    if (!requiredResourceTypes.Contains(KnownResourceTypes.DomainResource) && !requiredResourceTypes.Contains(restriction.Resource))
                    {
                        // For a system level search requiredResourceTypes will have DomainResource as default. For system level search we need to apply all clinical scope restrictions.
                        // Not a system level search and the scope restricted resource type is not a required resource type then do not add the scope restriction
                        continue;
                    }

                    // Form the AND expression for resource type and its searchParameters restrictions.
                    var smartSearchExpressions = new List<Expression>();

                    // Check if there are any search parameter constraint for this clinicalScopeResourceType
                    // If search parameters are defined in the restriction, add them to searchParams.
                    if (restriction.SearchParameters != null && restriction.SearchParameters.Parameters.Any())
                    {
                        // Throw 400 if chained, include or revinclude in searchParameters with ApplyFineGrainedAccessControlWithSearchParameters
                        if (_contextAccessor.RequestContext?.AccessControlContext?.ApplyFineGrainedAccessControlWithSearchParameters == true)
                        {
                            bool containsComplexParam = restriction.SearchParameters.Parameters.Any(param => ExpressionParser.ContainsChainOrReverseParameter(param.Item1));
                            if (containsComplexParam || restriction.SearchParameters.Include.Any() || restriction.SearchParameters.RevInclude.Any())
                            {
                                throw new BadRequestException(string.Format(Core.Resources.IncludeRevIncludeChainedSearchesDoNotSupportFinerGrainedResourceConstraintsUsingSearchParameters));
                            }
                        }

                        isFineGrainedAccessControlWithSearchParameters = true;
                        if (!TryBuildSmartScopeExpression(
                            restriction,
                            clinicalScopeResourceType.ToString(),
                            includeResourceTypePredicate: true,
                            out Expression andExp,
                            out string unenforceableParameter,
                            out string negatedParameter))
                        {
                            // This predicate is the authorization constraint attached to the scope (for example
                            // patient=<id> on "patient/Observation.rs?patient=<id>"). Dropping only the predicate
                            // would leave the resource-type leg and widen the scope to every resource of that
                            // type, so the whole scope is withdrawn instead. Scopes are alternatives (their legs
                            // are unioned), so withdrawing one only narrows access; other scopes for the same type
                            // still apply. Whether anything is left to authorize the type is checked below.
                            unenforceableScopeConstraints.Add((restriction.Resource, unenforceableParameter));
                            continue;
                        }

                        if (negatedParameter != null)
                        {
                            negatedScopeLegs.Add((andExp, restriction.Resource, clinicalScopeResourceType, negatedParameter));
                        }

                        finalSmartSearchExpressions.Add(andExp);
                    }
                    else
                    {
                        smartSearchExpressions.Add(Expression.SearchParameter(ResourceTypeSearchParameter, Expression.StringEquals(FieldName.TokenCode, null, clinicalScopeResourceType.ToString(), false)));
                        finalSmartSearchExpressions.Add(Expression.And(smartSearchExpressions.ToArray()));
                    }

                    clinicalScopeResources.Add(clinicalScopeResourceType);
                }

                if (!allowAllResourceTypes)
                {
                    // The SQL Server scope-union generator does not apply a negation (":not", ":missing=true") inside
                    // a scope leg, so a negated constraint would match the resources it should exclude, even when it
                    // is the only leg. A negated scope is withdrawn like an unenforceable scope; the other scopes
                    // still apply.
                    bool isSystemLevelSearch = requiredResourceTypes.Contains(KnownResourceTypes.DomainResource) || requiredResourceTypes.Contains("*");
                    foreach ((Expression leg, string resourceType, ResourceType? clinicalScopeResource, string parameter) in negatedScopeLegs)
                    {
                        finalSmartSearchExpressions.Remove(leg);
                        if (clinicalScopeResource.HasValue)
                        {
                            unenforceableScopeConstraints.Add((resourceType, parameter));

                            // One entry is added per leg, so this keeps the type authorized while another leg remains.
                            clinicalScopeResources.Remove(clinicalScopeResource.Value);
                        }
                        else
                        {
                            // A wildcard scope covers each requested type, so each one must still be authorized by
                            // another scope.
                            IEnumerable<string> withdrawnResourceTypes = isSystemLevelSearch
                                ? new[] { KnownResourceTypes.All }
                                : requiredResourceTypes.Distinct(StringComparer.Ordinal);
                            foreach (string withdrawnResourceType in withdrawnResourceTypes)
                            {
                                unenforceableScopeConstraints.Add((withdrawnResourceType, parameter));
                            }

                            constrainedAllResourceTypesScopeCount--;
                        }
                    }

                    hasConstrainedAllResourceTypesScope = constrainedAllResourceTypesScopeCount > 0;

                    // A requested resource type whose only scopes were withdrawn above has nothing left that
                    // authorizes it. Deny explicitly rather than returning a silently empty or partial result, so
                    // the configuration problem is diagnosable. Not relaxed by "Prefer: handling=lenient".
                    foreach ((string resourceType, string parameter) in unenforceableScopeConstraints)
                    {
                        if (!hasConstrainedAllResourceTypesScope &&
                            !clinicalScopeResources.Any(r => string.Equals(r.ToString(), resourceType, StringComparison.Ordinal)))
                        {
                            throw new InvalidSearchOperationException(
                                string.Format(CultureInfo.InvariantCulture, Core.Resources.SmartScopeSearchParameterNotEnforceable, parameter));
                        }
                    }

                    // We are applying smart scopes only for the resource types that are requested in the search
                    // i.e. if the search is for /Observation, then we should only apply smart scopes for the Observation type
                    // i.e. if the search is for /Observation?_include=Observation:subject, then we should only apply smart scopes for the Observation and Patient type
                    // i.e. if the search is for /_type=Observation,Practitioner then we should only apply smart scopes for the Observation and Practitioner type
                    if ((isFineGrainedAccessControlWithSearchParameters || _contextAccessor.RequestContext?.AccessControlContext?.ApplyFineGrainedAccessControlWithSearchParameters == true) && finalSmartSearchExpressions.Any())
                    {
                        // Check if any scopes with search parameters were present
                        // If yes then, go ahead with the Union expression
                        // If not then, we can simply use clinicalScopeResources
                        if (isFineGrainedAccessControlWithSearchParameters)
                        {
                            // Builds the search expression like (((ResourceType = A AND <search params 1 for A>) AND (ResourceType = A AND <search params 2 for A>)) OR ((ResourceType = B AND <search params 1 for B>) AND (ResourceType = B AND <search params 2 for B>)))
                            var unionExpr = Expression.Union(UnionOperator.All, finalSmartSearchExpressions);
                            unionExpr.IsSmartV2UnionExpressionForScopesSearchParameters = true;
                            searchExpressions.Add(unionExpr);
                        }
                        else if (clinicalScopeResources.Any())
                        {
                            if (clinicalScopeResources.Count == 1)
                            {
                                searchExpressions.Add(Expression.SearchParameter(ResourceTypeSearchParameter, Expression.StringEquals(FieldName.TokenCode, null, clinicalScopeResources[0].ToString(), false)));
                            }
                            else
                            {
                                searchExpressions.Add(Expression.SearchParameter(ResourceTypeSearchParameter, Expression.In(FieldName.TokenCode, null, clinicalScopeResources)));
                            }
                        }
                    }
                    else
                    {
                        // If ApplyFineGrainedAccessControlWithSearchParameters is false, we only filter by resource type and use format like (ResourceType in (A, B))
                        if (clinicalScopeResources.Any())
                        {
                            if (clinicalScopeResources.Count == 1)
                            {
                                searchExpressions.Add(Expression.SearchParameter(ResourceTypeSearchParameter, Expression.StringEquals(FieldName.TokenCode, null, clinicalScopeResources[0].ToString(), false)));
                            }
                            else
                            {
                                searchExpressions.Add(Expression.SearchParameter(ResourceTypeSearchParameter, Expression.In(FieldName.TokenCode, null, clinicalScopeResources)));
                            }
                        }
                        else // block all queries
                        {
                            searchExpressions.Add(Expression.SearchParameter(ResourceTypeSearchParameter, Expression.StringEquals(FieldName.TokenCode, null, "none", false)));
                        }
                    }
                }
            }

            return injectedScopeParameters;
        }

        /// <summary>
        /// Applies the wildcard ("*") scopes of a search without _include/_revinclude. Scopes are alternatives, so an
        /// unfiltered wildcard scope grants every resource, a single filtered wildcard scope is merged into the query,
        /// and several distinct filtered wildcard scopes are combined as a SMART scope union (a resource matching any
        /// of them is granted). Wildcard scopes with a semantic constraint are withdrawn into
        /// <paramref name="unenforceableScopeConstraints"/>.
        /// </summary>
        /// <returns>True when the wildcard scopes authorize the request, so resource-specific scopes need not be applied.</returns>
        private bool ApplyWildcardScopesToDirectSearch(
            List<Expression> searchExpressions,
            SearchParams searchParams,
            List<string> requiredResourceTypes,
            IReadOnlyCollection<ScopeRestriction> grantedScopes,
            HashSet<Tuple<string, string>> injectedScopeParameters,
            List<(string ResourceType, string Parameter)> unenforceableScopeConstraints)
        {
            var wildcardScopes = grantedScopes.Where(restriction => restriction.Resource == KnownResourceTypes.All).ToList();
            if (wildcardScopes.Any(restriction => !HasScopeSearchParameters(restriction)))
            {
                return true;
            }

            var enforceableScopes = new List<ScopeRestriction>();
            var seenConstraints = new HashSet<string>(StringComparer.Ordinal);
            foreach (ScopeRestriction restriction in wildcardScopes)
            {
                ThrowIfWildcardScopeHasComplexParameters(restriction);

                // A semantic predicate ranks and thresholds rather than authorizes, so it cannot be applied as a
                // mandatory scope constraint. Withdraw the scope like any other unenforceable one: scopes are
                // alternatives, so the request is denied only when no other scope authorizes the requested types.
                if (TryFindSemanticScopeConstraint(restriction, requiredResourceTypes, out string semanticParameter))
                {
                    IEnumerable<string> withdrawnResourceTypes = requiredResourceTypes.Contains(KnownResourceTypes.DomainResource)
                        ? new[] { KnownResourceTypes.All }
                        : requiredResourceTypes.Distinct(StringComparer.Ordinal);

                    foreach (string withdrawnResourceType in withdrawnResourceTypes)
                    {
                        unenforceableScopeConstraints.Add((withdrawnResourceType, semanticParameter));
                    }

                    continue;
                }

                // Identical constraints granted by several scopes are the same alternative.
                string constraintKey = string.Join(
                    "&",
                    restriction.SearchParameters.Parameters
                        .Select(param => $"{Uri.EscapeDataString(param.Item1)}={Uri.EscapeDataString(param.Item2)}")
                        .OrderBy(param => param, StringComparer.Ordinal));
                if (seenConstraints.Add(constraintKey))
                {
                    enforceableScopes.Add(restriction);
                }
            }

            if (enforceableScopes.Count == 0)
            {
                return false;
            }

            // Each scope becomes one leg of the union; its own parameters remain ANDed within the leg.
            string[] targetResourceTypes = requiredResourceTypes.Distinct(StringComparer.Ordinal).ToArray();
            var parsedLegs = new List<(ScopeRestriction Restriction, List<Expression> Parameters)>();
            foreach (ScopeRestriction restriction in enforceableScopes)
            {
                var parsedParameters = new List<Expression>();
                string withdrawnParameter = null;
                foreach (Tuple<string, string> param in restriction.SearchParameters.Parameters)
                {
                    // A constraint that does not apply to the requested types cannot be enforced, nor can a negated
                    // or :missing=true constraint inside a union leg (SQL does not apply a negation there; a single
                    // scope is merged into the query instead, where negation is supported). Scopes are alternatives,
                    // so the scope is withdrawn; the request is denied only when no other scope authorizes the
                    // requested types.
                    if (!TryParseScopeParameter(_expressionParser, param, targetResourceTypes, parsedParameters, out string unenforceableParameter) ||
                        (enforceableScopes.Count > 1 && parsedParameters.Any(ContainsNegation)))
                    {
                        withdrawnParameter = unenforceableParameter ?? param.Item1;
                        break;
                    }
                }

                if (withdrawnParameter != null)
                {
                    foreach (string withdrawnResourceType in GetWithdrawnWildcardResourceTypes(requiredResourceTypes))
                    {
                        unenforceableScopeConstraints.Add((withdrawnResourceType, withdrawnParameter));
                    }

                    continue;
                }

                parsedLegs.Add((restriction, parsedParameters));
            }

            if (parsedLegs.Count == 0)
            {
                return false;
            }

            if (parsedLegs.Count == 1)
            {
                MergeWildcardScopeIntoQuery(parsedLegs[0].Restriction, searchParams, injectedScopeParameters);
                return true;
            }

            var scopeLegs = new List<Expression>();
            foreach ((ScopeRestriction _, List<Expression> parsedParameters) in parsedLegs)
            {
                var andedParameters = parsedParameters.Select(parsed =>
                {
                    var parameterExpression = Expression.And(parsed);
                    parameterExpression.IsSmartV2UnionExpressionForScopesSearchParameters = true;
                    return (Expression)parameterExpression;
                }).ToArray();

                var scopeLeg = Expression.And(andedParameters);
                scopeLeg.IsSmartV2UnionExpressionForScopesSearchParameters = true;
                scopeLegs.Add(scopeLeg);
            }

            var unionExpression = Expression.Union(UnionOperator.All, scopeLegs);
            unionExpression.IsSmartV2UnionExpressionForScopesSearchParameters = true;
            searchExpressions.Add(unionExpression);
            return true;
        }

        private static void MergeWildcardScopeIntoQuery(
            ScopeRestriction restriction,
            SearchParams searchParams,
            HashSet<Tuple<string, string>> injectedScopeParameters)
        {
            // The constraint is ANDed with the caller's query and applies across all requested resource types.
            foreach (Tuple<string, string> param in restriction.SearchParameters.Parameters)
            {
                searchParams.Add(param.Item1, param.Item2);

                // Remember the constraint so that, once the query has been parsed, we can verify the predicate
                // actually survived parsing instead of being dropped as "unsupported".
                injectedScopeParameters.Add(param);
            }
        }

        /// <summary>
        /// A withdrawn wildcard scope covers every requested type, so each one must still be authorized by another scope.
        /// </summary>
        private static IEnumerable<string> GetWithdrawnWildcardResourceTypes(List<string> requiredResourceTypes)
        {
            return requiredResourceTypes.Contains(KnownResourceTypes.DomainResource) || requiredResourceTypes.Contains("*")
                ? new[] { KnownResourceTypes.All }
                : requiredResourceTypes.Distinct(StringComparer.Ordinal);
        }

        private static bool ContainsNegation(Expression expression)
        {
            return expression.AcceptVisitor(NegationPresenceVisitor.Instance, context: null);
        }

        private static void ThrowIfWildcardScopeHasComplexParameters(ScopeRestriction restriction)
        {
            bool containsComplexParam = restriction.SearchParameters.Parameters.Any(param => ExpressionParser.ContainsChainOrReverseParameter(param.Item1));
            if (containsComplexParam || restriction.SearchParameters.Include.Any() || restriction.SearchParameters.RevInclude.Any())
            {
                throw new BadRequestException(string.Format(Core.Resources.IncludeRevIncludeChainedSearchesDoNotSupportFinerGrainedResourceConstraintsUsingSearchParameters));
            }
        }

        /// <summary>
        /// Finds a semantic predicate among the constraints of a wildcard scope, parsed against the request's resource
        /// types exactly as they are once merged into the query. A constraint that cannot be parsed is not reported
        /// here; <see cref="EnsureSmartScopeConstraintsAreEnforceable"/> denies it after the query is parsed.
        /// </summary>
        private bool TryFindSemanticScopeConstraint(
            ScopeRestriction restriction,
            IEnumerable<string> resourceTypes,
            out string semanticParameter)
        {
            string[] targetResourceTypes = resourceTypes.ToArray();
            foreach (Tuple<string, string> parameter in restriction.SearchParameters.Parameters)
            {
                try
                {
                    if (ContainsVectorSearch(_expressionParser.Parse(targetResourceTypes, parameter.Item1, parameter.Item2)))
                    {
                        semanticParameter = parameter.Item1;
                        return true;
                    }
                }
                catch (SearchParameterNotSupportedException)
                {
                    // Not a semantic predicate.
                }
            }

            semanticParameter = null;
            return false;
        }

        /// <summary>
        /// Parses one scope search parameter for <paramref name="targetResourceType"/> and appends the resulting
        /// predicates to <paramref name="parsedExpressions"/>. Returns false, with the offending parameter, when the
        /// parameter is unsupported or is a semantic predicate, neither of which can be enforced as a scope constraint.
        /// Throws a <see cref="BadRequestException"/> when the parameter compares a token code with unsupported characters.
        /// </summary>
        internal static bool TryParseScopeParameter(
            IExpressionParser expressionParser,
            Tuple<string, string> param,
            string targetResourceType,
            List<Expression> parsedExpressions,
            out string unenforceableParameter)
        {
            return TryParseScopeParameter(expressionParser, param, new[] { targetResourceType }, parsedExpressions, out unenforceableParameter);
        }

        private static bool TryParseScopeParameter(
            IExpressionParser expressionParser,
            Tuple<string, string> param,
            string[] targetResourceTypes,
            List<Expression> parsedExpressions,
            out string unenforceableParameter)
        {
            unenforceableParameter = null;

            // Normalize each parameter through SearchParams before parsing for the target resource type.
            var smartSearchParams = new SearchParams();
            smartSearchParams.Add(param.Item1, param.Item2);
            foreach (Tuple<string, string> q in smartSearchParams.Parameters)
            {
                Expression parsed;
                try
                {
                    parsed = expressionParser.Parse(targetResourceTypes, q.Item1, q.Item2)
                        .AcceptVisitor(SmartScopeLocalReferenceRewriter.Instance, null);
                }
                catch (SearchParameterNotSupportedException)
                {
                    unenforceableParameter = q.Item1;
                    return false;
                }

                // A semantic predicate ranks and thresholds rather than filters, and is evaluated only once over the
                // primary matches, so it cannot be enforced as a scope constraint.
                if (ContainsVectorSearch(parsed))
                {
                    unenforceableParameter = q.Item1;
                    return false;
                }

                parsed = SmartScopeTokenCodeValidator.ValidateAndRequireBinaryMatch(parsed, q.Item1);

                parsedExpressions.Add(parsed);
            }

            return true;
        }

        internal static bool HasScopeSearchParameters(ScopeRestriction restriction)
        {
            return restriction.SearchParameters != null && restriction.SearchParameters.Parameters.Any();
        }

        private bool TryBuildSmartScopeExpression(
            ScopeRestriction restriction,
            string targetResourceType,
            bool includeResourceTypePredicate,
            out Expression scopeExpression,
            out string unenforceableParameter,
            out string negatedParameter)
        {
            scopeExpression = null;
            unenforceableParameter = null;
            negatedParameter = null;

            var andedSmartSearchExpressions = new List<Expression>();
            foreach (Tuple<string, string> param in restriction.SearchParameters.Parameters)
            {
                var fineGrainedSmartSearchExpressions = new List<Expression>();
                if (includeResourceTypePredicate)
                {
                    fineGrainedSmartSearchExpressions.Add(
                        Expression.SearchParameter(ResourceTypeSearchParameter, Expression.StringEquals(FieldName.TokenCode, null, targetResourceType, false)));
                }

                if (!TryParseScopeParameter(_expressionParser, param, targetResourceType, fineGrainedSmartSearchExpressions, out unenforceableParameter))
                {
                    return false;
                }

                if (negatedParameter == null && fineGrainedSmartSearchExpressions.Any(ContainsNegation))
                {
                    negatedParameter = param.Item1;
                }

                var individualAndExp = Expression.And(fineGrainedSmartSearchExpressions.ToArray());
                individualAndExp.IsSmartV2UnionExpressionForScopesSearchParameters = true;
                andedSmartSearchExpressions.Add(individualAndExp);
            }

            var andExp = Expression.And(andedSmartSearchExpressions.ToArray());
            andExp.IsSmartV2UnionExpressionForScopesSearchParameters = true;
            scopeExpression = andExp;
            return true;
        }

        /// <summary>
        /// Denies the request when a SMART clinical scope constraint that was merged into the caller's query was
        /// dropped during parsing because its search parameter is unavailable (disabled, pending delete, or
        /// otherwise unsupported). Such a constraint is a mandatory authorization predicate: losing it widens the
        /// caller's effective scope, so the request fails closed rather than returning a superset of the data the
        /// scope allows.
        /// </summary>
        /// <param name="injectedScopeParameters">Constraints that SMART scopes merged into the query.</param>
        /// <param name="unsupportedSearchParameters">Query parameters that could not be parsed.</param>
        private static void EnsureSmartScopeConstraintsAreEnforceable(
            HashSet<Tuple<string, string>> injectedScopeParameters,
            List<Tuple<string, string>> unsupportedSearchParameters)
        {
            if (injectedScopeParameters.Count == 0 || unsupportedSearchParameters.Count == 0)
            {
                return;
            }

            // Matching on the exact (name, value) pair rather than on the name alone keeps an unrelated but
            // similarly named parameter supplied by the caller (for example "patient:missing") from being
            // mistaken for the scope constraint.
            Tuple<string, string> droppedConstraint = unsupportedSearchParameters.FirstOrDefault(injectedScopeParameters.Contains);

            if (droppedConstraint != null)
            {
                throw new InvalidSearchOperationException(
                    string.Format(CultureInfo.InvariantCulture, Core.Resources.SmartScopeSearchParameterNotEnforceable, droppedConstraint.Item1));
            }
        }

        private sealed class VectorSearchPresenceVisitor : DefaultExpressionVisitor<object, bool>
        {
            public static readonly VectorSearchPresenceVisitor Instance = new VectorSearchPresenceVisitor();

            private VectorSearchPresenceVisitor()
                : base((found, current) => found || current)
            {
            }

            public override bool VisitVectorSearch(VectorSearchExpression expression, object context) => true;
        }

        private sealed class NegationPresenceVisitor : DefaultExpressionVisitor<object, bool>
        {
            public static readonly NegationPresenceVisitor Instance = new NegationPresenceVisitor();

            private NegationPresenceVisitor()
                : base((found, current) => found || current)
            {
            }

            public override bool VisitNotExpression(NotExpression expression, object context) => true;

            public override bool VisitMissingSearchParameter(MissingSearchParameterExpression expression, object context) => expression.IsMissing;
        }
    }
}
