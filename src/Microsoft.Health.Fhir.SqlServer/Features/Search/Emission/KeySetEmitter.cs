// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Health.Fhir.SqlServer.Features.Schema.Model;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Emission;

internal enum PhysicalShape
{
    SemiJoin,
    KeyJoin,
}

internal sealed class KeySetEmitter(
    ISqlServerFhirModel model,
    HashingSqlQueryParameterManager parameters,
    LeafPredicateEmitter leaves,
    CompartmentAuthEmitter compartments,
    PhysicalShape physicalShape)
{
    private static readonly RowShape ResourceKeys = new(ColumnSet.Key, [new(ColumnSet.Key, KeyProvenance.Index)], [], StatementId.Match, AuthDomain.Matches);
    private static readonly RowShape RepeatedKeys = ResourceKeys with { UniqueKeys = [] };
    private int _alias;

    internal static string EnsureUnique(string sql, RowShape shape)
    {
        if (shape.IsUniqueOn(shape.AvailableColumns))
        {
            return sql;
        }

        if (shape.AvailableColumns != ColumnSet.Key && shape.AvailableColumns != (ColumnSet.Key | ColumnSet.SortValue))
        {
            throw new InvalidOperationException("Only narrow keys can be deduplicated.");
        }

        var columns = shape.AvailableColumns == ColumnSet.Key ? "T1, Sid1" : "T1, Sid1, SortValue";
        return $"SELECT DISTINCT {columns} FROM ({sql}) AS repeated";
    }

    internal static string Types(string column, EquatableArray<short> ids) => ids.Count switch
    {
        0 => "1 = 0",
        1 => $"{column} = {ids[0]}",
        _ => $"{column} IN ({string.Join(", ", ids)})",
    };

    internal string EmitKeySet(MatchFilter filter, SearchScope scope)
    {
        if (filter is MatchFilter.Or union)
        {
            var branches = union.Operands.Select(branch => EmitKeySet(branch, scope));
            return EnsureUnique(string.Join("\nUNION ALL\n", branches), RepeatedKeys);
        }

        var terms = MatchFilterFactory.Conjuncts(filter).ToList();
        var predicates = Scope(scope);
        var joins = new List<string>();
        string from = "dbo.Resource r";
        var driver = terms.OfType<MatchFilter.TableExists>().FirstOrDefault();
        if (driver != null)
        {
            terms.Remove(driver);
            from = $"({ProbeKeys(driver.Probe, scope.Types)}) AS seed JOIN dbo.Resource r ON r.ResourceTypeId = seed.T1 AND r.ResourceSurrogateId = seed.Sid1";
        }

        foreach (var term in terms)
        {
            if (term is MatchFilter.Or || (physicalShape == PhysicalShape.KeyJoin && term is MatchFilter.TableExists))
            {
                string keys = term is MatchFilter.TableExists exists ? ProbeKeys(exists.Probe, scope.Types) : EmitKeySet(term, scope);
                var alias = $"keys{++_alias}";
                joins.Add($"JOIN ({keys}) AS {alias} ON {alias}.T1 = r.ResourceTypeId AND {alias}.Sid1 = r.ResourceSurrogateId");
            }
            else if (term is MatchFilter.ResourcePredicate resource)
            {
                // A derived probe exposes only T1 and Sid1, so unqualified resource columns remain unambiguous.
                predicates.Add(leaves.Scalar(resource.Predicate, ResourceTableSearchParameterQueryGenerator.Instance));
            }
            else if (term is not MatchFilter.All)
            {
                predicates.Add(EmitPredicate(term, new("r")));
            }
        }

        var where = predicates.Count == 0 ? string.Empty : "\nWHERE " + string.Join("\nAND ", predicates);
        return EnsureUnique($"SELECT r.ResourceTypeId AS T1, r.ResourceSurrogateId AS Sid1 FROM {from}\n{string.Join("\n", joins)}{where}", ResourceKeys);
    }

    internal string Authorize(TraversalAuth auth, string candidate)
    {
        var predicates = new List<string>();
        if (auth.AllowedTypes.IsRestricted)
        {
            predicates.Add(Types($"{candidate}.ResourceTypeId", auth.AllowedTypes.Ids));
        }

        if (auth.Compartment != null)
        {
            predicates.Add(compartments.Emit(auth.Compartment, candidate));
        }

        if (auth.GranularScope is not MatchFilter.All)
        {
            predicates.Add(EmitPredicate(auth.GranularScope, new(candidate)));
        }

        return predicates.Count == 0 ? string.Empty : " AND " + string.Join(" AND ", predicates);
    }

    internal string EmitPredicate(MatchFilter filter, KeyAlias key)
    {
        switch (filter)
        {
            case MatchFilter.All:
                return "1 = 1";
            case MatchFilter.Empty:
                return "1 = 0";
            case MatchFilter.And andFilter:
                return "(" + string.Join(" AND ", andFilter.Operands.Select(child => EmitPredicate(child, key))) + ")";
            case MatchFilter.Or orFilter:
                return "(" + string.Join(" OR ", orFilter.Operands.Select(child => EmitPredicate(child, key))) + ")";
            case MatchFilter.TableExists exists:
                return TablePredicate(exists.Probe, key);
            case MatchFilter.TableNotExists missing:
                return "NOT " + TablePredicate(missing.Probe, key);
            case MatchFilter.ResourcePredicate resource:
                return $"EXISTS (SELECT 1 FROM dbo.Resource scalarRow WHERE {key.Correlate("scalarRow")} AND {leaves.Scalar(resource.Predicate, ResourceTableSearchParameterQueryGenerator.Instance)})";
            case MatchFilter.Compartment compartment:
                return $"EXISTS (SELECT 1 FROM dbo.CompartmentAssignment ca WHERE {key.Correlate("ca")} AND ca.IsHistory = 0 AND {leaves.Emit(compartment.Expression, CompartmentQueryGenerator.Instance)})";
            case MatchFilter.NotReferenced absent:
                var source = absent.Expression.SourceResourceType == null ? string.Empty : $" AND a.ResourceTypeId = {model.GetResourceTypeId(absent.Expression.SourceResourceType)}";
                var id = absent.Expression.ReferenceSearchParameter == null ? string.Empty : $" AND a.SearchParamId = {model.GetSearchParamId(absent.Expression.ReferenceSearchParameter.Url)}";
                return $"({key.Current} AND NOT EXISTS (SELECT 1 FROM dbo.ReferenceSearchParam a WHERE a.ReferenceResourceTypeId = {key.Name}.ResourceTypeId AND a.ReferenceResourceId = {key.Name}.ResourceId{source}{id}))";
            case MatchFilter.NotReferencing unassigned:
                return $"({key.Current} AND {key.Name}.ResourceTypeId = {model.GetResourceTypeId(unassigned.Expression.SourceResourceType)} AND NOT EXISTS (SELECT 1 FROM dbo.ReferenceSearchParam a WHERE {key.Correlate("a")} AND a.SearchParamId = {model.GetSearchParamId(unassigned.Expression.ReferenceSearchParameter.Url)}))";
            case MatchFilter.Chain chain:
                return Chain(chain, key);
            default:
                throw new NotSupportedException(filter.GetType().Name);
        }
    }

    private List<string> Scope(SearchScope scope)
    {
        var predicates = new List<string>();
        if (scope.Types.IsRestricted)
        {
            predicates.Add(Types("r.ResourceTypeId", scope.Types.Ids));
        }

        if (scope.Versions.IsHistory is bool history)
        {
            predicates.Add($"r.IsHistory = {(history ? 1 : 0)}");
        }

        if (scope.Versions.IsDeleted is bool deleted)
        {
            predicates.Add($"r.IsDeleted = {(deleted ? 1 : 0)}");
        }

        if (scope.Versions.ExcludeInvisible)
        {
            predicates.Add("r.RawResource <> 0xF");
        }

        if (scope.SurrogateIds.Min is long min)
        {
            predicates.Add($"r.ResourceSurrogateId >= {parameters.AddParameter(VLatest.Resource.ResourceSurrogateId, min, false)}");
        }

        if (scope.SurrogateIds.Max is long max)
        {
            predicates.Add($"r.ResourceSurrogateId <= {parameters.AddParameter(VLatest.Resource.ResourceSurrogateId, max, false)}");
        }

        return predicates;
    }

    private string ProbeKeys(TableProbe probe, ResourceTypeSet types)
    {
        var restriction = types.IsRestricted ? Types("p.ResourceTypeId", types.Ids) + " AND " : string.Empty;
        var select = $"SELECT p.ResourceTypeId AS T1, p.ResourceSurrogateId AS Sid1 FROM {probe.Generator.Table.TableName} p WHERE {restriction}";
        var sql = probe.Arms.Count <= 1
            ? select + leaves.Probe(probe)
            : string.Join("\nUNION ALL\n", probe.Arms.Select(arm => select + leaves.Probe(probe with { Arms = [arm] })));
        return EnsureUnique(sql, RepeatedKeys);
    }

    private string TablePredicate(TableProbe probe, KeyAlias key) =>
        $"EXISTS (SELECT 1 FROM {probe.Generator.Table.TableName} p WHERE {key.Correlate("p")} AND {leaves.Probe(probe)})";

    private string Chain(MatchFilter.Chain chain, KeyAlias key)
    {
        var link = chain.Link;
        var suffix = ++_alias;
        var reference = $"link{suffix}";
        var candidate = new KeyAlias(link.Reversed ? $"refSource{suffix}" : $"refTarget{suffix}");
        var source = link.Reversed ? candidate : key;
        var target = link.Reversed ? key : candidate;
        var sourceKey = source.Correlate(reference);
        var targetKey = $"{reference}.ReferenceResourceTypeId = {target.Name}.ResourceTypeId AND {reference}.ReferenceResourceId = {target.Name}.ResourceId";
        return $"""
            EXISTS (SELECT 1 FROM dbo.ReferenceSearchParam {reference}
            JOIN dbo.Resource {candidate.Name} ON {(link.Reversed ? sourceKey : targetKey)}
            WHERE {(link.Reversed ? targetKey : sourceKey)}
            AND {reference}.BaseUri IS NULL AND {reference}.SearchParamId = {link.ReferenceSearchParamId}
            AND {Types($"{reference}.ResourceTypeId", link.SourceTypes)}
            AND {Types($"{reference}.ReferenceResourceTypeId", link.TargetTypes)}
            AND {candidate.Current}{Authorize(link.Auth, candidate.Name)}
            AND {EmitPredicate(chain.Target, candidate)})
            """;
    }

    internal readonly record struct KeyAlias(string Name)
    {
        internal string Current => $"{Name}.IsHistory = 0 AND {Name}.IsDeleted = 0";

        internal string Correlate(string other) => $"{other}.ResourceTypeId = {Name}.ResourceTypeId AND {other}.ResourceSurrogateId = {Name}.ResourceSurrogateId";
    }
}
