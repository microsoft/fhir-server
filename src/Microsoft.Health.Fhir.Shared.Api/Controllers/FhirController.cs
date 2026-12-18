// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using EnsureThat;
using Hl7.Fhir.Model;
using Hl7.Fhir.Rest;
using Medino;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.JsonPatch;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Microsoft.Health.Api.Features.AnonymousOperation;
using Microsoft.Health.Api.Features.Audit;
using Microsoft.Health.Core.Features.Context;
using Microsoft.Health.Fhir.Api.Configs;
using Microsoft.Health.Fhir.Api.Extensions;
using Microsoft.Health.Fhir.Api.Features.ActionConstraints;
using Microsoft.Health.Fhir.Api.Features.ActionResults;
using Microsoft.Health.Fhir.Api.Features.AnonymousOperations;
using Microsoft.Health.Fhir.Api.Features.Filters;
using Microsoft.Health.Fhir.Api.Features.Filters.Metrics;
using Microsoft.Health.Fhir.Api.Features.Headers;
using Microsoft.Health.Fhir.Api.Features.Partitions;
using Microsoft.Health.Fhir.Api.Features.Resources;
using Microsoft.Health.Fhir.Api.Models;
using Microsoft.Health.Fhir.Core.Extensions;
using Microsoft.Health.Fhir.Core.Features;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Operations;
using Microsoft.Health.Fhir.Core.Features.Operations.Versions;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Persistence.Orchestration;
using Microsoft.Health.Fhir.Core.Features.Resources.Patch;
using Microsoft.Health.Fhir.Core.Features.Routing;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Parameters;
using Microsoft.Health.Fhir.Core.Messages.Create;
using Microsoft.Health.Fhir.Core.Messages.Delete;
using Microsoft.Health.Fhir.Core.Messages.Get;
using Microsoft.Health.Fhir.Core.Messages.Patch;
using Microsoft.Health.Fhir.Core.Messages.Upsert;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.ValueSets;

namespace Microsoft.Health.Fhir.Api.Controllers
{
    /// <summary>
    /// FHIR Rest API
    /// </summary>
    [ServiceFilter(typeof(AuditLoggingFilterAttribute))]
    [ServiceFilter(typeof(OperationOutcomeExceptionFilterAttribute))]
    [ServiceFilter(typeof(ValidateFormatParametersAttribute))]
    [ServiceFilter(typeof(QueryLatencyOverEfficiencyFilterAttribute))]
    [ServiceFilter(typeof(QueryCacheFilterAttribute))]
    [ValidateResourceTypeFilter]
    [ValidateModelState]
    public class FhirController : Controller
    {
        private readonly IMediator _mediator;
        private readonly RequestContextAccessor<IFhirRequestContext> _fhirRequestContextAccessor;
        private readonly IUrlResolver _urlResolver;
        private readonly ISearchParameterOperations _searchParameterOperations;
        private readonly ILogger<FhirController> _logger;

        /// <summary>
        /// Initializes a new instance of the <see cref="FhirController" /> class.
        /// </summary>
        /// <param name="mediator">The mediator.</param>
        /// <param name="fhirRequestContextAccessor">The FHIR request context accessor.</param>
        /// <param name="urlResolver">The urlResolver.</param>
        /// <param name="uiConfiguration">The UI configuration.</param>
        /// <param name="authorizationService">The authorization service.</param>
        /// <param name="searchParameterOperations">The search parameter operations.</param>
        /// <param name="logger">The logger.</param>
        public FhirController(
            IMediator mediator,
            RequestContextAccessor<IFhirRequestContext> fhirRequestContextAccessor,
            IUrlResolver urlResolver,
            IOptions<FeatureConfiguration> uiConfiguration,
            IAuthorizationService authorizationService,
            ISearchParameterOperations searchParameterOperations,
            ILogger<FhirController> logger)
        {
            EnsureArg.IsNotNull(mediator, nameof(mediator));
            EnsureArg.IsNotNull(fhirRequestContextAccessor, nameof(fhirRequestContextAccessor));
            EnsureArg.IsNotNull(urlResolver, nameof(urlResolver));
            EnsureArg.IsNotNull(uiConfiguration, nameof(uiConfiguration));
            EnsureArg.IsNotNull(uiConfiguration.Value, nameof(uiConfiguration));
            EnsureArg.IsNotNull(authorizationService, nameof(authorizationService));
            EnsureArg.IsNotNull(searchParameterOperations, nameof(searchParameterOperations));
            EnsureArg.IsNotNull(logger, nameof(logger));

            _mediator = mediator;
            _fhirRequestContextAccessor = fhirRequestContextAccessor;
            _urlResolver = urlResolver;
            _searchParameterOperations = searchParameterOperations;
            _logger = logger;
        }

        [ApiExplorerSettings(IgnoreApi = true)]
        [Route(KnownRoutes.CustomError)]
        [AllowAnonymous]
        [PartitionIndependent]
        public IActionResult CustomError(int? statusCode = null)
        {
            HttpStatusCode returnCode;
            OperationOutcome.IssueType issueType;
            string diagnosticInfo;

            switch (statusCode)
            {
                case (int)HttpStatusCode.Unauthorized:
                    issueType = OperationOutcome.IssueType.Login;
                    returnCode = HttpStatusCode.Unauthorized;
                    diagnosticInfo = Resources.Unauthorized;
                    break;
                case (int)HttpStatusCode.Forbidden:
                    issueType = OperationOutcome.IssueType.Forbidden;
                    returnCode = HttpStatusCode.Forbidden;
                    diagnosticInfo = Resources.Forbidden;
                    break;
                case (int)HttpStatusCode.NotFound:
                    issueType = OperationOutcome.IssueType.NotFound;
                    returnCode = HttpStatusCode.NotFound;
                    diagnosticInfo = Resources.NotFoundException;
                    break;
                case (int)HttpStatusCode.MethodNotAllowed:
                    issueType = OperationOutcome.IssueType.NotSupported;
                    returnCode = HttpStatusCode.MethodNotAllowed;
                    diagnosticInfo = Resources.OperationNotSupported;
                    break;
                default:
                    issueType = OperationOutcome.IssueType.Exception;
                    returnCode = HttpStatusCode.InternalServerError;
                    diagnosticInfo = Resources.GeneralInternalError;
                    break;
            }

            return FhirResult.Create(
                _logger,
                new OperationOutcome
                {
                    Id = _fhirRequestContextAccessor.RequestContext.CorrelationId,
                    Issue = new List<OperationOutcome.IssueComponent>
                    {
                        new OperationOutcome.IssueComponent
                        {
                            Severity = OperationOutcome.IssueSeverity.Error,
                            Code = issueType,
                            Diagnostics = diagnosticInfo,
                        },
                    },
                }.ToResourceElement(),
                returnCode);
        }

        /// <summary>
        /// Creates a new resource
        /// </summary>
        /// <param name="resource">The resource.</param>
        [HttpPost]
        [Route(KnownRoutes.ResourceType)]
        [AuditEventType(AuditEventSubType.Create)]
        [ServiceFilter(typeof(SearchParameterFilterAttribute))]
        [TypeFilter(typeof(CrudEndpointMetricEmitterAttribute))]
        public async Task<IActionResult> Create([FromBody] Resource resource)
        {
            var response = await ExecuteWithSearchParameterRetryAsync(
                resource.TypeName,
                () => _mediator.CreateResourceAsync(
                    new CreateResourceRequest(resource.ToResourceElement(), GetBundleResourceContext()),
                    HttpContext.RequestAborted),
                "Create");

            ReturnPreference? returnPreference = GetSearchValueWarningReturnPreference(out IReadOnlyList<OperationOutcomeIssue> searchValueWarnings);
            return FhirResult.Create(_logger, response, HttpStatusCode.Created, true, true, true, _urlResolver, returnPreference, additionalIssues: searchValueWarnings);
        }

        /// <summary>
        /// Conditionally creates a new resource
        /// </summary>
        /// <param name="resource">The resource.</param>
        [HttpPost]
        [ConditionalConstraint]
        [Route(KnownRoutes.ResourceType)]
        [AuditEventType(AuditEventSubType.ConditionalCreate)]
        [ServiceFilter(typeof(SearchParameterFilterAttribute))]
        public async Task<IActionResult> ConditionalCreate([FromBody] Resource resource)
        {
            StringValues conditionalCreateHeader = HttpContext.Request.Headers[KnownHeaders.IfNoneExist];
            var preferHeader = _fhirRequestContextAccessor.GetReturnPreferenceValue();

            SetupConditionalRequestWithQueryOptimizeConcurrency();

            Tuple<string, string>[] conditionalParameters = QueryHelpers.ParseQuery(conditionalCreateHeader)
                .SelectMany(query => query.Value, (query, value) => Tuple.Create(query.Key, value)).ToArray();

            var response = await ExecuteWithSearchParameterRetryAsync(
                resource.TypeName,
                () => _mediator.SendAsync<UpsertResourceResponse>(
                new ConditionalCreateResourceRequest(resource.ToResourceElement(), conditionalParameters, GetBundleResourceContext()),
                HttpContext.RequestAborted),
                "ConditionalCreate");

            if (response?.Outcome == null)
            {
                return Ok();
            }

            var statusCode = HttpStatusCode.Created;
            var message = Resources.ConditionalCreateResourceCreated;
            if (response.Outcome.Outcome != SaveOutcomeType.Created)
            {
                statusCode = HttpStatusCode.OK;
                message = Resources.ConditionalCreateResourceAlreadyExists;
            }

            return FhirResult.Create(
                _logger,
                response.Outcome.RawResourceElement,
                statusCode,
                true,
                true,
                true,
                _urlResolver,
                preferHeader,
                message,
                _fhirRequestContextAccessor.RequestContext?.BundleIssues.Where(PartiallyComparedSearchValueIssue.IsMatch));
        }

        /// <summary>
        /// Updates or creates a new resource
        /// </summary>
        /// <param name="resource">The resource.</param>
        /// <param name="ifMatchHeader">Optional If-Match header</param>
        /// <param name="metaHistory">Optional query parameter to indicate if the historical version should be recorded if the only changes are to metadata</param>
        [HttpPut]
        [ValidateResourceIdFilter]
        [Route(KnownRoutes.ResourceTypeById)]
        [AuditEventType(AuditEventSubType.Update)]
        [ServiceFilter(typeof(SearchParameterFilterAttribute))]
        [TypeFilter(typeof(CrudEndpointMetricEmitterAttribute))]
        public async Task<IActionResult> Update([FromBody] Resource resource, [ModelBinder(typeof(WeakETagBinder))] WeakETag ifMatchHeader, [FromQuery(Name = KnownQueryParameterNames.MetaHistory)] bool metaHistory = true)
        {
            var response = await ExecuteWithSearchParameterRetryAsync(
                resource.TypeName,
                () => _mediator.UpsertResourceAsync(
                    new UpsertResourceRequest(resource.ToResourceElement(), GetBundleResourceContext(), ifMatchHeader, metaHistory),
                    HttpContext.RequestAborted),
                "Update");

            return ToSaveOutcomeResult(response);
        }

        /// <summary>
        /// Updates or creates a new resource
        /// </summary>
        /// <param name="resource">The resource.</param>
        [HttpPut]
        [Route(KnownRoutes.ResourceType)]
        [AuditEventType(AuditEventSubType.ConditionalUpdate)]
        [ServiceFilter(typeof(SearchParameterFilterAttribute))]
        public async Task<IActionResult> ConditionalUpdate([FromBody] Resource resource)
        {
            SetupConditionalRequestWithQueryOptimizeConcurrency();

            IReadOnlyList<Tuple<string, string>> conditionalParameters = GetQueriesForSearch();

            ConditionalUpdateNoMatchBehavior noMatchBehavior = HttpContext.GetConditionalUpdateNoMatchBehavior();
            var response = await ExecuteWithSearchParameterRetryAsync(
                resource.TypeName,
                () => _mediator.SendAsync<UpsertResourceResponse>(
                new ConditionalUpsertResourceRequest(resource.ToResourceElement(), conditionalParameters, GetBundleResourceContext(), noMatchBehavior),
                HttpContext.RequestAborted),
                "ConditionalUpdate");

            SaveOutcome saveOutcome = response.Outcome;

            return ToSaveOutcomeResult(saveOutcome);
        }

        private FhirResult ToSaveOutcomeResult(SaveOutcome saveOutcome)
        {
            switch (saveOutcome.Outcome)
            {
                case SaveOutcomeType.Created:
                case SaveOutcomeType.Updated:
                    bool created = saveOutcome.Outcome == SaveOutcomeType.Created;
                    ReturnPreference? returnPreference = GetSearchValueWarningReturnPreference(out IReadOnlyList<OperationOutcomeIssue> searchValueWarnings);
                    return FhirResult.Create(
                        _logger,
                        saveOutcome.RawResourceElement,
                        created ? HttpStatusCode.Created : HttpStatusCode.OK,
                        setETagheader: true,
                        setLastModifiedHeader: true,
                        setLocationHeader: created,
                        urlResolver: _urlResolver,
                        returnPreference: returnPreference,
                        additionalIssues: searchValueWarnings);
            }

            return FhirResult.Create(_logger, saveOutcome.RawResourceElement, HttpStatusCode.BadRequest);
        }

        /// <summary>
        /// Returns <see cref="ReturnPreference.OperationOutcome"/> when the client asked for it with the Prefer header and the request
        /// used search values that are only partially compared (long URI values, or reference ids longer than the maximum resource id
        /// length); otherwise <c>null</c>, which keeps the default response. Transaction entries get the warnings too: an entry with a
        /// successful status and only informational or warning issues doesn't fail the transaction.
        /// </summary>
        /// <param name="searchValueWarnings">The warnings to return, or <c>null</c>.</param>
        private ReturnPreference? GetSearchValueWarningReturnPreference(out IReadOnlyList<OperationOutcomeIssue> searchValueWarnings)
        {
            searchValueWarnings = null;

            // This runs after the write is saved, so an invalid Prefer value must not turn it into an error response.
            ReturnPreference? returnPreference;
            try
            {
                returnPreference = _fhirRequestContextAccessor.GetReturnPreferenceValue();
            }
            catch (BadRequestException)
            {
                return null;
            }

            if (returnPreference != ReturnPreference.OperationOutcome)
            {
                return null;
            }

            List<OperationOutcomeIssue> warnings = _fhirRequestContextAccessor.RequestContext?.BundleIssues
                .Where(PartiallyComparedSearchValueIssue.IsMatch)
                .GroupBy(i => i.Diagnostics, StringComparer.Ordinal)
                .Select(g => g.First())
                .ToList();
            if (warnings == null || warnings.Count == 0)
            {
                return null;
            }

            searchValueWarnings = warnings;
            return ReturnPreference.OperationOutcome;
        }

        /// <summary>
        /// Reads the specified resource.
        /// </summary>
        /// <param name="typeParameter">The type.</param>
        /// <param name="idParameter">The identifier.</param>
        [HttpGet]
        [ValidateIdSegmentAttribute]
        [Route(KnownRoutes.ResourceTypeById, Name = RouteNames.ReadResource)]
        [AuditEventType(AuditEventSubType.Read)]
        [TypeFilter(typeof(CrudEndpointMetricEmitterAttribute))]
        public async Task<IActionResult> Read(string typeParameter, string idParameter)
        {
            RawResourceElement response = await _mediator.GetResourceAsync(
                new GetResourceRequest(new ResourceKey(typeParameter, idParameter), GetBundleResourceContext()),
                HttpContext.RequestAborted);

            return FhirResult.Create(_logger, response)
                .SetETagHeader()
                .SetLastModifiedHeader();
        }

        /// <summary>
        /// Returns the history of all resources in the system
        /// </summary>
        /// <param name="historyModel">Model for history parameters.</param>
        [HttpGet]
        [Route(KnownRoutes.History, Name = RouteNames.History)]
        [AuditEventType(AuditEventSubType.HistorySystem)]
        [TypeFilter(typeof(SearchEndpointMetricEmitterAttribute))]
        public async Task<IActionResult> SystemHistory(HistoryModel historyModel)
        {
            ResourceElement response = await _mediator.SearchResourceHistoryAsync(
                historyModel.Since,
                historyModel.Before,
                historyModel.At,
                historyModel.Count,
                historyModel.Summary,
                historyModel.ContinuationToken,
                historyModel.Sort,
                HttpContext.RequestAborted);

            return FhirResult.Create(_logger, response);
        }

        /// <summary>
        /// Returns the history of a specific resource type
        /// </summary>
        /// <param name="typeParameter">The resource type.</param>
        /// <param name="historyModel">Model for history parameters.</param>
        [HttpGet]
        [Route(KnownRoutes.ResourceTypeHistory, Name = RouteNames.HistoryType)]
        [AuditEventType(AuditEventSubType.HistoryType)]
        [TypeFilter(typeof(SearchEndpointMetricEmitterAttribute))]
        public async Task<IActionResult> TypeHistory(
            string typeParameter,
            HistoryModel historyModel)
        {
            ResourceElement response = await _mediator.SearchResourceHistoryAsync(
                typeParameter,
                historyModel.Since,
                historyModel.Before,
                historyModel.At,
                historyModel.Count,
                historyModel.Summary,
                historyModel.ContinuationToken,
                historyModel.Sort,
                HttpContext.RequestAborted);

            return FhirResult.Create(_logger, response);
        }

        /// <summary>
        /// Returns the history of a resource
        /// </summary>
        /// <param name="typeParameter">The resource type.</param>
        /// <param name="idParameter">The identifier.</param>
        /// <param name="historyModel">Model for history parameters.</param>
        [HttpGet]
        [Route(KnownRoutes.ResourceTypeByIdHistory, Name = RouteNames.HistoryTypeId)]
        [AuditEventType(AuditEventSubType.HistoryInstance)]
        [TypeFilter(typeof(SearchEndpointMetricEmitterAttribute))]
        public async Task<IActionResult> History(
            string typeParameter,
            string idParameter,
            HistoryModel historyModel)
        {
            ResourceElement response = await _mediator.SearchResourceHistoryAsync(
                typeParameter,
                idParameter,
                historyModel.Since,
                historyModel.Before,
                historyModel.At,
                historyModel.Count,
                historyModel.Summary,
                historyModel.ContinuationToken,
                historyModel.Sort,
                HttpContext.RequestAborted);

            return FhirResult.Create(_logger, response);
        }

        /// <summary>
        /// Reads the specified version of the resource.
        /// </summary>
        /// <param name="typeParameter">The type.</param>
        /// <param name="idParameter">The identifier.</param>
        /// <param name="vidParameter">The versionId.</param>
        [HttpGet]
        [ValidateIdSegmentAttribute]
        [Route(KnownRoutes.ResourceTypeByIdAndVid, Name = RouteNames.ReadResourceWithVersionRoute)]
        [AuditEventType(AuditEventSubType.VRead)]
        [TypeFilter(typeof(CrudEndpointMetricEmitterAttribute))]
        public async Task<IActionResult> VRead(string typeParameter, string idParameter, string vidParameter)
        {
            RawResourceElement response = await _mediator.GetResourceAsync(
                new GetResourceRequest(new ResourceKey(typeParameter, idParameter, vidParameter), GetBundleResourceContext()),
                HttpContext.RequestAborted);

            return FhirResult.Create(_logger, response, HttpStatusCode.OK)
                .SetETagHeader()
                .SetLastModifiedHeader();
        }

        /// <summary>
        /// Deletes the specified resource
        /// </summary>
        /// <param name="typeParameter">The type.</param>
        /// <param name="idParameter">The identifier.</param>
        /// <param name="hardDeleteModel">The model for hard-delete indicating whether to hard-delete the resource or not.</param>
        /// <param name="allowPartialSuccess">Allows for partial success of delete operation. Only applicable for hard delete on Cosmos services</param>
        [HttpDelete]
        [ValidateIdSegmentAttribute]
        [Route(KnownRoutes.ResourceTypeById)]
        [AuditEventType(AuditEventSubType.Delete)]
        [ServiceFilter(typeof(SearchParameterFilterAttribute))]
        [TypeFilter(typeof(CrudEndpointMetricEmitterAttribute))]
        public async Task<IActionResult> Delete(string typeParameter, string idParameter, HardDeleteModel hardDeleteModel, [FromQuery] bool allowPartialSuccess)
        {
            var response = await ExecuteWithSearchParameterRetryAsync(
                typeParameter,
                () => _mediator.DeleteResourceAsync(
                    new DeleteResourceRequest(
                        new ResourceKey(typeParameter, idParameter),
                        hardDeleteModel.IsHardDelete ? DeleteOperation.HardDelete : DeleteOperation.SoftDelete,
                        GetBundleResourceContext(),
                        allowPartialSuccess),
                    HttpContext.RequestAborted),
                "Delete");

            return FhirResult.NoContent(_logger).SetETagHeader(response.WeakETag);
        }

        /// <summary>
        /// Deletes the specified resource's history, keeping the current version
        /// </summary>
        /// <param name="typeParameter">The type.</param>
        /// <param name="idParameter">The identifier.</param>
        /// <param name="allowPartialSuccess">Allows for partial success of delete operation. Only applicable on Cosmos services</param>
        [HttpDelete]
        [ValidateIdSegmentAttribute]
        [Route(KnownRoutes.PurgeHistoryResourceTypeById)]
        [AuditEventType(AuditEventSubType.PurgeHistory)]
        public async Task<IActionResult> PurgeHistory(string typeParameter, string idParameter, [FromQuery] bool allowPartialSuccess)
        {
            DeleteResourceResponse response = await _mediator.DeleteResourceAsync(
                new DeleteResourceRequest(
                    new ResourceKey(typeParameter, idParameter),
                    DeleteOperation.PurgeHistory,
                    GetBundleResourceContext(),
                    allowPartialSuccess),
                HttpContext.RequestAborted);

            return FhirResult.NoContent(_logger).SetETagHeader(response.WeakETag);
        }

        /// <summary>
        /// Deletes the specified resource
        /// </summary>
        /// <param name="typeParameter">The type.</param>
        /// <param name="hardDeleteModel">The model for hard-delete indicating whether to hard-delete the resource or not.</param>
        /// <param name="maxDeleteCount">Specifies the maximum number of resources that can be deleted.</param>
        [HttpDelete]
        [Route(KnownRoutes.ResourceType)]
        [AuditEventType(AuditEventSubType.ConditionalDelete)]
        [ServiceFilter(typeof(SearchParameterFilterAttribute))]
        public async Task<IActionResult> ConditionalDelete(string typeParameter, HardDeleteModel hardDeleteModel, [FromQuery(Name = KnownQueryParameterNames.Count)] int? maxDeleteCount)
        {
            IReadOnlyList<Tuple<string, string>> conditionalParameters = GetQueriesForSearch();

            SetupConditionalRequestWithQueryOptimizeConcurrency();

            var response = await ExecuteWithSearchParameterRetryAsync(
                typeParameter,
                () => _mediator.SendAsync(
                new ConditionalDeleteResourceRequest(
                    typeParameter,
                    conditionalParameters,
                    hardDeleteModel.IsHardDelete ? DeleteOperation.HardDelete : DeleteOperation.SoftDelete,
                    maxDeleteCount.GetValueOrDefault(1),
                    GetBundleResourceContext()),
                HttpContext.RequestAborted),
                "ConditionalDelete");

            if (maxDeleteCount.HasValue)
            {
                Response.Headers[KnownHeaders.ItemsDeleted] = (response?.ResourcesDeleted ?? 0).ToString(CultureInfo.InvariantCulture);
            }

            if (GetSearchValueWarningReturnPreference(out IReadOnlyList<OperationOutcomeIssue> searchValueWarnings) == ReturnPreference.OperationOutcome)
            {
                var operationOutcome = new OperationOutcome { Issue = searchValueWarnings.Select(i => i.ToPoco()).ToList() };
                return FhirResult.Create(_logger, operationOutcome.ToResourceElement(), HttpStatusCode.OK).SetETagHeader(response?.WeakETag);
            }

            return FhirResult.NoContent(_logger).SetETagHeader(response?.WeakETag);
        }

        /// <summary>
        /// Patches the specified resource.
        /// </summary>
        /// <param name="patchDocument">The JSON patch document.</param>
        /// <param name="typeParameter">The type.</param>
        /// <param name="idParameter">The identifier.</param>
        /// <param name="ifMatchHeader">Optional If-Match header.</param>
        /// <param name="metaHistory">Optional flag indicating if a historical version should be created if the changes are only to metadata.</param>
        [HttpPatch]
        [ValidateIdSegmentAttribute]
        [Route(KnownRoutes.ResourceTypeById)]
        [AuditEventType(AuditEventSubType.Patch)]
        [ServiceFilter(typeof(SearchParameterFilterAttribute))]
        [Consumes("application/json-patch+json")]
        public async Task<IActionResult> PatchJson([FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Disallow)] JsonPatchDocument patchDocument, string typeParameter, string idParameter, [ModelBinder(typeof(WeakETagBinder))] WeakETag ifMatchHeader, [FromQuery(Name = KnownQueryParameterNames.MetaHistory)] bool metaHistory = true)
        {
            var payload = new JsonPatchPayload(patchDocument);

            UpsertResourceResponse response = await _mediator.PatchResourceAsync(
                new PatchResourceRequest(
                    new ResourceKey(typeParameter, idParameter),
                    payload,
                    GetBundleResourceContext(),
                    ifMatchHeader,
                    metaHistory),
                HttpContext.RequestAborted);

            return ToSaveOutcomeResult(response.Outcome);
        }

        /// <summary>
        /// Conditionally patches a specified resource.
        /// </summary>
        /// <param name="typeParameter">Type of resource to patch.</param>
        /// <param name="patchDocument">The JSON patch document.</param>
         /// <param name="ifMatchHeader">Optional If-Match header.</param>
         /// <param name="metaHistory">Optional flag indicating if a historical version should be created if the changes are only to metadata.</param>
        [HttpPatch]
        [Route(KnownRoutes.ResourceType)]
        [AuditEventType(AuditEventSubType.ConditionalPatch)]
        [ServiceFilter(typeof(SearchParameterFilterAttribute))]
        [Consumes("application/json-patch+json")]
        public async Task<IActionResult> ConditionalPatchJson(string typeParameter, [FromBody] JsonPatchDocument patchDocument, [ModelBinder(typeof(WeakETagBinder))] WeakETag ifMatchHeader, [FromQuery(Name = KnownQueryParameterNames.MetaHistory)] bool metaHistory = true)
        {
            IReadOnlyList<Tuple<string, string>> conditionalParameters = GetQueriesForSearch();
            var payload = new JsonPatchPayload(patchDocument);

            SetupConditionalRequestWithQueryOptimizeConcurrency();

            UpsertResourceResponse response = await _mediator.ConditionalPatchResourceAsync(
                new ConditionalPatchResourceRequest(typeParameter, payload, conditionalParameters, GetBundleResourceContext(), ifMatchHeader, metaHistory),
                HttpContext.RequestAborted);
            return ToSaveOutcomeResult(response.Outcome);
        }

        /// <summary>
        /// Patches the specified resource.
        /// </summary>
        /// <param name="paramsResource">The JSON FHIR Parameters Resource.</param>
        /// <param name="typeParameter">The type.</param>
        /// <param name="idParameter">The identifier.</param>
        /// <param name="ifMatchHeader">Optional If-Match header.</param>
        /// <param name="metaHistory">Optional flag indicating if a historical version should be created if the changes are only to metadata.</param>
        [HttpPatch]
        [ValidateIdSegmentAttribute]
        [Route(KnownRoutes.ResourceTypeById)]
        [AuditEventType(AuditEventSubType.Patch)]
        [ServiceFilter(typeof(SearchParameterFilterAttribute))]
        [Consumes("application/fhir+json")]
        public async Task<IActionResult> PatchFhir([FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Disallow)] Parameters paramsResource, string typeParameter, string idParameter, [ModelBinder(typeof(WeakETagBinder))] WeakETag ifMatchHeader, [FromQuery(Name = KnownQueryParameterNames.MetaHistory)] bool metaHistory = true)
        {
            var payload = new FhirPathPatchPayload(paramsResource);

            UpsertResourceResponse response = await _mediator.PatchResourceAsync(
                new PatchResourceRequest(new ResourceKey(typeParameter, idParameter), payload, GetBundleResourceContext(), ifMatchHeader, metaHistory),
                HttpContext.RequestAborted);
            return ToSaveOutcomeResult(response.Outcome);
        }

        /// <summary>
        /// Conditionally patches a specified resource.
        /// </summary>
        /// <param name="typeParameter">Type of resource to patch.</param>
        /// <param name="paramsResource">The JSON FHIR Parameters Resource.</param>
        /// <param name="ifMatchHeader">Optional If-Match header.</param>
        /// <param name="metaHistory">Optional flag indicating if a historical version should be created if the changes are only to metadata.</param>
        [HttpPatch]
        [Route(KnownRoutes.ResourceType)]
        [AuditEventType(AuditEventSubType.ConditionalPatch)]
        [ServiceFilter(typeof(SearchParameterFilterAttribute))]
        [Consumes("application/fhir+json")]
        public async Task<IActionResult> ConditionalPatchFhir(string typeParameter, [FromBody] Parameters paramsResource, [ModelBinder(typeof(WeakETagBinder))] WeakETag ifMatchHeader, [FromQuery(Name = KnownQueryParameterNames.MetaHistory)] bool metaHistory = true)
        {
            IReadOnlyList<Tuple<string, string>> conditionalParameters = GetQueriesForSearch();
            var payload = new FhirPathPatchPayload(paramsResource);

            SetupConditionalRequestWithQueryOptimizeConcurrency();

            UpsertResourceResponse response = await _mediator.ConditionalPatchResourceAsync(
                new ConditionalPatchResourceRequest(typeParameter, payload, conditionalParameters, GetBundleResourceContext(), ifMatchHeader, metaHistory),
                HttpContext.RequestAborted);
            return ToSaveOutcomeResult(response.Outcome);
        }

        /// <summary>
        /// Searches across all resource types.
        /// </summary>
        [HttpGet]
        [Route("", Name = RouteNames.SearchAllResources)]
        [AuditEventType(AuditEventSubType.SearchSystem)]
        [TypeFilter(typeof(SearchEndpointMetricEmitterAttribute))]
        public async Task<IActionResult> Search()
        {
            return await SearchByResourceType(typeParameter: null);
        }

        /// <summary>
        /// Searches for resources.
        /// </summary>
        /// <param name="typeParameter">The resource type.</param>
        [HttpGet]
        [Route(KnownRoutes.ResourceType, Name = RouteNames.SearchResources)]
        [AuditEventType(AuditEventSubType.SearchType)]
        [TypeFilter(typeof(SearchEndpointMetricEmitterAttribute))]
        public async Task<IActionResult> SearchByResourceType(string typeParameter)
        {
            return await PerformSearch(typeParameter, GetQueriesForSearch());
        }

        private IReadOnlyList<Tuple<string, string>> GetQueriesForSearch()
        {
            return Request.GetQueriesForSearch();
        }

        /// <summary>
        /// Searches by compartment.
        /// </summary>
        /// <param name="compartmentTypeParameter">The compartment type.</param>
        /// <param name="idParameter">The identifier.</param>
        /// <param name="typeParameter">The resource type.</param>
        [HttpGet]
        [Route(KnownRoutes.CompartmentTypeByResourceType, Name = RouteNames.SearchCompartmentByResourceType)]
        [AuditEventType(AuditEventSubType.Search)]
        [TypeFilter(typeof(SearchEndpointMetricEmitterAttribute))]
        public async Task<IActionResult> SearchCompartmentByResourceType(string compartmentTypeParameter, string idParameter, string typeParameter)
        {
            IReadOnlyList<Tuple<string, string>> queries = GetQueriesForSearch();
            return await PerformCompartmentSearch(compartmentTypeParameter, idParameter, typeParameter, queries);
        }

        private async Task<IActionResult> PerformCompartmentSearch(string compartmentType, string compartmentId, string resourceType, IReadOnlyList<Tuple<string, string>> queries)
        {
            ResourceElement response = await _mediator.SearchResourceCompartmentAsync(compartmentType, compartmentId, resourceType, queries, HttpContext.RequestAborted);

            return FhirResult.Create(_logger, response);
        }

        private async Task<IActionResult> PerformSearch(string type, IReadOnlyList<Tuple<string, string>> queries)
        {
            ResourceElement response = await _mediator.SearchResourceAsync(type, queries, HttpContext.RequestAborted);

            return FhirResult.Create(_logger, response);
        }

        /// <summary>
        /// Returns the Capability Statement of this server which is used to determine
        /// what FHIR features are supported by this implementation.
        /// </summary>
        [HttpGet]
        [FhirAnonymousOperation(FhirAnonymousOperationType.Metadata)]
        [Route(KnownRoutes.Metadata, Name = RouteNames.Metadata)]
        public async Task<IActionResult> Metadata()
        {
            ResourceElement response = await _mediator.GetCapabilitiesAsync(HttpContext.RequestAborted);

            return FhirResult.Create(_logger, response);
        }

        /// <summary>
        /// Returns the SMART configuration of this server.
        /// </summary>
        [HttpGet]
        [FhirAnonymousOperation(FhirAnonymousOperationType.WellKnown)]
        [Route(KnownRoutes.WellKnownSmartConfiguration, Name = RouteNames.WellKnownSmartConfiguration)]
        [PartitionIndependent]
        public async Task<IActionResult> WellKnownSmartConfiguration()
        {
            SmartConfigurationResult response = await _mediator.GetSmartConfigurationAsync(_fhirRequestContextAccessor.RequestContext.BaseUri, HttpContext.RequestAborted);

            return OperationSmartConfigurationResult.Ok(response);
        }

        /// <summary>
        /// Returns the list of versions the server supports along with the default version it will use if no fhirVersion parameter is present.
        /// </summary>
        [HttpGet]
        [FhirAnonymousOperation(FhirAnonymousOperationType.Versions)]
        [Route(KnownRoutes.Versions)]
        public async Task<IActionResult> Versions()
        {
            VersionsResult response = await _mediator.GetOperationVersionsAsync(HttpContext.RequestAborted);

            return new OperationVersionsResult(response, HttpStatusCode.OK, _logger);
        }

        /// <summary>
        /// Handles batch and transaction requests
        /// </summary>
        /// <param name="bundle">The bundle being posted</param>
        [HttpPost]
        [Route("", Name = RouteNames.PostBundle)]
        [AuditEventType(AuditEventSubType.BundlePost)]
        public async Task<IActionResult> BatchAndTransactions([FromBody] Resource bundle)
        {
            ResourceElement bundleResponse = await _mediator.PostBundle(bundle.ToResourceElement(), HttpContext.RequestAborted);

            return FhirResult.Create(_logger, bundleResponse);
        }

        /// <summary>
        /// Executes an action with retry logic if the resource type is SearchParameter, and it is not a part of parallel bundle.
        /// </summary>
        private async Task<T> ExecuteWithSearchParameterRetryAsync<T>(string resourceType, Func<Task<T>> action, string info)
        {
            if (resourceType == KnownResourceTypes.SearchParameter)
            {
                var context = GetBundleResourceContext();
                if (context != null && context.IsParallelBundle)
                {
                    return await action();
                }

                return await SearchParameterRetry.ExecuteAsync(
                    async () =>
                    {
                        await _searchParameterOperations.GetAndApplySearchParameterUpdates(HttpContext.RequestAborted);
                        _fhirRequestContextAccessor.RequestContext.SetSearchParameterLastUpdated(_searchParameterOperations.SearchParamLastUpdated);
                        return await action();
                    },
                    info);
            }

            return await action();
        }

        /// <summary>
        /// Returns an instance of <see cref="BundleResourceContext"/> with bundle related information, if a resource if part of a bundle.
        /// </summary>
        /// <returns>Returns null if the resource is not part of a bundle.</returns>
        private BundleResourceContext GetBundleResourceContext()
        {
            if (_fhirRequestContextAccessor.RequestContext?.Properties.TryGetValue(
                BundleOrchestratorNamingConventions.HttpBundleInnerRequestExecutionContext,
                out object bundleResourceContext) == true)
            {
                return (BundleResourceContext)bundleResourceContext;
            }

            return null;
        }

        private void SetupConditionalRequestWithQueryOptimizeConcurrency()
        {
            if (HttpContext?.Request?.Headers != null && _fhirRequestContextAccessor != null)
            {
                ConditionalQueryProcessingLogic processingLogic = HttpContext.GetConditionalQueryProcessingLogic();

                if (processingLogic == ConditionalQueryProcessingLogic.Parallel)
                {
                    _fhirRequestContextAccessor.RequestContext.DecorateRequestContextWithOptimizedConcurrency();
                }
            }
        }
    }
}
