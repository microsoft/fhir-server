// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Storage
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.DataSourceValidation)]
    public class RawResourceBlobWriterTests
    {
        [Fact]
        public async Task GivenResources_WhenWriting_ThenOffsetsAddressUtf8Lines()
        {
            var resources = new[] { "{\"id\":\"a\"}", "{\"id\":\"\u00e9\"}", "{\"id\":\"last\"}" };
            using var stream = new MemoryStream();

            var offsets = await RawResourceBlobWriter.WriteAsync(stream, resources, CancellationToken.None);

            Assert.Equal(new[] { 0, Encoding.UTF8.GetByteCount(resources[0] + Environment.NewLine), Encoding.UTF8.GetByteCount(resources[0] + Environment.NewLine + resources[1] + Environment.NewLine) }, offsets);
            foreach (var (resource, offset) in System.Linq.Enumerable.Zip(resources, offsets))
            {
                stream.Position = offset;
                using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
                Assert.Equal(resource, reader.ReadLine());
            }
        }

        [Theory]
        [InlineData("line\nline")]
        [InlineData("line\rline")]
        public async Task GivenALineBreak_WhenWriting_ThenTheResourceIsRejected(string resource)
        {
            using var stream = new MemoryStream();

            await Assert.ThrowsAsync<ArgumentException>(() => RawResourceBlobWriter.WriteAsync(stream, new[] { resource }, CancellationToken.None));
            Assert.Empty(stream.ToArray());
        }

        [Fact]
        public async Task GivenNoResources_WhenWriting_ThenNothingIsWritten()
        {
            using var stream = new MemoryStream();

            var offsets = await RawResourceBlobWriter.WriteAsync(stream, Array.Empty<string>(), CancellationToken.None);

            Assert.Empty(offsets);
            Assert.Empty(stream.ToArray());
        }
    }
}
