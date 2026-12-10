// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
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
using Microsoft.Health.Fhir.Core.Features.Storage;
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
    public class SearchParameterRowGeneratorTests
    {
        private const int RowCount = 1024;
        private const BindingFlags InstanceFields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        [Theory]
        [InlineData("2026-10-01T00:00:00Z")]
        [InlineData("2026-10-01T00:00:00.1234567Z")]
        [InlineData("2026-10-01T05:30:00.0000001+05:30")]
        [InlineData("2026-09-30T17:00:00.9999999-07:00")]
        [InlineData("0001-01-01T00:00:00Z")]
        [InlineData("9999-12-31T23:59:59.9999999Z")]
        public void GivenInstantSearchValue_WhenGeneratingDateRow_ThenBothEndpointsKeepTheSameUtcTick(string literal)
        {
            var parameter = new SearchParameterInfo("start", "start", ValueSets.SearchParamType.Date, new Uri("http://hl7.org/fhir/SearchParameter/Slot-start"));
            var generator = new DateTimeSearchParamListRowGenerator(CreateModel(parameter), new SearchParameterToSearchValueTypeMap());
            DateTimeOffset instant = DateTimeOffset.Parse(literal, CultureInfo.InvariantCulture);

            Assert.True(generator.TryGenerateRow(1, 100, 3, new DateTimeSearchValue(instant), null, out var row));

            Assert.Equal(instant.ToUniversalTime(), row.StartDateTime);
            Assert.Equal(row.StartDateTime, row.EndDateTime);
            Assert.Equal(TimeSpan.Zero, row.StartDateTime.Offset);
            Assert.Equal(TimeSpan.Zero, row.EndDateTime.Offset);
            Assert.False(row.IsLongerThanADay);
        }

        [Theory]
        [InlineData("Token")]
        [InlineData("TokenText")]
        [InlineData("String")]
        [InlineData("Reference")]
        [InlineData("Uri")]
        [InlineData("Number")]
        [InlineData("Quantity")]
        [InlineData("Date")]
        [InlineData("Reference-Token")]
        [InlineData("Token-Token")]
        [InlineData("Token-Date")]
        [InlineData("Token-Quantity")]
        [InlineData("Token-String")]
        [InlineData("Token-Number-Number")]
        public void GivenManyValues_WhenGeneratingRows_ThenDeduplicationUsesAllFieldsAndLinearComparisons(string kind)
        {
            // Arrange
            string[] components = (kind == "TokenText" ? "Token" : kind).Split('-');
            var parameter = new SearchParameterInfo(
                "test",
                "test",
                components.Length == 1 ? Enum.Parse<ValueSets.SearchParamType>(components[0]) : ValueSets.SearchParamType.Composite,
                new Uri("https://example.org/search/test"),
                components.Select(c => new SearchParameterComponentInfo
                {
                    ResolvedSearchParameter = new SearchParameterInfo(c, c, Enum.Parse<ValueSets.SearchParamType>(c)),
                }).ToArray());
            var entries = Enumerable.Range(0, RowCount).Select(i =>
            {
                var value = components.Length == 1 ? CreateValue(components[0], i) : new CompositeSearchValue(
                    components.Select(c => (IReadOnlyList<ISearchValue>)new[] { CreateValue(c, i) }).ToArray());
                return new SearchIndexEntry(parameter, value);
            }).ToArray();
            var resources = Wrap(entries.Concat(entries).ToArray());
            var model = CreateModel(parameter);
            var map = new SearchParameterToSearchValueTypeMap();
            var token = new TokenSearchParamListRowGenerator(model, map);
            var text = new StringSearchParamListRowGenerator(model, map);
            var number = new NumberSearchParamListRowGenerator(model, map);
            var quantity = new QuantitySearchParamListRowGenerator(model, map);
            var date = new DateTimeSearchParamListRowGenerator(model, map);
            var reference = new ReferenceSearchParamListRowGenerator(model, map);
            date.GenerateRows(Array.Empty<MergeResourceWrapper>()).ToArray();

            // Act / Assert
            switch (kind)
            {
                case "Token": AssertRows(token.GenerateRows(resources)); break;
                case "TokenText": AssertRows(new TokenTextListRowGenerator(model, map).GenerateRows(resources)); break;
                case "String": AssertRows(text.GenerateRows(resources)); break;
                case "Reference": AssertRows(reference.GenerateRows(resources)); break;
                case "Uri": AssertRows(new UriSearchParamListRowGenerator(model, map).GenerateRows(resources)); break;
                case "Number": AssertRows(number.GenerateRows(resources)); break;
                case "Quantity": AssertRows(quantity.GenerateRows(resources)); break;
                case "Date": AssertRows(date.GenerateRows(resources)); break;
                case "Reference-Token": AssertRows(new ReferenceTokenCompositeSearchParamListRowGenerator(model, reference, token, map).GenerateRows(resources)); break;
                case "Token-Token": AssertRows(new TokenTokenCompositeSearchParamListRowGenerator(model, token, map).GenerateRows(resources)); break;
                case "Token-Date": AssertRows(new TokenDateTimeCompositeSearchParamListRowGenerator(model, token, date, map).GenerateRows(resources)); break;
                case "Token-Quantity": AssertRows(new TokenQuantityCompositeSearchParamListRowGenerator(model, token, quantity, map).GenerateRows(resources)); break;
                case "Token-String": AssertRows(new TokenStringCompositeSearchParamListRowGenerator(model, token, text, map).GenerateRows(resources)); break;
                case "Token-Number-Number": AssertRows(new TokenNumberNumberCompositeSearchParamListRowGenerator(model, token, number, map).GenerateRows(resources)); break;
                default: throw new NotSupportedException(kind);
            }
        }

        [Theory]
        [InlineData("0.123456789012345678", true)]
        [InlineData("123456789012345678", true)]
        [InlineData("1.234567890123456789", true)]
        [InlineData("1.0000000000000000000", true)]
        [InlineData("0.0000000000000000000", true)]
        [InlineData("999999999999999999", true)]
        [InlineData("1000000000000000000", false)]
        [InlineData("0.0000000000000000001", true)]
        [InlineData("-0.0000000000000000001", true)]
        [InlineData("1.2345678901234567895", true)]
        [InlineData("-1000000000000000000", false)]
        [InlineData("1234567890123456789.123456789012345678", false)]
        public void GivenDecimalValue_WhenValidatingSqlDecimalBounds_ThenValidationMatchesSchemaContract(string valueText, bool expectedToPass)
        {
            decimal value = decimal.Parse(valueText, CultureInfo.InvariantCulture);

            if (expectedToPass)
            {
                var validated = SqlDecimalValidator.Validate(value);
                Assert.Equal(value, validated);
            }
            else
            {
                Assert.Throws<SqlDecimalValueOutOfRangeException>(() => SqlDecimalValidator.Validate(value));
            }
        }

        [Theory]
        [InlineData("99.994", true)]
        [InlineData("99.995", false)]
        [InlineData("-99.994", true)]
        [InlineData("-99.995", false)]
        [InlineData("100", false)]
        public void GivenDecimalValue_WhenRoundingToSqlScale_ThenOverflowIsRejected(string valueText, bool expectedToPass)
        {
            // Arrange
            decimal value = decimal.Parse(valueText, CultureInfo.InvariantCulture);

            // Act / Assert
            if (expectedToPass)
            {
                Assert.Equal(value, SqlDecimalValidator.Validate(value, precision: 4, scale: 2));
            }
            else
            {
                Assert.Throws<SqlDecimalValueOutOfRangeException>(() =>
                    SqlDecimalValidator.Validate(value, precision: 4, scale: 2));
            }
        }

        [Theory]
        [InlineData("Token-Quantity")]
        [InlineData("Token-Number-Number")]
        public void GivenCompositeNumberOrQuantityValue_WhenValueExceedsSqlDecimalContract_ThenRowGenerationThrows(string kind)
        {
            // Arrange
            var model = CreateModel(new SearchParameterInfo(
                kind,
                kind,
                ValueSets.SearchParamType.Composite,
                new Uri("https://example.org/search/" + kind),
                new[]
                {
                    new SearchParameterComponentInfo { ResolvedSearchParameter = new SearchParameterInfo("token", "token", ValueSets.SearchParamType.Token) },
                    new SearchParameterComponentInfo { ResolvedSearchParameter = new SearchParameterInfo(kind == "Token-Quantity" ? "quantity" : "number", kind == "Token-Quantity" ? "quantity" : "number", kind == "Token-Quantity" ? ValueSets.SearchParamType.Quantity : ValueSets.SearchParamType.Number) },
                    kind == "Token-Number-Number" ? new SearchParameterComponentInfo { ResolvedSearchParameter = new SearchParameterInfo("number", "number", ValueSets.SearchParamType.Number) } : null,
                }.Where(c => c != null).ToArray()));

            var map = new SearchParameterToSearchValueTypeMap();
            var token = new TokenSearchParamListRowGenerator(model, map);
            var quantity = new QuantitySearchParamListRowGenerator(model, map);
            var number = new NumberSearchParamListRowGenerator(model, map);
            var value = 1000000000000000000m;

            // Act / Assert
            if (kind == "Token-Quantity")
            {
                Assert.Throws<SqlDecimalValueOutOfRangeException>(() =>
                    new TokenQuantityCompositeSearchParamListRowGenerator(model, token, quantity, map).TryGenerateRow(
                        1,
                        1,
                        1,
                        (new TokenSearchValue("system", "code", "display"), new QuantitySearchValue("system", "mg", value)),
                        new HashSet<Microsoft.Health.Fhir.SqlServer.Features.Schema.Model.TokenQuantityCompositeSearchParamListRow>(),
                        out _));
            }
            else
            {
                Assert.Throws<SqlDecimalValueOutOfRangeException>(() =>
                    new TokenNumberNumberCompositeSearchParamListRowGenerator(model, token, number, map).TryGenerateRow(
                        1,
                        1,
                        1,
                        (new TokenSearchValue("system", "code", "display"), new NumberSearchValue(value), new NumberSearchValue(1m)),
                        new HashSet<Microsoft.Health.Fhir.SqlServer.Features.Schema.Model.TokenNumberNumberCompositeSearchParamListRow>(),
                        out _));
            }
        }

        [Fact]
        public void GivenManyClaims_WhenGeneratingRows_ThenDeduplicationUsesAllFieldsAndLinearComparisons()
        {
            // Arrange
            var model = Substitute.For<ISqlServerFhirModel>();
            model.GetClaimTypeId("role").Returns((byte)1);
            var claims = Enumerable.Range(0, RowCount).Select(i => KeyValuePair.Create("role", $"Role-{i}")).ToArray();
            var resources = Wrap(Array.Empty<SearchIndexEntry>(), claims.Concat(
                claims.Select(c => KeyValuePair.Create(c.Key, c.Value.ToLowerInvariant()))).ToArray());
            var generator = new ResourceWriteClaimListRowGenerator(model);

            // Act
            var rows = AssertRows(generator.GenerateRows(resources));

            // Assert
            Assert.Equal(claims.Select(c => c.Value), rows.Select(r => r.ClaimValue));
        }

        [Fact]
        public void GivenHistoryNullAndVectorEntries_WhenGeneratingSearchRows_ThenOnlyCurrentNonVectorMatchingValuesAreYielded()
        {
            // Arrange
            var tokenParam = new SearchParameterInfo("code", "code", ValueSets.SearchParamType.Token, new Uri("https://example.org/search/code"));
            var vectorParam = new SearchParameterInfo("vec", "vec", ValueSets.SearchParamType.Token, new Uri("https://example.org/search/vec"), vectorConfig: new VectorSearchParameterConfig());
            var stringParam = new SearchParameterInfo("name", "name", ValueSets.SearchParamType.String, new Uri("https://example.org/search/name"));

            var tokenValue = new TokenSearchValue("system", "match", "Match");
            var resources = new[]
            {
                new MergeResourceWrapper(
                    new ResourceWrapper("hist", "1", "Patient", null, null, DateTimeOffset.UnixEpoch, false, new[] { new SearchIndexEntry(tokenParam, new TokenSearchValue("system", "history", "History")) }, null, null, resourceSurrogateId: 1) { IsHistory = true },
                    keepHistory: false,
                    hasVersionToCompare: false),
                new MergeResourceWrapper(
                    new ResourceWrapper("null-indices", "1", "Patient", null, null, DateTimeOffset.UnixEpoch, false, null, null, null, resourceSurrogateId: 2),
                    keepHistory: false,
                    hasVersionToCompare: false),
                new MergeResourceWrapper(
                    new ResourceWrapper(
                        "current",
                        "1",
                        "Patient",
                        null,
                        null,
                        DateTimeOffset.UnixEpoch,
                        false,
                        new[]
                        {
                            new SearchIndexEntry(vectorParam, new TokenSearchValue("system", "vector", "Vector")),
                            new SearchIndexEntry(stringParam, new StringSearchValue("ignored")),
                            new SearchIndexEntry(tokenParam, tokenValue),
                            new SearchIndexEntry(tokenParam, tokenValue),
                        },
                        null,
                        null,
                        resourceSurrogateId: 3),
                    keepHistory: false,
                    hasVersionToCompare: false),
            };

            var generator = new TokenSearchParamListRowGenerator(CreateModel(tokenParam), new SearchParameterToSearchValueTypeMap());

            // Act
            var rows = generator.GenerateRows(resources).ToArray();

            // Assert
            var row = Assert.Single(rows);
            Assert.Equal(3, row.ResourceSurrogateId);
            Assert.Equal("match", row.Code);
        }

        [Fact]
        public void GivenMultipleResources_WhenGeneratingRows_ThenDeduplicationResetsPerResource()
        {
            // Arrange
            var tokenParam = new SearchParameterInfo("code", "code", ValueSets.SearchParamType.Token, new Uri("https://example.org/search/code"));
            var compositeParam = new SearchParameterInfo(
                "comp",
                "comp",
                ValueSets.SearchParamType.Composite,
                new Uri("https://example.org/search/comp"),
                new[]
                {
                    new SearchParameterComponentInfo { ResolvedSearchParameter = new SearchParameterInfo("c1", "c1", ValueSets.SearchParamType.Token) },
                    new SearchParameterComponentInfo { ResolvedSearchParameter = new SearchParameterInfo("c2", "c2", ValueSets.SearchParamType.Token) },
                });

            var tokenEntry = new SearchIndexEntry(tokenParam, new TokenSearchValue("system", "dup", "Dup"));
            var compositeEntry = new SearchIndexEntry(
                compositeParam,
                new CompositeSearchValue(new IReadOnlyList<ISearchValue>[]
                {
                    new[] { new TokenSearchValue("system", "a", "A") },
                    new[] { new TokenSearchValue("system", "b", "B") },
                }));

            // Reuse the same ResourceSurrogateId across both wrappers so rows would collide if
            // deduplication state were not cleared between resources.
            var resources = new[]
            {
                new MergeResourceWrapper(
                    new ResourceWrapper("p1", "1", "Patient", null, null, DateTimeOffset.UnixEpoch, false, new[] { tokenEntry, tokenEntry, compositeEntry, compositeEntry }, null, null, resourceSurrogateId: 42),
                    keepHistory: false,
                    hasVersionToCompare: false),
                new MergeResourceWrapper(
                    new ResourceWrapper("p2", "1", "Patient", null, null, DateTimeOffset.UnixEpoch, false, new[] { tokenEntry, compositeEntry }, null, null, resourceSurrogateId: 42),
                    keepHistory: false,
                    hasVersionToCompare: false),
            };

            var map = new SearchParameterToSearchValueTypeMap();
            var tokenGenerator = new TokenSearchParamListRowGenerator(CreateModel(tokenParam), map);
            var compositeModel = CreateModel(compositeParam);
            var compositeGenerator = new TokenTokenCompositeSearchParamListRowGenerator(
                compositeModel,
                new TokenSearchParamListRowGenerator(compositeModel, map),
                map);

            // Act
            var tokenRows = tokenGenerator.GenerateRows(resources).ToArray();
            var compositeRows = compositeGenerator.GenerateRows(resources).ToArray();

            // Assert
            Assert.Equal(2, tokenRows.Length);
            Assert.Equal(2, compositeRows.Length);
        }

        private static TRow[] AssertRows<TRow>(IEnumerable<TRow> generated)
            where TRow : struct
        {
            using var enumerator = generated.GetEnumerator();
            Assert.True(enumerator.MoveNext());

            // Capture the live iterator's actual deduplication set, including the separate claim generator.
            // Looking up a static comparer alone would miss regressions in constructor/set wiring.
            var set = Assert.Single(enumerator.GetType().GetFields(InstanceFields)
                .Select(f => f.GetValue(enumerator)).OfType<HashSet<TRow>>());
            var rows = new List<TRow> { enumerator.Current };
            while (enumerator.MoveNext())
            {
                rows.Add(enumerator.Current);
            }

            Assert.Equal(RowCount, rows.Count);
            Assert.Equal(RowCount, set.Count);
            var comparer = set.Comparer;
            int comparisons = 0;
            var countingComparer = EqualityComparer<TRow>.Create(
                (left, right) =>
                {
                    comparisons++;
                    return comparer.Equals(left, right);
                },
                comparer.GetHashCode);
            var countedSet = new HashSet<TRow>(countingComparer);
            foreach (var key in set.Concat(set))
            {
                countedSet.Add(key);
            }

            Assert.Equal(RowCount, countedSet.Count);

            // Permit incidental collisions, not the quadratic chain produced by default row hashing.
            Assert.InRange(comparisons, RowCount, RowCount * 4);
            AssertEveryInstanceFieldParticipatesInEquality(comparer);
            return rows.ToArray();
        }

        private static void AssertEveryInstanceFieldParticipatesInEquality<TRow>(IEqualityComparer<TRow> comparer)
            where TRow : struct
        {
            var fields = typeof(TRow).GetFields(InstanceFields);
            Assert.NotEmpty(fields);
            foreach (var field in fields)
            {
                var context = $"{typeof(TRow).Name}.{field.Name}";
                var rows = new List<TRow> { default };
                foreach (var value in GetFieldValues(field))
                {
                    // Boxed mutation covers future fields without maintaining a second field/constructor list.
                    object boxed = default(TRow);
                    field.SetValue(boxed, value);
                    var changed = (TRow)boxed;
                    Assert.False(EqualityComparer<TRow>.Default.Equals(default, changed), $"{context}: mutation must change default equality.");
                    rows.Add(changed);
                }

                foreach (var left in rows)
                {
                    foreach (var right in rows)
                    {
                        bool expected = EqualityComparer<TRow>.Default.Equals(left, right);
                        Assert.True(expected == comparer.Equals(left, right), $"{context}: comparer differs from default equality.");
                        if (expected)
                        {
                            Assert.Equal(comparer.GetHashCode(left), comparer.GetHashCode(right));
                        }
                    }
                }
            }
        }

        private static IEnumerable<object> GetFieldValues(FieldInfo field)
        {
            var underlying = Nullable.GetUnderlyingType(field.FieldType);
            var type = underlying ?? field.FieldType;
            object[] values = type switch
            {
                var t when t == typeof(byte) => new object[] { (byte)1 },
                var t when t == typeof(short) => new object[] { (short)1 },
                var t when t == typeof(long) => new object[] { 1L },
                var t when t == typeof(int) => new object[] { 1 },
                var t when t == typeof(bool) => new object[] { true },
                var t when t == typeof(decimal) => new object[] { 1m, 1.0m, 2m },
                var t when t == typeof(DateTimeOffset) => new object[] { DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.ToOffset(TimeSpan.FromHours(1)), DateTimeOffset.UnixEpoch.AddTicks(1) },
                var t when t == typeof(string) => new object[] { string.Empty, "text", "Text", new string("text".ToCharArray()) },
                _ => throw new NotSupportedException($"Add test values for {field.DeclaringType.Name}.{field.Name} ({field.FieldType})."),
            };
            return underlying == null ? values : values.Prepend(Activator.CreateInstance(underlying));
        }

        private static ISearchValue CreateValue(string kind, int i) => kind switch
        {
            "Token" => new TokenSearchValue("system", $"code-{i}", $"display-{i}"),
            "String" => new StringSearchValue($"text-{i}"),
            "Reference" => new ReferenceSearchValue(ReferenceKind.InternalOrExternal, null, null, $"id-{i}"),
            "Uri" => new UriSearchValue($"https://example.org/{i}", false),
            "Number" => new NumberSearchValue(i + 1m),
            "Quantity" => new QuantitySearchValue("system", "mg", i + 1m),
            "Date" => new DateTimeSearchValue(DateTimeOffset.UnixEpoch.AddDays(i)),
            _ => throw new NotSupportedException(kind),
        };

        private static MergeResourceWrapper[] Wrap(SearchIndexEntry[] entries, KeyValuePair<string, string>[] claims = null) =>
            new[]
            {
                new MergeResourceWrapper(
                    new ResourceWrapper("id", "1", "Patient", null, null, DateTimeOffset.UnixEpoch, false, entries, null, claims, resourceSurrogateId: 1),
                    keepHistory: false,
                    hasVersionToCompare: false),
            };

        private static SqlServerFhirModel CreateModel(SearchParameterInfo parameter)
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
            SetModelField(model, "_searchParamUriToId", new Dictionary<Uri, short>
            {
                [SearchParameterNames.IdUri] = 1,
                [SearchParameterNames.LastUpdatedUri] = 2,
                [parameter.Url] = 3,
            });
            foreach (var field in new[] { "_systemToId", "_quantityCodeToId" })
            {
                var cache = new FhirMemoryCache<int>(field, NullLogger.Instance, ignoreCase: true);
                Assert.True(cache.TryAdd("system", 1));
                Assert.True(cache.TryAdd("mg", 2));
                SetModelField(model, field, cache);
            }

            return model;
        }

        private static void SetModelField(SqlServerFhirModel model, string name, object value) =>
            typeof(SqlServerFhirModel).GetField(name, InstanceFields).SetValue(model, value);
    }
}
