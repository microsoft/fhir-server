// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using Hl7.Fhir.Model;
using Hl7.Fhir.Serialization;
using Microsoft.Health.Fhir.Ignixa.Features.Operations.Import;
using Microsoft.Health.Fhir.Shared.Core.Features.Operations.Import;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using Xunit;

namespace Microsoft.Health.Fhir.Shared.Core.UnitTests.Features.Operations.Import
{
    [Trait(Traits.OwningTeam, OwningTeam.FhirImport)]
    [Trait(Traits.Category, Categories.Import)]
    public class ImportErrorSerializerTests
    {
        private readonly FhirJsonSerializer _jsonSerializer = new FhirJsonSerializer();

        [Fact]
        public void GivenImportProcessError_WhenSerialize_ValidStringShouldBeReturned()
        {
            string errorMessage = "Test Error";
            ImportErrorSerializer serializer = new ImportErrorSerializer(_jsonSerializer);

            string outcome = serializer.Serialize(10, new Exception(errorMessage), 0);

            FhirJsonParser parser = new FhirJsonParser();
            OperationOutcome operationOutcome = parser.Parse<OperationOutcome>(outcome);

            Assert.Equal(OperationOutcome.IssueSeverity.Error, operationOutcome.Issue[0].Severity);
            Assert.Equal($"Failed to process resource at line: {10} with stream start offset: {0}", operationOutcome.Issue[0].Diagnostics);
            Assert.Equal(errorMessage, operationOutcome.Issue[0].Details.Text);
        }

        [Theory]
        [InlineData("Simple error message", 10, 0)]
        [InlineData("Error with \"quotes\", <tags>, 'apostrophes', +plus & line\nbreak\t\r\\slash", 42, 1024)]
        public void GivenImportProcessError_WhenSerializedByIgnixa_ThenOutputMatchesFirelyExactly(string errorMessage, long index, long offset)
        {
            var firelySerializer = new ImportErrorSerializer(_jsonSerializer);
            var ignixaSerializer = new IgnixaImportErrorSerializer();

            string firelyOutput = firelySerializer.Serialize(index, new InvalidOperationException(errorMessage), offset);
            string ignixaOutput = ignixaSerializer.Serialize(index, new InvalidOperationException(errorMessage), offset);

            Assert.Equal(firelyOutput, ignixaOutput);
        }

        [Fact]
        public void GivenNullOrEmptyErrorInputs_WhenSerializedByIgnixa_ThenMatchesFirelyGuards()
        {
            var firelySerializer = new ImportErrorSerializer(_jsonSerializer);
            var ignixaSerializer = new IgnixaImportErrorSerializer();

            Assert.Throws<ArgumentNullException>(() => firelySerializer.Serialize(0, (Exception)null, 0));
            Assert.Throws<ArgumentNullException>(() => ignixaSerializer.Serialize(0, (Exception)null, 0));

            Assert.Throws<ArgumentException>(() => firelySerializer.Serialize(0, string.Empty, 0));
            Assert.Throws<ArgumentException>(() => ignixaSerializer.Serialize(0, string.Empty, 0));

            Assert.Throws<ArgumentNullException>(() => firelySerializer.Serialize(0, (string)null, 0));
            Assert.Throws<ArgumentNullException>(() => ignixaSerializer.Serialize(0, (string)null, 0));
        }
    }
}
