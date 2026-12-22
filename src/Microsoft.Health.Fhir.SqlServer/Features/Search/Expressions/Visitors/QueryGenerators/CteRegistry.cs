// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using EnsureThat;
using Microsoft.Health.SqlServer;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators
{
    /// <summary>
    /// Owns the numbering, statement batching, wiring and bookkeeping of every CTE that <see cref="SqlQueryGenerator"/> emits.
    /// It writes the separator and header that open a CTE, so no caller edits text that has already been written.
    /// </summary>
    internal sealed class CteRegistry
    {
        private readonly IndentedStringBuilder _sb;
        private readonly List<CteRecord> _records = [];
        private readonly List<CteId> _includeResults = [];
        private readonly Dictionary<string, List<CteId>> _includeLimitsByResourceType = new();
        private List<CteId> _includeIterateSources = [];
        private CteRecord _previousInBatch;
        private int _lastId = -1;
        private int _smartScopeStart = -1;
        private bool _isOpen;

        public CteRegistry(IndentedStringBuilder sb)
        {
            _sb = EnsureArg.IsNotNull(sb, nameof(sb));
        }

        internal enum CteRole
        {
            Filter,
            Concatenation,
            ChainLink,
            All,
            NotExists,
            Sort,
            SortWithFilter,
            Top,
            Include,
            IncludeLimit,
            IncludeUnionAll,
            UnionMember,
            UnionAggregate,
            UnionJoin,
            UnionRemainder,
            SmartScopeMember,
            SmartScopeAggregate,
            FilteredDataAlias,
        }

        internal enum CteColumnSet
        {
            None,
            Sid,
            SidAndSortValue,
            SidAndChainTarget,
            Match,
            MatchAndSortValue,
            MatchRow,
            MatchRowAndSortValue,
        }

        /// <summary>The most recently allocated CTE.</summary>
        public CteRecord Current => _records[_lastId];

        public CteRecord Previous => Find(Current.Id.Previous);

        public CteId RestrictingPredecessorOfCurrent =>
            Current.RestrictingPredecessor ?? throw new InvalidOperationException($"{Current.Name} has no predecessor to restrict.");

        public bool AnyUnion { get; private set; }

        public CteId? UnionResult { get; private set; }

        public CteId? SmartScopeResult { get; private set; }

        /// <summary>Once a sort CTE is emitted, restricting CTEs carry its SortValue forward.</summary>
        public bool SortEmitted { get; private set; }

        /// <summary>A level-1 CTE emitted since the last union exposes T2/Sid2, so the following level-1 CTEs bind there.</summary>
        public bool ChainTargetExposedSinceUnion { get; private set; }

        public CteId? MainSelect { get; private set; }

        public IReadOnlyList<CteId> IncludeResults => _includeResults;

        public IReadOnlyList<CteId> IncludeIterateSources => _includeIterateSources;

        public CteRecord this[CteId id] => Find(id);

        public static CteRole RoleOf(SearchParamTableExpressionKind kind) => kind switch
        {
            SearchParamTableExpressionKind.Normal => CteRole.Filter,
            SearchParamTableExpressionKind.Concatenation => CteRole.Concatenation,
            SearchParamTableExpressionKind.Chain => CteRole.ChainLink,
            SearchParamTableExpressionKind.All => CteRole.All,
            SearchParamTableExpressionKind.NotExists => CteRole.NotExists,
            SearchParamTableExpressionKind.Sort => CteRole.Sort,
            SearchParamTableExpressionKind.SortWithFilter => CteRole.SortWithFilter,
            SearchParamTableExpressionKind.Top => CteRole.Top,
            SearchParamTableExpressionKind.Include => CteRole.Include,
            SearchParamTableExpressionKind.IncludeLimit => CteRole.IncludeLimit,
            SearchParamTableExpressionKind.IncludeUnionAll => CteRole.IncludeUnionAll,
            SearchParamTableExpressionKind.Union => CteRole.UnionMember,
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind.ToString()),
        };

        public void Open(CteRole role, int chainLevel = 0, IReadOnlyList<CteId> members = null)
        {
            if (_isOpen)
            {
                throw new InvalidOperationException($"{Current.Name} must be closed before another CTE is opened.");
            }

            var id = new CteId(_lastId + 1);
            WriteSeparatorBefore(role);

            // A concatenation is the second half of a predicate split across two CTEs, so it restricts the same input as the first half.
            CteId? restrictingPredecessor = role == CteRole.Concatenation
                ? Find(id.Previous)?.RestrictingPredecessor
                : (id.Value > 0 ? id.Previous : null);
            var record = new CteRecord(id, role, chainLevel, restrictingPredecessor, members ?? (role == CteRole.Concatenation ? [id.Previous, id] : []));
            if (role is CteRole.UnionAggregate or CteRole.SmartScopeAggregate)
            {
                record.Columns = record.Members.Select(member => Find(member)?.Columns).FirstOrDefault() ?? CteColumnSet.None;
                AnyUnion = true;
                ChainTargetExposedSinceUnion = false;
                if (role == CteRole.SmartScopeAggregate)
                {
                    SmartScopeResult = id;
                }
            }

            Store(record);
            _isOpen = true;
            _sb.Append(id.Name).AppendLine(" AS").AppendLine("(");
        }

        public void Close()
        {
            if (!_isOpen)
            {
                throw new InvalidOperationException("No CTE is open.");
            }

            _isOpen = false;
            SortEmitted |= Current.Role is CteRole.Sort or CteRole.SortWithFilter;
            _sb.Append(')');
        }

        public void Project(CteColumnSet columns) => Current.Columns = columns;

        /// <summary>Records whether the current CTE restricts its predecessor's chain target (T2/Sid2) rather than its source (T1/Sid1).</summary>
        public void BindToPredecessor(bool onChainTarget) => Current.RestrictsOnChainTarget = onChainTarget;

        public void MarkChainTargetExposedSinceUnion() => ChainTargetExposedSinceUnion = true;

        public void MarkUnionResult() => UnionResult = Current.Id;

        public void MarkMainSelect() => MainSelect = Current.Id;

        /// <summary>
        /// The CTEs that every member of a union projects must match.
        /// Not enforced yet: the include statement's smart scope replay still unions legs with and without SortValue.
        /// </summary>
        public bool HasUnionColumnParity(CteId union) =>
            Find(union).Members.Select(member => Find(member)?.Columns).Distinct().Count() <= 1;

        /// <summary>Ends the current WITH statement. The next CTE opens a new one.</summary>
        public void EndBatch()
        {
            _sb.AppendLine();
            _previousInBatch = null;
        }

        public void BeginSmartScope() => _smartScopeStart = _lastId;

        /// <summary>
        /// The include statement cannot reference the CTEs of the search statement, so the SMART scope union is replayed into it under its original names.
        /// </summary>
        public void ReplaySmartScope(Action emit)
        {
            EnsureArg.IsNotNull(emit, nameof(emit));

            int resumeAfter = _lastId;
            _lastId = _smartScopeStart;
            emit();
            _lastId = resumeAfter;
        }

        /// <summary>Re-exposes the persisted search results in the include statement under the name of the search statement's last CTE.</summary>
        public void AppendFilteredDataAlias(CteColumnSet columns)
        {
            if (_previousInBatch is null)
            {
                _sb.Append(";WITH ");
            }
            else
            {
                _sb.AppendLine().Append(',');
            }

            var alias = new CteRecord(new CteId(_lastId), CteRole.FilteredDataAlias, 0, null, []) { Columns = columns };
            Store(alias);
            _sb.Append(alias.Name).Append(" AS (SELECT * FROM @FilteredData)");
        }

        public void AddIncludeResult() => _includeResults.Add(Current.Id);

        public void AddIncludeLimit(string resourceType, CteId limit)
        {
            if (!_includeLimitsByResourceType.TryGetValue(resourceType, out List<CteId> limits))
            {
                limits = [];
                _includeLimitsByResourceType.Add(resourceType, limits);
            }

            if (!limits.Contains(limit))
            {
                limits.Add(limit);
            }
        }

        /// <summary>Replaces the :iterate sources with a snapshot of the include limits of <paramref name="resourceType"/>.</summary>
        public bool UseIncludeLimitsAsIterateSources(string resourceType)
        {
            bool found = _includeLimitsByResourceType.TryGetValue(resourceType, out List<CteId> limits);
            _includeIterateSources = found ? [.. limits] : [];
            return found;
        }

        /// <summary>Adds the include limits of <paramref name="resourceType"/> to the :iterate sources carried over from earlier includes.</summary>
        public void AddIncludeLimitsToIterateSources(string resourceType)
        {
            if (_includeLimitsByResourceType.TryGetValue(resourceType, out List<CteId> limits))
            {
                _includeIterateSources.AddRange(limits);
            }

            _includeIterateSources = _includeIterateSources.Distinct().ToList();
        }

        private CteRecord Find(CteId id) => id.Value >= 0 && id.Value < _records.Count ? _records[id.Value] : null;

        private void Store(CteRecord record)
        {
            if (record.Id.Value < _records.Count)
            {
                _records[record.Id.Value] = record;
            }
            else
            {
                _records.Add(record);
            }

            _lastId = record.Id.Value;
            _previousInBatch = record;
        }

        private void WriteSeparatorBefore(CteRole role)
        {
            if (_previousInBatch is null)
            {
                _sb.AppendLine(";WITH");
            }
            else if (_previousInBatch.Role is CteRole.UnionMember or CteRole.SmartScopeMember)
            {
                _sb.AppendLine(",");
            }
            else if (role is CteRole.UnionJoin or CteRole.UnionRemainder)
            {
                _sb.AppendLine(", ");
            }
            else
            {
                _sb.AppendLine().Append(',');
            }
        }

        internal readonly record struct CteId(int Value)
        {
            public string Name => "cte" + Value;

            public CteId Previous => new(Value - 1);

            public CteId Next => new(Value + 1);
        }

        internal sealed class CteRecord
        {
            public CteRecord(CteId id, CteRole role, int chainLevel, CteId? restrictingPredecessor, IReadOnlyList<CteId> members)
            {
                Id = id;
                Role = role;
                ChainLevel = chainLevel;
                RestrictingPredecessor = restrictingPredecessor;
                Members = members;
            }

            public CteId Id { get; }

            public string Name => Id.Name;

            public CteRole Role { get; }

            public int ChainLevel { get; }

            /// <summary>Table expressions above chain level 0 project the chain target as T2/Sid2.</summary>
            public bool ExposesChainTarget => ChainLevel > 0;

            /// <summary>The CTE whose rows this CTE narrows; null for the first CTE of the search.</summary>
            public CteId? RestrictingPredecessor { get; }

            /// <summary>The CTEs combined with UNION ALL: union legs for an aggregate, the first half and itself for a concatenation.</summary>
            public IReadOnlyList<CteId> Members { get; }

            public CteColumnSet Columns { get; internal set; }

            public bool RestrictsOnChainTarget { get; internal set; }
        }
    }
}
