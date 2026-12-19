// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Generic;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using Xunit;

namespace Microsoft.Health.Fhir.Core.UnitTests.Features.Search
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Search)]
    public class TruncatedSearchValueIssueTests
    {
        [Fact]
        public void GivenWarningsForDifferentParameters_WhenAddedOrMerged_ThenOneInformationalWarningNamesAllOfThemInPlace()
        {
            // Arrange
            var other = new OperationOutcomeIssue(OperationOutcomeConstants.IssueSeverity.Warning, OperationOutcomeConstants.IssueType.NotSupported, "other");
            var issues = new List<OperationOutcomeIssue>();

            // Act
            Assert.True(TruncatedSearchValueIssue.AddOrMerge(issues, new[] { "subject" }));
            issues.Add(other);
            Assert.True(TruncatedSearchValueIssue.AddOrMerge(issues, new[] { "identifier" }));
            Assert.False(TruncatedSearchValueIssue.AddOrMerge(issues, new[] { "subject", "identifier" }));

            // Assert
            Assert.Equal(2, issues.Count);
            Assert.Equal(OperationOutcomeConstants.IssueSeverity.Warning, issues[0].Severity);
            Assert.Equal(OperationOutcomeConstants.IssueType.Informational, issues[0].Code);
            Assert.StartsWith("Truncated search value for parameter 'identifier, subject': ", issues[0].Diagnostics, System.StringComparison.Ordinal);
            Assert.Same(other, issues[1]);
        }

        [Fact]
        public void GivenTheWarning_WhenCheckedAsAPartialComparison_ThenItIsTreatedAsInformational()
        {
            // Arrange
            var issues = new List<OperationOutcomeIssue>();
            TruncatedSearchValueIssue.AddOrMerge(issues, new[] { "identifier" });

            // Act and Assert
            Assert.True(TruncatedSearchValueIssue.IsMatch(issues[0]));
            Assert.True(PartiallyComparedSearchValueIssue.IsMatch(issues[0]));
            Assert.False(TruncatedSearchValueIssue.IsMatch(new OperationOutcomeIssue(OperationOutcomeConstants.IssueSeverity.Error, OperationOutcomeConstants.IssueType.Informational, issues[0].Diagnostics)));
            Assert.False(PartiallyComparedSearchValueIssue.IsMatch(new OperationOutcomeIssue(OperationOutcomeConstants.IssueSeverity.Warning, OperationOutcomeConstants.IssueType.NotSupported, "other")));
        }

        [Fact]
        public void GivenAnotherInformationalWarningAboutASearchParameter_WhenCheckedAsAPartialComparison_ThenItIsNotMatched()
        {
            // Arrange: same severity and code, and an opening that generic search parameter messages use.
            var issue = new OperationOutcomeIssue(
                OperationOutcomeConstants.IssueSeverity.Warning,
                OperationOutcomeConstants.IssueType.Informational,
                "Search parameter 'identifier' is not supported.");

            // Act and Assert
            Assert.False(TruncatedSearchValueIssue.IsMatch(issue));
            Assert.False(PartiallyComparedSearchValueIssue.IsMatch(issue));
        }
    }
}
