// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search.Verification;

/// <summary>
/// Bounded executable verification against in-memory FHIR R4 semantics. The input is the original Core
/// request and the resource graph, without SQL, index rows or continuations. Database behavior, exact
/// collations and query-plan selection require live SQL Server integration tests.
/// </summary>
internal sealed class FhirSearchReferenceOracle(IReadOnlyList<FhirFixture> records)
{
    internal FhirFixture[] Matches(SearchOptions options)
    {
        var versions = options.ResourceVersionTypes;
        var terms = Terms(options.Expression).ToArray();
        var resources = records.Where(r => !r.Invisible &&
            (r.History ? versions.HasFlag(ResourceVersionType.History) : versions.HasFlag(ResourceVersionType.Latest) || versions.HasFlag(ResourceVersionType.SoftDeleted)) &&
            (r.Deleted ? versions.HasFlag(ResourceVersionType.SoftDeleted) : versions.HasFlag(ResourceVersionType.Latest) || versions.HasFlag(ResourceVersionType.History)) &&
            MatchesAll(r, terms));
        var (field, direction) = options.Sort.FirstOrDefault();
        bool descending = direction == SortOrder.Descending;
        return field?.Code switch
        {
            null or "_type" => descending
                ? resources.OrderByDescending(r => FhirFixture.TypeId(r.Type)).ThenByDescending(r => r.Sid).ToArray()
                : resources.OrderBy(r => FhirFixture.TypeId(r.Type)).ThenBy(r => r.Sid).ToArray(),
            "_lastUpdated" => descending ? resources.OrderByDescending(r => r.Updated).ToArray() : resources.OrderBy(r => r.Updated).ToArray(),
            "name" => (descending ? resources.OrderByDescending(r => r.Name, StringComparer.OrdinalIgnoreCase) :
                resources.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase)).ThenBy(r => r.Sid).ToArray(),
            "date" => (descending ? resources.OrderByDescending(r => r.Dates.Max(d => (int?)d.Start)) :
                resources.OrderBy(r => r.Dates.Min(d => (int?)d.Start))).ThenBy(r => r.Sid).ToArray(),
            _ => throw new NotSupportedException(field.Code),
        };
    }

    internal FhirFixture[] Includes(SearchOptions options, IReadOnlyList<FhirFixture> page)
    {
        var terms = Terms(options.Expression).ToArray();
        var included = new HashSet<FhirFixture>();
        foreach (var edge in terms.OfType<IncludeExpression>().OrderBy(i => i.Iterate))
        {
            var seeds = edge.Iterate ? page.Concat(included).ToArray() : page;
            foreach (var candidate in records.Where(Current).Except(page))
            {
                if (edge.AllowedResourceTypesByScope != null && !edge.AllowedResourceTypesByScope.Contains(candidate.Type))
                {
                    continue;
                }

                bool matches = seeds.Any(seed =>
                {
                    var source = edge.Reversed ? candidate : seed;
                    var target = edge.Reversed ? seed : candidate;
                    return (edge.SourceResourceType is null or "*" || source.Type == edge.SourceResourceType) &&
                        (edge.TargetResourceType == null || target.Type == edge.TargetResourceType) &&
                        References(source, target, edge.ReferenceSearchParameter?.Code);
                });
                if (matches && terms.Where(t => t is CompartmentSearchExpression || t.IsSmartV2UnionExpressionForScopesSearchParameters).All(t => Evaluate(candidate, t)))
                {
                    included.Add(candidate);
                }
            }
        }

        return included.OrderBy(r => FhirFixture.TypeId(r.Type)).ThenBy(r => r.Sid).ToArray();
    }

    private static IEnumerable<Expression> Terms(Expression expression) => expression switch
    {
        null => [],
        MultiaryExpression { MultiaryOperation: MultiaryOperator.And, IsSmartV2UnionExpressionForScopesSearchParameters: false } andGroup =>
            andGroup.Expressions.SelectMany(Terms),
        _ => [expression],
    };

    private static bool Current(FhirFixture r) => !r.History && !r.Deleted && !r.Invisible;

    private static bool References(FhirFixture source, FhirFixture target, string field) =>
        source.ExternalBase == null && ((field is null or "subject" && target.Type == "Patient" && source.Subject == target.Id) ||
            (field is null or "encounter" && target.Type == "Encounter" && source.Encounter == target.Id));

    private bool MatchesAll(FhirFixture resource, Expression[] terms)
    {
        var dates = terms.OfType<SearchParameterExpression>().Where(t => t.Parameter.Code == "date").ToArray();
        if (dates.Length == 2 && dates.Any(d => d.Expression is BinaryExpression { FieldName: FieldName.DateTimeEnd }) &&
            dates.Any(d => d.Expression is BinaryExpression { FieldName: FieldName.DateTimeStart }))
        {
            if (!resource.Dates.Any(period => dates.All(d => Field(resource, d.Expression, period))))
            {
                return false;
            }
        }

        return terms.All(term => Evaluate(resource, term));
    }

    private bool Evaluate(FhirFixture r, Expression term) => term switch
    {
        IncludeExpression => true,
        CompartmentSearchExpression compartment => r.Type == compartment.CompartmentType ? r.Id == compartment.CompartmentId :
            r.ExternalBase == null && r.Subject == compartment.CompartmentId,
        UnionExpression union => union.Expressions.Any(x => Evaluate(r, x)),
        MultiaryExpression { MultiaryOperation: MultiaryOperator.And } group => group.Expressions.All(x => Evaluate(r, x)),
        MultiaryExpression group => group.Expressions.Any(x => Evaluate(r, x)),
        NotExpression not => !Evaluate(r, not.Expression),
        ChainedExpression chain => records.Where(Current).Any(other =>
            Linked(chain, chain.Reversed ? other : r, chain.Reversed ? r : other) && Evaluate(other, chain.Expression)),
        MissingSearchParameterExpression missing => (Read(r, missing.Parameter.Code) == null) == missing.IsMissing,
        SearchParameterExpression { Expression: NotExpression not } parameter => !AnyValue(r, parameter.Parameter.Code, not.Expression),
        SearchParameterExpression parameter => AnyValue(r, parameter.Parameter.Code, parameter.Expression),
        _ => throw new NotSupportedException(term.ToString()),
    };

    private static bool Linked(ChainedExpression chain, FhirFixture source, FhirFixture target) =>
        chain.ResourceTypes.Contains(source.Type) && chain.TargetResourceTypes.Contains(target.Type) && References(source, target, chain.ReferenceSearchParameter.Code);

    private static object Read(FhirFixture r, string field) => field switch
    {
        "_type" => r.Type,
        "_lastUpdated" => r.Updated,
        "code" => r.Code,
        "name" => r.Name,
        "gender" => r.Gender,
        "date" => r.Dates.Length == 0 ? null : r.Dates,
        "subject" => r.Subject,
        "encounter" => r.Encounter,
        "url" => r.Uri,
        "value-number" => r.Number,
        "value-quantity" => r.Quantity,
        _ => throw new NotSupportedException(field),
    };

    private static bool AnyValue(FhirFixture r, string field, Expression expression) =>
        Read(r, field) switch
        {
            null => false,
            ValueTuple<int, int>[] dates => dates.Any(period => Field(r, expression, period)),
            var value => Field(r, expression, value),
        };

    private static bool Field(FhirFixture r, Expression expression, object value) => expression switch
    {
        MultiaryExpression { MultiaryOperation: MultiaryOperator.And } andGroup => andGroup.Expressions.All(e => Field(r, e, value)),
        MultiaryExpression group => group.Expressions.Any(e => Field(r, e, value)),
        BinaryExpression binary => Compare(binary, value),
        InExpression<string> list => list.Values.Contains((string)value),
        StringExpression text => CompareText(text, r, value),
        MissingFieldExpression { FieldName: FieldName.ReferenceBaseUri } => r.ExternalBase == null,
        _ => throw new NotSupportedException(expression.ToString()),
    };

    private static bool CompareText(StringExpression text, FhirFixture r, object item)
    {
        string value = text.FieldName switch
        {
            FieldName.ReferenceResourceType => "Patient",
            FieldName.ReferenceBaseUri => r.ExternalBase,
            _ => (string)item,
        };
        var comparison = text.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return text.StringOperator switch
        {
            StringOperator.Equals => string.Equals(value, text.Value, comparison),
            StringOperator.StartsWith => value.StartsWith(text.Value, comparison),
            StringOperator.Contains => value.Contains(text.Value, comparison),
            _ => throw new NotSupportedException(text.ToString()),
        };
    }

    private static bool Compare(BinaryExpression predicate, object value)
    {
        if (value is ValueTuple<int, int> period)
        {
            value = FhirFixture.At(predicate.FieldName == FieldName.DateTimeStart ? period.Item1 : period.Item2);
        }

        int difference = ((IComparable)value).CompareTo(predicate.Value);
        return predicate.BinaryOperator switch
        {
            BinaryOperator.GreaterThan => difference > 0,
            BinaryOperator.GreaterThanOrEqual => difference >= 0,
            BinaryOperator.LessThan => difference < 0,
            BinaryOperator.LessThanOrEqual => difference <= 0,
            BinaryOperator.Equal => difference == 0,
            BinaryOperator.NotEqual => difference != 0,
            _ => throw new NotSupportedException(predicate.ToString()),
        };
    }
}
