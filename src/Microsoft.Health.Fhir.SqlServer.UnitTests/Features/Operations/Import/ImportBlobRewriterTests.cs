// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Azure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Health.Fhir.Core.Features.Operations;
using Microsoft.Health.Fhir.Core.Features.Operations.Import;
using Microsoft.Health.Fhir.SqlServer.Features.Operations.Import;
using Newtonsoft.Json.Linq;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Operations.Import
{
    public class ImportBlobRewriterTests
    {
        [Fact]
        public async Task GivenMultipleSuffixes_WhenRewritten_ThenOneReadProducesCommittedCopies()
        {
            var store = Substitute.For<IIntegrationDataStoreClient>();
            const string input = "{\"resourceType\":\"Observation\",\"id\":\"obs\",\"subject\":{\"reference\":\"Patient/p\"},\"focus\":[{\"reference\":\"https://other.example/Patient/p\"}]}\n{\"resourceType\":\"Patient\",\"id\":\"p\"}\n";
            var definition = CreateDefinition();
            definition.BytesToRead = 1;
            var staged = new Dictionary<Uri, string>();
            var committed = new Dictionary<Uri, string>();
            store.PrepareResourceAsync("big-data", Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(call => new Uri("https://storage.example/big-data/" + call.ArgAt<string>(1)));
            store.GetPropertiesAsync(Arg.Any<Uri>(), Arg.Any<CancellationToken>())
                .Returns(new Dictionary<string, object> { [IntegrationDataStoreClientConstants.BlobPropertyLength] = (long)Encoding.UTF8.GetByteCount(input) });
            store.DownloadResourceAsync(Arg.Any<Uri>(), 0, Arg.Any<CancellationToken>())
                .Returns(_ => new MemoryStream(Encoding.UTF8.GetBytes(input)));
            store.UploadBlockAsync(Arg.Any<Uri>(), Arg.Any<Stream>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var uri = call.ArgAt<Uri>(0);
                    using var reader = new StreamReader(call.ArgAt<Stream>(1), Encoding.UTF8, leaveOpen: true);
                    staged[uri] = reader.ReadToEnd();
                    return Task.CompletedTask;
                });
            store.CommitAsync(Arg.Any<Uri>(), Arg.Any<string[]>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    Uri uri = call.ArgAt<Uri>(0);
                    committed[uri] = staged[uri];
                    return Task.CompletedTask;
                });

            var result = await ImportBlobRewriter.RewriteAsync(store, definition, NullLogger.Instance, CancellationToken.None);

            Assert.Equal(6, result.SucceededResources);
            Assert.Equal(Encoding.UTF8.GetByteCount(input), result.ProcessedBytes);
            Assert.Equal(3, committed.Count);
            foreach (int suffix in definition.ResourceIdSuffixes)
            {
                var uri = new Uri("https://storage.example/big-data/" + suffix + "/folder/input.ndjson");
                string[] lines = committed[uri].Split('\n', StringSplitOptions.RemoveEmptyEntries);
                Assert.Equal(2, lines.Length);
                JObject resource = JObject.Parse(lines[0]);
                Assert.Equal("obs-" + suffix, (string)resource["id"]);
                Assert.Equal("Patient/p-" + suffix, (string)resource["subject"]["reference"]);
                Assert.Equal("https://other.example/Patient/p", (string)resource["focus"][0]["reference"]);
                Assert.Equal("p-" + suffix, (string)JObject.Parse(lines[1])["id"]);
            }

            await store.Received(1).DownloadResourceAsync(new Uri(definition.ResourceLocation), 0, Arg.Any<CancellationToken>());
            await store.Received(3).CommitAsync(Arg.Any<Uri>(), Arg.Any<string[]>(), Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task GivenLargeInput_WhenRewritten_ThenStagesEightMiBBlocksWithoutLosingData()
        {
            var store = Substitute.For<IIntegrationDataStoreClient>();
            string record = "{\"resourceType\":\"Patient\",\"id\":\"p\",\"text\":\"" + new string('x', 4 * 1024 * 1024) + "\"}\n";
            string input = record + record + record;
            var definition = CreateDefinition();
            definition.ResourceIdSuffixes = new[] { 0 };
            var staged = new List<string>();
            string[] committedBlocks = null;
            store.PrepareResourceAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(call => new Uri("https://storage.example/big-data/" + call.ArgAt<string>(1)));
            store.GetPropertiesAsync(Arg.Any<Uri>(), Arg.Any<CancellationToken>())
                .Returns(new Dictionary<string, object> { [IntegrationDataStoreClientConstants.BlobPropertyLength] = (long)Encoding.UTF8.GetByteCount(input) });
            store.DownloadResourceAsync(Arg.Any<Uri>(), 0, Arg.Any<CancellationToken>())
                .Returns(_ => new MemoryStream(Encoding.UTF8.GetBytes(input)));
            store.UploadBlockAsync(Arg.Any<Uri>(), Arg.Any<Stream>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    using var reader = new StreamReader(call.ArgAt<Stream>(1), Encoding.UTF8, leaveOpen: true);
                    staged.Add(reader.ReadToEnd());
                    return Task.CompletedTask;
                });
            store.CommitAsync(Arg.Any<Uri>(), Arg.Any<string[]>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    committedBlocks = call.ArgAt<string[]>(1);
                    return Task.CompletedTask;
                });

            var result = await ImportBlobRewriter.RewriteAsync(store, definition, NullLogger.Instance, CancellationToken.None);

            Assert.Equal(3, result.SucceededResources);
            Assert.Equal(2, staged.Count);
            Assert.True(Encoding.UTF8.GetByteCount(staged[0]) >= 8 * 1024 * 1024);
            Assert.True(Encoding.UTF8.GetByteCount(staged[1]) < 8 * 1024 * 1024);
            Assert.Equal(input.Replace("\"id\":\"p\"", "\"id\":\"p-0\""), string.Concat(staged));
            Assert.Equal(2, committedBlocks.Length);
            Assert.NotEqual(committedBlocks[0], committedBlocks[1]);
        }

        [Fact]
        public async Task GivenMissingId_WhenRewritten_ThenNoCopyIsCommitted()
        {
            var store = Substitute.For<IIntegrationDataStoreClient>();
            store.PrepareResourceAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(call => new Uri("https://storage.example/big-data/" + call.ArgAt<string>(1)));
            store.GetPropertiesAsync(Arg.Any<Uri>(), Arg.Any<CancellationToken>())
                .Returns(new Dictionary<string, object> { [IntegrationDataStoreClientConstants.BlobPropertyLength] = 27L });
            store.DownloadResourceAsync(Arg.Any<Uri>(), 0, Arg.Any<CancellationToken>())
                .Returns(_ => new MemoryStream(Encoding.UTF8.GetBytes("{\"resourceType\":\"Patient\"}\n")));

            await Assert.ThrowsAsync<FormatException>(() => ImportBlobRewriter.RewriteAsync(store, CreateDefinition(), NullLogger.Instance, CancellationToken.None));

            await store.DidNotReceiveWithAnyArgs().CommitAsync(default, default, default);
        }

        [Fact]
        public async Task GivenTransientCommitFailure_WhenRetried_ThenAllCopiesAreCommitted()
        {
            var store = Substitute.For<IIntegrationDataStoreClient>();
            store.PrepareResourceAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(call => new Uri("https://storage.example/big-data/" + call.ArgAt<string>(1)));
            store.GetPropertiesAsync(Arg.Any<Uri>(), Arg.Any<CancellationToken>())
                .Returns(new Dictionary<string, object> { [IntegrationDataStoreClientConstants.BlobPropertyLength] = 36L });
            store.DownloadResourceAsync(Arg.Any<Uri>(), 0, Arg.Any<CancellationToken>())
                .Returns(_ => new MemoryStream(Encoding.UTF8.GetBytes("{\"resourceType\":\"Patient\",\"id\":\"p\"}\n")));
            int commits = 0;
            store.CommitAsync(Arg.Any<Uri>(), Arg.Any<string[]>(), Arg.Any<CancellationToken>())
                .Returns(_ => ++commits == 1 ? Task.FromException(new RequestFailedException(503, "busy")) : Task.CompletedTask);

            var result = await ImportBlobRewriter.RewriteAsync(store, CreateDefinition(), NullLogger.Instance, CancellationToken.None);

            Assert.Equal(3, result.SucceededResources);
            Assert.Equal(4, commits);
            await store.Received(2).DownloadResourceAsync(Arg.Any<Uri>(), 0, Arg.Any<CancellationToken>());
        }

        private static ImportProcessingJobDefinition CreateDefinition() => new ImportProcessingJobDefinition
        {
            ResourceLocation = "https://storage.example/input/folder/input.ndjson",
            BaseUriString = "https://fhir.example/",
            RewriteContainerName = "big-data",
            ResourceIdSuffixes = new[] { 0, 1, 2 },
        };
    }
}
