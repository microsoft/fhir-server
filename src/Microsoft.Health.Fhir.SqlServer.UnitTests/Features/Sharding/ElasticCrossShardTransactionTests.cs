// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Threading;
using System.Threading.Tasks;
using System.Transactions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Health.Abstractions.Exceptions;
using Microsoft.Health.Fhir.SqlServer.Features.Sharding;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Sharding
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Sharding)]
    public class ElasticCrossShardTransactionTests
    {
        [Fact]
        public void GivenATransactionThatWasNotPromoted_WhenCheckedAfterASecondEnlistment_ThenItFails()
        {
            using var transaction = new CommittableTransaction();

            Assert.Throws<TransactionFailedException>(
                () => ElasticCrossShardTransaction.EnsurePromoted(transaction, 1, NullLogger.Instance));
        }

        [Fact]
        public async Task GivenACommitWhoseOutcomeIsInDoubt_WhenCommitted_ThenTheClientIsToldTheOutcomeIsUnknown()
        {
            using var transaction = new CommittableTransaction();
            transaction.EnlistDurable(Guid.NewGuid(), new InDoubtEnlistment(), EnlistmentOptions.None);

            TransactionFailedException ex = await Assert.ThrowsAsync<TransactionFailedException>(
                () => ElasticCrossShardTransaction.CommitAsync(transaction, NullLogger.Instance));

            Assert.Equal(ElasticCrossShardTransaction.OutcomeUnknownMessage, ex.Message);
        }

        [Fact]
        public void GivenWorkRegisteredForTheEnd_WhenTheTransactionIsDisposed_ThenEachActionRunsOnceEvenIfAnotherThrows()
        {
            var transaction = new ElasticCrossShardTransaction(_ => throw new InvalidOperationException(), TimeSpan.FromSeconds(30), NullLogger.Instance);
            int ran = 0;
            transaction.OnEnded(() => throw new InvalidOperationException("boom"));
            transaction.OnEnded(() => ran++);

            transaction.Dispose();
            transaction.Dispose();

            Assert.Equal(1, ran);
        }

        [Fact]
        public async Task GivenSeveralCommittedActions_WhenOneFails_ThenTheOthersStillRun()
        {
            using var transaction = new ElasticCrossShardTransaction(_ => throw new InvalidOperationException(), TimeSpan.FromSeconds(30), NullLogger.Instance);
            int ran = 0;
            transaction.OnCommitted(_ => throw new InvalidOperationException("boom"));
            for (int i = 0; i < 10; i++)
            {
                transaction.OnCommitted(_ =>
                {
                    Interlocked.Increment(ref ran);
                    return Task.CompletedTask;
                });
            }

            await transaction.RunCommittedActionsAsync(CancellationToken.None);
            await transaction.RunCommittedActionsAsync(CancellationToken.None);

            Assert.Equal(10, ran);
        }

        private sealed class InDoubtEnlistment : ISinglePhaseNotification
        {
            public void SinglePhaseCommit(SinglePhaseEnlistment singlePhaseEnlistment) => singlePhaseEnlistment.InDoubt();

            public void Prepare(PreparingEnlistment preparingEnlistment) => preparingEnlistment.Prepared();

            public void Commit(Enlistment enlistment) => enlistment.Done();

            public void Rollback(Enlistment enlistment) => enlistment.Done();

            public void InDoubt(Enlistment enlistment) => enlistment.Done();
        }
    }
}
