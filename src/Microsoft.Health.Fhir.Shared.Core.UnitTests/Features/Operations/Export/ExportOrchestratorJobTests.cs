// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Health.Fhir.Core.Features.Operations.Export;
using Microsoft.Health.Fhir.Core.Features.Operations.Export.Models;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.JobManagement;
using Microsoft.Health.Test.Utilities;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.Core.UnitTests.Features.Operations.Export
{
    [Trait(Traits.OwningTeam, OwningTeam.FhirImport)]
    [Trait(Traits.Category, Categories.Export)]
    public class ExportOrchestratorJobTests
    {
        private readonly ISearchService _searchService = Substitute.For<ISearchService>();

        [Fact]
        public void GivenAllValidResourceTypes_WhenValidating_ThenNoExceptionIsThrown()
        {
            _searchService.IsValidResourceType("Patient").Returns(true);
            _searchService.IsValidResourceType("Observation").Returns(true);

            var record = CreateRecord("Patient,Observation");
            var resourceTypes = new[] { "Patient", "Observation" };

            TestableExportOrchestratorJob.InvokeValidateResourceTypes(_searchService, resourceTypes, record);

            Assert.Null(record.FailureDetails);
        }

        [Fact]
        public void GivenAnInvalidResourceType_WhenValidating_ThenJobExecutionExceptionWithBadRequestIsThrown()
        {
            _searchService.IsValidResourceType("Patient").Returns(true);
            _searchService.IsValidResourceType("InvalidType").Returns(false);

            var record = CreateRecord("Patient,InvalidType");
            var resourceTypes = new[] { "Patient", "InvalidType" };

            var ex = Assert.Throws<JobExecutionException>(
                () => TestableExportOrchestratorJob.InvokeValidateResourceTypes(_searchService, resourceTypes, record));

            Assert.Contains("InvalidType", ex.Message);
            Assert.NotNull(record.FailureDetails);
            Assert.Equal(HttpStatusCode.BadRequest, record.FailureDetails.FailureStatusCode);
        }

        [Fact]
        public void GivenMultipleInvalidResourceTypes_WhenValidating_ThenExceptionMessageContainsAllInvalidTypes()
        {
            _searchService.IsValidResourceType(Arg.Any<string>()).Returns(false);

            var record = CreateRecord("FakeTypeA,FakeTypeB");
            var resourceTypes = new[] { "FakeTypeA", "FakeTypeB" };

            var ex = Assert.Throws<JobExecutionException>(
                () => TestableExportOrchestratorJob.InvokeValidateResourceTypes(_searchService, resourceTypes, record));

            Assert.Contains("FakeTypeA", ex.Message);
            Assert.Contains("FakeTypeB", ex.Message);
            Assert.Equal(HttpStatusCode.BadRequest, record.FailureDetails.FailureStatusCode);
        }

        [Fact]
        public void GivenNullResourceTypes_WhenValidating_ThenNoExceptionIsThrown()
        {
            var record = CreateRecord(null);

            TestableExportOrchestratorJob.InvokeValidateResourceTypes(_searchService, null, record);

            Assert.Null(record.FailureDetails);
        }

        [Fact]
        public void GivenEmptyResourceTypes_WhenValidating_ThenNoExceptionIsThrown()
        {
            var record = CreateRecord(null);

            TestableExportOrchestratorJob.InvokeValidateResourceTypes(_searchService, Array.Empty<string>(), record);

            Assert.Null(record.FailureDetails);
        }

        [Fact]
        public void GivenWhitespaceResourceType_WhenValidating_ThenExceptionMessageContainsEmptyPlaceholder()
        {
            var record = CreateRecord(" ");
            var resourceTypes = new[] { " " };

            var ex = Assert.Throws<JobExecutionException>(
                () => TestableExportOrchestratorJob.InvokeValidateResourceTypes(_searchService, resourceTypes, record));

            Assert.Contains("<empty>", ex.Message);
            Assert.Equal(HttpStatusCode.BadRequest, record.FailureDetails.FailureStatusCode);
        }

        [Fact]
        public void GivenConcatenatedResourceTypes_WhenValidating_ThenJobExecutionExceptionWithBadRequestIsThrown()
        {
            // Simulates the ASP.NET model binding bug where _type=Specimen&_type=Person becomes "SpecimenPerson"
            _searchService.IsValidResourceType("SpecimenPerson").Returns(false);

            var record = CreateRecord("SpecimenPerson");
            var resourceTypes = new[] { "SpecimenPerson" };

            var ex = Assert.Throws<JobExecutionException>(
                () => TestableExportOrchestratorJob.InvokeValidateResourceTypes(_searchService, resourceTypes, record));

            Assert.Contains("SpecimenPerson", ex.Message);
            Assert.Equal(HttpStatusCode.BadRequest, record.FailureDetails.FailureStatusCode);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("*")]
        [InlineData("Observation,Patient")]
        public void GivenSmartJobIncludePermissions_WhenCreatingAndSerializingProcessingJob_ThenPermissionsArePreservedIndependentlyOfOutputType(string includeTypes)
        {
            // Arrange
            var record = new ExportJobRecord(
                new Uri("http://localhost/$export"),
                ExportJobType.All,
                ExportFormatTags.ResourceName,
                resourceType: "Observation,Patient",
                filters: null,
                hash: "hash",
                rollingFileSizeInMB: 64,
                smartRequest: true,
                authorizedIncludeResourceTypes: includeTypes?.Split(','));

            // Act
            var processingRecord = TestableExportOrchestratorJob.InvokeCreateExportRecord(record, "Observation");
            var deserializedRecord = JsonConvert.DeserializeObject<ExportJobRecord>(JsonConvert.SerializeObject(processingRecord));

            // Assert
            Assert.True(deserializedRecord.SmartRequest);
            Assert.Equal("Observation", deserializedRecord.ResourceType);
            Assert.Equal(record.AuthorizedIncludeResourceTypes, deserializedRecord.AuthorizedIncludeResourceTypes);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void GivenSameGroupInDifferentPartitions_WhenCreatingExportRecords_ThenArtifactNamesAreDistinctAndStable(bool customContainer)
        {
            // Arrange
            const string partitionA = "0123456789abcdef0123456789abcdef";
            const string partitionB = "fedcba9876543210fedcba9876543210";
            string container = customContainer ? "customer-container" : null;
            var recordA = CreatePartitionedRecord(partitionA, container);
            var recordB = CreatePartitionedRecord(partitionB, container);
            var restoredA = JsonConvert.DeserializeObject<ExportJobRecord>(JsonConvert.SerializeObject(recordA));

            // Act
            var outputA = TestableExportOrchestratorJob.InvokeCreateExportRecord(recordA, "Patient", long.MaxValue);
            var outputB = TestableExportOrchestratorJob.InvokeCreateExportRecord(recordB, "Patient", long.MaxValue);
            var resumedA = TestableExportOrchestratorJob.InvokeCreateExportRecord(restoredA, "Patient", long.MaxValue);

            // Assert
            Assert.Equal(outputA.StorageAccountContainerName, resumedA.StorageAccountContainerName);
            Assert.Equal(outputA.ExportFormat, resumedA.ExportFormat);
            if (customContainer)
            {
                Assert.Equal(container, outputA.StorageAccountContainerName);
                Assert.Equal(container, outputB.StorageAccountContainerName);
                Assert.NotEqual(outputA.ExportFormat, outputB.ExportFormat);
                Assert.Contains(partitionA, outputA.ExportFormat);
            }
            else
            {
                Assert.NotEqual(outputA.StorageAccountContainerName, outputB.StorageAccountContainerName);
                Assert.InRange(outputA.StorageAccountContainerName.Length, 3, 63);
                Assert.Matches("^[a-z0-9]+(?:-[a-z0-9]+)*$", outputA.StorageAccountContainerName);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void GivenLegacyExport_WhenResumed_ThenOriginalArtifactNamesAreUsed(bool customContainer)
        {
            // Arrange
            var record = CreatePartitionedRecord(null, customContainer ? "customer-container" : null);
            var legacyDefinition = JObject.FromObject(record);
            legacyDefinition.Remove("artifactPartitionKey");
            var restored = legacyDefinition.ToObject<ExportJobRecord>();

            // Act
            var output = TestableExportOrchestratorJob.InvokeCreateExportRecord(restored, "Patient", 42);

            // Assert
            Assert.Equal(customContainer ? "customer-container" : "export-42", output.StorageAccountContainerName);
            Assert.Equal(
                customContainer ? $"{ExportFormatTags.Timestamp}-42/{ExportFormatTags.ResourceName}-{ExportFormatTags.Id}" : $"{ExportFormatTags.ResourceName}-{ExportFormatTags.Id}",
                output.ExportFormat);
        }

        private static ExportJobRecord CreatePartitionedRecord(string partitionKey, string container)
        {
            return new ExportJobRecord(
                new Uri("http://localhost/$export"),
                ExportJobType.All,
                ExportFormatTags.ResourceName,
                resourceType: "Patient",
                filters: null,
                hash: "hash",
                rollingFileSizeInMB: 64,
                storageAccountContainerName: container,
                artifactPartitionKey: partitionKey);
        }

        private static ExportJobRecord CreateRecord(string resourceType)
        {
            return new ExportJobRecord(
                new Uri("http://localhost/ExportJob"),
                ExportJobType.All,
                ExportFormatTags.ResourceName,
                resourceType,
                filters: null,
                hash: "hash",
                rollingFileSizeInMB: 64);
        }

        /// <summary>
        /// Concrete subclass to expose the protected static ValidateResourceTypes for testing.
        /// </summary>
        private class TestableExportOrchestratorJob : ExportOrchestratorJob
        {
            public override Task<string> ExecuteAsync(JobInfo jobInfo, CancellationToken cancellationToken)
            {
                throw new NotImplementedException();
            }

            public static void InvokeValidateResourceTypes(ISearchService searchService, IEnumerable<string> resourceTypes, ExportJobRecord record)
            {
                ValidateResourceTypes(searchService, resourceTypes, record);
            }

            public static ExportJobRecord InvokeCreateExportRecord(ExportJobRecord record, string resourceType, long groupId = 1)
            {
                return CreateExportRecord(record, groupId: groupId, resourceType: resourceType);
            }
        }
    }
}
