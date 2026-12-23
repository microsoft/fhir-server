// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Hl7.Fhir.ElementModel;
using Hl7.Fhir.FhirPath;
using Hl7.FhirPath;
using Hl7.FhirPath.Expressions;

namespace Microsoft.Health.Fhir.Core.Features.FhirPath
{
    /// <summary>
    /// Compiles expressions with the Firely FHIRPath engine.
    /// </summary>
    public sealed class FirelyFhirPathProvider : IFhirPathProvider
    {
        private static readonly ConditionalWeakTable<ScopedNode, Dictionary<string, ScopedNode>> ContainedByParent = new();
        private static readonly ConditionalWeakTable<ScopedNode, Dictionary<string, ScopedNode>> BundledByParent = new();

        private readonly FhirPathCompiler _compiler;
        private readonly CompiledFhirPathCache _cache;

        /// <summary>
        /// Initializes a new instance of the <see cref="FirelyFhirPathProvider"/> class.
        /// </summary>
        public FirelyFhirPathProvider()
        {
            ElementNavFhirExtensions.PrepareFhirSymbolTableFunctions();

            // Hl7.Fhir.Base 5.11.4's ReferencedResourceCache uses Dictionary.Add and throws on duplicate contained ids or Bundle fullUrls.
            var symbols = new SymbolTable(FhirPathCompiler.DefaultSymbolTable);
            symbols.Add("resolve", (ITypedElement element, EvaluationContext context) => Resolve(element, context), doNullProp: false);
            symbols.Add("resolve", (IEnumerable<ITypedElement> elements, EvaluationContext context) => elements.Select(element => Resolve(element, context)).Where(resolved => resolved is not null), doNullProp: false);
            _compiler = new FhirPathCompiler(symbols);
            _cache = new CompiledFhirPathCache(
                CompiledFhirPathCache.DefaultCapacity,
                expression => new FirelyCompiledFhirPath(expression, _compiler.Compile(expression)));
        }

        /// <inheritdoc />
        public ICompiledFhirPath Compile(string expression)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(expression);
            return _cache.GetOrAdd(expression);
        }

        private static ITypedElement Resolve(ITypedElement element, EvaluationContext context)
        {
            if (element is null)
            {
                return null;
            }

            string url = element switch
            {
                { Value: string s } => s,
                { InstanceType: "Reference" } => element.ParseResourceReference()?.Reference,
                _ => null,
            };

            if (string.IsNullOrEmpty(url))
            {
                return null;
            }

            if (element is ScopedNode scopedNode)
            {
                if (url == "#")
                {
                    return LocateContainer(scopedNode);
                }

                string resolvedUrl = scopedNode.MakeAbsolute(url);
                ScopedNode localResource = LocateLocalResource(scopedNode, resolvedUrl);
                if (localResource is not null)
                {
                    return localResource;
                }
            }

            return context is FhirEvaluationContext fhirContext && fhirContext.ElementResolver is not null
                ? fhirContext.ElementResolver(url)
                : null;
        }

        private static ScopedNode LocateContainer(ScopedNode containee)
        {
            for (ScopedNode scan = containee; scan is not null; scan = scan.ParentResource)
            {
                if (scan.ParentResource is ScopedNode parent
                    && ReferenceEquals(scan.Parent, parent)
                    && string.Equals(scan.Name, "contained", StringComparison.Ordinal))
                {
                    return parent;
                }
            }

            return null;
        }

        private static ScopedNode LocateLocalResource(ScopedNode scopedNode, string resolvedUrl)
        {
            foreach (ScopedNode parent in scopedNode.ParentResources())
            {
                if (parent.InstanceType == "Bundle")
                {
                    return BundledByParent.GetValue(parent, BuildBundleIndex).GetValueOrDefault(resolvedUrl);
                }

                if (string.Equals(parent.Id(), resolvedUrl, StringComparison.Ordinal))
                {
                    return parent;
                }

                if (parent.AtResource && resolvedUrl.StartsWith("#", StringComparison.Ordinal))
                {
                    ScopedNode resource = ContainedByParent.GetValue(parent, BuildContainedIndex).GetValueOrDefault(resolvedUrl[1..]);
                    if (resource is not null)
                    {
                        return resource;
                    }
                }
            }

            return null;
        }

        private static Dictionary<string, ScopedNode> BuildContainedIndex(ScopedNode parent)
        {
            var index = new Dictionary<string, ScopedNode>(StringComparer.Ordinal);
            foreach (ITypedElement contained in parent.Children("contained"))
            {
                string id = contained.Children("id").FirstOrDefault()?.Value as string;
                if (!string.IsNullOrEmpty(id) && contained is ScopedNode resource)
                {
                    index.TryAdd(id, resource);
                }
            }

            return index;
        }

        private static Dictionary<string, ScopedNode> BuildBundleIndex(ScopedNode parent)
        {
            var index = new Dictionary<string, ScopedNode>(StringComparer.Ordinal);
            foreach (ITypedElement entry in parent.Children("entry"))
            {
                string fullUrl = entry.Children("fullUrl").FirstOrDefault()?.Value as string;
                if (!string.IsNullOrEmpty(fullUrl) && entry.Children("resource").FirstOrDefault() is ScopedNode resource)
                {
                    index.TryAdd(fullUrl, resource);
                }
            }

            return index;
        }
    }
}
