// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Linq;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.ValueSets;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search.Verification;

internal static class SearchFields
{
    internal static readonly SearchParameterInfo ResourceType = new("_type", "_type", SearchParamType.Token, SearchParameterNames.ResourceTypeUri);
    internal static readonly SearchParameterInfo LastUpdated = new("_lastUpdated", "_lastUpdated", SearchParamType.Date, SearchParameterNames.LastUpdatedUri);
    internal static readonly SearchParameterInfo Code = Field("code", SearchParamType.Token);
    internal static readonly SearchParameterInfo Gender = Field("gender", SearchParamType.Token);
    internal static readonly SearchParameterInfo Name = Field("name", SearchParamType.String);
    internal static readonly SearchParameterInfo Date = Field("date", SearchParamType.Date);
    internal static readonly SearchParameterInfo Subject = Field("subject", SearchParamType.Reference, FhirFixture.Patient);
    internal static readonly SearchParameterInfo Encounter = Field("encounter", SearchParamType.Reference, FhirFixture.EncounterType);
    internal static readonly SearchParameterInfo Number = Field("value-number", SearchParamType.Number);
    internal static readonly SearchParameterInfo Quantity = Field("value-quantity", SearchParamType.Quantity);
    internal static readonly SearchParameterInfo UriField = Field("url", SearchParamType.Uri);
    internal static readonly SearchParameterInfo Performer = Field("performer", SearchParamType.Reference, FhirFixture.Patient);
    internal static readonly SearchParameterInfo DerivedFrom = Field("derived-from", SearchParamType.Reference, FhirFixture.Observation);
    private static readonly SearchParameterInfo[] Fields = [Code, Gender, Name, Date, Subject, Encounter, Number, Quantity, UriField, ResourceType, LastUpdated, Performer, DerivedFrom];

    internal static short Id(Uri uri) => checked((short)(10 + Array.IndexOf(Fields, Fields.Single(p => p.Url == uri))));

    internal static Expression Token(SearchParameterInfo field, string value) =>
        Expression.SearchParameter(field, Expression.StringEquals(FieldName.TokenCode, null, value, false));

    internal static Expression OfType(string type) => Token(ResourceType, type);

    internal static Expression Updated(BinaryOperator op, int day) =>
        Expression.SearchParameter(LastUpdated, new BinaryExpression(op, FieldName.DateTimeStart, null, FhirFixture.At(day)));

    internal static IncludeExpression Include(bool reversed = false, string[] allowed = null) =>
        new([reversed ? "Patient" : "Observation"], Subject, "Observation", "Patient", ["Patient"], false, reversed, false, allowed);

    internal static ChainedExpression Chain(Expression target, bool reversed = false) =>
        new(["Observation"], Subject, ["Patient"], reversed, target);

    internal static SearchOptions SortedReplay(SortOrder direction)
    {
        var options = Request(Expression.And(OfType("Patient"), Include(true)), 2);
        options.Sort = [(Name, direction)];
        options.IncludeCount = 1;
        options.IncludesOperationSupported = true;
        return options;
    }

    internal static SearchOptions Request(Expression expression, int size = 3) => new()
    {
        Expression = expression,
        MaxItemCount = size,
        IncludeCount = 32,
        Sort = [],
        UnsupportedSearchParams = [],
        IncludeTotal = TotalType.Accurate,
        NormalizedQueryShape = "fixture",
    };

    private static SearchParameterInfo Field(string code, SearchParamType type, params string[] targets) =>
        new(code, code, type, new Uri($"http://example.org/{code}"), targetResourceTypes: targets);
}
