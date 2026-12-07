// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Logging;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.SearchValues;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.SqlServer.Features.Storage.TvpRowGeneration;
using Microsoft.Health.Fhir.SqlServer.Features.Storage.TvpRowGeneration.Merge;
using Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search.Expressions.Visitors.QueryGenerators;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Fhir.ValueSets;
using Microsoft.Health.Test.Utilities;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Storage.TvpRowGeneration
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Search)]
    public class TruncatedSearchValueLoggerTests : IClassFixture<ModelInfoProviderFixture>
    {
        private static readonly SearchParameterInfo Identifier = new SearchParameterInfo("identifier", "identifier", SearchParamType.Token, new Uri("http://hl7.org/fhir/SearchParameter/Observation-identifier"));

        private static readonly SearchParameterInfo ValueQuantity = new SearchParameterInfo("value-quantity", "value-quantity", SearchParamType.Quantity, new Uri("http://hl7.org/fhir/SearchParameter/Observation-value-quantity"));

        private static readonly SearchParameterInfo Subject = new SearchParameterInfo("subject", "subject", SearchParamType.Reference, new Uri("http://hl7.org/fhir/SearchParameter/Observation-subject"));

        private static readonly SearchParameterInfo CodeValueQuantity = new SearchParameterInfo("code-value-quantity", "code-value-quantity", SearchParamType.Composite, new Uri("http://hl7.org/fhir/SearchParameter/Observation-code-value-quantity"));

        private readonly CapturingLogger _logger = new CapturingLogger();

        [Fact]
        public void GivenSystemsOf255And256Characters_WhenWrittenOnTheFullLengthSchema_ThenNothingIsLogged()
        {
            // Arrange
            var resources = Wrap(false, Token(SystemOfLength(255)), Token(SystemOfLength(256)));

            // Act
            TruncatedSearchValueLogger.Log(resources, 256, _logger);

            // Assert
            Assert.Empty(_logger.Messages);
        }

        [Fact]
        public void GivenSystemsOf255And256Characters_WhenWrittenOnAnOlderSchema_ThenOnlyThe256CharacterSystemIsLogged()
        {
            // Arrange
            var resources = Wrap(false, Token(SystemOfLength(255)), Token(SystemOfLength(256)));

            // Act
            TruncatedSearchValueLogger.Log(resources, 255, _logger);

            // Assert
            string message = Assert.Single(_logger.Messages);
            Assert.Contains("ValueKind=System, Count=1, MaxLength=256, IndexedLength=255", message, StringComparison.Ordinal);
        }

        [Fact]
        public void GivenOverlongValues_WhenWritten_ThenEachKindIsLoggedWithoutItsValue()
        {
            // Arrange
            string system = SystemOfLength(300);
            string code = new string('c', 256);
            var baseUri = new Uri("https://example.org/" + new string('b', 108) + "/");
            var resources = Wrap(
                false,
                Token(system),
                new SearchIndexEntry(ValueQuantity, new QuantitySearchValue(system, code, 1)),
                new SearchIndexEntry(Subject, new ReferenceSearchValue(ReferenceKind.InternalOrExternal, baseUri, "Patient", "p1")));

            // Act
            TruncatedSearchValueLogger.Log(resources, 256, _logger);

            // Assert
            Assert.Equal(4, _logger.Messages.Count);
            Assert.Contains(_logger.Messages, m => m.Contains("SearchParameter=http://hl7.org/fhir/SearchParameter/Observation-identifier, ValueKind=System, Count=1, MaxLength=300", StringComparison.Ordinal));
            Assert.Contains(_logger.Messages, m => m.Contains("Observation-value-quantity, ValueKind=System, Count=1, MaxLength=300", StringComparison.Ordinal));
            Assert.Contains(_logger.Messages, m => m.Contains("ValueKind=QuantityCode, Count=1, MaxLength=256, IndexedLength=255", StringComparison.Ordinal));
            Assert.Contains(_logger.Messages, m => m.Contains("ValueKind=ReferenceBaseUri, Count=1, MaxLength=129, IndexedLength=128", StringComparison.Ordinal));
            Assert.All(_logger.Messages, m => Assert.DoesNotContain("ssss", m, StringComparison.Ordinal));
            Assert.All(_logger.Messages, m => Assert.DoesNotContain("cccc", m, StringComparison.Ordinal));
            Assert.All(_logger.Messages, m => Assert.DoesNotContain("example.org", m, StringComparison.Ordinal));
        }

        [Fact]
        public void GivenAReferenceBaseUriOf128Characters_WhenWritten_ThenNothingIsLogged()
        {
            // Arrange
            var baseUri = new Uri("https://example.org/" + new string('b', 107) + "/");
            var resources = Wrap(false, new SearchIndexEntry(Subject, new ReferenceSearchValue(ReferenceKind.InternalOrExternal, baseUri, "Patient", "p1")));

            // Act
            TruncatedSearchValueLogger.Log(resources, 256, _logger);

            // Assert
            Assert.Equal(128, baseUri.ToString().Length);
            Assert.Empty(_logger.Messages);
        }

        [Fact]
        public void GivenAnOverlongSystemInACompositeComponent_WhenWritten_ThenTheCompositeParameterIsLogged()
        {
            // Arrange
            var composite = new CompositeSearchValue(new[]
            {
                new ISearchValue[] { new TokenSearchValue(SystemOfLength(257), "code", null) },
                new ISearchValue[] { new QuantitySearchValue("http://unitsofmeasure.org", "mg", 1) },
            });
            var resources = Wrap(false, new SearchIndexEntry(CodeValueQuantity, composite));

            // Act
            TruncatedSearchValueLogger.Log(resources, 256, _logger);

            // Assert
            string message = Assert.Single(_logger.Messages);
            Assert.Contains("Observation-code-value-quantity, ValueKind=System, Count=1, MaxLength=257", message, StringComparison.Ordinal);
        }

        [Fact]
        public void GivenAHistoryVersion_WhenWritten_ThenNothingIsLogged()
        {
            // Arrange
            var resources = Wrap(true, Token(SystemOfLength(300)));

            // Act
            TruncatedSearchValueLogger.Log(resources, 256, _logger);

            // Assert
            Assert.Empty(_logger.Messages);
        }

        private static string SystemOfLength(int length) => "urn:system:" + new string('s', length - 11);

        private static SearchIndexEntry Token(string system) => new SearchIndexEntry(Identifier, new TokenSearchValue(system, "code", null));

        private static IReadOnlyList<MergeResourceWrapper> Wrap(bool isHistory, params SearchIndexEntry[] entries)
        {
            var wrapper = new ResourceWrapper("obs-1", "1", "Observation", null, null, DateTimeOffset.UnixEpoch, false, entries.ToList(), null, null, resourceSurrogateId: 1) { IsHistory = isHistory };
            return new[] { new MergeResourceWrapper(wrapper, keepHistory: false, hasVersionToCompare: false) };
        }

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
