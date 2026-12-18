// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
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

        private static readonly SearchParameterInfo Probability = new SearchParameterInfo("probability", "probability", SearchParamType.Number, new Uri("http://hl7.org/fhir/SearchParameter/RiskAssessment-probability"));

        private readonly CapturingLogger _logger = new CapturingLogger();

        public static TheoryData<string, int, bool> NonAsciiBaseUriSegments => new TheoryData<string, int, bool>
        {
            // "https://example.org/" + segment + "/" is 21 characters plus the segment's UTF-16 length.
            { "é", 107, false },
            { "é", 108, true },
            { "€", 107, false },
            { "€", 108, true },
            { "Ω", 107, false },
            { "\U0001F600", 53, false },
            { "\U0001F600", 54, true },
        };

        [Fact]
        public void GivenSystemsOf255And256Characters_WhenWritten_ThenOnlyThe256CharacterSystemIsLogged()
        {
            // Arrange
            var resources = Wrap(false, Token(SystemOfLength(255)), Token(SystemOfLength(256)));

            // Act
            TruncatedSearchValueLogger.Log(resources, _logger);

            // Assert
            string message = Assert.Single(_logger.Messages);
            Assert.Contains("ValueKind=System, Count=1, MaxLength=256, IndexedLength=255", message, StringComparison.Ordinal);
        }

        [Fact]
        public void GivenOverlongValues_WhenWritten_ThenEachKindIsLoggedWithoutItsValue()
        {
            // Arrange
            string system = "urn:SYSMARKER:" + new string('s', 286);
            string code = "CODEMARKER" + new string('c', 246);
            var baseUri = new Uri("https://baseuri-marker.example/" + new string('b', 97) + "/");
            var resources = Wrap(
                false,
                Token(system),
                new SearchIndexEntry(ValueQuantity, new QuantitySearchValue(system, code, 1)),
                new SearchIndexEntry(Subject, new ReferenceSearchValue(ReferenceKind.InternalOrExternal, baseUri, "Patient", "p1")));

            // Act
            TruncatedSearchValueLogger.Log(resources, _logger);

            // Assert
            Assert.Equal(4, _logger.Messages.Count);
            Assert.Contains(_logger.Messages, m => m.Contains("SearchParameter=http://hl7.org/fhir/SearchParameter/Observation-identifier, ValueKind=System, Count=1, MaxLength=300", StringComparison.Ordinal));
            Assert.Contains(_logger.Messages, m => m.Contains("Observation-value-quantity, ValueKind=System, Count=1, MaxLength=300", StringComparison.Ordinal));
            Assert.Contains(_logger.Messages, m => m.Contains("ValueKind=QuantityCode, Count=1, MaxLength=256, IndexedLength=255", StringComparison.Ordinal));
            Assert.Contains(_logger.Messages, m => m.Contains("ValueKind=ReferenceBaseUri, Count=1, MaxLength=129, IndexedLength=128", StringComparison.Ordinal));
            Assert.All(_logger.Messages, m => Assert.DoesNotContain("SYSMARKER", m, StringComparison.Ordinal));
            Assert.All(_logger.Messages, m => Assert.DoesNotContain("CODEMARKER", m, StringComparison.Ordinal));
            Assert.All(_logger.Messages, m => Assert.DoesNotContain("baseuri-marker", m, StringComparison.Ordinal));
        }

        [Fact]
        public void GivenATokenWithALongSystemAndNoCode_WhenWritten_ThenNothingIsLogged()
        {
            // Arrange: tokens without a code are not stored, so their system is never truncated.
            var resources = Wrap(false, new SearchIndexEntry(Identifier, new TokenSearchValue(SystemOfLength(300), null, null)));

            // Act
            TruncatedSearchValueLogger.Log(resources, _logger);

            // Assert
            Assert.Empty(_logger.Messages);
        }

        [Fact]
        public void GivenTwoResourcesWithOverlongSystemsForTheSameParameter_WhenWritten_ThenOneWarningCountsBoth()
        {
            // Arrange: the longer value comes first, so the maximum must not be overwritten by the shorter one.
            var resources = Wrap(false, Token(SystemOfLength(300))).Concat(Wrap(false, Token(SystemOfLength(260)))).ToList();

            // Act
            TruncatedSearchValueLogger.Log(resources, _logger);

            // Assert
            string message = Assert.Single(_logger.Messages);
            Assert.Contains("ValueKind=System, Count=2, MaxLength=300, IndexedLength=255", message, StringComparison.Ordinal);
        }

        [Fact]
        public void GivenAReferenceBaseUriOf128Characters_WhenWritten_ThenNothingIsLogged()
        {
            // Arrange
            var baseUri = new Uri("https://example.org/" + new string('b', 107) + "/");
            var resources = Wrap(false, new SearchIndexEntry(Subject, new ReferenceSearchValue(ReferenceKind.InternalOrExternal, baseUri, "Patient", "p1")));

            // Act
            TruncatedSearchValueLogger.Log(resources, _logger);

            // Assert
            Assert.Equal(128, baseUri.ToString().Length);
            Assert.Empty(_logger.Messages);
        }

        [Theory]
        [MemberData(nameof(NonAsciiBaseUriSegments))]
        public void GivenANonAsciiReferenceBaseUri_WhenWritten_ThenItIsLoggedExactlyWhenItCanExceedTheStoredBytes(string character, int repeat, bool expectLogged)
        {
            // Arrange
            var baseUri = new Uri("https://example.org/" + string.Concat(Enumerable.Repeat(character, repeat)) + "/");
            string stored = baseUri.ToString();
            var resources = Wrap(false, new SearchIndexEntry(Subject, new ReferenceSearchValue(ReferenceKind.InternalOrExternal, baseUri, "Patient", "p1")));

            // Act
            TruncatedSearchValueLogger.Log(resources, _logger);

            // Assert: the value reaches SQL unescaped and is far over 128 bytes in UTF-8, but BaseUri is stored in code page 1252,
            // where it never takes more bytes than UTF-16 code units, so values that are not logged always fit.
            Assert.Contains(character, stored, StringComparison.Ordinal);
            Assert.True(Encoding.UTF8.GetByteCount(stored) > 128);
            Assert.Equal(expectLogged, stored.Length > 128);
            if (expectLogged)
            {
                string message = Assert.Single(_logger.Messages);
                Assert.Contains("ValueKind=ReferenceBaseUri", message, StringComparison.Ordinal);
                Assert.DoesNotContain(character, message, StringComparison.Ordinal);
            }
            else
            {
                Assert.Empty(_logger.Messages);
                Assert.True(CodePagesEncodingProvider.Instance.GetEncoding(1252).GetByteCount(stored) <= 128);
            }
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
            TruncatedSearchValueLogger.Log(resources, _logger);

            // Assert
            string message = Assert.Single(_logger.Messages);
            Assert.Contains("Observation-code-value-quantity, ValueKind=System, Count=1, MaxLength=257", message, StringComparison.Ordinal);
        }

        [Fact]
        public void GivenNumberAndQuantityValues_WhenWritten_ThenOnlyValuesThatNeedMoreDecimalPlacesThanTheIndexAreLogged()
        {
            // Arrange: trailing zeros beyond 18 decimal places do not change the stored number, so they are not logged.
            var resources = Wrap(
                false,
                new SearchIndexEntry(ValueQuantity, new QuantitySearchValue("http://unitsofmeasure.org", "mg", 1.0000000000000000003m)),
                new SearchIndexEntry(ValueQuantity, new QuantitySearchValue("http://unitsofmeasure.org", "mg", 1.0000000000000000000m)),
                new SearchIndexEntry(Probability, new NumberSearchValue(0.000000000000000000001m)),
                new SearchIndexEntry(Probability, new NumberSearchValue(0.25m)));

            // Act
            TruncatedSearchValueLogger.Log(resources, _logger);

            // Assert
            Assert.Equal(2, _logger.Messages.Count);
            Assert.Contains(_logger.Messages, m => m.Contains("Observation-value-quantity, ValueKind=DecimalPlaces, Count=1, MaxLength=19, IndexedLength=18", StringComparison.Ordinal));
            Assert.Contains(_logger.Messages, m => m.Contains("RiskAssessment-probability, ValueKind=DecimalPlaces, Count=1, MaxLength=21, IndexedLength=18", StringComparison.Ordinal));
            Assert.All(_logger.Messages, m => Assert.DoesNotContain("1.0000000000000000003", m, StringComparison.Ordinal));
        }

        [Fact]
        public void GivenAHistoryVersion_WhenWritten_ThenNothingIsLogged()
        {
            // Arrange
            var resources = Wrap(true, Token(SystemOfLength(300)));

            // Act
            TruncatedSearchValueLogger.Log(resources, _logger);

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
