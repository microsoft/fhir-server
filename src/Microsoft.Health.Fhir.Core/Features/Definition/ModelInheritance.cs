// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Runtime.CompilerServices;
using EnsureThat;
using Microsoft.Health.Fhir.Core.Models;

namespace Microsoft.Health.Fhir.Core.Features.Definition
{
    /// <summary>
    /// The resource type inheritance graph that search parameter definitions propagate along.
    /// For example, Patient inherits from DomainResource, which inherits from Resource.
    /// Cached per <see cref="IModelInfoProvider"/>.
    /// </summary>
    internal sealed class ModelInheritance
    {
        private static readonly ConditionalWeakTable<IModelInfoProvider, ModelInheritance> Cache = new();

        private ModelInheritance(IModelInfoProvider modelInfoProvider)
        {
            var resourceTypeNames = Array.AsReadOnly(modelInfoProvider.GetResourceTypeNames().ToArray());
            var parentByType = new Dictionary<string, string>(StringComparer.Ordinal);
            var chainByResourceType = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
            var topologicalOrder = new List<string>();

            foreach (string resourceType in resourceTypeNames)
            {
                if (!chainByResourceType.ContainsKey(resourceType))
                {
                    chainByResourceType[resourceType] = ResolveChain(resourceType, modelInfoProvider, parentByType, topologicalOrder);
                }
            }

            var descendants = topologicalOrder.ToDictionary(type => type, type => new List<string> { type }, StringComparer.Ordinal);
            foreach (string type in topologicalOrder)
            {
                for (string ancestor = parentByType[type]; ancestor != null; ancestor = parentByType[ancestor])
                {
                    descendants[ancestor].Add(type);
                }
            }

            ResourceTypeNames = resourceTypeNames;
            TopologicalOrder = topologicalOrder.AsReadOnly();
            ParentByType = parentByType;
            ChainByResourceType = chainByResourceType;
            DescendantsIncludingSelf = descendants.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<string>)Array.AsReadOnly(pair.Value.ToArray()), StringComparer.Ordinal);
        }

        /// <summary>
        /// The model's resource type names, in <see cref="IModelInfoProvider.GetResourceTypeNames"/> order.
        /// </summary>
        public IReadOnlyList<string> ResourceTypeNames { get; }

        /// <summary>
        /// Every type reachable from <see cref="ResourceTypeNames"/> through base types (stopping before Base), parents strictly before children.
        /// </summary>
        public IReadOnlyList<string> TopologicalOrder { get; }

        /// <summary>
        /// The parent of every type in <see cref="TopologicalOrder"/>; null for a root.
        /// </summary>
        public IReadOnlyDictionary<string, string> ParentByType { get; }

        /// <summary>
        /// The inheritance chain of every resource type name, root first and the resource type itself last.
        /// </summary>
        public IReadOnlyDictionary<string, IReadOnlyList<string>> ChainByResourceType { get; }

        /// <summary>
        /// Every type in <see cref="TopologicalOrder"/> followed by its transitive descendants, in topological order.
        /// </summary>
        public IReadOnlyDictionary<string, IReadOnlyList<string>> DescendantsIncludingSelf { get; }

        public static ModelInheritance For(IModelInfoProvider modelInfoProvider)
        {
            EnsureArg.IsNotNull(modelInfoProvider, nameof(modelInfoProvider));

            return Cache.GetValue(modelInfoProvider, provider => new ModelInheritance(provider));
        }

        private static ReadOnlyCollection<string> ResolveChain(
            string resourceType,
            IModelInfoProvider modelInfoProvider,
            Dictionary<string, string> parentByType,
            List<string> topologicalOrder)
        {
            var unresolved = new List<string>();
            var onPath = new HashSet<string>(StringComparer.Ordinal);
            string current = resourceType;

            while (current != null && !parentByType.ContainsKey(current))
            {
                unresolved.Add(current);
                onPath.Add(current);

                string parent = GetBaseTypeName(current, modelInfoProvider);

                // A base type pointing back into the chain being resolved is a cycle; cut it so the graph stays acyclic.
                if (parent != null && onPath.Contains(parent))
                {
                    parent = null;
                }

                parentByType[current] = parent;
                current = parent;
            }

            // The root-most unresolved type's parent, if any, was resolved by an earlier chain.
            for (int i = unresolved.Count - 1; i >= 0; i--)
            {
                topologicalOrder.Add(unresolved[i]);
            }

            var chain = new List<string>();
            for (string type = resourceType; type != null; type = parentByType[type])
            {
                chain.Add(type);
            }

            chain.Reverse();
            return Array.AsReadOnly(chain.ToArray());
        }

        private static string GetBaseTypeName(string type, IModelInfoProvider modelInfoProvider)
        {
            Type baseType = modelInfoProvider.GetTypeForFhirType(type)?.BaseType;
            string baseTypeName = baseType == null ? null : modelInfoProvider.GetFhirTypeNameForType(baseType);

            return baseTypeName == null || string.Equals(KnownResourceTypes.Base, baseTypeName, StringComparison.OrdinalIgnoreCase)
                ? null
                : baseTypeName;
        }
    }
}
