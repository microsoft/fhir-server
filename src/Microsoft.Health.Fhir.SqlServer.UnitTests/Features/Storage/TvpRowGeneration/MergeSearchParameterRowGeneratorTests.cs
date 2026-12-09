// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Medino;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Features.Operations;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Registry;
using Microsoft.Health.Fhir.Core.Features.Search.SearchValues;
using Microsoft.Health.Fhir.Core.Features.Search.SemanticSearch;
using Microsoft.Health.Fhir.Core.Features.Validation.FhirPrimitiveTypes;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.SqlServer.Features.Schema;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.Fhir.SqlServer.Features.Storage.TvpRowGeneration;
using Microsoft.Health.Fhir.SqlServer.Features.Storage.TvpRowGeneration.Merge;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.SqlServer.Features.Client;
using Microsoft.Health.SqlServer.Features.Schema;
using Microsoft.Health.SqlServer.Features.Storage;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Storage.TvpRowGeneration
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Search)]
    public class MergeSearchParameterRowGeneratorTests
    {
        private const BindingFlags InstanceFields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        [Fact]
        public void GivenGeneratorWithoutOverriddenConvertSearchValue_WhenConstructed_ThenDetectsNotOverriddenAndGeneratesRows()
        {
            // Arrange
            var param = new SearchParameterInfo("name", "name", ValueSets.SearchParamType.String, new Uri("https://example.org/search/name"));
            var model = CreateModel(param);
            var generator = new DefaultConvertRowGenerator(model, new SearchParameterToSearchValueTypeMap());
            var resources = new[]
            {
                WrapResource(100, new[] { new SearchIndexEntry(param, new StringSearchValue("Alice")) }),
            };

            // Act
            var isOverridden = (bool)typeof(MergeSearchParameterRowGenerator<StringSearchValue, TestRow>)
                .GetField("_isConvertSearchValueOverridden", InstanceFields)
                .GetValue(generator);
            var rows = generator.GenerateRows(resources).ToArray();

            // Assert
            Assert.False(isOverridden);
            var row = Assert.Single(rows);
            Assert.Equal((short)1, row.ResourceTypeId);
            Assert.Equal(100L, row.ResourceSurrogateId);
            Assert.Equal((short)3, row.SearchParamId);
            Assert.Equal("Alice", row.Value);
        }

        [Fact]
        public void GivenGeneratorWithOverriddenConvertSearchValue_WhenGeneratingRows_ThenInvokesOverride()
        {
            // Arrange
            var param = new SearchParameterInfo("name", "name", ValueSets.SearchParamType.String, new Uri("https://example.org/search/name"));
            var model = CreateModel(param);
            var generator = new OverriddenConvertRowGenerator(model, new SearchParameterToSearchValueTypeMap());
            var resources = new[]
            {
                WrapResource(200, new[] { new SearchIndexEntry(param, new StringSearchValue("Bob")) }),
            };

            // Act
            var isOverridden = (bool)typeof(MergeSearchParameterRowGenerator<StringSearchValue, TestRow>)
                .GetField("_isConvertSearchValueOverridden", InstanceFields)
                .GetValue(generator);
            var rows = generator.GenerateRows(resources).ToArray();

            // Assert
            Assert.True(isOverridden);
            Assert.Equal(1, generator.ConvertCalls);
            Assert.Equal(2, rows.Length);
            Assert.Equal(new[] { "Bob", "BOB" }, rows.Select(r => r.Value).ToArray());
        }

        [Fact]
        public void GivenMultipleResourcesWithDuplicateAndSharedValues_WhenGeneratingRows_ThenDeduplicatesPerResourceAndResetsBetweenResources()
        {
            // Arrange
            var param = new SearchParameterInfo("name", "name", ValueSets.SearchParamType.String, new Uri("https://example.org/search/name"));
            var model = CreateModel(param);
            var generator = new DefaultConvertRowGenerator(model, new SearchParameterToSearchValueTypeMap());
            var resources = new[]
            {
                WrapResource(
                    1,
                    new[]
                    {
                        new SearchIndexEntry(param, new StringSearchValue("Same")),
                        new SearchIndexEntry(param, new StringSearchValue("Same")),
                        new SearchIndexEntry(param, new StringSearchValue("Other")),
                    }),
                WrapResource(
                    2,
                    new[]
                    {
                        new SearchIndexEntry(param, new StringSearchValue("Same")),
                    }),
            };

            // Act
            var rows = generator.GenerateRows(resources).ToArray();

            // Assert
            Assert.Equal(3, rows.Length);
            Assert.Equal(new[] { (1L, "Same"), (1L, "Other"), (2L, "Same") }, rows.Select(r => (r.ResourceSurrogateId, r.Value)).ToArray());
        }

        [Fact]
        public void GivenHistoryResourcesVectorParamsAndNullOrEmptyIndices_WhenGeneratingRows_ThenFiltersAndSkipsCorrectly()
        {
            // Arrange
            var stringParam = new SearchParameterInfo("name", "name", ValueSets.SearchParamType.String, new Uri("https://example.org/search/name"));
            var vectorParam = new SearchParameterInfo("vector-name", "vector-name", ValueSets.SearchParamType.String, new Uri("https://example.org/search/vector-name"), vectorConfig: new VectorSearchParameterConfig());
            var tokenParam = new SearchParameterInfo("code", "code", ValueSets.SearchParamType.Token, new Uri("https://example.org/search/code"));

            var model = CreateModel(stringParam, vectorParam, tokenParam);
            var generator = new DefaultConvertRowGenerator(model, new SearchParameterToSearchValueTypeMap());

            var resources = new[]
            {
                WrapResource(1, new[] { new SearchIndexEntry(stringParam, new StringSearchValue("HistoryValue")) }, isHistory: true),
                WrapResource(2, null),
                WrapResource(3, Array.Empty<SearchIndexEntry>()),
                WrapResource(
                    4,
                    new[]
                    {
                        new SearchIndexEntry(vectorParam, new StringSearchValue("ExcludedVector")),
                        new SearchIndexEntry(tokenParam, new TokenSearchValue("sys", "code", "disp")),
                        new SearchIndexEntry(stringParam, new StringSearchValue("KeptValue")),
                    }),
            };

            // Act
            var rows = generator.GenerateRows(resources).ToArray();

            // Assert
            var row = Assert.Single(rows);
            Assert.Equal(4L, row.ResourceSurrogateId);
            Assert.Equal("KeptValue", row.Value);
        }

        private static MergeResourceWrapper WrapResource(long surrogateId, IReadOnlyCollection<SearchIndexEntry> searchIndices, bool isHistory = false)
        {
            var wrapper = new ResourceWrapper("id-" + surrogateId, "1", "Patient", null, null, DateTimeOffset.UnixEpoch, false, searchIndices, null, null, resourceSurrogateId: surrogateId)
            {
                IsHistory = isHistory,
            };

            return new MergeResourceWrapper(wrapper, keepHistory: false, hasVersionToCompare: false);
        }

        private static SqlServerFhirModel CreateModel(params SearchParameterInfo[] parameters)
        {
            var schema = new SchemaInformation(SchemaVersionConstants.Min, SchemaVersionConstants.Max) { Current = SchemaVersionConstants.Max };
            var model = new SqlServerFhirModel(
                schema,
                Substitute.For<ISearchParameterDefinitionManager>(),
                () => Substitute.For<ISearchParameterStatusDataStore>(),
                Options.Create(new SecurityConfiguration()),
                Substitute.For<IScopeProvider<SqlConnectionWrapperFactory>>(),
                Substitute.For<IMediator>(),
                Substitute.For<ISqlRetryService>(),
                ResourceIdPolicy.Standard,
                NullLogger<SqlServerFhirModel>.Instance);
            SetModelField(model, "_highestInitializedVersion", schema.Current);
            SetModelField(model, "_resourceTypeToId", new Dictionary<string, short> { ["Patient"] = 1 });

            var paramIds = new Dictionary<Uri, short>
            {
                [SearchParameterNames.IdUri] = 1,
                [SearchParameterNames.LastUpdatedUri] = 2,
            };
            short nextId = 3;
            foreach (var p in parameters)
            {
                paramIds[p.Url] = nextId++;
            }

            SetModelField(model, "_searchParamUriToId", paramIds);
            return model;
        }

        private static void SetModelField(SqlServerFhirModel model, string name, object value) =>
            typeof(SqlServerFhirModel).GetField(name, InstanceFields).SetValue(model, value);

        private readonly struct TestRow : IEquatable<TestRow>
        {
            public TestRow(short resourceTypeId, long resourceSurrogateId, short searchParamId, string value)
            {
                ResourceTypeId = resourceTypeId;
                ResourceSurrogateId = resourceSurrogateId;
                SearchParamId = searchParamId;
                Value = value;
            }

            public short ResourceTypeId { get; }

            public long ResourceSurrogateId { get; }

            public short SearchParamId { get; }

            public string Value { get; }

            public bool Equals(TestRow other) =>
                ResourceTypeId == other.ResourceTypeId &&
                ResourceSurrogateId == other.ResourceSurrogateId &&
                SearchParamId == other.SearchParamId &&
                string.Equals(Value, other.Value, StringComparison.Ordinal);

            public override bool Equals(object obj) => obj is TestRow other && Equals(other);

            public override int GetHashCode() => HashCode.Combine(ResourceTypeId, ResourceSurrogateId, SearchParamId, Value);
        }

        private class DefaultConvertRowGenerator : MergeSearchParameterRowGenerator<StringSearchValue, TestRow>
        {
            public DefaultConvertRowGenerator(SqlServerFhirModel model, SearchParameterToSearchValueTypeMap map)
                : base(model, map)
            {
            }

            internal override bool TryGenerateRow(short resourceTypeId, long resourceRecordId, short searchParamId, StringSearchValue searchValue, HashSet<TestRow> results, out TestRow row)
            {
                row = new TestRow(resourceTypeId, resourceRecordId, searchParamId, searchValue.String);
                return results.Add(row);
            }
        }

        private sealed class OverriddenConvertRowGenerator : DefaultConvertRowGenerator
        {
            public OverriddenConvertRowGenerator(SqlServerFhirModel model, SearchParameterToSearchValueTypeMap map)
                : base(model, map)
            {
            }

            public int ConvertCalls { get; private set; }

            protected override IEnumerable<StringSearchValue> ConvertSearchValue(SearchIndexEntry entry)
            {
                ConvertCalls++;
                var value = (StringSearchValue)entry.Value;
                yield return value;
                yield return new StringSearchValue(value.String.ToUpperInvariant());
            }
        }
    }
}
