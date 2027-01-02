// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.SqlServer.Features.Schema.Model;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;

/// <summary>
/// Hashes the shape of a plan and its parameter signature, ignoring parameter values.
/// Every variant starts with a tag and every string and list with its length, so two shapes never share an encoding.
/// </summary>
internal static class PlanShapeWriter
{
    private enum Node : byte
    {
        All,
        Empty,
        And,
        Or,
        Exists,
        NotExists,
        Resource,
        Chain,
        NotReferenced,
        NotReferencing,
        Compartment,
        ResourceTypes,
        Parameter,
        MissingParameter,
        Multiary,
        Not,
        PrimaryKeyRange,
        LongerThanADay,
        Binary,
        String,
        MissingField,
        In,
        OrderBySurrogate,
        OrderByTypeThenSurrogate,
        OrderBySearchValue,
    }

    internal static string Fingerprint(SqlSearchPlan plan, string emitterVersion, ReadOnlySpan<SqlParameter> parameters)
    {
        var shape = new ShapeBuffer(stackalloc byte[2048]);
        try
        {
            shape.Text(emitterVersion);
            Scope(ref shape, plan.Scope);
            Filter(ref shape, plan.Filter);
            Page(ref shape, plan.Page);
            Includes(ref shape, plan.Includes);
            shape.Number((int)plan.Projection);
            shape.Number(parameters.Length);
            foreach (var parameter in parameters)
            {
                shape.Text(parameter.ParameterName);
                shape.Number((int)parameter.SqlDbType);
                shape.Number(parameter.Size);
                shape.Number(parameter.Precision);
                shape.Number(parameter.Scale);
            }

            Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
            SHA256.HashData(shape.Written, hash);
            return Convert.ToHexString(hash);
        }
        finally
        {
            shape.Dispose();
        }
    }

    private static void Scope(ref ShapeBuffer shape, SearchScope scope)
    {
        Types(ref shape, scope.Types);
        shape.Flag(scope.Versions.IsHistory);
        shape.Flag(scope.Versions.IsDeleted);
        shape.Flag(scope.Versions.ExcludeInvisible);
        shape.Flag(scope.SurrogateIds.Min.HasValue);
        shape.Flag(scope.SurrogateIds.Max.HasValue);
    }

    private static void Page(ref ShapeBuffer shape, OrderAndPage page)
    {
        switch (page.Order)
        {
            case OrderSpec.Surrogate:
                shape.Tag(Node.OrderBySurrogate);
                break;
            case OrderSpec.TypeThenSurrogate:
                shape.Tag(Node.OrderByTypeThenSurrogate);
                break;
            case OrderSpec.SearchValue sort:
                shape.Tag(Node.OrderBySearchValue);
                shape.Text(sort.Parameter.Url?.OriginalString);
                break;
            default:
                throw new NotSupportedException(page.Order.GetType().Name);
        }

        shape.Number((int)page.Order.Direction);
        shape.Number((int)page.Phase);
        shape.Flag(page.Lookahead);
        shape.Flag(page.Cursor != null);
        if (page.Cursor is { } cursor)
        {
            shape.Flag(cursor.ResourceTypeId.HasValue);
            shape.Flag(cursor.SortValue.HasValue);
            shape.Flag(cursor.TextValue != null);
        }
    }

    private static void Includes(ref ShapeBuffer shape, IncludePlan includes)
    {
        shape.Number((int)includes.Mode);
        shape.Flag(includes.Cursor != null);
        shape.Number(includes.Edges.Count);
        foreach (var edge in includes.Edges)
        {
            shape.Number(edge.Id);
            shape.Flag(edge.Reversed);
            shape.Number(edge.ReferenceSearchParamId);
            Ids(ref shape, edge.SeedTypes);
            Ids(ref shape, edge.ProducedTypes);
            shape.Number(edge.Producers.Count);
            foreach (var producer in edge.Producers)
            {
                shape.Number((producer as ProducerRef.Edge)?.Id);
            }

            Auth(ref shape, edge.Auth);
        }
    }

    private static void Filter(ref ShapeBuffer shape, MatchFilter filter)
    {
        switch (filter)
        {
            case MatchFilter.All:
                shape.Tag(Node.All);
                break;
            case MatchFilter.Empty:
                shape.Tag(Node.Empty);
                break;
            case MatchFilter.And conjunction:
                shape.Tag(Node.And);
                Operands(ref shape, conjunction.Operands);
                break;
            case MatchFilter.Or union:
                shape.Tag(Node.Or);
                Operands(ref shape, union.Operands);
                break;
            case MatchFilter.TableExists exists:
                shape.Tag(Node.Exists);
                Probe(ref shape, exists.Probe);
                break;
            case MatchFilter.TableNotExists missing:
                shape.Tag(Node.NotExists);
                Probe(ref shape, missing.Probe);
                break;
            case MatchFilter.ResourcePredicate resource:
                shape.Tag(Node.Resource);
                Scalar(ref shape, resource.Predicate);
                break;
            case MatchFilter.Chain chain:
                shape.Tag(Node.Chain);
                shape.Number(chain.Link.ReferenceSearchParamId);
                Ids(ref shape, chain.Link.SourceTypes);
                Ids(ref shape, chain.Link.TargetTypes);
                shape.Flag(chain.Link.Reversed);
                Auth(ref shape, chain.Link.Auth);
                Filter(ref shape, chain.Target);
                break;
            case MatchFilter.NotReferenced absent:
                shape.Tag(Node.NotReferenced);
                shape.Text(absent.Expression.ReferenceSearchParameter?.Url.OriginalString);
                shape.Text(absent.Expression.SourceResourceType);
                shape.Flag(absent.Expression.WildCard);
                break;
            case MatchFilter.NotReferencing unassigned:
                shape.Tag(Node.NotReferencing);
                shape.Text(unassigned.Expression.ReferenceSearchParameter.Url.OriginalString);
                shape.Text(unassigned.Expression.SourceResourceType);
                break;
            case MatchFilter.Compartment compartment:
                shape.Tag(Node.Compartment);
                shape.Text(compartment.Expression.CompartmentType);
                break;
            default:
                throw new NotSupportedException(filter.GetType().Name);
        }
    }

    private static void Operands(ref ShapeBuffer shape, EquatableArray<MatchFilter> operands)
    {
        shape.Number(operands.Count);
        foreach (var operand in operands)
        {
            Filter(ref shape, operand);
        }
    }

    private static void Probe(ref ShapeBuffer shape, TableProbe probe)
    {
        shape.Text(probe.Generator.GetType().Name);
        shape.Number(probe.SearchParamId);
        shape.Number(probe.Arms.Count);
        foreach (var arm in probe.Arms)
        {
            Scalar(ref shape, arm);
        }
    }

    private static void Scalar(ref ShapeBuffer shape, ScalarPredicate predicate)
    {
        shape.Flag(predicate.Negated);
        Leaf(ref shape, predicate.Expression);
    }

    private static void Leaf(ref ShapeBuffer shape, Expression expression)
    {
        switch (expression)
        {
            case SearchParameterExpression { Parameter.Code: SearchParameterNames.ResourceType } type when MatchFilterFactory.TryValues(type, out var types):
                // Type ids are literals in the statement, so the values are part of the shape. Their order is not.
                shape.Tag(Node.ResourceTypes);
                shape.Number(types.Length);
                foreach (var value in types)
                {
                    shape.Text(value);
                }

                break;
            case SearchParameterExpression parameter:
                shape.Tag(Node.Parameter);
                shape.Text(parameter.Parameter.Url?.OriginalString);
                shape.Text(parameter.Parameter.Code);
                Leaf(ref shape, parameter.Expression);
                break;
            case MissingSearchParameterExpression missing:
                shape.Tag(Node.MissingParameter);
                shape.Text(missing.Parameter.Url?.OriginalString);
                shape.Flag(missing.IsMissing);
                break;
            case MultiaryExpression group:
                shape.Tag(Node.Multiary);
                shape.Number((int)group.MultiaryOperation);
                shape.Number(group.Expressions.Count);
                for (int i = 0; i < group.Expressions.Count; i++)
                {
                    Leaf(ref shape, group.Expressions[i]);
                }

                break;
            case NotExpression not:
                shape.Tag(Node.Not);
                Leaf(ref shape, not.Expression);
                break;
            case BinaryExpression { Value: PrimaryKeyRange range } primary:
                shape.Tag(Node.PrimaryKeyRange);
                shape.Number((int)primary.BinaryOperator);
                shape.Number(range.CurrentValue.ResourceTypeId);
                for (int i = 0; i < range.NextResourceTypeIds.Length; i++)
                {
                    if (range.NextResourceTypeIds[i])
                    {
                        shape.Number(i);
                    }
                }

                shape.Number(-1);
                break;
            case BinaryExpression { FieldName: SqlFieldName.DateTimeIsLongerThanADay } length:
                shape.Tag(Node.LongerThanADay);
                shape.Number(length.ComponentIndex);
                shape.Flag((bool)length.Value);
                break;
            case BinaryExpression binary:
                shape.Tag(Node.Binary);
                shape.Number((int)binary.FieldName);
                shape.Number(binary.ComponentIndex);
                shape.Number((int)binary.BinaryOperator);
                shape.Text(binary.Value.GetType().Name);
                break;
            case StringExpression text:
                shape.Tag(Node.String);
                shape.Number((int)text.FieldName);
                shape.Number(text.ComponentIndex);
                shape.Number((int)text.StringOperator);
                shape.Flag(text.IgnoreCase);
                shape.Flag(text.RequiresBinaryMatch);
                shape.Text(text.FieldName == FieldName.ReferenceResourceType ? text.Value : null);
                shape.Flag(text.FieldName == FieldName.TokenCode && text.Value.Length == VLatest.TokenSearchParam.Code.Metadata.MaxLength);
                break;
            case MissingFieldExpression missing:
                shape.Tag(Node.MissingField);
                shape.Number((int)missing.FieldName);
                shape.Number(missing.ComponentIndex);
                break;
            case InExpression<string> list:
                In(ref shape, list.FieldName, list.ComponentIndex, list.Values.Count);
                break;
            case InExpression<short> ids:
                In(ref shape, ids.FieldName, ids.ComponentIndex, ids.Values.Count);
                break;
            default:
                throw new NotSupportedException(expression.GetType().Name);
        }
    }

    private static void In(ref ShapeBuffer shape, FieldName field, int? componentIndex, int count)
    {
        shape.Tag(Node.In);
        shape.Number((int)field);
        shape.Number(componentIndex);
        shape.Number(count);
    }

    private static void Auth(ref ShapeBuffer shape, TraversalAuth auth)
    {
        Types(ref shape, auth.AllowedTypes);
        Filter(ref shape, auth.GranularScope);
        var membership = auth.Compartment;
        shape.Flag(membership != null);
        if (membership == null)
        {
            return;
        }

        shape.Text(membership.CompartmentResourceType);
        var shared = membership.SharedResourceTypes.AsSpan();
        shape.Number(shared.Length);
        foreach (var type in shared)
        {
            shape.Text(type);
        }

        var rules = membership.MembershipRules.AsSpan();
        shape.Number(rules.Length);
        foreach (var rule in rules)
        {
            shape.Text(rule.ResourceType);
            var urls = rule.SearchParameterUrls.AsSpan();
            shape.Number(urls.Length);
            foreach (var url in urls)
            {
                shape.Text(url.OriginalString);
            }
        }

        var conditional = membership.ConditionalRules.AsSpan();
        shape.Number(conditional.Length);
        foreach (var rule in conditional)
        {
            shape.Text(rule.ResourceType);
            shape.Text(rule.ReferenceSearchParameterUrl);
            shape.Number((int)rule.Visibility);
        }
    }

    private static void Types(ref ShapeBuffer shape, ResourceTypeSet types)
    {
        shape.Flag(types.IsRestricted);
        Ids(ref shape, types.Ids);
    }

    private static void Ids(ref ShapeBuffer shape, EquatableArray<short> ids)
    {
        shape.Number(ids.Count);
        foreach (short id in ids)
        {
            shape.Number(id);
        }
    }

    /// <summary>Grows from the caller's stack buffer into pooled arrays.</summary>
    private ref struct ShapeBuffer
    {
        private Span<byte> _bytes;
        private byte[] _rented;
        private int _length;

        internal ShapeBuffer(Span<byte> initial)
        {
            _bytes = initial;
        }

        internal readonly ReadOnlySpan<byte> Written => _bytes[.._length];

        internal void Tag(Node node) => Reserve(1)[0] = (byte)node;

        internal void Flag(bool value) => Reserve(1)[0] = value ? (byte)1 : (byte)0;

        internal void Flag(bool? value) => Reserve(1)[0] = value switch { null => 0, false => 1, true => 2 };

        internal void Number(int value) => BinaryPrimitives.WriteInt32LittleEndian(Reserve(sizeof(int)), value);

        internal void Number(int? value)
        {
            Flag(value.HasValue);
            if (value is int number)
            {
                Number(number);
            }
        }

        internal void Text(string value)
        {
            if (value == null)
            {
                Number(-1);
                return;
            }

            // Encodes once into the most the text can need, then keeps what it used.
            var target = Reserve(sizeof(int) + Encoding.UTF8.GetMaxByteCount(value.Length));
            int count = Encoding.UTF8.GetBytes(value, target[sizeof(int)..]);
            BinaryPrimitives.WriteInt32LittleEndian(target, count);
            _length -= target.Length - sizeof(int) - count;
        }

        internal void Dispose()
        {
            if (_rented != null)
            {
                ArrayPool<byte>.Shared.Return(_rented);
                _rented = null;
            }
        }

        private Span<byte> Reserve(int count)
        {
            if (_bytes.Length - _length < count)
            {
                byte[] larger = ArrayPool<byte>.Shared.Rent(Math.Max(_bytes.Length * 2, _length + count));
                Written.CopyTo(larger);
                Dispose();
                _bytes = _rented = larger;
            }

            var reserved = _bytes.Slice(_length, count);
            _length += count;
            return reserved;
        }
    }
}
