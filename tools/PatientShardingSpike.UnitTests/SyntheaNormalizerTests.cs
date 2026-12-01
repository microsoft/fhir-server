// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Text;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Synthea;
using Xunit;

namespace Microsoft.Health.Internal.Fhir.PatientShardingSpike.UnitTests
{
    public class SyntheaNormalizerTests
    {
        private const string Json = """{"resourceType":"Practitioner","id":"dr","name":[{"text":"Dr. Ángela Jiménez"}]}""";

        [Fact]
        public void GivenALatin1Line_WhenEnsuringUtf8_ThenItIsReEncodedAsUtf8()
        {
            byte[] latin1 = Encoding.Latin1.GetBytes(Json);

            ReadOnlyMemory<byte> result = SyntheaNormalizer.EnsureUtf8(latin1, out bool transcoded);

            Assert.True(transcoded);
            Assert.Equal(Encoding.UTF8.GetBytes(Json), result.ToArray());
        }

        [Fact]
        public void GivenAValidUtf8Line_WhenEnsuringUtf8_ThenItIsReturnedUnchanged()
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(Json);

            ReadOnlyMemory<byte> result = SyntheaNormalizer.EnsureUtf8(utf8, out bool transcoded);

            Assert.False(transcoded);
            Assert.Equal(utf8, result.ToArray());
        }
    }
}
