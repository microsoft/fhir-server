// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using Hl7.Fhir.Model;
using Hl7.Fhir.Serialization;
using Medino;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Features.Authentication;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Microsoft.Health.Abstractions.Features.Transactions;
using Microsoft.Health.Api.Features.Audit;
using Microsoft.Health.Core.Features.Security.Authorization;
using Microsoft.Health.Fhir.Api.Features.Bundle;
using Microsoft.Health.Fhir.Api.Features.ContentTypes;
using Microsoft.Health.Fhir.Api.Features.Exceptions;
using Microsoft.Health.Fhir.Api.Features.Formatters;
using Microsoft.Health.Fhir.Api.Features.Resources.Bundle;
using Microsoft.Health.Fhir.Api.Features.Routing;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Exceptions;
using Microsoft.Health.Fhir.Core.Extensions;
using Microsoft.Health.Fhir.Core.Features;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Persistence.Orchestration;
using Microsoft.Health.Fhir.Core.Features.Resources;
using Microsoft.Health.Fhir.Core.Features.Resources.Bundle;
using Microsoft.Health.Fhir.Core.Features.Routing;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Parameters;
using Microsoft.Health.Fhir.Core.Features.Security;
using Microsoft.Health.Fhir.Core.Features.Security.Authorization;
using Microsoft.Health.Fhir.Core.Features.Validation;
using Microsoft.Health.Fhir.Core.Logging.Metrics;
using Microsoft.Health.Fhir.Core.Messages.Bundle;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.Core.Registration;
using Microsoft.Health.Fhir.Core.UnitTests.Features.Context;
using Microsoft.Health.Fhir.Shared.Core.Features.Search;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Fhir.ValueSets;
using Microsoft.Health.Test.Utilities;
using Newtonsoft.Json.Linq;
using NSubstitute;
using NSubstitute.Core;
using Xunit;
using static Hl7.Fhir.Model.Bundle;
using Task = System.Threading.Tasks.Task;

namespace Microsoft.Health.Fhir.Api.UnitTests.Features.Resources.Bundle
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Bundle)]
    public class BundleHandlerTests
    {
        private readonly BundleHandler _bundleHandler;
        private readonly IRouter _router;
        private readonly BundleConfiguration _bundleConfiguration;
        private readonly IMediator _mediator;
        private readonly IBundleMetricHandler _bundleMetricHandler;
        private readonly ITransactionHandler _transactionHandler;
        private readonly FhirRequestContextAccessor _fhirRequestContextAccessor;
        private readonly DefaultHttpContext _httpContext;
        private DefaultFhirRequestContext _fhirRequestContext;
        private readonly IProvideProfilesForValidation _profilesResolver;
        private readonly IHostApplicationLifetime _hostApplicationLifetime = Substitute.For<IHostApplicationLifetime>();

        public BundleHandlerTests()
        {
            _router = Substitute.For<IRouter>();

            _fhirRequestContext = new DefaultFhirRequestContext
            {
                BaseUri = new Uri("https://localhost/"),
                CorrelationId = Guid.NewGuid().ToString(),
                ResponseHeaders = new HeaderDictionary(),
                RequestHeaders = new HeaderDictionary(),
            };

            _bundleConfiguration = new BundleConfiguration();

            _transactionHandler = Substitute.For<ITransactionHandler>();

            _profilesResolver = Substitute.For<IProvideProfilesForValidation>();
            _profilesResolver.GetProfilesTypes().Returns(new HashSet<string>() { "ValueSet", "StructureDefinition", "CodeSystem" });

            _mediator = Substitute.For<IMediator>();

            _bundleMetricHandler = Substitute.For<IBundleMetricHandler>();

            _fhirRequestContextAccessor = new FhirRequestContextAccessor { RequestContext = _fhirRequestContext };

            _httpContext = new DefaultHttpContext()
            {
                Request =
                {
                    Scheme = "https",
                    Host = new HostString("localhost"),
                    PathBase = new PathString("/"),
                },
            };

            _bundleHandler = CreateBundleHandler();
        }

        [Fact]
        public async Task GivenAnEmptyBatchBundle_WhenProcessed_ReturnsABundleResponseWithNoEntries()
        {
            var bundle = new Hl7.Fhir.Model.Bundle
            {
                Type = BundleType.Batch,
            };

            var bundleRequest = new BundleRequest(bundle.ToResourceElement());

            BundleResponse bundleResponse = await _bundleHandler.HandleAsync(bundleRequest, CancellationToken.None);

            var bundleResource = bundleResponse.Bundle.ToPoco<Hl7.Fhir.Model.Bundle>();
            Assert.Equal(BundleType.BatchResponse, bundleResource.Type);
            Assert.Empty(bundleResource.Entry);

            Assert.True(bundleResponse.Info.BundleType == BundleType.Batch, "BundleType is different than the expected.");
            Assert.True(bundleResponse.Info.ProcessingLogic == BundleProcessingLogic.Sequential, "BundleProcessingLogic is different than the expected.");
            Assert.True(bundleResponse.Info.ExecutionTime.TotalMilliseconds > 0, "ExecutionTime is not higher than zero.");
            Assert.True(bundleResponse.Info.Complexity == BundleComplexity.Low, "BundleComplexity is different than the expected.");
        }

        [Fact]
        public async Task GivenABundleWithAGet_WhenNotAuthorized_ReturnsABundleResponseWithCorrectEntry()
        {
            var bundle = new Hl7.Fhir.Model.Bundle
            {
                Type = BundleType.Batch,
                Entry = new List<EntryComponent>
                {
                    new EntryComponent
                    {
                        Request = new RequestComponent
                        {
                            Method = HTTPVerb.GET,
                            Url = "/Patient",
                        },
                    },
                },
            };

            _router.When(r => r.RouteAsync(Arg.Any<RouteContext>()))
                .Do(RouteAsyncFunction);

            var bundleRequest = new BundleRequest(bundle.ToResourceElement());

            BundleResponse bundleResponse = await _bundleHandler.HandleAsync(bundleRequest, CancellationToken.None);

            var bundleResource = bundleResponse.Bundle.ToPoco<Hl7.Fhir.Model.Bundle>();
            Assert.Equal(BundleType.BatchResponse, bundleResource.Type);
            Assert.Single(bundleResource.Entry);

            EntryComponent entryComponent = bundleResource.Entry.First();
            Assert.Equal("403", entryComponent.Response.Status);

            var operationOutcome = entryComponent.Response.Outcome as OperationOutcome;
            Assert.NotNull(operationOutcome);
            Assert.Single(operationOutcome.Issue);

            var issueComponent = operationOutcome.Issue.First();

            Assert.Equal(OperationOutcome.IssueSeverity.Error, issueComponent.Severity);
            Assert.Equal(OperationOutcome.IssueType.Forbidden, issueComponent.Code);
            Assert.Equal("Authorization failed.", issueComponent.Diagnostics);

            Assert.True(bundleResponse.Info.BundleType == BundleType.Batch, "BundleType is different than the expected.");
            Assert.True(bundleResponse.Info.ProcessingLogic == BundleProcessingLogic.Sequential, "BundleProcessingLogic is different than the expected.");
            Assert.True(bundleResponse.Info.ExecutionTime.TotalMilliseconds > 0, "ExecutionTime is not higher than zero.");
            Assert.True(bundleResponse.Info.Complexity == BundleComplexity.Low, "BundleComplexity is different than the expected.");
        }

        [Fact]
        public async Task GivenABundle_WhenMultipleRequests_ReturnsABundleResponseWithCorrectOrder()
        {
            var bundle = new Hl7.Fhir.Model.Bundle
            {
                Type = BundleType.Batch,
                Entry = new List<EntryComponent>
                {
                    new EntryComponent
                    {
                        Request = new RequestComponent
                        {
                            Method = HTTPVerb.GET,
                            Url = "/Patient",
                        },
                    },
                    new EntryComponent
                    {
                        Request = new RequestComponent
                        {
                            Method = HTTPVerb.POST,
                            Url = "/Patient",
                        },
                        Resource = new Patient(),
                    },
                    new EntryComponent
                    {
                        Request = new RequestComponent
                        {
                            Method = HTTPVerb.PUT,
                            Url = "/Patient/789",
                        },
                        Resource = new Patient(),
                    },
                },
            };

            _router.When(r => r.RouteAsync(Arg.Any<RouteContext>()))
                .Do(RouteAsyncFunction);

            var bundleRequest = new BundleRequest(bundle.ToResourceElement());
            BundleResponse bundleResponse = await _bundleHandler.HandleAsync(bundleRequest, default);

            // Ensures success sign is emitted.
            _bundleMetricHandler.Received(1).EmitSuccess();
            _bundleMetricHandler.Received(1).EmitLatency(Arg.Any<BundleMetricNotification>());

            var bundleResource = bundleResponse.Bundle.ToPoco<Hl7.Fhir.Model.Bundle>();
            Assert.Equal(BundleType.BatchResponse, bundleResource.Type);
            Assert.Equal(3, bundleResource.Entry.Count);
            Assert.Equal("403", bundleResource.Entry[0].Response.Status);
            Assert.Equal("404", bundleResource.Entry[1].Response.Status);
            Assert.Equal("200", bundleResource.Entry[2].Response.Status);

            Assert.True(bundleResponse.Info.BundleType == BundleType.Batch, "BundleType is different than the expected.");
            Assert.True(bundleResponse.Info.ProcessingLogic == BundleProcessingLogic.Sequential, "BundleProcessingLogic is different than the expected.");
            Assert.True(bundleResponse.Info.ExecutionTime.TotalMilliseconds > 0, "ExecutionTime is not higher than zero.");
            Assert.True(bundleResponse.Info.Complexity == BundleComplexity.Low, "BundleComplexity is different than the expected.");
        }

        [Fact]
        [Trait(Traits.Category, Categories.Profiles)]
        public async Task GivenABundle_WithMultipleProfileChanges_OnlyExecuteProfileRefreshOnce()
        {
            var bundle = new Hl7.Fhir.Model.Bundle
            {
                Type = BundleType.Batch,
                Entry = new List<EntryComponent>
                {
                    new EntryComponent
                    {
                        Request = new RequestComponent
                        {
                            Method = HTTPVerb.POST,
                            Url = "/StructureDefinition",
                        },
                        Resource = new StructureDefinition(),
                    },
                    new EntryComponent
                    {
                        Request = new RequestComponent
                        {
                            Method = HTTPVerb.POST,
                            Url = "/ValueSet",
                        },
                        Resource = new ValueSet(),
                    },
                    new EntryComponent
                    {
                        Request = new RequestComponent
                        {
                            Method = HTTPVerb.POST,
                            Url = "/ValueSet",
                        },
                        Resource = new ValueSet(),
                    },
                    new EntryComponent
                    {
                        Request = new RequestComponent
                        {
                            Method = HTTPVerb.POST,
                            Url = "/ValueSet",
                        },
                        Resource = new ValueSet(),
                    },
                    new EntryComponent
                    {
                        Request = new RequestComponent
                        {
                            Method = HTTPVerb.POST,
                            Url = "/CodeSystem",
                        },
                        Resource = new CodeSystem(),
                    },
                },
            };

            var localAsyncFunction = (CallInfo callInfo) =>
            {
                var routeContext = callInfo.Arg<RouteContext>();
                routeContext.Handler = context =>
                {
                    switch (context.Request.Method)
                    {
                        case "POST":
                            context.Response.StatusCode = 200;
                            break;
                        default:
                            context.Response.StatusCode = 404;
                            break;
                    }

                    return Task.CompletedTask;
                };
            };

            _router.When(r => r.RouteAsync(Arg.Any<RouteContext>()))
                .Do(localAsyncFunction);

            var bundleRequest = new BundleRequest(bundle.ToResourceElement());
            BundleResponse bundleResponse = await _bundleHandler.HandleAsync(bundleRequest, default);

            var bundleResource = bundleResponse.Bundle.ToPoco<Hl7.Fhir.Model.Bundle>();
            Assert.Equal(BundleType.BatchResponse, bundleResource.Type);
            Assert.Equal(5, bundleResource.Entry.Count);

            // As the bundle contains multiple profile changes (with ValueSet, StructureDefinition and CodeSystem), the profile resolver should be refreshed once.
            _profilesResolver.Received(1).Refresh();

            Assert.True(bundleResponse.Info.BundleType == BundleType.Batch, "BundleType is different than the expected.");
            Assert.True(bundleResponse.Info.ProcessingLogic == BundleProcessingLogic.Sequential, "BundleProcessingLogic is different than the expected.");
            Assert.True(bundleResponse.Info.ExecutionTime.TotalMilliseconds > 0, "ExecutionTime is not higher than zero.");
            Assert.True(bundleResponse.Info.Complexity == BundleComplexity.Medium, "BundleComplexity is different than the expected: medium is expected as profiles are refreshed.");
        }

        [Fact]
        public async Task GivenABundle_WithASingleRecordAndSequential_ProcessItAsABundle()
        {
            var bundle = new Hl7.Fhir.Model.Bundle
            {
                Type = BundleType.Transaction,
                Entry = new List<EntryComponent>
                {
                    new EntryComponent
                    {
                        Request = new RequestComponent
                        {
                            Method = HTTPVerb.POST,
                            Url = "/Observation",
                        },
                        Resource = new Observation(),
                    },
                },
            };

            var localAsyncFunction = (CallInfo callInfo) =>
            {
                var routeContext = callInfo.Arg<RouteContext>();
                routeContext.Handler = context =>
                {
                    context.Response.StatusCode = 200;
                    return Task.CompletedTask;
                };
            };

            _router.When(r => r.RouteAsync(Arg.Any<RouteContext>()))
                .Do(localAsyncFunction);

            var bundleRequest = new BundleRequest(bundle.ToResourceElement());
            BundleResponse bundleResponse = await _bundleHandler.HandleAsync(bundleRequest, default);

            // Ensures success sign is emitted.
            _bundleMetricHandler.Received(1).EmitSuccess();
            _bundleMetricHandler.Received(1).EmitLatency(Arg.Any<BundleMetricNotification>());

            var bundleResource = bundleResponse.Bundle.ToPoco<Hl7.Fhir.Model.Bundle>();
            Assert.Equal(BundleType.TransactionResponse, bundleResource.Type);
            Assert.Single(bundleResource.Entry);

            Assert.True(bundleResponse.Info.BundleType == BundleType.Transaction, "BundleType is different than the expected.");
            Assert.True(bundleResponse.Info.ProcessingLogic == BundleProcessingLogic.Parallel, "BundleProcessingLogic is different than the expected.");
            Assert.True(bundleResponse.Info.ExecutionTime.TotalMilliseconds > 0, "ExecutionTime is not higher than zero.");
            Assert.True(bundleResponse.Info.Complexity == BundleComplexity.Low, "BundleComplexity is different than the expected.");
        }

        [Theory]
        [InlineData(0, BundleProcessingLogic.Sequential)]
        [InlineData(1, BundleProcessingLogic.Sequential)]
        [InlineData(2, BundleProcessingLogic.Sequential)]
        [InlineData(0, BundleProcessingLogic.Parallel)]
        [InlineData(1, BundleProcessingLogic.Parallel)]
        [InlineData(2, BundleProcessingLogic.Parallel)]
        public async Task GivenATransactionWithConditionalReferences_WhenCallerHasNoSearchPermission_ThenForbiddenIsReturnedRegardlessOfMatches(int matchCount, BundleProcessingLogic processingLogic)
        {
            _bundleConfiguration.TransactionDefaultProcessingLogic = processingLogic;

            var authorizationService = Substitute.For<IAuthorizationService<DataActions>>();
            authorizationService.CheckAccess(Arg.Any<DataActions>(), Arg.Any<CancellationToken>())
                .Returns(ci => ci.Arg<DataActions>() & (DataActions.Write | DataActions.Create | DataActions.Update));

            var searchService = Substitute.For<ISearchService>();
            SearchResultEntry[] matches = Enumerable.Range(0, matchCount)
                .Select(i => new SearchResultEntry(
                    new ResourceWrapper(
                        $"patient-{i}",
                        "1",
                        KnownResourceTypes.Patient,
                        new RawResource("data", FhirResourceFormat.Json, isMetaSet: false),
                        null,
                        DateTimeOffset.MinValue,
                        false,
                        null,
                        null,
                        null)))
                .ToArray();
            searchService.SearchAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<Tuple<string, string>>>(), Arg.Any<CancellationToken>())
                .Returns(new SearchResult(matches, null, null, Array.Empty<Tuple<string, string>>()));

            BundleHandler bundleHandler = CreateBundleHandler(authorizationService: authorizationService, searchService: searchService);

            var bundle = new Hl7.Fhir.Model.Bundle
            {
                Type = BundleType.Transaction,
                Entry = Enumerable.Range(0, 2).Select(_ => new EntryComponent
                {
                    Request = new RequestComponent { Method = HTTPVerb.POST, Url = "Observation" },
                    Resource = new Observation { Subject = new ResourceReference("Patient?identifier=http://example.org|123") },
                }).ToList(),
            };

            await Assert.ThrowsAsync<UnauthorizedFhirActionException>(() => bundleHandler.HandleAsync(new BundleRequest(bundle.ToResourceElement()), CancellationToken.None));

            Assert.Empty(searchService.ReceivedCalls());
            await _router.DidNotReceiveWithAnyArgs().RouteAsync(default);
        }

        [Fact]
        public async Task GivenATransaction_WithACrashDuringCSharpTransaction_ReturnAProperError()
        {
            var bundle = new Hl7.Fhir.Model.Bundle
            {
                Type = BundleType.Transaction,
                Entry = new List<EntryComponent>
                {
                    new EntryComponent
                    {
                        Request = new RequestComponent
                        {
                            Method = HTTPVerb.POST,
                            Url = "/Observation",
                        },
                        Resource = new Observation(),
                    },
                    new EntryComponent
                    {
                        Request = new RequestComponent
                        {
                            Method = HTTPVerb.POST,
                            Url = "/Observation",
                        },
                        Resource = new Observation(),
                    },
                },
            };

            var localAsyncFunction = (CallInfo callInfo) =>
            {
                var routeContext = callInfo.Arg<RouteContext>();
                routeContext.Handler = context =>
                {
                    // This exception simulates a possible failure committing a C# transaction.
                    throw new InvalidOperationException("This SqlTransaction has completed; it is no longer usable.");
                };
            };

            _router.When(r => r.RouteAsync(Arg.Any<RouteContext>()))
                .Do(localAsyncFunction);

            var bundleRequest = new BundleRequest(bundle.ToResourceElement());
            FhirTransactionFailedException fhirTfe = await Assert.ThrowsAsync<FhirTransactionFailedException>(async () => await _bundleHandler.HandleAsync(bundleRequest, default));

            Assert.True(fhirTfe.ResponseStatusCode == System.Net.HttpStatusCode.InternalServerError);
        }

        // Scenario: the inner requests succeed, but committing the C# transaction throws because the
        // ambient SqlTransaction was already zombied (e.g. by a SQL error during an earlier entry that
        // was not surfaced before reaching Complete()). At that point the real cause is gone and we only
        // see a generic "This SqlTransaction has completed" InvalidOperationException, so the handler maps
        // it to a 500. This is the fallback path - contrast with the 409 test below, where the conflict is
        // surfaced by an inner request before commit and can be mapped to a precise status.
        [Fact]
        public async Task GivenATransaction_WhenTransactionIsZombiedAtCommit_ThenHttp500IsReturned()
        {
            _bundleConfiguration.TransactionDefaultProcessingLogic = BundleProcessingLogic.Sequential;

            var bundle = new Hl7.Fhir.Model.Bundle
            {
                Type = BundleType.Transaction,
                Entry = new List<EntryComponent>
                {
                    new EntryComponent
                    {
                        Request = new RequestComponent
                        {
                            Method = HTTPVerb.POST,
                            Url = "/Observation",
                        },
                        Resource = new Observation(),
                    },
                    new EntryComponent
                    {
                        Request = new RequestComponent
                        {
                            Method = HTTPVerb.POST,
                            Url = "/Observation",
                        },
                        Resource = new Observation(),
                    },
                },
            };

            ITransactionScope transactionScope = Substitute.For<ITransactionScope>();
            _transactionHandler.BeginTransaction().Returns(transactionScope);
            transactionScope
                .When(scope => scope.Complete())
                .Do(_ => throw new InvalidOperationException("This SqlTransaction has completed; it is no longer usable."));

            _router.When(r => r.RouteAsync(Arg.Any<RouteContext>()))
                .Do(info =>
                {
                    info.Arg<RouteContext>().Handler = context =>
                    {
                        context.Response.StatusCode = StatusCodes.Status201Created;
                        return Task.CompletedTask;
                    };
                });

            var bundleRequest = new BundleRequest(bundle.ToResourceElement());
            FhirTransactionFailedException fhirTfe = await Assert.ThrowsAsync<FhirTransactionFailedException>(() => _bundleHandler.HandleAsync(bundleRequest, default));

            Assert.Equal(HttpStatusCode.InternalServerError, fhirTfe.ResponseStatusCode);
        }

        // Scenario: an inner request fails fast with a 409 conflict (as the SQL data store now does for a
        // concurrency conflict inside an ambient transaction, throwing ResourceConflictException). Because
        // the conflict is surfaced as an entry response before the transaction is committed, the handler can
        // propagate the precise 409 to the caller instead of the generic 500 from the zombied-at-commit path
        // above. This is the user-facing behavior that the SqlServerFhirDataStore fail-fast enables.
        [Fact]
        public async Task GivenATransaction_WhenInnerRequestReturnsConflictOperationOutcome_ThenHttp409IsReturned()
        {
            _bundleConfiguration.TransactionDefaultProcessingLogic = BundleProcessingLogic.Sequential;

            var bundle = new Hl7.Fhir.Model.Bundle
            {
                Type = BundleType.Transaction,
                Entry = new List<EntryComponent>
                {
                    new EntryComponent
                    {
                        Request = new RequestComponent
                        {
                            Method = HTTPVerb.POST,
                            Url = "/Observation",
                        },
                        Resource = new Observation(),
                    },
                    new EntryComponent
                    {
                        Request = new RequestComponent
                        {
                            Method = HTTPVerb.POST,
                            Url = "/Observation",
                        },
                        Resource = new Observation(),
                    },
                },
            };

            _router.When(r => r.RouteAsync(Arg.Any<RouteContext>()))
                .Do(info =>
                {
                    info.Arg<RouteContext>().Handler = async context =>
                    {
                        var outcome = new OperationOutcome
                        {
                            Issue = new List<OperationOutcome.IssueComponent>
                            {
                                new OperationOutcome.IssueComponent
                                {
                                    Severity = OperationOutcome.IssueSeverity.Error,
                                    Code = OperationOutcome.IssueType.Conflict,
                                    Diagnostics = "Resource has been recently updated or added",
                                },
                            },
                        };

                        context.Response.StatusCode = StatusCodes.Status409Conflict;
                        await context.Response.WriteAsync(outcome.ToJson());
                    };
                });

            var bundleRequest = new BundleRequest(bundle.ToResourceElement());
            FhirTransactionFailedException fhirTfe = await Assert.ThrowsAsync<FhirTransactionFailedException>(() => _bundleHandler.HandleAsync(bundleRequest, default));

            Assert.Equal(HttpStatusCode.Conflict, fhirTfe.ResponseStatusCode);
        }

        [Fact]
        public async Task GivenATransaction_WithACancellationHappens_ReturnAProperError()
        {
            using (CancellationTokenSource tokenSource = new CancellationTokenSource())
            {
                CancellationToken cancellationToken = tokenSource.Token;

                var bundle = new Hl7.Fhir.Model.Bundle
                {
                    Type = BundleType.Transaction,
                    Entry = new List<EntryComponent>
                    {
                        new EntryComponent
                        {
                            Request = new RequestComponent
                            {
                                Method = HTTPVerb.POST,
                                Url = "/Observation",
                            },
                            Resource = new Observation(),
                        },
                    },
                };

                var localAsyncFunction = (CallInfo callInfo) =>
                {
                    // Forcing the cancellation of the token and stopping the entire execution.
                    tokenSource.Cancel();
                };

                _router.When(r => r.RouteAsync(Arg.Any<RouteContext>())).Do(localAsyncFunction);

                var bundleRequest = new BundleRequest(bundle.ToResourceElement());

                // As the cancellation is requested during the bundle execution and the before the max transaction time, a FhirTransactionCancelledException is expected.
                // Resulting in a HTTP408 error.
                FhirTransactionCancelledException fhirTce = await Assert.ThrowsAsync<FhirTransactionCancelledException>(async () => await _bundleHandler.HandleAsync(bundleRequest, cancellationToken));
                Assert.True(fhirTce.ResponseStatusCode == System.Net.HttpStatusCode.RequestTimeout);

                // Client cancellations are not service failures.
                _bundleMetricHandler.DidNotReceive().EmitFailure(Arg.Any<string>());
                _bundleMetricHandler.DidNotReceive().EmitSuccess();
                _bundleMetricHandler.Received(1).EmitLatency(Arg.Any<BundleMetricNotification>());
            }
        }

        [Fact]
        public async Task GivenATransactionBundleRequestWithNullUrl_WhenProcessing_ReturnsABadRequest()
        {
            var bundle = new Hl7.Fhir.Model.Bundle
            {
                Type = BundleType.Transaction,
                Entry = new List<EntryComponent>
                {
                    new EntryComponent
                    {
                        Request = new RequestComponent
                        {
                            Method = HTTPVerb.PUT,
                            Url = null,
                        },
                        Resource = new Basic { Id = "test"},
                    },
                },
            };

            _router.When(r => r.RouteAsync(Arg.Any<RouteContext>()))
                .Do(RouteAsyncFunction);

            var bundleRequest = new BundleRequest(bundle.ToResourceElement());

            await Assert.ThrowsAsync<RequestNotValidException>(async () => await _bundleHandler.HandleAsync(bundleRequest, default));
        }

        [Fact]
        public async Task GivenATransactionBundleRequestWithNullRequestMethod_WhenProcessing_ReturnsABadRequest()
        {
            var bundle = new Hl7.Fhir.Model.Bundle
            {
                Type = BundleType.Transaction,
                Entry = new List<EntryComponent>
                {
                    new EntryComponent
                    {
                        Request = new RequestComponent
                        {
                            Method = null,
                            Url = "/Patient",
                        },
                        Resource = new Basic { Id = "test"},
                    },
                },
            };

            _router.When(r => r.RouteAsync(Arg.Any<RouteContext>()))
                .Do(RouteAsyncFunction);

            var bundleRequest = new BundleRequest(bundle.ToResourceElement());
            await Assert.ThrowsAsync<RequestNotValidException>(async () => await _bundleHandler.HandleAsync(bundleRequest, default));
        }

        [Fact]
        public async Task GivenABundle_WhenProcessed_CertainResponseHeadersArePropagatedToOuterResponse()
        {
            var bundle = new Hl7.Fhir.Model.Bundle
            {
                Type = BundleType.Batch,
                Entry = new List<EntryComponent>
                {
                    new EntryComponent { Request = new RequestComponent { Method = HTTPVerb.GET, Url = "/Patient" } },
                    new EntryComponent { Request = new RequestComponent { Method = HTTPVerb.GET, Url = "/Patient" } },
                },
            };

            string headerName = "x-ms-request-charge";

            _router.When(r => r.RouteAsync(Arg.Any<RouteContext>()))
                .Do(info =>
                {
                    info.Arg<RouteContext>().Handler = context =>
                    {
                        IHeaderDictionary headers = context.Response.Headers;
                        headers.TryGetValue(headerName, out StringValues existing);
                        headers[headerName] = (existing == default(StringValues) ? 2.0 : double.Parse(existing.ToString()) + 2.0).ToString(CultureInfo.InvariantCulture);
                        return Task.CompletedTask;
                    };
                });

            var bundleRequest = new BundleRequest(bundle.ToResourceElement());
            BundleResponse bundleResponse = await _bundleHandler.HandleAsync(bundleRequest, default);
            Assert.Equal("4", _fhirRequestContext.ResponseHeaders[headerName].ToString());

            Assert.True(bundleResponse.Info.BundleType == BundleType.Batch, "BundleType is different than the expected.");
            Assert.True(bundleResponse.Info.ProcessingLogic == BundleProcessingLogic.Sequential, "BundleProcessingLogic is different than the expected.");
            Assert.True(bundleResponse.Info.ExecutionTime.TotalMilliseconds > 0, "ExecutionTime is not higher than zero.");
            Assert.True(bundleResponse.Info.Complexity == BundleComplexity.Low, "BundleComplexity is different than the expected.");
        }

        [Fact]
        public async Task GivenABundle_WhenOneRequestProducesA429_429IsRetriedThenSubsequentRequestAreSkipped()
        {
            var bundle = new Hl7.Fhir.Model.Bundle
            {
                Type = BundleType.Batch,
                Entry = new List<EntryComponent>
                {
                    new EntryComponent { Request = new RequestComponent { Method = HTTPVerb.GET, Url = "/Patient" } },
                    new EntryComponent { Request = new RequestComponent { Method = HTTPVerb.GET, Url = "/Patient" } },
                    new EntryComponent { Request = new RequestComponent { Method = HTTPVerb.GET, Url = "/Patient" } },
                },
            };

            int callCount = 0;

            _router.When(r => r.RouteAsync(Arg.Any<RouteContext>()))
                .Do(info =>
                {
                    info.Arg<RouteContext>().Handler = context =>
                    {
                        callCount++;
                        context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                        return Task.CompletedTask;
                    };
                });

            var bundleRequest = new BundleRequest(bundle.ToResourceElement());
            BundleResponse bundleResponse = await _bundleHandler.HandleAsync(bundleRequest, default);

            Assert.Equal(2, callCount);
            var bundleResource = bundleResponse.Bundle.ToPoco<Hl7.Fhir.Model.Bundle>();
            Assert.Equal(3, bundleResource.Entry.Count);
            Assert.All(bundleResource.Entry, e => Assert.Equal("429", e.Response.Status));

            Assert.True(bundleResponse.Info.BundleType == BundleType.Batch, "BundleType is different than the expected.");
            Assert.True(bundleResponse.Info.ProcessingLogic == BundleProcessingLogic.Sequential, "BundleProcessingLogic is different than the expected.");
            Assert.True(bundleResponse.Info.ExecutionTime.TotalMilliseconds > 0, "ExecutionTime is not higher than zero.");
            Assert.True(bundleResponse.Info.Complexity == BundleComplexity.Low, "BundleComplexity is different than the expected.");
        }

        [Fact]
        public async Task GivenABundle_WhenOneRequestProducesA429_429IsRetriedThenSucceeds()
        {
            var bundle = new Hl7.Fhir.Model.Bundle
            {
                Type = BundleType.Batch,
                Entry = new List<EntryComponent>
                {
                    new EntryComponent { Request = new RequestComponent { Method = HTTPVerb.GET, Url = "/Patient" } },
                    new EntryComponent { Request = new RequestComponent { Method = HTTPVerb.GET, Url = "/Patient" } },
                    new EntryComponent { Request = new RequestComponent { Method = HTTPVerb.GET, Url = "/Patient" } },
                },
            };

            int callCount = 0;

            _router.When(r => r.RouteAsync(Arg.Any<RouteContext>()))
                .Do(info =>
                {
                    info.Arg<RouteContext>().Handler = context =>
                    {
                        callCount++;
                        if (callCount == 2)
                        {
                            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                        }
                        else
                        {
                            context.Response.StatusCode = StatusCodes.Status200OK;
                        }

                        return Task.CompletedTask;
                    };
                });

            var bundleRequest = new BundleRequest(bundle.ToResourceElement());
            BundleResponse bundleResponse = await _bundleHandler.HandleAsync(bundleRequest, default);

            Assert.Equal(4, callCount);
            var bundleResource = bundleResponse.Bundle.ToPoco<Hl7.Fhir.Model.Bundle>();
            Assert.Equal(3, bundleResource.Entry.Count);
            foreach (var entry in bundleResource.Entry)
            {
                Assert.Equal("200", entry.Response.Status);
            }

            Assert.True(bundleResponse.Info.BundleType == BundleType.Batch, "BundleType is different than the expected.");
            Assert.True(bundleResponse.Info.ProcessingLogic == BundleProcessingLogic.Sequential, "BundleProcessingLogic is different than the expected.");
            Assert.True(bundleResponse.Info.ExecutionTime.TotalMilliseconds > 0, "ExecutionTime is not higher than zero.");
            Assert.True(bundleResponse.Info.Complexity == BundleComplexity.Low, "BundleComplexity is different than the expected.");
        }

        [Theory]
        [InlineData(BundleType.Batch)]
        [InlineData(BundleType.Transaction)]
        public async Task GivenABundle_WhenOneRequestProducesA429_ThenCancelledTheRequestDuringDelay(BundleType bundleType)
        {
            const int RetryAfterSeconds = 3;
            const int CancellationAfterSeconds = 1;

            // Set Retry-After header.
            _fhirRequestContext.ResponseHeaders.Add("retry-after", RetryAfterSeconds.ToString());

            var bundle = new Hl7.Fhir.Model.Bundle
            {
                Type = bundleType,
                Entry = new List<EntryComponent>
                {
                    new EntryComponent { Request = new RequestComponent { Method = HTTPVerb.GET, Url = "/Patient" } },
                    new EntryComponent { Request = new RequestComponent { Method = HTTPVerb.GET, Url = "/Patient" } },
                    new EntryComponent { Request = new RequestComponent { Method = HTTPVerb.GET, Url = "/Patient" } },
                },
            };

            int callCount = 0;

            _router.When(r => r.RouteAsync(Arg.Any<RouteContext>()))
                .Do(info =>
                {
                    info.Arg<RouteContext>().Handler = context =>
                    {
                        callCount++;
                        if (callCount == 2)
                        {
                            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                        }
                        else
                        {
                            context.Response.StatusCode = StatusCodes.Status200OK;
                        }

                        return Task.CompletedTask;
                    };
                });

            var bundleRequest = new BundleRequest(bundle.ToResourceElement());

            CancellationTokenSource tokenSource = new CancellationTokenSource();
            tokenSource.CancelAfter(TimeSpan.FromSeconds(CancellationAfterSeconds));

            if (bundleType == BundleType.Batch)
            {
                BundleResponse bundleResponse = await _bundleHandler.HandleAsync(bundleRequest, tokenSource.Token);

                Assert.Equal(2, callCount); // Two calls should be executed, as the second one is throttled and before retried it's cancelled.
                var bundleResource = bundleResponse.Bundle.ToPoco<Hl7.Fhir.Model.Bundle>();

                Assert.Equal(3, bundleResource.Entry.Count);

                Assert.Equal("200", bundleResource.Entry[0].Response.Status);
                Assert.Equal("408", bundleResource.Entry[1].Response.Status); // Record marked as Request Timeout due to cancellation, before attempting to retry the throttled request.
                Assert.Equal("408", bundleResource.Entry[2].Response.Status); // Record marked as Request Timeout due to cancellation.

                Assert.True(bundleResponse.Info.BundleType == BundleType.Batch, "BundleType is different than the expected.");
                Assert.True(bundleResponse.Info.ProcessingLogic == BundleProcessingLogic.Sequential, "BundleProcessingLogic is different than the expected.");
                Assert.True(bundleResponse.Info.ExecutionTime.TotalMilliseconds > 0, "ExecutionTime is not higher than zero.");
                Assert.True(bundleResponse.Info.Complexity == BundleComplexity.Low, "BundleComplexity is different than the expected.");
            }
            else
            {
                FhirTransactionCancelledException fhirTce = await Assert.ThrowsAsync<FhirTransactionCancelledException>(async () => await _bundleHandler.HandleAsync(bundleRequest, tokenSource.Token));
                Assert.True(fhirTce.ResponseStatusCode == System.Net.HttpStatusCode.RequestTimeout);

                Assert.Equal(2, callCount); // Two calls should be executed, as the second one is throttled and before retried it's cancelled.

                // Client cancellations are not service failures.
                _bundleMetricHandler.DidNotReceive().EmitFailure(Arg.Any<string>());
                _bundleMetricHandler.DidNotReceive().EmitSuccess();
                _bundleMetricHandler.Received(1).EmitLatency(Arg.Any<BundleMetricNotification>());
            }
        }

        [Theory]
        [InlineData(BundleProcessingLogic.Parallel)]
        [InlineData(BundleProcessingLogic.Sequential)]
        public async Task GivenATransaction_WithMultipleEntriesAndOneFailsWithClientError_ReturnClientErrorNotTimeout(BundleProcessingLogic bundleProcessingLogic)
        {
            _bundleConfiguration.TransactionDefaultProcessingLogic = bundleProcessingLogic;
            _bundleConfiguration.SupportsBundleOrchestrator = true;

            // When a transaction bundle has multiple entries processed in parallel, and one entry
            // fails with a client error (400), the transaction should return that client error
            // instead of 408 (Request Timeout) from entries cancelled as a side effect.
            int callCount = 0;

            var bundle = new Hl7.Fhir.Model.Bundle
            {
                Type = BundleType.Transaction,
                Entry = new List<EntryComponent>
                {
                    new EntryComponent
                    {
                        Request = new RequestComponent
                        {
                            Method = HTTPVerb.POST,
                            Url = "/Observation",
                        },
                        Resource = new Observation(),
                    },
                    new EntryComponent
                    {
                        Request = new RequestComponent
                        {
                            Method = HTTPVerb.POST,
                            Url = "/Patient",
                        },
                        Resource = new Patient(),
                    },
                    new EntryComponent
                    {
                        Request = new RequestComponent
                        {
                            Method = HTTPVerb.POST,
                            Url = "/Patient",
                        },
                        Resource = new Patient(),
                    },
                    new EntryComponent
                    {
                        Request = new RequestComponent
                        {
                            Method = HTTPVerb.POST,
                            Url = "/Patient",
                        },
                        Resource = new Patient(),
                    },
                },
            };

            _router.When(r => r.RouteAsync(Arg.Any<RouteContext>()))
                .Do(callInfo =>
                {
                    int currentCall = Interlocked.Increment(ref callCount);
                    if (currentCall == 1)
                    {
                        // First entry: handler returns 400 BadRequest with OperationOutcome.
                        var routeContext = callInfo.Arg<RouteContext>();
                        routeContext.Handler = async context =>
                        {
                            context.Response.StatusCode = (int)System.Net.HttpStatusCode.BadRequest;
                            var outcome = new OperationOutcome
                            {
                                Issue = new List<OperationOutcome.IssueComponent>
                                {
                                    new OperationOutcome.IssueComponent
                                    {
                                        Severity = OperationOutcome.IssueSeverity.Error,
                                        Code = OperationOutcome.IssueType.Invalid,
                                        Diagnostics = "Validation failed",
                                    },
                                },
                            };
                            var serializer = new FhirJsonSerializer();
                            byte[] bytes = System.Text.Encoding.UTF8.GetBytes(serializer.SerializeToString(outcome));
                            await context.Response.Body.WriteAsync(bytes, 0, bytes.Length);
                        };
                    }

                    // Second entry: no handler set, simulating a route that was not resolved.
                });

            var bundleRequest = new BundleRequest(bundle.ToResourceElement());
            FhirTransactionFailedException fhirTfe = await Assert.ThrowsAsync<FhirTransactionFailedException>(async () => await _bundleHandler.HandleAsync(bundleRequest, default));

            // The client error (400) should take priority over 408 from cancelled entries.
            Assert.True(fhirTfe.ResponseStatusCode == System.Net.HttpStatusCode.BadRequest);
            Assert.True(fhirTfe.IsErrorCausedDueClientFailure());
        }

        [Theory]
        [InlineData(0)]
        [InlineData(3)]
        public async Task GivenAParallelTransaction_WhenSiblingsReturnFailedDependencyAfterAClientError_ThenReturnTheClientError(int clientErrorEntryIndex)
        {
            // Reproduces the cancellation race: one entry fails with HTTP 400 and cancels the bundle orchestrator operation,
            // while its siblings observe the canceled operation and return HTTP 424. The transaction must return the original
            // HTTP 400, never HTTP 500 or HTTP 424, regardless of which entry finishes first.
            const int numberOfEntries = 4;

            _bundleConfiguration.TransactionDefaultProcessingLogic = BundleProcessingLogic.Parallel;
            _bundleConfiguration.SupportsBundleOrchestrator = true;

            var bundle = new Hl7.Fhir.Model.Bundle
            {
                Type = BundleType.Transaction,
                Entry = new List<EntryComponent>(),
            };

            for (int i = 0; i < numberOfEntries; i++)
            {
                bundle.Entry.Add(new EntryComponent
                {
                    Request = new RequestComponent { Method = HTTPVerb.POST, Url = "/Patient" },
                    Resource = new Patient(),
                });
            }

            // Hold every entry until all of them are running, so the client error and the dependent failures overlap.
            int routedEntries = 0;
            int runningEntries = 0;
            var allEntriesRunning = new System.Threading.Tasks.TaskCompletionSource(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);

            _router.When(r => r.RouteAsync(Arg.Any<RouteContext>()))
                .Do(callInfo =>
                {
                    int entryIndex = Interlocked.Increment(ref routedEntries) - 1;
                    bool isClientError = entryIndex == clientErrorEntryIndex;

                    callInfo.Arg<RouteContext>().Handler = async context =>
                    {
                        if (Interlocked.Increment(ref runningEntries) == numberOfEntries)
                        {
                            allEntriesRunning.TrySetResult();
                        }

                        await allEntriesRunning.Task.WaitAsync(TimeSpan.FromSeconds(30));

                        context.Response.StatusCode = isClientError ? StatusCodes.Status400BadRequest : StatusCodes.Status424FailedDependency;
                        var outcome = new OperationOutcome
                        {
                            Issue = new List<OperationOutcome.IssueComponent>
                            {
                                new OperationOutcome.IssueComponent
                                {
                                    Severity = OperationOutcome.IssueSeverity.Error,
                                    Code = isClientError ? OperationOutcome.IssueType.Invalid : OperationOutcome.IssueType.Processing,
                                    Diagnostics = isClientError ? "Validation failed" : Core.Resources.TransactionEntryFailedDependency,
                                },
                            },
                        };

                        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(new FhirJsonSerializer().SerializeToString(outcome));
                        await context.Response.Body.WriteAsync(bytes, 0, bytes.Length);
                    };
                });

            var bundleRequest = new BundleRequest(bundle.ToResourceElement());
            FhirTransactionFailedException fhirTfe = await Assert.ThrowsAsync<FhirTransactionFailedException>(async () => await _bundleHandler.HandleAsync(bundleRequest, default));

            Assert.Equal(numberOfEntries, runningEntries);
            Assert.Equal(HttpStatusCode.BadRequest, fhirTfe.ResponseStatusCode);
            Assert.True(fhirTfe.IsErrorCausedDueClientFailure());
        }

        [Fact]
        public async Task GivenAParallelTransaction_WhenTheClientCancelsMidTransaction_ThenNoFailureMetricIsEmitted()
        {
            const int numberOfEntries = 2;

            _bundleConfiguration.TransactionDefaultProcessingLogic = BundleProcessingLogic.Parallel;
            _bundleConfiguration.SupportsBundleOrchestrator = true;

            Hl7.Fhir.Model.Bundle bundle = CreateTransactionBundle("/Patient", "/Patient");

            int runningEntries = 0;
            int cancelledEntries = 0;
            var allEntriesRunning = new System.Threading.Tasks.TaskCompletionSource(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);

            _router.When(r => r.RouteAsync(Arg.Any<RouteContext>()))
                .Do(callInfo =>
                {
                    callInfo.Arg<RouteContext>().Handler = async context =>
                    {
                        if (Interlocked.Increment(ref runningEntries) == numberOfEntries)
                        {
                            allEntriesRunning.TrySetResult();
                        }

                        if (await WaitForCancellationAndReturnRequestTimeoutAsync(context))
                        {
                            Interlocked.Increment(ref cancelledEntries);
                        }
                    };
                });

            using var tokenSource = new CancellationTokenSource();
            var bundleRequest = new BundleRequest(bundle.ToResourceElement());

            System.Threading.Tasks.Task<BundleResponse> handleTask = _bundleHandler.HandleAsync(bundleRequest, tokenSource.Token);

            // The client disconnects while every entry of the transaction is still running.
            await allEntriesRunning.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await tokenSource.CancelAsync();

            FhirTransactionCancelledException fhirTce = await Assert.ThrowsAsync<FhirTransactionCancelledException>(() => handleTask);
            Assert.Equal(HttpStatusCode.RequestTimeout, fhirTce.ResponseStatusCode);

            // Every running entry must observe the client cancellation, not time out on its own.
            Assert.Equal(numberOfEntries, cancelledEntries);

            // Client cancellations are not service failures.
            _bundleMetricHandler.DidNotReceive().EmitFailure(Arg.Any<string>());
            _bundleMetricHandler.DidNotReceive().EmitSuccess();
        }

        [Theory]
        [InlineData("/Patient", "/Observation")]
        [InlineData("/Observation", "/Patient")]
        public async Task GivenAParallelTransaction_WhenAnEntryFailsAndTheServiceCancelsItsSiblings_ThenAFailureMetricIsEmitted(string firstUrl, string secondUrl)
        {
            _bundleConfiguration.TransactionDefaultProcessingLogic = BundleProcessingLogic.Parallel;
            _bundleConfiguration.SupportsBundleOrchestrator = true;

            // The Observation entry fails with an internal error. The Patient entry waits until the service cancels it.
            Hl7.Fhir.Model.Bundle bundle = CreateTransactionBundle(firstUrl, secondUrl);

            var waitingEntryRunning = new System.Threading.Tasks.TaskCompletionSource(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
            bool? waitingEntryCancelled = null;

            _router.When(r => r.RouteAsync(Arg.Any<RouteContext>()))
                .Do(callInfo =>
                {
                    RouteContext routeContext = callInfo.Arg<RouteContext>();
                    bool isFailingEntry = routeContext.HttpContext.Request.Path.Value.Contains("Observation", StringComparison.Ordinal);

                    routeContext.Handler = async context =>
                    {
                        if (isFailingEntry)
                        {
                            await waitingEntryRunning.Task.WaitAsync(TimeSpan.FromSeconds(30));
                            await WriteOperationOutcomeAsync(context, StatusCodes.Status500InternalServerError, OperationOutcome.IssueType.Exception, "Internal error");
                        }
                        else
                        {
                            waitingEntryRunning.TrySetResult();
                            waitingEntryCancelled = await WaitForCancellationAndReturnRequestTimeoutAsync(context);
                        }
                    };
                });

            var bundleRequest = new BundleRequest(bundle.ToResourceElement());

            // The client never cancels the request, so any cancellation was triggered by the service and must count as a failure.
            await Assert.ThrowsAnyAsync<BaseFhirTransactionException>(() => _bundleHandler.HandleAsync(bundleRequest, CancellationToken.None));

            // The sibling must be cancelled by the service after the failure, not time out on its own.
            Assert.True(waitingEntryCancelled, "The waiting entry did not observe the service-initiated cancellation.");

            _bundleMetricHandler.Received(1).EmitFailure(Arg.Any<string>());
            _bundleMetricHandler.DidNotReceive().EmitSuccess();
        }

        [Fact]
        public async Task GivenAConfigurationEntryLimit_WhenExceeded_ThenBundleEntryLimitExceededExceptionShouldBeThrown()
        {
            _bundleConfiguration.EntryLimit = 1;
            var requestBundle = Samples.GetDefaultBatch();
            var bundleRequest = new BundleRequest(requestBundle);

            var expectedMessage = "The number of entries in the bundle exceeded the configured limit of 1.";

            var exception = await Assert.ThrowsAsync<BundleEntryLimitExceededException>(async () => await _bundleHandler.HandleAsync(bundleRequest, CancellationToken.None));
            Assert.Equal(exception.Message, expectedMessage);
        }

        [Fact]
        public async Task GivenExpandedBundleHeader_WhenNormalLimitIsExceededButExpandedBundleLimitIsNotExceeded_ThenBundleIsProcessed()
        {
            _bundleConfiguration.EntryLimit = 1;
            _bundleConfiguration.EntryLimitExpanded = 2;
            _httpContext.Request.Headers[KnownHeaders.ExpandedBundle] = "true";
            BundleRequest bundleRequest = CreateBundleRequest(2);

            BundleResponse response = await _bundleHandler.HandleAsync(bundleRequest, CancellationToken.None);

            Assert.NotNull(response);
        }

        [Fact]
        public async Task GivenExpandedBundleHeader_WhenExpandedBundleLimitIsExceeded_ThenBundleEntryLimitExceededExceptionShouldBeThrown()
        {
            _bundleConfiguration.EntryLimit = 1;
            _bundleConfiguration.EntryLimitExpanded = 2;
            _httpContext.Request.Headers[KnownHeaders.ExpandedBundle] = "true";
            BundleRequest bundleRequest = CreateBundleRequest(3);

            BundleEntryLimitExceededException exception = await Assert.ThrowsAsync<BundleEntryLimitExceededException>(
                () => _bundleHandler.HandleAsync(bundleRequest, CancellationToken.None));

            Assert.Equal("The number of entries in the bundle exceeded the configured limit of 2.", exception.Message);
        }

        [Theory]
        [InlineData("")]
        [InlineData("false")]
        [InlineData("invalid")]
        public async Task GivenExpandedBundleHeaderWithoutTrueValue_WhenNormalLimitIsExceeded_ThenNormalLimitIsEnforced(string headerValue)
        {
            _bundleConfiguration.EntryLimit = 1;
            _bundleConfiguration.EntryLimitExpanded = 3;
            _httpContext.Request.Headers[KnownHeaders.ExpandedBundle] = headerValue;
            BundleRequest bundleRequest = CreateBundleRequest(2);

            BundleEntryLimitExceededException exception = await Assert.ThrowsAsync<BundleEntryLimitExceededException>(
                () => _bundleHandler.HandleAsync(bundleRequest, CancellationToken.None));

            Assert.Equal("The number of entries in the bundle exceeded the configured limit of 1.", exception.Message);
        }

        [Fact]
        public async Task GivenABundleWithAnExportPost_WhenProcessed_ThenItIsProcessedCorrectly()
        {
            var bundle = new Hl7.Fhir.Model.Bundle
            {
                Type = BundleType.Batch,
                Entry = new List<EntryComponent>
                {
                    new EntryComponent { Request = new RequestComponent { Method = HTTPVerb.POST, Url = "/$export" } },
                },
            };
            var bundleRequest = new BundleRequest(bundle.ToResourceElement());

            BundleResponse bundleResponse = await _bundleHandler.HandleAsync(bundleRequest, CancellationToken.None);

            var bundleResource = bundleResponse.Bundle.ToPoco<Hl7.Fhir.Model.Bundle>();
            Assert.Equal(BundleType.BatchResponse, bundleResource.Type);
            Assert.Single(bundleResource.Entry);

            Assert.True(bundleResponse.Info.BundleType == BundleType.Batch, "BundleType is different than the expected.");
            Assert.True(bundleResponse.Info.ProcessingLogic == BundleProcessingLogic.Sequential, "BundleProcessingLogic is different than the expected.");
            Assert.True(bundleResponse.Info.ExecutionTime.TotalMilliseconds > 0, "ExecutionTime is not higher than zero.");
            Assert.True(bundleResponse.Info.Complexity == BundleComplexity.Low, "BundleComplexity is different than the expected.");
        }

        // PUT calls are mocked to succeed while POST calls are mocked to fail.
        [Theory]
        [InlineData(BundleType.Batch, HTTPVerb.POST, HTTPVerb.PUT, 1, 1)]
        [InlineData(BundleType.Transaction, HTTPVerb.PUT, HTTPVerb.PUT, 2, 0)]
        public async Task GivenABundleWithMultipleCalls_WhenProcessed_ThenANotificationWillBeEmitted(BundleType type, HTTPVerb method1, HTTPVerb method2, int code200s, int code404s)
        {
            var bundle = new Hl7.Fhir.Model.Bundle
            {
                Type = type,
                Entry = new List<EntryComponent>
                {
                    new EntryComponent
                    {
                        Request = new RequestComponent
                        {
                            Method = method1,
                            Url = "unused1",
                        },
                        Resource = new Patient(),
                    },
                    new EntryComponent
                    {
                        Request = new RequestComponent
                        {
                            Method = method2,
                            Url = "unused2",
                        },
                        Resource = new Patient(),
                    },
                },
            };

            _router.When(r => r.RouteAsync(Arg.Any<RouteContext>()))
                .Do(RouteAsyncFunction);

            BundleMetricsNotification notification = null;
            await _mediator.PublishAsync(Arg.Do<BundleMetricsNotification>(note => notification = note), Arg.Any<CancellationToken>());

            var bundleRequest = new BundleRequest(bundle.ToResourceElement());
            BundleResponse bundleResponse = await _bundleHandler.HandleAsync(bundleRequest, default);

            var bundleResource = bundleResponse.Bundle.ToPoco<Hl7.Fhir.Model.Bundle>();
            Assert.Equal(type == BundleType.Batch ? BundleType.BatchResponse : BundleType.TransactionResponse, bundleResource.Type);
            Assert.Equal(2, bundleResource.Entry.Count);

            await _mediator.Received().PublishAsync(Arg.Any<BundleMetricsNotification>(), Arg.Any<CancellationToken>());

            Assert.Equal(type == BundleType.Batch ? AuditEventSubType.Batch : AuditEventSubType.Transaction, notification.FhirOperation);
            Assert.Equal("https", notification.Protocol); // Verify protocol is set correctly

            var results = notification.ApiCallResults;

            Assert.Equal(code200s, results["200"].Count());

            if (code404s > 0)
            {
                Assert.Equal(code404s, results["404"].Count());
            }
            else
            {
                Assert.Single(results.Keys);
            }

            Assert.True(bundleResponse.Info.BundleType == type, "BundleType is different than the expected.");
            Assert.True(bundleResponse.Info.ProcessingLogic == BundleProcessingLogic.Sequential, "BundleProcessingLogic is different than the expected.");
            Assert.True(bundleResponse.Info.ExecutionTime.TotalMilliseconds > 0, "ExecutionTime is not higher than zero.");
            Assert.True(bundleResponse.Info.Complexity == BundleComplexity.Low, "BundleComplexity is different than the expected.");
        }

        [Fact]
        public async Task GivenAFailedTransaction_WhenProcessed_ThenNoNotificationWillBeEmitted()
        {
            var bundle = new Hl7.Fhir.Model.Bundle
            {
                Type = BundleType.Transaction,
                Entry = new List<EntryComponent>
                {
                    new EntryComponent
                    {
                        Request = new RequestComponent
                        {
                            Method = HTTPVerb.PUT,
                            Url = "unused1",
                        },
                        Resource = new Patient(),
                    },
                    new EntryComponent
                    {
                        Request = new RequestComponent
                        {
                            // This will fail and cause an exception to be thrown
                            Method = HTTPVerb.GET,
                            Url = "unused2",
                        },
                    },
                },
            };

            _router.When(r => r.RouteAsync(Arg.Any<RouteContext>()))
                .Do(RouteAsyncFunction);

            var bundleRequest = new BundleRequest(bundle.ToResourceElement());
            await Assert.ThrowsAsync<FhirTransactionFailedException>(() => _bundleHandler.HandleAsync(bundleRequest, default));

            await _mediator.DidNotReceive().PublishAsync(Arg.Any<BundleMetricsNotification>(), Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task GivenABundleRequest_WhenEmptyRequestsExist_ThenABundleResponseShouldHaveEmptyResponseComponents()
        {
            var bundle = new Hl7.Fhir.Model.Bundle
            {
                Type = BundleType.Batch,
                Entry = new List<EntryComponent>
                {
                    new EntryComponent
                    {
                        Request = new RequestComponent
                        {
                            Method = null,
                            Url = "/Patient/123",
                        },
                        Resource = new Patient(),
                    },
                    new EntryComponent
                    {
                        Request = new RequestComponent
                        {
                            Method = HTTPVerb.GET,
                            Url = "/Patient",
                        },
                    },
                    new EntryComponent
                    {
                        Request = new RequestComponent
                        {
                            Method = null,
                            Url = "/Patient",
                        },
                        Resource = new Patient(),
                    },
                    new EntryComponent
                    {
                        Request = new RequestComponent
                        {
                            Method = HTTPVerb.PUT,
                            Url = "/Patient/789",
                        },
                        Resource = new Patient(),
                    },
                },
            };

            _router.When(r => r.RouteAsync(Arg.Any<RouteContext>()))
                .Do(RouteAsyncFunction);

            var bundleRequest = new BundleRequest(bundle.ToResourceElement());
            BundleResponse bundleResponse = await _bundleHandler.HandleAsync(bundleRequest, default);

            var bundleResource = bundleResponse.Bundle.ToPoco<Hl7.Fhir.Model.Bundle>();
            Assert.Equal(BundleType.BatchResponse, bundleResource.Type);

            var empties = bundleResource.Entry
                .Count(
                    x =>
                    {
                        return (x.Response?.Outcome as OperationOutcome)?.Issue?
                            .Any(
                                y =>
                                {
                                    return y.Severity == OperationOutcome.IssueSeverity.Error
                                        && y.Code == OperationOutcome.IssueType.Invalid
                                        && y.Diagnostics.Contains("Request is empty", StringComparison.OrdinalIgnoreCase);
                                }) ?? false;
                    });
            Assert.Equal(2, empties);
        }

        [Fact]
        public async Task GivenABundleRequest_WhenBatchAndParallelProcessing_ThenTheRequestShouldBeProcessedSuccessfully()
        {
            _bundleConfiguration.BatchDefaultProcessingLogic = BundleProcessingLogic.Parallel;
            _bundleConfiguration.SupportsBundleOrchestrator = true;

            var bundle = new Hl7.Fhir.Model.Bundle
            {
                Type = BundleType.Batch,
                Entry = new List<EntryComponent>
                {
                    new EntryComponent
                    {
                        Request = new RequestComponent
                        {
                            Method = HTTPVerb.POST,
                            Url = "/Observation",
                        },
                        Resource = new Observation(),
                    },
                },
            };

            var localAsyncFunction = (CallInfo callInfo) =>
            {
                var routeContext = callInfo.Arg<RouteContext>();
                routeContext.Handler = context =>
                {
                    context.Response.StatusCode = 200;
                    return Task.CompletedTask;
                };
            };

            _router.When(r => r.RouteAsync(Arg.Any<RouteContext>()))
                .Do(localAsyncFunction);

            var bundleRequest = new BundleRequest(bundle.ToResourceElement());
            BundleResponse bundleResponse = await _bundleHandler.HandleAsync(bundleRequest, default);

            var bundleResource = bundleResponse.Bundle.ToPoco<Hl7.Fhir.Model.Bundle>();
            Assert.Equal(BundleType.BatchResponse, bundleResource.Type);
            Assert.Single(bundleResource.Entry);

            Assert.True(bundleResponse.Info.BundleType == BundleType.Batch, "BundleType is different than the expected.");
            Assert.True(bundleResponse.Info.ProcessingLogic == BundleProcessingLogic.Parallel, "BundleProcessingLogic is different than the expected.");
            Assert.True(bundleResponse.Info.ExecutionTime.TotalMilliseconds > 0, "ExecutionTime is not higher than zero.");
            Assert.True(bundleResponse.Info.Complexity == BundleComplexity.Low, "BundleComplexity is different than the expected.");
        }

        [Theory]
        [InlineData(BundleProcessingLogic.Sequential)]
        [InlineData(BundleProcessingLogic.Parallel)]
        public async Task GivenABatch_WhenEntriesReturnPersistedResources_ThenTheirResponseJsonIsKeptRawAndOtherResponsesAreParsed(BundleProcessingLogic processingLogic)
        {
            _bundleConfiguration.BatchDefaultProcessingLogic = processingLogic;
            _bundleConfiguration.SupportsBundleOrchestrator = true;

            const string persistedPatient = """{"resourceType":"Patient","id":"created","meta":{"versionId":"1","lastUpdated":"2026-12-01T18:40:43.56+00:00"},"gender":"female"}""";
            const string patientWithoutMeta = """{"resourceType":"Patient","id":"no-meta","gender":"male"}""";
            string notFoundOutcome = new OperationOutcome
            {
                Issue = { new OperationOutcome.IssueComponent { Severity = OperationOutcome.IssueSeverity.Error, Code = OperationOutcome.IssueType.NotFound } },
            }.ToJson();

            var bundle = new Hl7.Fhir.Model.Bundle
            {
                Type = BundleType.Batch,
                Entry = new List<EntryComponent>
                {
                    new EntryComponent { Request = new RequestComponent { Method = HTTPVerb.POST, Url = "/Patient" }, Resource = new Patient() },
                    new EntryComponent { Request = new RequestComponent { Method = HTTPVerb.GET, Url = "/Patient/missing" } },
                    new EntryComponent { Request = new RequestComponent { Method = HTTPVerb.PUT, Url = "/Patient/no-meta" }, Resource = new Patient { Id = "no-meta" } },
                    new EntryComponent { Request = new RequestComponent { Method = HTTPVerb.DELETE, Url = "/Patient/deleted" } },
                },
            };

            _router.When(r => r.RouteAsync(Arg.Any<RouteContext>()))
                .Do(info =>
                {
                    info.Arg<RouteContext>().Handler = async context =>
                    {
                        switch (context.Request.Method)
                        {
                            case "POST":
                                context.Response.StatusCode = StatusCodes.Status201Created;
                                await context.Response.WriteAsync(persistedPatient);
                                break;
                            case "GET":
                                context.Response.StatusCode = StatusCodes.Status404NotFound;
                                await context.Response.WriteAsync(notFoundOutcome);
                                break;
                            case "PUT":
                                context.Response.StatusCode = StatusCodes.Status200OK;
                                await context.Response.WriteAsync(patientWithoutMeta);
                                break;
                            default:
                                context.Response.StatusCode = StatusCodes.Status204NoContent;
                                break;
                        }
                    };
                });

            BundleMetricsNotification notification = null;
            await _mediator.PublishAsync(Arg.Do<BundleMetricsNotification>(note => notification = note), Arg.Any<CancellationToken>());

            BundleResponse bundleResponse = await _bundleHandler.HandleAsync(new BundleRequest(bundle.ToResourceElement()), default);

            var bundleResource = bundleResponse.Bundle.ToPoco<Hl7.Fhir.Model.Bundle>();
            Assert.Equal(processingLogic, bundleResponse.Info.ProcessingLogic);
            Assert.Equal(4, bundleResource.Entry.Count);

            RawBundleEntryComponent created = Assert.IsType<RawBundleEntryComponent>(bundleResource.Entry[0]);
            Assert.Null(created.Resource);
            Assert.Equal("Patient", created.ResourceElement.InstanceType);
            Assert.Equal("created", created.ResourceElement.Id);
            Assert.Equal("1", created.ResourceElement.VersionId);
            Assert.Equal(persistedPatient, created.ResourceElement.RawResource.Data);
            Assert.Equal("201", created.Response.Status);

            EntryComponent notFound = bundleResource.Entry[1];
            Assert.IsNotType<RawBundleEntryComponent>(notFound);
            Assert.Null(notFound.Resource);
            Assert.Equal("404", notFound.Response.Status);
            Assert.IsType<OperationOutcome>(notFound.Response.Outcome);

            EntryComponent withoutMeta = bundleResource.Entry[2];
            Assert.IsNotType<RawBundleEntryComponent>(withoutMeta);
            Assert.Equal("no-meta", Assert.IsType<Patient>(withoutMeta.Resource).Id);

            EntryComponent deleted = bundleResource.Entry[3];
            Assert.IsNotType<RawBundleEntryComponent>(deleted);
            Assert.Null(deleted.Resource);
            Assert.Null(deleted.Response.Outcome);
            Assert.Equal("204", deleted.Response.Status);

            Assert.True(BundleSerializer.CanSerialize(bundleResource));

            Assert.NotNull(notification);
            Assert.Equal("Patient", Assert.Single(notification.ApiCallResults["201"]).ResourceType);
            Assert.Equal("Patient", Assert.Single(notification.ApiCallResults["200"]).ResourceType);
        }

        [Theory]
        [InlineData(BundleType.Batch, BundleProcessingLogic.Sequential)]
        [InlineData(BundleType.Batch, BundleProcessingLogic.Parallel)]
        [InlineData(BundleType.Transaction, BundleProcessingLogic.Sequential)]
        [InlineData(BundleType.Transaction, BundleProcessingLogic.Parallel)]
        public async Task GivenEntriesWithAndWithoutUnrecognizedCodes_WhenProcessed_ThenOnlyEntriesWithUnrecognizedCodesAreSerialized(BundleType bundleType, BundleProcessingLogic processingLogic)
        {
            _bundleConfiguration.BatchDefaultProcessingLogic = processingLogic;
            _bundleConfiguration.TransactionDefaultProcessingLogic = processingLogic;
            _bundleConfiguration.SupportsBundleOrchestrator = true;

            var validPatient = new Patient { Gender = AdministrativeGender.Female, Name = { new HumanName { Family = "Valid" } } };
            var invalidPatient = new Patient
            {
                GenderElement = new Code<AdministrativeGender> { ObjectValue = "notARealGender" },
                Name = { new HumanName { Family = "Invalid" } },
            };
            Patient validBefore = (Patient)validPatient.DeepCopy();
            Patient invalidBefore = (Patient)invalidPatient.DeepCopy();

            var bundle = new Hl7.Fhir.Model.Bundle
            {
                Type = bundleType,
                Entry = new List<EntryComponent>
                {
                    new EntryComponent { Request = new RequestComponent { Method = HTTPVerb.POST, Url = "/Patient" }, Resource = validPatient },
                    new EntryComponent { Request = new RequestComponent { Method = HTTPVerb.POST, Url = "/Patient" }, Resource = invalidPatient },
                },
            };

            var subRequests = new ConcurrentBag<(object ItemsResource, string Body, string ContentType)>();
            _router.When(r => r.RouteAsync(Arg.Any<RouteContext>()))
                .Do(info =>
                {
                    info.Arg<RouteContext>().Handler = async context =>
                    {
                        context.Items.TryGetValue(FhirJsonInputFormatter.BundleEntryResourceKey, out object itemsResource);
                        using var reader = new System.IO.StreamReader(context.Request.Body);
                        subRequests.Add((itemsResource, await reader.ReadToEndAsync(), context.Request.ContentType));
                        context.Response.StatusCode = StatusCodes.Status201Created;
                    };
                });

            BundleResponse bundleResponse = await _bundleHandler.HandleAsync(new BundleRequest(bundle.ToResourceElement()), default);

            Assert.Equal(processingLogic, bundleResponse.Info.ProcessingLogic);
            Assert.Equal(2, subRequests.Count);

            var passedThrough = Assert.Single(subRequests, s => s.ItemsResource != null);
            Patient boundValid = Assert.IsType<Patient>(passedThrough.ItemsResource);
            Assert.NotSame(validPatient, boundValid);
            Assert.True(boundValid.IsExactly(validBefore));
            Assert.Empty(passedThrough.Body);
            Assert.Equal(KnownContentTypes.JsonContentType, passedThrough.ContentType);

            var serialized = Assert.Single(subRequests, s => s.ItemsResource == null);
            Assert.Contains("\"family\":\"Invalid\"", serialized.Body, StringComparison.Ordinal);
            Assert.Contains("\"gender\":\"notARealGender\"", serialized.Body, StringComparison.Ordinal);
            Assert.Equal(KnownContentTypes.JsonContentType, serialized.ContentType);

            Assert.True(validPatient.IsExactly(validBefore));
            Assert.True(invalidPatient.IsExactly(invalidBefore));
        }

        [Theory]
        [InlineData(BundleProcessingLogic.Sequential)]
        [InlineData(BundleProcessingLogic.Parallel)]
        public async Task GivenAnEntryRetriedAfterA429_WhenTheFirstAttemptChangedItsModel_ThenTheRetryBindsTheOriginalResource(BundleProcessingLogic processingLogic)
        {
            _bundleConfiguration.BatchDefaultProcessingLogic = processingLogic;
            _bundleConfiguration.SupportsBundleOrchestrator = true;

            var patient = new Patient { Gender = AdministrativeGender.Female, Name = { new HumanName { Family = "Doe" } } };
            Patient original = (Patient)patient.DeepCopy();
            var bundle = new Hl7.Fhir.Model.Bundle
            {
                Type = BundleType.Batch,
                Entry = new List<EntryComponent>
                {
                    new EntryComponent { Request = new RequestComponent { Method = HTTPVerb.POST, Url = "/Patient" }, Resource = patient },
                },
            };

            var boundModels = new List<Patient>();
            var boundAsReceived = new List<Patient>();
            _router.When(r => r.RouteAsync(Arg.Any<RouteContext>()))
                .Do(info =>
                {
                    info.Arg<RouteContext>().Handler = async context =>
                    {
                        var bound = (Patient)await BindBodyLikeMvc(context);
                        boundModels.Add(bound);
                        boundAsReceived.Add((Patient)bound.DeepCopy());

                        // Like the create handler, assign server values to the bound resource.
                        bound.Id = "assigned-" + boundModels.Count;
                        bound.Meta = new Meta { VersionId = "1", LastUpdated = DateTimeOffset.UtcNow };

                        if (boundModels.Count == 1)
                        {
                            context.Response.Headers["Retry-After"] = "1";
                            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                        }
                        else
                        {
                            context.Response.StatusCode = StatusCodes.Status201Created;
                        }
                    };
                });

            BundleResponse bundleResponse = await _bundleHandler.HandleAsync(new BundleRequest(bundle.ToResourceElement()), default);

            Assert.Equal(2, boundModels.Count);
            Assert.NotSame(boundModels[0], boundModels[1]);
            Assert.Equal("assigned-1", boundModels[0].Id);

            // Each attempt, including the retry, received the client's resource before the handler changed it.
            Assert.True(boundAsReceived[0].IsExactly(original));
            Assert.True(boundAsReceived[1].IsExactly(original));
            Assert.Null(boundAsReceived[1].Id);
            Assert.Null(boundAsReceived[1].Meta);
            Assert.True(patient.IsExactly(original));
            Assert.Equal("201", bundleResponse.Bundle.ToPoco<Hl7.Fhir.Model.Bundle>().Entry[0].Response.Status);
        }

        [Fact]
        public async Task GivenASubRequestWithPretty_WhenItReturnsAPersistedResource_ThenTheEntryIsParsedInsteadOfKeptRaw()
        {
            const string indentedPatient = "{\n  \"resourceType\": \"Patient\",\n  \"id\": \"p1\",\n  \"meta\": { \"versionId\": \"1\", \"lastUpdated\": \"2026-12-01T00:00:00+00:00\" }\n}";
            var bundle = new Hl7.Fhir.Model.Bundle
            {
                Type = BundleType.Batch,
                Entry = new List<EntryComponent>
                {
                    new EntryComponent { Request = new RequestComponent { Method = HTTPVerb.GET, Url = "/Patient/p1?_pretty=true" } },
                    new EntryComponent { Request = new RequestComponent { Method = HTTPVerb.GET, Url = "/Patient/p1" } },
                },
            };

            _router.When(r => r.RouteAsync(Arg.Any<RouteContext>()))
                .Do(info =>
                {
                    info.Arg<RouteContext>().Handler = async context =>
                    {
                        context.Response.StatusCode = StatusCodes.Status200OK;
                        await context.Response.WriteAsync(indentedPatient);
                    };
                });

            BundleResponse bundleResponse = await _bundleHandler.HandleAsync(new BundleRequest(bundle.ToResourceElement()), default);

            var bundleResource = bundleResponse.Bundle.ToPoco<Hl7.Fhir.Model.Bundle>();
            Assert.IsNotType<RawBundleEntryComponent>(bundleResource.Entry[0]);
            Assert.Equal("p1", Assert.IsType<Patient>(bundleResource.Entry[0].Resource).Id);
            Assert.IsType<RawBundleEntryComponent>(bundleResource.Entry[1]);
        }

        [Fact]
        public async Task GivenAnEntryWithAnUnrecognizedCode_WhenProcessed_ThenItsSerializedSizeIsRecordedOnce()
        {
            const int narrativeSize = 6 * 1024 * 1024;
            var invalidPatient = new Patient
            {
                GenderElement = new Code<AdministrativeGender> { ObjectValue = "notARealGender" },
                Text = new Narrative { Status = Narrative.NarrativeStatus.Generated, Div = $"<div xmlns=\"http://www.w3.org/1999/xhtml\">{new string('a', narrativeSize)}</div>" },
            };
            long serializedBytes = new FhirJsonSerializer().SerializeToBytes(invalidPatient).LongLength;

            var bundle = new Hl7.Fhir.Model.Bundle
            {
                Type = BundleType.Batch,
                Entry = new List<EntryComponent>
                {
                    new EntryComponent { Request = new RequestComponent { Method = HTTPVerb.POST, Url = "/Patient" }, Resource = invalidPatient },
                },
            };

            _router.When(r => r.RouteAsync(Arg.Any<RouteContext>()))
                .Do(callInfo =>
                {
                    callInfo.Arg<RouteContext>().Handler = context =>
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        return Task.CompletedTask;
                    };
                });

            var logger = new CapturingLogger();
            await CreateBundleHandler(logger).HandleAsync(new BundleRequest(bundle.ToResourceElement()), default);

            JObject statistics = JObject.Parse(logger.Messages.Single(m => m.Contains("\"bundleStatistics\"", StringComparison.Ordinal)));
            JToken largeEntry = Assert.Single(statistics["resourceSize"]["large"]);
            Assert.Equal(serializedBytes, largeEntry["resourceBytes"].Value<long>());
            Assert.Equal(1, statistics["resourceSize"]["over5MiB"].Value<int>());
        }

        private static async System.Threading.Tasks.Task<Resource> BindBodyLikeMvc(HttpContext context)
        {
            var formatter = new FhirJsonInputFormatter(new FhirJsonParser(), System.Buffers.ArrayPool<char>.Shared);
            var metadata = new Microsoft.AspNetCore.Mvc.ModelBinding.Metadata.DefaultModelMetadata(
                new Microsoft.AspNetCore.Mvc.ModelBinding.EmptyModelMetadataProvider(),
                Substitute.For<Microsoft.AspNetCore.Mvc.ModelBinding.Metadata.ICompositeMetadataDetailsProvider>(),
                new Microsoft.AspNetCore.Mvc.ModelBinding.Metadata.DefaultMetadataDetails(
                    Microsoft.AspNetCore.Mvc.ModelBinding.Metadata.ModelMetadataIdentity.ForType(typeof(Resource)),
                    Microsoft.AspNetCore.Mvc.ModelBinding.ModelAttributes.GetAttributesForType(typeof(Resource))));
            var formatterContext = new Microsoft.AspNetCore.Mvc.Formatters.InputFormatterContext(
                context,
                "resource",
                new Microsoft.AspNetCore.Mvc.ModelBinding.ModelStateDictionary(),
                metadata,
                (stream, encoding) => new System.IO.StreamReader(stream, encoding));

            Microsoft.AspNetCore.Mvc.Formatters.InputFormatterResult result = await formatter.ReadRequestBodyAsync(formatterContext, Encoding.UTF8);
            Assert.True(result.IsModelSet);
            return (Resource)result.Model;
        }

        [Theory]
        [InlineData(BundleProcessingLogic.Sequential)]
        [InlineData(BundleProcessingLogic.Parallel)]
        public async Task GivenABatchWithALargeEntry_WhenProcessed_ThenBundleStatisticsIncludeResourceSizeAndSearchIndexValues(BundleProcessingLogic processingLogic)
        {
            const int largeEntryPayloadSize = 6 * 1024 * 1024;
            _bundleConfiguration.BatchDefaultProcessingLogic = processingLogic;
            _bundleConfiguration.SupportsBundleOrchestrator = true;

            var largePatient = new Patient
            {
                Text = new Narrative
                {
                    Status = Narrative.NarrativeStatus.Generated,
                    Div = $"<div xmlns=\"http://www.w3.org/1999/xhtml\">{new string('a', largeEntryPayloadSize)}</div>",
                },
            };

            // The size the entry body had when it was serialized for the sub-request.
            long serializedLargeEntryBytes = new FhirJsonSerializer().SerializeToBytes(largePatient).LongLength;

            var bundle = new Hl7.Fhir.Model.Bundle
            {
                Type = BundleType.Batch,
                Entry = new List<EntryComponent>
                {
                    new EntryComponent
                    {
                        Request = new RequestComponent { Method = HTTPVerb.POST, Url = "/Patient" },
                        Resource = largePatient,
                    },
                    new EntryComponent
                    {
                        Request = new RequestComponent { Method = HTTPVerb.PUT, Url = "/Patient/123" },
                        Resource = new Patient { Id = "123" },
                    },
                },
            };

            _router.When(r => r.RouteAsync(Arg.Any<RouteContext>()))
                .Do(callInfo =>
                {
                    callInfo.Arg<RouteContext>().Handler = context =>
                    {
                        // Simulates the value recorded by ResourceWrapperFactory for the inner request.
                        if (context.Request.Method == "PUT")
                        {
                            _fhirRequestContextAccessor.RequestContext.Properties[ResourceWrapperFactory.SearchIndexValuesPropertyName] = 150;
                        }

                        context.Response.StatusCode = 200;
                        return Task.CompletedTask;
                    };
                });

            var logger = new CapturingLogger();
            BundleHandler bundleHandler = CreateBundleHandler(logger);

            await bundleHandler.HandleAsync(new BundleRequest(bundle.ToResourceElement()), default);

            JObject statistics = JObject.Parse(logger.Messages.Single(m => m.Contains("\"bundleStatistics\"", StringComparison.Ordinal)));

            JToken largeEntry = Assert.Single(statistics["resourceSize"]["large"]);
            Assert.Equal(0, largeEntry["index"].Value<int>());
            Assert.Equal("Patient", largeEntry["resourceType"].Value<string>());
            Assert.Equal(serializedLargeEntryBytes, largeEntry["resourceBytes"].Value<long>());
            Assert.Equal(1, statistics["resourceSize"]["over5MiB"].Value<int>());

            JToken heavyEntry = Assert.Single(statistics["searchIndex"]["heavy"]);
            Assert.Equal(1, heavyEntry["index"].Value<int>());
            Assert.Equal(150, heavyEntry["indexValues"].Value<int>());

            Assert.Equal(JTokenType.Null, statistics["bundleRequestBodyBytes"].Type);
        }

        [Theory]
        [InlineData(1, true)] // The bundle ran past the limit before the cancellation: the service is too slow.
        [InlineData(100, false)] // The client cancelled before the limit: a customer error.
        public async Task GivenASequentialBatch_WhenAShortEntryIsCancelled_ThenTheBundleElapsedTimeClassifiesTheTimeout(int maxExecutionTimeInSeconds, bool expectServiceTimeout)
        {
            _bundleConfiguration.BatchDefaultProcessingLogic = BundleProcessingLogic.Sequential;
            _bundleConfiguration.MaxExecutionTimeInSeconds = maxExecutionTimeInSeconds;

            using var cancellationTokenSource = new CancellationTokenSource();
            int requestNumber = 0;

            _router.When(r => r.RouteAsync(Arg.Any<RouteContext>()))
                .Do(callInfo =>
                {
                    callInfo.Arg<RouteContext>().Handler = async context =>
                    {
                        if (Interlocked.Increment(ref requestNumber) == 1)
                        {
                            // The first entry is slow, so the bundle (not the second entry) runs past the limit.
                            await Task.Delay(TimeSpan.FromMilliseconds(1100));
                            context.Response.StatusCode = 200;
                            return;
                        }

                        // The second entry is short and is cancelled.
                        await cancellationTokenSource.CancelAsync();
                        await WriteOperationOutcomeAsync(context, StatusCodes.Status408RequestTimeout, OperationOutcome.IssueType.Timeout, "The operation was canceled.");
                    };
                });

            JObject statistics = await RunBatchAndGetStatisticsAsync(numberOfEntries: 2, cancellationTokenSource.Token);

            Assert.Equal(1, statistics["success"].Value<int>());
            Assert.Equal(expectServiceTimeout ? 1 : 0, statistics["errors"].Value<int>());
            Assert.Equal(expectServiceTimeout ? 1 : 0, statistics["serviceTimeouts"].Value<int>());
            Assert.Equal(expectServiceTimeout ? 0 : 1, statistics["customerErrors"].Value<int>());
            Assert.Equal(expectServiceTimeout ? 0 : 1, statistics["clientCancellations"].Value<int>());
        }

        [Theory]
        [InlineData(BundleProcessingLogic.Sequential)]
        [InlineData(BundleProcessingLogic.Parallel)]
        public async Task GivenABatch_WhenAnEntryIsCancelledWhileTheServiceIsStopping_ThenItIsCountedAsAServiceTimeout(BundleProcessingLogic processingLogic)
        {
            _bundleConfiguration.BatchDefaultProcessingLogic = processingLogic;
            _bundleConfiguration.SupportsBundleOrchestrator = true;

            using var applicationStopping = new CancellationTokenSource();
            await applicationStopping.CancelAsync();
            _hostApplicationLifetime.ApplicationStopping.Returns(applicationStopping.Token);

            using var cancellationTokenSource = new CancellationTokenSource();

            _router.When(r => r.RouteAsync(Arg.Any<RouteContext>()))
                .Do(callInfo =>
                {
                    callInfo.Arg<RouteContext>().Handler = async context =>
                    {
                        // Shutdown aborts the request well before the max execution time.
                        await cancellationTokenSource.CancelAsync();
                        await WriteOperationOutcomeAsync(context, StatusCodes.Status408RequestTimeout, OperationOutcome.IssueType.Timeout, "The operation was canceled.");
                    };
                });

            JObject statistics = await RunBatchAndGetStatisticsAsync(numberOfEntries: 1, cancellationTokenSource.Token);

            Assert.Equal(1, statistics["errors"].Value<int>());
            Assert.Equal(1, statistics["serviceTimeouts"].Value<int>());
            Assert.Equal(0, statistics["customerErrors"].Value<int>());
            Assert.Equal(0, statistics["clientCancellations"].Value<int>());
        }

        [Fact]
        public async Task GivenAParallelTransaction_WhenASiblingFailsInternally_ThenCancelledEntriesAreCountedAsServiceTimeouts()
        {
            const int numberOfEntries = 2;
            bool? siblingCancelled = null;

            _bundleConfiguration.TransactionDefaultProcessingLogic = BundleProcessingLogic.Parallel;
            _bundleConfiguration.SupportsBundleOrchestrator = true;

            Hl7.Fhir.Model.Bundle bundle = CreateTransactionBundle("/Patient", "/Patient");

            int runningEntries = 0;
            var allEntriesRunning = new System.Threading.Tasks.TaskCompletionSource(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);

            _router.When(r => r.RouteAsync(Arg.Any<RouteContext>()))
                .Do(callInfo =>
                {
                    callInfo.Arg<RouteContext>().Handler = async context =>
                    {
                        if (Interlocked.Increment(ref runningEntries) == 1)
                        {
                            // The first entry fails inside the service once its sibling is running, which cancels the sibling.
                            await allEntriesRunning.Task.WaitAsync(TimeSpan.FromSeconds(30));
                            await WriteOperationOutcomeAsync(context, StatusCodes.Status500InternalServerError, OperationOutcome.IssueType.Exception, "Internal failure.");
                            return;
                        }

                        allEntriesRunning.TrySetResult();
                        siblingCancelled = await WaitForCancellationAndReturnRequestTimeoutAsync(context);
                    };
                });

            var logger = new CapturingLogger();
            BundleHandler bundleHandler = CreateBundleHandler(logger);

            await Assert.ThrowsAsync<FhirTransactionFailedException>(() => bundleHandler.HandleAsync(new BundleRequest(bundle.ToResourceElement()), default));

            // The sibling must be cancelled by the service after the failure, not time out on its own.
            Assert.True(siblingCancelled, "The sibling entry did not observe the service-initiated cancellation.");

            JObject statistics = JObject.Parse(logger.Messages.Single(m => m.Contains("\"bundleStatistics\"", StringComparison.Ordinal)));
            Assert.Equal(numberOfEntries, statistics["errors"].Value<int>());
            Assert.Equal(1, statistics["serviceTimeouts"].Value<int>());
            Assert.Equal(0, statistics["customerErrors"].Value<int>());
            Assert.Equal(0, statistics["clientCancellations"].Value<int>());
        }

        private async System.Threading.Tasks.Task<JObject> RunBatchAndGetStatisticsAsync(int numberOfEntries, CancellationToken cancellationToken)
        {
            var bundle = new Hl7.Fhir.Model.Bundle { Type = BundleType.Batch };
            for (int i = 0; i < numberOfEntries; i++)
            {
                bundle.Entry.Add(new EntryComponent
                {
                    Request = new RequestComponent { Method = HTTPVerb.PUT, Url = $"/Patient/{i}" },
                    Resource = new Patient { Id = i.ToString(CultureInfo.InvariantCulture) },
                });
            }

            var logger = new CapturingLogger();
            BundleHandler bundleHandler = CreateBundleHandler(logger);

            try
            {
                await bundleHandler.HandleAsync(new BundleRequest(bundle.ToResourceElement()), cancellationToken);
            }
            catch (OperationCanceledException)
            {
                // The bundle may observe the cancellation after the entries are registered; statistics are still logged.
            }

            return JObject.Parse(logger.Messages.Single(m => m.Contains("\"bundleStatistics\"", StringComparison.Ordinal)));
        }

#if !Stu3
        [Fact]
        public async Task GivenABinaryJsonPatchEntry_WhenProcessed_ThenResourceSizeIsTheBase64EncodedDataSize()
        {
            const int decodedPatchSize = (int)(4.5 * 1024 * 1024);

            var bundle = new Hl7.Fhir.Model.Bundle
            {
                Type = BundleType.Batch,
                Entry = new List<EntryComponent>
                {
                    new EntryComponent
                    {
                        Request = new RequestComponent { Method = HTTPVerb.PATCH, Url = "/Patient/123" },
                        Resource = new Binary { ContentType = "application/json-patch+json", Data = new byte[decodedPatchSize] },
                    },
                },
            };

            _router.When(r => r.RouteAsync(Arg.Any<RouteContext>()))
                .Do(RouteAsyncFunction);

            var logger = new CapturingLogger();
            BundleHandler bundleHandler = CreateBundleHandler(logger);

            await bundleHandler.HandleAsync(new BundleRequest(bundle.ToResourceElement()), default);

            JObject statistics = JObject.Parse(logger.Messages.Single(m => m.Contains("\"bundleStatistics\"", StringComparison.Ordinal)));
            JToken largeEntry = Assert.Single(statistics["resourceSize"]["large"]);
            Assert.Equal("Binary", largeEntry["resourceType"].Value<string>());
            Assert.Equal(Convert.ToBase64String(new byte[decodedPatchSize]).Length, largeEntry["resourceBytes"].Value<long>());
        }

        [Fact]
        public async Task GivenAPatchEntry_WhenProcessed_ThenSearchIndexValuesAreAttributedToThePatchedResourceType()
        {
            var bundle = new Hl7.Fhir.Model.Bundle
            {
                Type = BundleType.Batch,
                Entry = new List<EntryComponent>
                {
                    new EntryComponent
                    {
                        Request = new RequestComponent { Method = HTTPVerb.PATCH, Url = "/Observation/123" },
                        Resource = new Binary { ContentType = "application/json-patch+json", Data = Encoding.UTF8.GetBytes("[]") },
                    },
                },
            };

            _router.When(r => r.RouteAsync(Arg.Any<RouteContext>()))
                .Do(callInfo =>
                {
                    RouteContext routeContext = callInfo.Arg<RouteContext>();
                    routeContext.RouteData.Values[KnownActionParameterNames.ResourceType] = "Observation";
                    routeContext.Handler = context =>
                    {
                        _fhirRequestContextAccessor.RequestContext.Properties[ResourceWrapperFactory.SearchIndexValuesPropertyName] = 150;
                        context.Response.StatusCode = 200;
                        return Task.CompletedTask;
                    };
                });

            var logger = new CapturingLogger();
            BundleHandler bundleHandler = CreateBundleHandler(logger);

            await bundleHandler.HandleAsync(new BundleRequest(bundle.ToResourceElement()), default);

            JObject statistics = JObject.Parse(logger.Messages.Single(m => m.Contains("\"bundleStatistics\"", StringComparison.Ordinal)));
            JToken heavyEntry = Assert.Single(statistics["searchIndex"]["heavy"]);
            Assert.Equal("Observation", heavyEntry["resourceType"].Value<string>());
        }
#endif

        [Theory]
        [InlineData(BundleProcessingLogic.Sequential)]
        [InlineData(BundleProcessingLogic.Parallel)]
        public async Task GivenAnEntryThrottledAfterIndexing_WhenCancelledDuringRetryDelay_ThenSearchIndexValuesAreLoggedOnce(BundleProcessingLogic processingLogic)
        {
            _bundleConfiguration.BatchDefaultProcessingLogic = processingLogic;
            _bundleConfiguration.SupportsBundleOrchestrator = true;
            _fhirRequestContext.ResponseHeaders.Add("retry-after", "3");

            var bundle = new Hl7.Fhir.Model.Bundle
            {
                Type = BundleType.Batch,
                Entry = new List<EntryComponent>
                {
                    new EntryComponent
                    {
                        Request = new RequestComponent { Method = HTTPVerb.PUT, Url = "/Patient/123" },
                        Resource = new Patient { Id = "123" },
                    },
                },
            };

            _router.When(r => r.RouteAsync(Arg.Any<RouteContext>()))
                .Do(callInfo =>
                {
                    callInfo.Arg<RouteContext>().Handler = context =>
                    {
                        _fhirRequestContextAccessor.RequestContext.Properties[ResourceWrapperFactory.SearchIndexValuesPropertyName] = 150;
                        context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                        return Task.CompletedTask;
                    };
                });

            var logger = new CapturingLogger();
            BundleHandler bundleHandler = CreateBundleHandler(logger);
            using var tokenSource = new CancellationTokenSource(TimeSpan.FromSeconds(1));

            await bundleHandler.HandleAsync(new BundleRequest(bundle.ToResourceElement()), tokenSource.Token);

            JObject statistics = JObject.Parse(logger.Messages.Single(m => m.Contains("\"bundleStatistics\"", StringComparison.Ordinal)));
            Assert.Equal(1, statistics["searchIndex"]["over100"].Value<int>());
            JToken heavyEntry = Assert.Single(statistics["searchIndex"]["heavy"]);
            Assert.Equal(150, heavyEntry["indexValues"].Value<int>());
        }

        [Fact]
        public async Task GivenABundleRequestWithContentLength_WhenProcessed_ThenBundleRequestBodyBytesUsesContentLength()
        {
            _httpContext.Request.ContentLength = 4242;

            var bundle = new Hl7.Fhir.Model.Bundle
            {
                Type = BundleType.Batch,
                Entry = new List<EntryComponent>
                {
                    new EntryComponent
                    {
                        Request = new RequestComponent { Method = HTTPVerb.PUT, Url = "/Patient/123" },
                        Resource = new Patient { Id = "123" },
                    },
                },
            };

            _router.When(r => r.RouteAsync(Arg.Any<RouteContext>()))
                .Do(RouteAsyncFunction);

            var logger = new CapturingLogger();
            BundleHandler bundleHandler = CreateBundleHandler(logger);

            await bundleHandler.HandleAsync(new BundleRequest(bundle.ToResourceElement()), default);

            JObject statistics = JObject.Parse(logger.Messages.Single(m => m.Contains("\"bundleStatistics\"", StringComparison.Ordinal)));
            Assert.Equal(4242, statistics["bundleRequestBodyBytes"].Value<long>());
        }

        [Theory]
        [InlineData(BundleType.Batch, true)]
        [InlineData(BundleType.Transaction, true)]
        [InlineData(BundleType.Batch, false)]
        [InlineData(BundleType.Transaction, false)]
        public async Task GivenAParallelBundle_WhenConditionalOperationsReachTheGroupSize_ThenThrottlingRespectsTheEnabledFlag(BundleType bundleType, bool isThrottlingEnabled)
        {
            Assert.True(_bundleConfiguration.IsConditionalOperationThrottlingEnabled);
            _bundleConfiguration.SupportsBundleOrchestrator = true;
            _bundleConfiguration.BatchDefaultProcessingLogic = BundleProcessingLogic.Parallel;
            _bundleConfiguration.TransactionDefaultProcessingLogic = BundleProcessingLogic.Parallel;
            _bundleConfiguration.IsConditionalOperationThrottlingEnabled = isThrottlingEnabled;
            _bundleConfiguration.ConditionalOperationGroupSize = 2;
            _bundleConfiguration.ConditionalOperationGroupDelayInMilliseconds = isThrottlingEnabled ? 100 : 5000;
            var dispatchTimes = new List<long>();
            var stopwatch = Stopwatch.StartNew();
            var bundle = new Hl7.Fhir.Model.Bundle
            {
                Type = bundleType,
                Entry = Enumerable.Range(0, 4)
                    .Select(index => new EntryComponent
                    {
                        Resource = new Patient(),
                        Request = new RequestComponent
                        {
                            Method = HTTPVerb.POST,
                            Url = "Patient",
                            IfNoneExist = index == 1 || index == 2 ? $"identifier={index}" : null,
                        },
                    })
                    .ToList(),
            };
            _router.When(router => router.RouteAsync(Arg.Any<RouteContext>())).Do(info =>
            {
                info.Arg<RouteContext>().Handler = context =>
                {
                    dispatchTimes.Add(stopwatch.ElapsedMilliseconds);
                    context.Response.StatusCode = StatusCodes.Status200OK;
                    return Task.CompletedTask;
                };
            });

            var bundleHandler = CreateBundleHandler();
            BundleResponse response = await bundleHandler.HandleAsync(new BundleRequest(bundle.ToResourceElement()), CancellationToken.None);

            Assert.Equal(BundleProcessingLogic.Parallel, response.Info.ProcessingLogic);
            Assert.Equal(4, dispatchTimes.Count);
            long dispatchInterval = dispatchTimes[3] - dispatchTimes[2];
            if (isThrottlingEnabled)
            {
                Assert.True(dispatchInterval >= _bundleConfiguration.ConditionalOperationGroupDelayInMilliseconds);
            }
            else
            {
                Assert.True(dispatchInterval < _bundleConfiguration.ConditionalOperationGroupDelayInMilliseconds);
            }

            Assert.All(response.Bundle.ToPoco<Hl7.Fhir.Model.Bundle>().Entry, entry => Assert.Equal("200", entry.Response.Status));
        }

        [Theory]
        [InlineData(BundleProcessingLogic.Sequential, HTTPVerb.POST)]
        [InlineData(BundleProcessingLogic.Sequential, HTTPVerb.PUT)]
        [InlineData(BundleProcessingLogic.Parallel, HTTPVerb.POST)]
        [InlineData(BundleProcessingLogic.Parallel, HTTPVerb.PUT)]
        public async Task GivenConflictingOuterBundleContext_WhenProcessingEntries_ThenEachEntryHasIsolatedServerContext(BundleProcessingLogic processingLogic, HTTPVerb httpVerb)
        {
            _bundleConfiguration.SupportsBundleOrchestrator = true;
            _bundleConfiguration.BatchDefaultProcessingLogic = processingLogic;
            const string contextKey = BundleOrchestratorNamingConventions.HttpBundleInnerRequestExecutionContext;
            const string forgedHeader = "{\"HttpVerb\":\"DELETE\"}";
            _httpContext.Request.Headers[contextKey] = forgedHeader;
            _fhirRequestContext.RequestHeaders[contextKey] = forgedHeader;
            var outerBundleContext = new BundleResourceContext(BundleType.Batch, processingLogic, HTTPVerb.DELETE, null, Guid.NewGuid());
            _fhirRequestContext.Properties[contextKey] = outerBundleContext;
            var capturedContexts = new ConcurrentBag<IFhirRequestContext>();
            var bundle = new Hl7.Fhir.Model.Bundle
            {
                Type = BundleType.Batch,
                Entry = new List<EntryComponent>
                {
                    new EntryComponent { Resource = new Patient { Id = "first" }, Request = new RequestComponent { Method = httpVerb, Url = "Patient/first" } },
                    new EntryComponent { Resource = new Patient { Id = "second" }, Request = new RequestComponent { Method = httpVerb, Url = "Patient/second" } },
                },
            };
            _router.When(router => router.RouteAsync(Arg.Any<RouteContext>())).Do(info =>
            {
                info.Arg<RouteContext>().Handler = async context =>
                {
                    var innerContext = _fhirRequestContextAccessor.RequestContext;
                    capturedContexts.Add(innerContext);
                    await Task.Yield();
                    Assert.Same(innerContext, _fhirRequestContextAccessor.RequestContext);
                    context.Response.StatusCode = StatusCodes.Status200OK;
                };
            });

            var response = await _bundleHandler.HandleAsync(new BundleRequest(bundle.ToResourceElement()), CancellationToken.None);

            Assert.Equal(processingLogic, response.Info.ProcessingLogic);
            Assert.Equal(2, capturedContexts.Count);
            Assert.All(response.Bundle.ToPoco<Hl7.Fhir.Model.Bundle>().Entry, entry => Assert.Equal("200", entry.Response.Status));
            var contexts = capturedContexts.ToArray();
            Assert.NotSame(contexts[0], contexts[1]);
            Assert.NotSame(contexts[0].Properties, contexts[1].Properties);
            Assert.NotSame(contexts[0].Properties[contextKey], contexts[1].Properties[contextKey]);
            Assert.All(contexts, context =>
            {
                Assert.NotSame(_fhirRequestContext, context);
                Assert.NotSame(_fhirRequestContext.Properties, context.Properties);
                var bundleContext = Assert.IsType<BundleResourceContext>(context.Properties[contextKey]);
                Assert.NotSame(outerBundleContext, bundleContext);
                Assert.Equal(httpVerb, bundleContext.HttpVerb);
                Assert.Equal(processingLogic, bundleContext.ProcessingLogic);
                Assert.Equal(BundleType.Batch, bundleContext.BundleType);
            });

            Assert.Same(outerBundleContext, _fhirRequestContext.Properties[contextKey]);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("create")]
        [InlineData("upsert")]
        public async Task GivenAConditionalUpdateNoMatchHeaderOnTheBundle_WhenProcessingEntries_ThenEachEntryInheritsIt(string headerValue)
        {
            if (headerValue != null)
            {
                _fhirRequestContext.RequestHeaders[KnownHeaders.ConditionalUpdateNoMatch] = headerValue;
            }

            var capturedHeaders = new ConcurrentBag<StringValues>();
            var bundle = new Hl7.Fhir.Model.Bundle
            {
                Type = BundleType.Batch,
                Entry = new List<EntryComponent>
                {
                    new EntryComponent { Resource = new Patient { Id = "first" }, Request = new RequestComponent { Method = HTTPVerb.PUT, Url = "Patient?_id=first&_lastUpdated=le2020-01-01" } },
                    new EntryComponent { Resource = new Patient { Id = "second" }, Request = new RequestComponent { Method = HTTPVerb.PUT, Url = "Patient?_id=second&_lastUpdated=le2020-01-01" } },
                },
            };
            _router.When(router => router.RouteAsync(Arg.Any<RouteContext>())).Do(info =>
            {
                info.Arg<RouteContext>().Handler = context =>
                {
                    capturedHeaders.Add(context.Request.Headers[KnownHeaders.ConditionalUpdateNoMatch]);
                    context.Response.StatusCode = StatusCodes.Status200OK;
                    return Task.CompletedTask;
                };
            });

            await _bundleHandler.HandleAsync(new BundleRequest(bundle.ToResourceElement()), CancellationToken.None);

            Assert.Equal(2, capturedHeaders.Count);
            Assert.All(capturedHeaders, value => Assert.Equal(headerValue, (string)value));
        }

        private static BundleRequest CreateBundleRequest(int entryCount)
        {
            var bundle = new Hl7.Fhir.Model.Bundle
            {
                Type = BundleType.Batch,
                Entry = Enumerable.Range(0, entryCount)
                    .Select(_ => new EntryComponent())
                    .ToList(),
            };

            return new BundleRequest(bundle.ToResourceElement());
        }

        private static Hl7.Fhir.Model.Bundle CreateTransactionBundle(params string[] urls)
        {
            return new Hl7.Fhir.Model.Bundle
            {
                Type = BundleType.Transaction,
                Entry = urls
                    .Select(url => new EntryComponent
                    {
                        Request = new RequestComponent { Method = HTTPVerb.POST, Url = url },
                        Resource = url.Contains("Observation", StringComparison.Ordinal) ? new Observation() : new Patient(),
                    })
                    .ToList(),
            };
        }

        private static async System.Threading.Tasks.Task<bool> WaitForCancellationAndReturnRequestTimeoutAsync(HttpContext context)
        {
            bool cancellationObserved;

            try
            {
                // Bounded wait, so a missing cancellation fails the test instead of hanging it.
                await Task.Delay(TimeSpan.FromSeconds(30), context.RequestAborted);
                cancellationObserved = false;
            }
            catch (OperationCanceledException)
            {
                cancellationObserved = context.RequestAborted.IsCancellationRequested;
            }

            await WriteOperationOutcomeAsync(context, StatusCodes.Status408RequestTimeout, OperationOutcome.IssueType.Timeout, "The operation was canceled.");

            // Callers assert on this value: a 408 written after the delay expired must not count as observed cancellation.
            return cancellationObserved;
        }

        private static async Task WriteOperationOutcomeAsync(HttpContext context, int statusCode, OperationOutcome.IssueType issueType, string diagnostics)
        {
            context.Response.StatusCode = statusCode;

            var outcome = new OperationOutcome
            {
                Issue = new List<OperationOutcome.IssueComponent>
                {
                    new OperationOutcome.IssueComponent
                    {
                        Severity = OperationOutcome.IssueSeverity.Error,
                        Code = issueType,
                        Diagnostics = diagnostics,
                    },
                },
            };

            byte[] bytes = Encoding.UTF8.GetBytes(new FhirJsonSerializer().SerializeToString(outcome));
            await context.Response.Body.WriteAsync(bytes, 0, bytes.Length);
        }

        private void RouteAsyncFunction(CallInfo callInfo)
        {
            var routeContext = callInfo.Arg<RouteContext>();
            routeContext.Handler = context =>
            {
                switch (context.Request.Method)
                {
                    case "GET":
                        context.Response.StatusCode = 403;
                        break;
                    case "POST":
                        context.Response.StatusCode = 404;
                        break;
                    default:
                        context.Response.StatusCode = 200;
                        break;
                }

                return Task.CompletedTask;
            };
        }

        private void ConfigureFeatures(IFeatureCollection featureCollection)
        {
            var httpAuthenticationFeature = Substitute.For<IHttpAuthenticationFeature>();

            var routingFeature = Substitute.For<IRoutingFeature>();
            var routeData = new RouteData();
            routeData.Routers.Add(_router);
            routingFeature.RouteData.Returns(routeData);

            featureCollection.Set(httpAuthenticationFeature);
            featureCollection.Set(routingFeature);
        }

        private BundleHandler CreateBundleHandler(ILogger<BundleHandler> logger = null, IAuthorizationService<DataActions> authorizationService = null, ISearchService searchService = null)
        {
            authorizationService ??= DisabledFhirAuthorizationService.Instance;

            var fhirRuntimeConfiguration = new AzureHealthDataServicesRuntimeConfiguration();

            IHttpContextAccessor httpContextAccessor = Substitute.For<IHttpContextAccessor>();

            var fhirJsonSerializer = new FhirJsonSerializer();
            var fhirJsonParser = new FhirJsonParser();

            var loggerResourceReferenceResolver = Substitute.For<ILogger<ResourceReferenceResolver>>();

            searchService ??= Substitute.For<ISearchService>();
            var resourceReferenceResolver = new ResourceReferenceResolver(searchService, new QueryStringParser(), authorizationService, _fhirRequestContextAccessor, loggerResourceReferenceResolver);

            var transactionBundleValidatorLogger = Substitute.For<ILogger<TransactionBundleValidator>>();
            var transactionBundleValidator = new TransactionBundleValidator(resourceReferenceResolver, transactionBundleValidatorLogger);

            var bundleHttpContextAccessor = new BundleHttpContextAccessor();

            var bundleOptions = Substitute.For<IOptions<BundleConfiguration>>();
            bundleOptions.Value.Returns(_bundleConfiguration);

            var bundleOrchestratorLogger = Substitute.For<ILogger<BundleOrchestrator>>();
            var bundleOrchestrator = new BundleOrchestrator(bundleOptions, bundleOrchestratorLogger);

            ConfigureFeatures(_httpContext.Features);
            httpContextAccessor.HttpContext.Returns(_httpContext);

            var resourceIdProvider = new ResourceIdProvider();

            IAuditEventTypeMapping auditEventTypeMapping = Substitute.For<IAuditEventTypeMapping>();

            return new BundleHandler(
                fhirRuntimeConfiguration,
                httpContextAccessor,
                _fhirRequestContextAccessor,
                fhirJsonSerializer,
                fhirJsonParser,
                _transactionHandler,
                bundleHttpContextAccessor,
                bundleOrchestrator,
                resourceIdProvider,
                transactionBundleValidator,
                resourceReferenceResolver,
                auditEventTypeMapping,
                bundleOptions,
                Options.Create(new CoreFeatureConfiguration()),
                authorizationService,
                _profilesResolver,
                Substitute.For<IModelInfoProvider>(),
                Substitute.For<ISearchParameterOperations>(),
                _mediator,
                _router,
                _bundleMetricHandler,
                _hostApplicationLifetime,
                logger ?? NullLogger<BundleHandler>.Instance);
        }

        private sealed class CapturingLogger : ILogger<BundleHandler>
        {
            public ConcurrentQueue<string> Messages { get; } = new ConcurrentQueue<string>();

            public IDisposable BeginScope<TState>(TState state) => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
            {
                Messages.Enqueue(formatter(state, exception));
            }
        }
    }
}
