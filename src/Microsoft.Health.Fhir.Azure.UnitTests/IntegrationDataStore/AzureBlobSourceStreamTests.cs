// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Health.Fhir.Azure.IntegrationDataStore;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.Azure.UnitTests.IntegrationDataStore
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Operations)]
    public class AzureBlobSourceStreamTests
    {
        [Fact]
        public void GivenBlob_WhenReading_ThenOpensSdkStreamAtRequestedOffsetAndDisposesIt()
        {
            var client = Substitute.For<BlobClient>();
            var inner = new MemoryStream(Encoding.UTF8.GetBytes("0123456789"));
            using var cancellation = new CancellationTokenSource();
            client.OpenRead(Arg.Any<BlobOpenReadOptions>(), Arg.Any<CancellationToken>()).Returns(call =>
            {
                var options = call.ArgAt<BlobOpenReadOptions>(0);
                inner.Position = options.Position;
                return inner;
            });

            using (var stream = new AzureBlobSourceStream(() => Task.FromResult(client), 5, NullLogger.Instance, cancellation.Token))
            {
                var bytes = new byte[3];
                Assert.Equal(3, stream.Read(bytes, 0, bytes.Length));
                Assert.Equal("567", Encoding.UTF8.GetString(bytes));
                Assert.Equal(8, stream.Position);
            }

            client.Received(1).OpenRead(Arg.Is<BlobOpenReadOptions>(options => options.Position == 5 && options.Conditions == null), cancellation.Token);
            Assert.False(inner.CanRead);
        }

        [Fact]
        public void GivenCancelledToken_WhenReading_ThenDoesNotOpenBlob()
        {
            var client = Substitute.For<BlobClient>();
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            using var stream = new AzureBlobSourceStream(() => Task.FromResult(client), 0, NullLogger.Instance, cancellation.Token);

            Assert.Throws<OperationCanceledException>(() => stream.Read(new byte[1], 0, 1));
            client.DidNotReceiveWithAnyArgs().OpenRead(default(BlobOpenReadOptions), default);
        }

        [Fact]
        public void GivenDisposedStream_WhenReading_ThenThrows()
        {
            var client = Substitute.For<BlobClient>();
            var stream = new AzureBlobSourceStream(() => Task.FromResult(client), 0, NullLogger.Instance);
            stream.Dispose();

            Assert.Throws<ObjectDisposedException>(() => stream.Read(new byte[1], 0, 1));
            client.DidNotReceiveWithAnyArgs().OpenRead(default(BlobOpenReadOptions), default);
        }
    }
}
