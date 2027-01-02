// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Text;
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
    StringBuilder sql,
    ISqlServerFhirModel model,
    HashingSqlQueryParameterManager parameters,
    LeafPredicateEmitter leaves,
    CompartmentAuthEmitter compartments,
    PhysicalShape physicalShape)
{
    private static readonly RowShape ResourceKeys = new(ColumnSet.Key, [new(ColumnSet.Key, KeyProvenance.Index)], [], StatementId.Match, AuthDomain.Matches);
    private static readonly RowShape RepeatedKeys = ResourceKeys with { UniqueKeys = [] };
    private int _alias;

    /// <summary>Starts deduplicating the rows written next, unless their shape is already unique.</summary>
    /// <returns>The text that closes the deduplication after the rows.</returns>
    internal static string OpenUnique(StringBuilder sql, RowShape shape)
    {
        if (shape.IsUniqueOn(shape.AvailableColumns))
        {
            return string.Empty;
        }

        if (shape.AvailableColumns != ColumnSet.Key && shape.AvailableColumns != (ColumnSet.Key | ColumnSet.SortValue))
        {
            throw new InvalidOperationException("Only narrow keys can be deduplicated.");
        }

        sql.Append(shape.AvailableColumns == ColumnSet.Key ? "SELECT DISTINCT T1, Sid1 FROM (" : "SELECT DISTINCT T1, Sid1, SortValue FROM (");
        return ") AS repeated";
    }

    internal static void Types(StringBuilder sql, string alias, string column, EquatableArray<short> ids)
    {
        switch (ids.Count)
        {
            case 0:
                sql.Append("1 = 0");
                break;
            case 1:
                sql.Append($"{alias}.{column} = {ids[0]}");
                break;
            default:
                sql.Append($"{alias}.{column} IN (");
                for (int i = 0; i < ids.Count; i++)
                {
                    sql.Append(i == 0 ? string.Empty : ", ").Append(ids[i]);
                }

                sql.Append(')');
                break;
        }
    }

    internal void EmitKeySet(MatchFilter filter, SearchScope scope)
    {
        if (filter is MatchFilter.Or union)
        {
            var closeUnion = OpenUnique(sql, RepeatedKeys);
            for (int i = 0; i < union.Operands.Count; i++)
            {
                sql.Append(i == 0 ? string.Empty : "\nUNION ALL\n");
                EmitKeySet(union.Operands[i], scope);
            }

            sql.Append(closeUnion);
            return;
        }

        var terms = MatchFilterFactory.Conjuncts(in filter);
        int driver = -1;
        for (int i = 0; i < terms.Length; i++)
        {
            if (terms[i] is MatchFilter.TableExists)
            {
                driver = i;
                break;
            }
        }

        var close = OpenUnique(sql, ResourceKeys);
        sql.Append("SELECT r.ResourceTypeId AS T1, r.ResourceSurrogateId AS Sid1 FROM ");
        if (driver < 0)
        {
            sql.Append("dbo.Resource r");
        }
        else
        {
            sql.Append('(');
            ProbeKeys(((MatchFilter.TableExists)terms[driver]).Probe, scope.Types);
            sql.Append(") AS seed JOIN dbo.Resource r ON r.ResourceTypeId = seed.T1 AND r.ResourceSurrogateId = seed.Sid1");
        }

        sql.Append('\n');
        bool joined = false;
        for (int i = 0; i < terms.Length; i++)
        {
            if (i == driver || !IsJoin(terms[i]))
            {
                continue;
            }

            sql.Append(joined ? "\nJOIN (" : "JOIN (");
            joined = true;
            if (terms[i] is MatchFilter.TableExists exists)
            {
                ProbeKeys(exists.Probe, scope.Types);
            }
            else
            {
                EmitKeySet(terms[i], scope);
            }

            int alias = ++_alias;
            sql.Append($") AS keys{alias} ON keys{alias}.T1 = r.ResourceTypeId AND keys{alias}.Sid1 = r.ResourceSurrogateId");
        }

        bool filtered = Scope(scope);
        for (int i = 0; i < terms.Length; i++)
        {
            if (i == driver || IsJoin(terms[i]) || terms[i] is MatchFilter.All)
            {
                continue;
            }

            Where(ref filtered);
            if (terms[i] is MatchFilter.ResourcePredicate resource)
            {
                // A derived probe exposes only T1 and Sid1, so unqualified resource columns remain unambiguous.
                leaves.Scalar(resource.Predicate, ResourceTableSearchParameterQueryGenerator.Instance);
            }
            else
            {
                EmitPredicate(terms[i], new("r"));
            }
        }

        sql.Append(close);
    }

    internal void Authorize(TraversalAuth auth, string candidate)
    {
        if (auth.AllowedTypes.IsRestricted)
        {
            sql.Append(" AND ");
            Types(sql, candidate, "ResourceTypeId", auth.AllowedTypes.Ids);
        }

        if (auth.Compartment != null)
        {
            sql.Append(" AND ").Append(compartments.Emit(auth.Compartment, candidate));
        }

        if (auth.GranularScope is not MatchFilter.All)
        {
            sql.Append(" AND ");
            EmitPredicate(auth.GranularScope, new(candidate));
        }
    }

    internal void EmitPredicate(MatchFilter filter, KeyAlias key)
    {
        switch (filter)
        {
            case MatchFilter.All:
                sql.Append("1 = 1");
                break;
            case MatchFilter.Empty:
                sql.Append("1 = 0");
                break;
            case MatchFilter.And andFilter:
                Group(andFilter.Operands, " AND ", key);
                break;
            case MatchFilter.Or orFilter:
                Group(orFilter.Operands, " OR ", key);
                break;
            case MatchFilter.TableExists exists:
                TablePredicate(exists.Probe, key);
                break;
            case MatchFilter.TableNotExists missing:
                sql.Append("NOT ");
                TablePredicate(missing.Probe, key);
                break;
            case MatchFilter.ResourcePredicate resource:
                sql.Append("EXISTS (SELECT 1 FROM dbo.Resource scalarRow WHERE ");
                key.Correlate(sql, "scalarRow");
                sql.Append(" AND ");
                leaves.Scalar(resource.Predicate, ResourceTableSearchParameterQueryGenerator.Instance);
                sql.Append(')');
                break;
            case MatchFilter.Compartment compartment:
                sql.Append("EXISTS (SELECT 1 FROM dbo.CompartmentAssignment ca WHERE ");
                key.Correlate(sql, "ca");
                sql.Append(" AND ca.IsHistory = 0 AND ");
                leaves.Emit(compartment.Expression, CompartmentQueryGenerator.Instance);
                sql.Append(')');
                break;
            case MatchFilter.NotReferenced absent:
                sql.Append('(');
                key.Current(sql);
                sql.Append($" AND NOT EXISTS (SELECT 1 FROM dbo.ReferenceSearchParam a WHERE a.ReferenceResourceTypeId = {key.Name}.ResourceTypeId AND a.ReferenceResourceId = {key.Name}.ResourceId");
                if (absent.Expression.SourceResourceType != null)
                {
                    sql.Append($" AND a.ResourceTypeId = {model.GetResourceTypeId(absent.Expression.SourceResourceType)}");
                }

                if (absent.Expression.ReferenceSearchParameter != null)
                {
                    sql.Append($" AND a.SearchParamId = {model.GetSearchParamId(absent.Expression.ReferenceSearchParameter.Url)}");
                }

                sql.Append("))");
                break;
            case MatchFilter.NotReferencing unassigned:
                sql.Append('(');
                key.Current(sql);
                sql.Append($" AND {key.Name}.ResourceTypeId = {model.GetResourceTypeId(unassigned.Expression.SourceResourceType)} AND NOT EXISTS (SELECT 1 FROM dbo.ReferenceSearchParam a WHERE ");
                key.Correlate(sql, "a");
                sql.Append($" AND a.SearchParamId = {model.GetSearchParamId(unassigned.Expression.ReferenceSearchParameter.Url)}))");
                break;
            case MatchFilter.Chain chain:
                Chain(chain, key);
                break;
            default:
                throw new NotSupportedException(filter.GetType().Name);
        }
    }

    private bool IsJoin(MatchFilter term) =>
        term is MatchFilter.Or || (physicalShape == PhysicalShape.KeyJoin && term is MatchFilter.TableExists);

    private void Group(EquatableArray<MatchFilter> operands, string separator, KeyAlias key)
    {
        sql.Append('(');
        for (int i = 0; i < operands.Count; i++)
        {
            sql.Append(i == 0 ? string.Empty : separator);
            EmitPredicate(operands[i], key);
        }

        sql.Append(')');
    }

    private bool Scope(SearchScope scope)
    {
        bool filtered = false;
        if (scope.Types.IsRestricted)
        {
            Where(ref filtered);
            Types(sql, "r", "ResourceTypeId", scope.Types.Ids);
        }

        if (scope.Versions.IsHistory is bool history)
        {
            Where(ref filtered);
            sql.Append(history ? "r.IsHistory = 1" : "r.IsHistory = 0");
        }

        if (scope.Versions.IsDeleted is bool deleted)
        {
            Where(ref filtered);
            sql.Append(deleted ? "r.IsDeleted = 1" : "r.IsDeleted = 0");
        }

        if (scope.Versions.ExcludeInvisible)
        {
            Where(ref filtered);
            sql.Append("r.RawResource <> 0xF");
        }

        if (scope.SurrogateIds.Min is long min)
        {
            Where(ref filtered);
            sql.Append($"r.ResourceSurrogateId >= {parameters.AddParameter(VLatest.Resource.ResourceSurrogateId, min, false)}");
        }

        if (scope.SurrogateIds.Max is long max)
        {
            Where(ref filtered);
            sql.Append($"r.ResourceSurrogateId <= {parameters.AddParameter(VLatest.Resource.ResourceSurrogateId, max, false)}");
        }

        return filtered;
    }

    private void Where(ref bool filtered)
    {
        sql.Append(filtered ? "\nAND " : "\nWHERE ");
        filtered = true;
    }

    private void ProbeKeys(TableProbe probe, ResourceTypeSet types)
    {
        var arms = probe.Arms.AsSpan();
        if (arms.Length <= 1)
        {
            // One SELECT deduplicates its own rows.
            ProbeArm("SELECT DISTINCT", probe, arms, types);
            return;
        }

        var close = OpenUnique(sql, RepeatedKeys);
        for (int i = 0; i < arms.Length; i++)
        {
            sql.Append(i == 0 ? string.Empty : "\nUNION ALL\n");
            ProbeArm("SELECT", probe, arms.Slice(i, 1), types);
        }

        sql.Append(close);
    }

    private void ProbeArm(string select, TableProbe probe, ReadOnlySpan<ScalarPredicate> arms, ResourceTypeSet types)
    {
        sql.Append($"{select} p.ResourceTypeId AS T1, p.ResourceSurrogateId AS Sid1 FROM {probe.Generator.Table.TableName} p WHERE ");
        if (types.IsRestricted)
        {
            Types(sql, "p", "ResourceTypeId", types.Ids);
            sql.Append(" AND ");
        }

        leaves.Probe(probe, arms);
    }

    private void TablePredicate(TableProbe probe, KeyAlias key)
    {
        sql.Append($"EXISTS (SELECT 1 FROM {probe.Generator.Table.TableName} p WHERE ");
        key.Correlate(sql, "p");
        sql.Append(" AND ");
        leaves.Probe(probe, probe.Arms.AsSpan());
        sql.Append(')');
    }

    private void Chain(MatchFilter.Chain chain, KeyAlias key)
    {
        var link = chain.Link;
        var suffix = ++_alias;
        var reference = $"link{suffix}";
        var candidate = new KeyAlias(link.Reversed ? $"refSource{suffix}" : $"refTarget{suffix}");
        sql.Append($"EXISTS (SELECT 1 FROM dbo.ReferenceSearchParam {reference}\nJOIN dbo.Resource {candidate.Name} ON ");
        if (link.Reversed)
        {
            candidate.Correlate(sql, reference);
            sql.Append("\nWHERE ");
            key.Referenced(sql, reference);
        }
        else
        {
            candidate.Referenced(sql, reference);
            sql.Append("\nWHERE ");
            key.Correlate(sql, reference);
        }

        sql.Append($"\nAND {reference}.BaseUri IS NULL AND {reference}.SearchParamId = {link.ReferenceSearchParamId}\nAND ");
        Types(sql, reference, "ResourceTypeId", link.SourceTypes);
        sql.Append("\nAND ");
        Types(sql, reference, "ReferenceResourceTypeId", link.TargetTypes);
        sql.Append("\nAND ");
        candidate.Current(sql);
        Authorize(link.Auth, candidate.Name);
        sql.Append("\nAND ");
        EmitPredicate(chain.Target, candidate);
        sql.Append(')');
    }

    internal readonly record struct KeyAlias(string Name)
    {
        internal void Current(StringBuilder sql) => sql.Append($"{Name}.IsHistory = 0 AND {Name}.IsDeleted = 0");

        internal void Correlate(StringBuilder sql, string other) =>
            sql.Append($"{other}.ResourceTypeId = {Name}.ResourceTypeId AND {other}.ResourceSurrogateId = {Name}.ResourceSurrogateId");

        internal void Referenced(StringBuilder sql, string link) =>
            sql.Append($"{link}.ReferenceResourceTypeId = {Name}.ResourceTypeId AND {link}.ReferenceResourceId = {Name}.ResourceId");
    }
}
