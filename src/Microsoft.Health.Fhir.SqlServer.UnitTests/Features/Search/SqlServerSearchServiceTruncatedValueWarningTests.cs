// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.SqlServer.Features.Search;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Fhir.ValueSets;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Search)]
    public class SqlServerSearchServiceTruncatedValueWarningTests
    {
        private static readonly SearchParameterInfo Identifier = new SearchParameterInfo("identifier", "identifier", SearchParamType.Token, new Uri("http://hl7.org/fhir/SearchParameter/Patient-identifier"));

        private readonly List<OperationOutcomeIssue> _bundleIssues = new List<OperationOutcomeIssue>();
        private readonly IFhirRequestContext _requestContext = Substitute.For<IFhirRequestContext>();
        private readonly CapturingLogger _logger = new CapturingLogger();

        public SqlServerSearchServiceTruncatedValueWarningTests()
        {
            _requestContext.BundleIssues.Returns(_bundleIssues);
        }

        [Fact]
        public void GivenAShortSystem_WhenSearching_ThenNoWarningIsAdded()
        {
            // Act
            SqlServerSearchService.AddTruncatedSearchValueWarning(CreateSystemExpression(254), _requestContext, _logger);

            // Assert
            Assert.Empty(_bundleIssues);
            Assert.Empty(_logger.Messages);
        }

        [Fact]
        public void GivenALongSystemSearchedTwice_WhenSearching_ThenOneWarningIsAddedWithoutTheValue()
        {
            // Arrange
            Expression expression = CreateSystemExpression(300);
            string system = ((StringExpression)((SearchParameterExpression)expression).Expression).Value;

            // Act
            SqlServerSearchService.AddTruncatedSearchValueWarning(expression, _requestContext, _logger);
            SqlServerSearchService.AddTruncatedSearchValueWarning(expression, _requestContext, _logger);

            // Assert
            OperationOutcomeIssue issue = Assert.Single(_bundleIssues);
            Assert.Equal(OperationOutcomeConstants.IssueSeverity.Warning, issue.Severity);
            Assert.Equal(OperationOutcomeConstants.IssueType.Informational, issue.Code);
            Assert.Contains("'identifier'", issue.Diagnostics, StringComparison.Ordinal);
            Assert.DoesNotContain(system, issue.Diagnostics, StringComparison.Ordinal);

            string logMessage = Assert.Single(_logger.Messages);
            Assert.Contains("identifier", logMessage, StringComparison.Ordinal);
            Assert.DoesNotContain(system, logMessage, StringComparison.Ordinal);
        }

        [Fact]
        public void GivenLongValuesOfEachKind_WhenSearching_ThenTheWarningAndLogNameTheParametersButNotTheValues()
        {
            // Arrange
            var valueQuantity = new SearchParameterInfo("value-quantity", "value-quantity", SearchParamType.Quantity, new Uri("http://hl7.org/fhir/SearchParameter/Observation-value-quantity"));
            var subject = new SearchParameterInfo("subject", "subject", SearchParamType.Reference, new Uri("http://hl7.org/fhir/SearchParameter/Observation-subject"));
            Expression expression = Expression.And(
                Expression.SearchParameter(Identifier, Expression.StringEquals(FieldName.TokenSystem, null, "urn:SYSMARKER:" + new string('s', 250), false)),
                Expression.SearchParameter(valueQuantity, Expression.StringEquals(FieldName.QuantityCode, null, "CODEMARKER" + new string('c', 250), false)),
                Expression.SearchParameter(subject, Expression.StringEquals(FieldName.ReferenceBaseUri, null, "https://baseuri-marker.example/" + new string('b', 97) + "/", false)));

            // Act
            SqlServerSearchService.AddTruncatedSearchValueWarning(expression, _requestContext, _logger);

            // Assert
            OperationOutcomeIssue issue = Assert.Single(_bundleIssues);
            string logMessage = Assert.Single(_logger.Messages);
            foreach (string text in new[] { issue.Diagnostics, logMessage })
            {
                Assert.Contains("identifier", text, StringComparison.Ordinal);
                Assert.Contains("value-quantity", text, StringComparison.Ordinal);
                Assert.Contains("subject", text, StringComparison.Ordinal);
                Assert.DoesNotContain("SYSMARKER", text, StringComparison.Ordinal);
                Assert.DoesNotContain("CODEMARKER", text, StringComparison.Ordinal);
                Assert.DoesNotContain("baseuri-marker", text, StringComparison.Ordinal);
            }
        }

        private static Expression CreateSystemExpression(int length) =>
            Expression.SearchParameter(Identifier, Expression.StringEquals(FieldName.TokenSystem, null, "urn:system:" + new string('s', length - 11), false));

        private sealed class CapturingLogger : ILogger
        {
            public List<string> Messages { get; } = new List<string>();

            public IDisposable BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
            {
                Messages.Add(formatter(state, exception));
            }
        }
    }
}
