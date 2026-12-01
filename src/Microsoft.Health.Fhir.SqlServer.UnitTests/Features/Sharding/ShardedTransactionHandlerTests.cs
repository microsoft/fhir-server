// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Threading;
using System.Threading.Tasks;
using System.Transactions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Health.Abstractions.Exceptions;
using Microsoft.Health.Abstractions.Features.Transactions;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.SqlServer.Features.Sharding;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.SqlServer.Features.Storage;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Sharding
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Sharding)]
    public sealed class ShardedTransactionHandlerTests : IDisposable
    {
        private readonly TestMeterFactory _meterFactory = new();
        private readonly FakeCrossShardTransactionFactory _transactions = new();
        private readonly SqlTransactionHandler _catalogHandler = new();
        private readonly DefaultHttpContext _httpContext = new();
        private readonly ShardedTransactionHandler _handler;

        public ShardedTransactionHandlerTests()
        {
            IHttpContextAccessor accessor = Substitute.For<IHttpContextAccessor>();
            accessor.HttpContext.Returns(_httpContext);

            _handler = new ShardedTransactionHandler(
                _catalogHandler,
                _transactions,
                new ShardingResponseHeaders(accessor),
                new ShardingMetrics(_meterFactory),
                NullLogger<ShardedTransactionHandler>.Instance);
        }

        public void Dispose()
        {
            _handler.Dispose();
            _catalogHandler.Dispose();
            _meterFactory.Dispose();
        }

        [Fact]
        public async Task GivenAnOpenTransaction_WhenCompleted_ThenTheShardsCommitBeforeTheCommittedActionsRun()
        {
            bool committedFirst = false;
            ITransactionScope scope = _handler.BeginTransaction();
            FakeCrossShardTransaction transaction = Assert.Single(_transactions.Started);
            Assert.Same(transaction, _handler.Current);
            await transaction.GetConnectionAsync(0, CancellationToken.None);
            await transaction.GetConnectionAsync(2, CancellationToken.None);
            transaction.OnCommitted(_ =>
            {
                committedFirst = transaction.Committed;
                return Task.CompletedTask;
            });

            scope.Complete();
            scope.Dispose();

            Assert.True(committedFirst);
            Assert.False(transaction.RolledBack);
            Assert.True(transaction.Disposed);
            Assert.Null(_handler.Current);
            Assert.Null(_catalogHandler.SqlTransactionScope);
            Assert.Equal("0", _httpContext.Response.Headers[ShardingResponseHeaders.TransactionRetries].ToString());
            Assert.Equal("2", _httpContext.Response.Headers[ShardingResponseHeaders.TransactionShards].ToString());
        }

        [Fact]
        public void GivenAnOpenTransaction_WhenDisposedWithoutCompleting_ThenItRollsBackAndANewTransactionCanStart()
        {
            bool actionRan = false;
            ITransactionScope scope = _handler.BeginTransaction();
            FakeCrossShardTransaction transaction = _transactions.Started[0];
            transaction.OnCommitted(_ =>
            {
                actionRan = true;
                return Task.CompletedTask;
            });

            scope.Dispose();

            Assert.True(transaction.RolledBack);
            Assert.False(actionRan);
            Assert.Null(_handler.Current);

            using ITransactionScope next = _handler.BeginTransaction();
            Assert.Equal(2, _transactions.Started.Count);
        }

        [Fact]
        public void GivenAnOpenTransaction_WhenAnotherStarts_ThenItIsRejected()
        {
            using ITransactionScope scope = _handler.BeginTransaction();

            Assert.Throws<TransactionFailedException>(() => _handler.BeginTransaction());
        }

        [Fact]
        public void GivenACommitThatFails_WhenCompleted_ThenTheFailureSurfacesAndTheTransactionRollsBack()
        {
            _transactions.OnBegin = t => t.CommitException = new TransactionAbortedException("aborted");
            ITransactionScope scope = _handler.BeginTransaction();
            FakeCrossShardTransaction transaction = _transactions.Started[0];

            Assert.Throws<TransactionAbortedException>(() => scope.Complete());
            scope.Dispose();

            Assert.True(transaction.RolledBack);
            Assert.Null(_handler.Current);
            Assert.False(_httpContext.Response.Headers.ContainsKey(ShardingResponseHeaders.TransactionShards));
        }

        [Fact]
        public async Task GivenCatalogWritesOutsideTheCrossShardTransaction_WhenShardsWereAlsoWritten_ThenNothingCommits()
        {
            var transaction = new FakeCrossShardTransaction();
            ITransactionScope catalogScope = Substitute.For<ITransactionScope>();
            var scope = new ShardedTransactionScope(
                _handler,
                catalogScope,
                transaction,
                new ShardingResponseHeaders(Substitute.For<IHttpContextAccessor>()),
                new ShardingMetrics(_meterFactory),
                NullLogger<ShardedTransactionHandler>.Instance,
                () => true);
            await transaction.GetConnectionAsync(1, CancellationToken.None);

            Assert.Throws<BadRequestException>(() => scope.Complete());
            scope.Dispose();

            Assert.False(transaction.Committed);
            Assert.True(transaction.RolledBack);
            catalogScope.DidNotReceive().Complete();
            catalogScope.Received(1).Dispose();
        }
    }
}
