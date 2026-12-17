// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Microsoft.Health.Core.Features.Context;
using Microsoft.Health.Core.Features.Security.Authorization;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Exceptions;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Operations;
using Microsoft.Health.Fhir.Core.Features.Operations.BulkDelete;
using Microsoft.Health.Fhir.Core.Features.Operations.BulkDelete.Handlers;
using Microsoft.Health.Fhir.Core.Features.Operations.BulkDelete.Messages;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Security;
using Microsoft.Health.Fhir.Core.Messages.Delete;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.JobManagement;
using Microsoft.Health.Test.Utilities;
using Newtonsoft.Json;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.Core.UnitTests.Features.Operations.BulkDelete
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.BulkDelete)]
    public class CreateBulkDeleteHandlerTests
    {
        private IAuthorizationService<DataActions> _authorizationService;
        private IQueueClient _queueClient;
        private RequestContextAccessor<IFhirRequestContext> _contextAccessor;
        private ISearchService _searchService;
        private CreateBulkDeleteHandler _handler;
        private string _testUrl = "https://test.com/";

        public CreateBulkDeleteHandlerTests()
        {
            _authorizationService = Substitute.For<IAuthorizationService<DataActions>>();
            _queueClient = Substitute.For<IQueueClient>();
            _searchService = Substitute.For<ISearchService>();

            _contextAccessor = Substitute.For<RequestContextAccessor<IFhirRequestContext>>();
            _contextAccessor.RequestContext = new FhirRequestContext(
                method: "bulkdeletetest",
                uriString: _testUrl,
                baseUriString: _testUrl,
                correlationId: "bulkdeletetest",
                requestHeaders: new Dictionary<string, StringValues>(),
                responseHeaders: new Dictionary<string, StringValues>());

            _handler = new CreateBulkDeleteHandler(
                _authorizationService,
                _queueClient,
                _contextAccessor,
                _searchService,
                Substitute.For<ILogger<CreateBulkDeleteHandler>>(),
                Options.Create(new CoreFeatureConfiguration { EnableSmartBulkDeleteRestriction = true }));
        }

        [Fact]
        public async Task GivenBulkDeleteRequest_WhenJobCreationRequested_ThenJobIsCreated()
        {
            var searchParams = new List<Tuple<string, string>>()
            {
                new Tuple<string, string>("param", "value"),
            };

            _authorizationService.CheckAccess(Arg.Any<DataActions>(), Arg.Any<CancellationToken>()).Returns(DataActions.HardDelete | DataActions.Delete | DataActions.Read);
            _contextAccessor.RequestContext.BundleIssues.Clear();
            _queueClient.EnqueueAsync((byte)QueueType.BulkDelete, Arg.Any<string[]>(), Arg.Any<long?>(), false, Arg.Any<CancellationToken>()).Returns(args =>
            {
                var definition = JsonConvert.DeserializeObject<BulkDeleteDefinition>(args.ArgAt<string[]>(1)[0]);
                Assert.Equal(_testUrl, definition.Url);
                Assert.Equal(_testUrl, definition.BaseUrl);
                Assert.Equal(DeleteOperation.HardDelete, definition.DeleteOperation);
                Assert.Equal(searchParams.Count, definition.SearchParameters.Count);
                Assert.False(definition.AllowProfileResourceModification);

                return new List<JobInfo>()
                    {
                        new JobInfo()
                        {
                            Id = 1,
                        },
                    };
            });

            var request = new CreateBulkDeleteRequest(DeleteOperation.HardDelete, KnownResourceTypes.Patient, searchParams, false, null, false);

            var response = await _handler.HandleAsync(request, CancellationToken.None);
            Assert.NotNull(response);
            Assert.Equal(1, response.Id);
            await _queueClient.ReceivedWithAnyArgs(1).EnqueueAsync((byte)QueueType.BulkDelete, Arg.Any<string[]>(), Arg.Any<long?>(), false, Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task GivenEditProfileDefinitionsAccess_WhenBulkDeleteJobCreated_ThenProfileModificationIsAllowed()
        {
            _authorizationService.CheckAccess(Arg.Any<DataActions>(), Arg.Any<CancellationToken>())
                .Returns(DataActions.HardDelete | DataActions.Delete | DataActions.Read | DataActions.EditProfileDefinitions);
            _contextAccessor.RequestContext.BundleIssues.Clear();
            _queueClient.EnqueueAsync((byte)QueueType.BulkDelete, Arg.Any<string[]>(), Arg.Any<long?>(), false, Arg.Any<CancellationToken>())
                .Returns(callInfo =>
                {
                    var definition = JsonConvert.DeserializeObject<BulkDeleteDefinition>(callInfo.ArgAt<string[]>(1)[0]);
                    Assert.True(definition.AllowProfileResourceModification);
                    return new List<JobInfo> { new() { Id = 1 } };
                });

            var request = new CreateBulkDeleteRequest(DeleteOperation.HardDelete, "StructureDefinition", new List<Tuple<string, string>>(), false, null, false);

            CreateBulkDeleteResponse response = await _handler.HandleAsync(request, CancellationToken.None);

            Assert.Equal(1, response.Id);
        }

        [Fact]
        public async Task GivenBulkDeleteRequestWithNoParameters_WhenJobCreationRequested_ThenJobIsCreated()
        {
            var searchParams = new List<Tuple<string, string>>();

            _authorizationService.CheckAccess(Arg.Any<DataActions>(), Arg.Any<CancellationToken>()).Returns(DataActions.HardDelete | DataActions.Delete | DataActions.Read);
            _contextAccessor.RequestContext.BundleIssues.Clear();
            _queueClient.EnqueueAsync((byte)QueueType.BulkDelete, Arg.Any<string[]>(), Arg.Any<long?>(), false, Arg.Any<CancellationToken>()).Returns(args =>
            {
                var definition = JsonConvert.DeserializeObject<BulkDeleteDefinition>(args.ArgAt<string[]>(1)[0]);
                Assert.Equal(_testUrl, definition.Url);
                Assert.Equal(_testUrl, definition.BaseUrl);
                Assert.Equal(DeleteOperation.HardDelete, definition.DeleteOperation);
                Assert.Equal(searchParams.Count, definition.SearchParameters.Count);

                return new List<JobInfo>()
                    {
                        new JobInfo()
                        {
                            Id = 1,
                        },
                    };
            });

            var request = new CreateBulkDeleteRequest(DeleteOperation.HardDelete, KnownResourceTypes.Patient, searchParams, false, null, false);

            var response = await _handler.HandleAsync(request, CancellationToken.None);
            Assert.NotNull(response);
            Assert.Equal(1, response.Id);
            await _queueClient.ReceivedWithAnyArgs(1).EnqueueAsync((byte)QueueType.BulkDelete, Arg.Any<string[]>(), Arg.Any<long?>(), false, Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task GivenBulkDeleteRequestWithInvalidSearchParameter_WhenJobCreationRequested_ThenBadRequestIsReturned()
        {
            var searchParams = new List<Tuple<string, string>>()
            {
                new Tuple<string, string>("param", "value"),
            };

            _authorizationService.CheckAccess(Arg.Any<DataActions>(), Arg.Any<CancellationToken>()).Returns(DataActions.HardDelete | DataActions.Delete | DataActions.Read);
            _contextAccessor.RequestContext.BundleIssues.Add(new OperationOutcomeIssue(OperationOutcomeConstants.IssueSeverity.Warning, OperationOutcomeConstants.IssueType.Conflict));

            var request = new CreateBulkDeleteRequest(DeleteOperation.HardDelete, KnownResourceTypes.Patient, searchParams, false, null, false);

            await Assert.ThrowsAsync<BadRequestException>(async () => await _handler.HandleAsync(request, CancellationToken.None));
        }

        [Fact]
        public async Task GivenBulkDeleteRequestWithALongUriSearchValue_WhenJobCreationRequested_ThenJobIsCreated()
        {
            var searchParams = new List<Tuple<string, string>>()
            {
                new Tuple<string, string>("_profile", "https://example.org/" + new string('b', 300)),
            };

            _authorizationService.CheckAccess(Arg.Any<DataActions>(), Arg.Any<CancellationToken>()).Returns(DataActions.HardDelete | DataActions.Delete | DataActions.Read);
            _contextAccessor.RequestContext.BundleIssues.Clear();
            OperationOutcomeIssue warning = LongUriSearchValueIssue.Create(new[] { "_profile" }, 256);
            _contextAccessor.RequestContext.BundleIssues.Add(warning);
            BulkDeleteDefinition enqueued = null;
            _queueClient.EnqueueAsync((byte)QueueType.BulkDelete, Arg.Any<string[]>(), Arg.Any<long?>(), false, Arg.Any<CancellationToken>()).Returns(args =>
            {
                enqueued = JsonConvert.DeserializeObject<BulkDeleteDefinition>(args.ArgAt<string[]>(1)[0]);
                return new List<JobInfo>
                {
                    new JobInfo() { Id = 1 },
                };
            });

            var request = new CreateBulkDeleteRequest(DeleteOperation.HardDelete, KnownResourceTypes.Patient, searchParams, false, null, false);

            var response = await _handler.HandleAsync(request, CancellationToken.None);

            Assert.Equal(1, response.Id);
            await _queueClient.ReceivedWithAnyArgs(1).EnqueueAsync((byte)QueueType.BulkDelete, Arg.Any<string[]>(), Arg.Any<long?>(), false, Arg.Any<CancellationToken>());
            Assert.Equal(new[] { warning.Diagnostics }, enqueued.SearchWarnings);
        }

        [Fact]
        public async Task GivenBulkDeleteRequestWithALongReferenceId_WhenJobCreationRequested_ThenJobIsCreated()
        {
            var searchParams = new List<Tuple<string, string>>()
            {
                new Tuple<string, string>("general-practitioner", "Practitioner/" + new string('a', 65)),
            };

            _authorizationService.CheckAccess(Arg.Any<DataActions>(), Arg.Any<CancellationToken>()).Returns(DataActions.HardDelete | DataActions.Delete | DataActions.Read);
            _contextAccessor.RequestContext.BundleIssues.Clear();
            OperationOutcomeIssue warning = LongReferenceIdIssue.Create("general-practitioner", 64);
            _contextAccessor.RequestContext.BundleIssues.Add(warning);
            BulkDeleteDefinition enqueued = null;
            _queueClient.EnqueueAsync((byte)QueueType.BulkDelete, Arg.Any<string[]>(), Arg.Any<long?>(), false, Arg.Any<CancellationToken>()).Returns(args =>
            {
                enqueued = JsonConvert.DeserializeObject<BulkDeleteDefinition>(args.ArgAt<string[]>(1)[0]);
                return new List<JobInfo>
                {
                    new JobInfo() { Id = 1 },
                };
            });

            var request = new CreateBulkDeleteRequest(DeleteOperation.HardDelete, KnownResourceTypes.Patient, searchParams, false, null, false);

            var response = await _handler.HandleAsync(request, CancellationToken.None);

            Assert.Equal(1, response.Id);
            Assert.Equal(new[] { warning.Diagnostics }, enqueued.SearchWarnings);
        }

        [Fact]
        public async Task GivenBulkDeleteRequestWithATruncatedSearchValue_WhenJobCreationRequested_ThenJobIsCreated()
        {
            var searchParams = new List<Tuple<string, string>>()
            {
                new Tuple<string, string>("identifier", "urn:system:" + new string('s', 250) + "|code"),
            };

            _authorizationService.CheckAccess(Arg.Any<DataActions>(), Arg.Any<CancellationToken>()).Returns(DataActions.HardDelete | DataActions.Delete | DataActions.Read);
            _contextAccessor.RequestContext.BundleIssues.Clear();
            TruncatedSearchValueIssue.AddOrMerge(_contextAccessor.RequestContext.BundleIssues, new[] { "identifier" });
            OperationOutcomeIssue warning = _contextAccessor.RequestContext.BundleIssues.Single();
            BulkDeleteDefinition enqueued = null;
            _queueClient.EnqueueAsync((byte)QueueType.BulkDelete, Arg.Any<string[]>(), Arg.Any<long?>(), false, Arg.Any<CancellationToken>()).Returns(args =>
            {
                enqueued = JsonConvert.DeserializeObject<BulkDeleteDefinition>(args.ArgAt<string[]>(1)[0]);
                return new List<JobInfo>
                {
                    new JobInfo() { Id = 1 },
                };
            });

            var request = new CreateBulkDeleteRequest(DeleteOperation.HardDelete, KnownResourceTypes.Patient, searchParams, false, null, false);

            var response = await _handler.HandleAsync(request, CancellationToken.None);

            Assert.Equal(1, response.Id);
            Assert.Equal(new[] { warning.Diagnostics }, enqueued.SearchWarnings);
        }

        [Fact]
        public async Task GivenBulkDeleteRequestWithALongUriSearchValueAndAnInvalidParameter_WhenJobCreationRequested_ThenBadRequestIsReturned()
        {
            var searchParams = new List<Tuple<string, string>>()
            {
                new Tuple<string, string>("param", "value"),
            };

            _authorizationService.CheckAccess(Arg.Any<DataActions>(), Arg.Any<CancellationToken>()).Returns(DataActions.HardDelete | DataActions.Delete | DataActions.Read);
            _contextAccessor.RequestContext.BundleIssues.Clear();
            _contextAccessor.RequestContext.BundleIssues.Add(LongUriSearchValueIssue.Create(new[] { "_profile" }, 256));
            _contextAccessor.RequestContext.BundleIssues.Add(new OperationOutcomeIssue(OperationOutcomeConstants.IssueSeverity.Warning, OperationOutcomeConstants.IssueType.NotSupported, "invalid"));

            var request = new CreateBulkDeleteRequest(DeleteOperation.HardDelete, KnownResourceTypes.Patient, searchParams, false, null, false);

            await Assert.ThrowsAsync<BadRequestException>(async () => await _handler.HandleAsync(request, CancellationToken.None));
        }

        [Theory]
        [InlineData(DeleteOperation.SoftDelete, DataActions.None, false)]
        [InlineData(DeleteOperation.SoftDelete, DataActions.Read, false)]
        [InlineData(DeleteOperation.SoftDelete, DataActions.Search, false)]
        [InlineData(DeleteOperation.SoftDelete, DataActions.Delete, false)]
        [InlineData(DeleteOperation.SoftDelete, DataActions.Delete | DataActions.ReadById, false)]
        [InlineData(DeleteOperation.SoftDelete, DataActions.Delete | DataActions.HardDelete, false)]
        [InlineData(DeleteOperation.HardDelete, DataActions.Delete, false)]
        [InlineData(DeleteOperation.HardDelete, DataActions.Delete | DataActions.HardDelete, false)]
        [InlineData(DeleteOperation.HardDelete, DataActions.Delete | DataActions.HardDelete | DataActions.ReadById, false)]
        [InlineData(DeleteOperation.HardDelete, DataActions.Delete | DataActions.Read, false)]
        [InlineData(DeleteOperation.HardDelete, DataActions.Delete | DataActions.Search, false)]
        [InlineData(DeleteOperation.HardDelete, DataActions.HardDelete | DataActions.Read, false)]
        [InlineData(DeleteOperation.HardDelete, DataActions.HardDelete | DataActions.Search, false)]
        [InlineData(DeleteOperation.PurgeHistory, DataActions.Delete, false)]
        [InlineData(DeleteOperation.PurgeHistory, DataActions.Delete | DataActions.HardDelete, false)]
        [InlineData(DeleteOperation.PurgeHistory, DataActions.Delete | DataActions.HardDelete | DataActions.ReadById, false)]
        [InlineData(DeleteOperation.PurgeHistory, DataActions.Delete | DataActions.Read, false)]
        [InlineData(DeleteOperation.PurgeHistory, DataActions.Delete | DataActions.Search, false)]
        [InlineData(DeleteOperation.PurgeHistory, DataActions.HardDelete | DataActions.Read, false)]
        [InlineData(DeleteOperation.PurgeHistory, DataActions.HardDelete | DataActions.Search, false)]
        [InlineData(DeleteOperation.HardDelete, DataActions.Delete | DataActions.HardDelete, true)]
        [InlineData(DeleteOperation.HardDelete, DataActions.Delete | DataActions.HardDelete | DataActions.ReadById, true)]
        [InlineData(DeleteOperation.HardDelete, DataActions.Delete | DataActions.Read, true)]
        [InlineData(DeleteOperation.HardDelete, DataActions.HardDelete | DataActions.Search, true)]
        public async Task GivenUnauthorizedUser_WhenJobCreationRequested_ThenUnauthorizedIsReturned(DeleteOperation deleteOperation, DataActions userRole, bool includeSoftDeleted)
        {
            _authorizationService.CheckAccess(Arg.Any<DataActions>(), Arg.Any<CancellationToken>()).Returns(userRole);
            var request = new CreateBulkDeleteRequest(deleteOperation, KnownResourceTypes.Patient, new List<Tuple<string, string>>(), includeSoftDeleted, null, false);

            await Assert.ThrowsAsync<UnauthorizedFhirActionException>(async () => await _handler.HandleAsync(request, CancellationToken.None));

            Assert.Empty(_searchService.ReceivedCalls());
            Assert.Empty(_queueClient.ReceivedCalls());
        }

        [Theory]
        [InlineData(DeleteOperation.SoftDelete, DataActions.Read, false)]
        [InlineData(DeleteOperation.SoftDelete, DataActions.Search, false)]
        [InlineData(DeleteOperation.HardDelete, DataActions.Read, false)]
        [InlineData(DeleteOperation.HardDelete, DataActions.Search, false)]
        [InlineData(DeleteOperation.PurgeHistory, DataActions.Read, false)]
        [InlineData(DeleteOperation.PurgeHistory, DataActions.Search, false)]
        [InlineData(DeleteOperation.HardDelete, DataActions.Read, true)]
        [InlineData(DeleteOperation.HardDelete, DataActions.Search, true)]
        public async Task GivenDeleteAndReadOrSearchPermissions_WhenJobCreationRequested_ThenJobIsCreated(DeleteOperation deleteOperation, DataActions searchPermission, bool includeSoftDeleted)
        {
            var grantedActions = DataActions.Delete | searchPermission;
            if (deleteOperation != DeleteOperation.SoftDelete)
            {
                grantedActions |= DataActions.HardDelete;
            }

            _authorizationService.CheckAccess(Arg.Any<DataActions>(), Arg.Any<CancellationToken>())
                .Returns(callInfo => callInfo.ArgAt<DataActions>(0) & grantedActions);
            _queueClient.EnqueueAsync((byte)QueueType.BulkDelete, Arg.Any<string[]>(), Arg.Any<long?>(), false, Arg.Any<CancellationToken>())
                .Returns(new List<JobInfo> { new() { Id = 1 } });
            var request = new CreateBulkDeleteRequest(deleteOperation, KnownResourceTypes.Patient, new List<Tuple<string, string>>(), includeSoftDeleted, null, false);

            CreateBulkDeleteResponse response = await _handler.HandleAsync(request, CancellationToken.None);

            Assert.Equal(1, response.Id);
            await _queueClient.Received(1).EnqueueAsync((byte)QueueType.BulkDelete, Arg.Any<string[]>(), Arg.Any<long?>(), false, Arg.Any<CancellationToken>());
        }

        [Theory]
        [InlineData(DeleteOperation.SoftDelete)]
        [InlineData(DeleteOperation.HardDelete)]
        [InlineData(DeleteOperation.PurgeHistory)]
        public async Task GivenSmartFineGrainedContextAndRestrictionEnabled_WhenJobCreationRequested_ThenUnauthorizedFhirActionExceptionIsThrown(DeleteOperation deleteOperation)
        {
            _authorizationService.CheckAccess(Arg.Any<DataActions>(), Arg.Any<CancellationToken>()).Returns(DataActions.HardDelete | DataActions.Delete | DataActions.Read);
            _contextAccessor.RequestContext.AccessControlContext.ApplyFineGrainedAccessControl = true;

            var request = new CreateBulkDeleteRequest(deleteOperation, KnownResourceTypes.Patient, new List<Tuple<string, string>>(), false, null, false);

            await Assert.ThrowsAsync<UnauthorizedFhirActionException>(async () => await _handler.HandleAsync(request, CancellationToken.None));
            await _queueClient.DidNotReceiveWithAnyArgs().EnqueueAsync(default, default, default, default, default);
        }

        [Fact]
        public async Task GivenSmartFineGrainedContextAndRestrictionDisabled_WhenJobCreationRequested_ThenJobIsCreated()
        {
            _authorizationService.CheckAccess(Arg.Any<DataActions>(), Arg.Any<CancellationToken>()).Returns(DataActions.HardDelete | DataActions.Delete | DataActions.Read);
            _contextAccessor.RequestContext.AccessControlContext.ApplyFineGrainedAccessControl = true;
            _contextAccessor.RequestContext.BundleIssues.Clear();
            _queueClient.EnqueueAsync((byte)QueueType.BulkDelete, Arg.Any<string[]>(), Arg.Any<long?>(), false, Arg.Any<CancellationToken>()).Returns(
                new List<JobInfo>
                {
                    new() { Id = 1 },
                });
            var handler = new CreateBulkDeleteHandler(
                _authorizationService,
                _queueClient,
                _contextAccessor,
                _searchService,
                Substitute.For<ILogger<CreateBulkDeleteHandler>>(),
                Options.Create(new CoreFeatureConfiguration { EnableSmartBulkDeleteRestriction = false }));

            var request = new CreateBulkDeleteRequest(DeleteOperation.HardDelete, KnownResourceTypes.Patient, new List<Tuple<string, string>>(), false, null, false);

            var response = await handler.HandleAsync(request, CancellationToken.None);

            Assert.Equal(1, response.Id);
            await _queueClient.Received(1).EnqueueAsync((byte)QueueType.BulkDelete, Arg.Any<string[]>(), Arg.Any<long?>(), false, Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task GivenBulkDeleteRequest_WhenJobCreationFails_ThenExceptionIsThrown()
        {
            _authorizationService.CheckAccess(Arg.Any<DataActions>(), Arg.Any<CancellationToken>()).Returns(DataActions.HardDelete | DataActions.Delete | DataActions.Read);
            _contextAccessor.RequestContext.BundleIssues.Clear();
            _queueClient.EnqueueAsync((byte)QueueType.BulkDelete, Arg.Any<string[]>(), Arg.Any<long?>(), false, Arg.Any<CancellationToken>()).Returns(new List<JobInfo>());

            var request = new CreateBulkDeleteRequest(DeleteOperation.HardDelete, null, new List<Tuple<string, string>>(), false, null, false);
            await Assert.ThrowsAsync<JobNotExistException>(async () => await _handler.HandleAsync(request, CancellationToken.None));
        }
    }
}
