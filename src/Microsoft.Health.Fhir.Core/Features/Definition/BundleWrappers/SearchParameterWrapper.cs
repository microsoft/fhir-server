// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using EnsureThat;
using Hl7.Fhir.ElementModel;
using Microsoft.Health.Fhir.Core.Extensions;
using Microsoft.Health.Fhir.Core.Models;

namespace Microsoft.Health.Fhir.Core.Features.Definition.BundleWrappers
{
    internal sealed class SearchParameterWrapper
    {
        private readonly Lazy<Fields> _fields;
        private readonly Lazy<IReadOnlyList<ITypedElement>> _component;
        private readonly Lazy<VectorSearchParameterConfig> _vectorConfig;

        public SearchParameterWrapper(ITypedElement searchParameter)
        {
            EnsureArg.IsNotNull(searchParameter, nameof(searchParameter));
            EnsureArg.Is(KnownResourceTypes.SearchParameter, searchParameter.InstanceType, StringComparison.Ordinal, nameof(searchParameter));

            // Index raw children once without schema-resolving unknown fields (e.g. xpath in R5).
            // POCOs and decorated elements without a matching source use only named, typed child reads.
            _fields = new(() => new Fields(searchParameter));
            _component = new(() => _fields.Value.HasComponent ? searchParameter.Children("component").ToArray() : []);
            _vectorConfig = new(() => _fields.Value.HasExtension ? searchParameter.Children("extension").ParseVectorConfig() : null);
        }

        public string Name => Scalar("name");

        public string Code => Scalar("code");

        public string Description => Scalar("description");

        public string Status => Scalar("status");

#pragma warning disable CA1056 // URI-like properties should not be strings
        public string Url => Scalar("url");
#pragma warning restore CA1056 // URI-like properties should not be strings

        public string Type => Scalar("type");

        public string Expression => Scalar("expression");

        public IReadOnlyList<string> Base => _fields.Value.Base;

        public IReadOnlyList<string> Target => _fields.Value.Target;

        public IReadOnlyList<ITypedElement> Component => _component.Value;

        public VectorSearchParameterConfig VectorConfig => _vectorConfig.Value;

        private string Scalar(string name) => _fields.Value.Scalar(name);

        private sealed class Fields
        {
            private static readonly string[] Names = ["name", "code", "description", "status", "url", "type", "expression"];
            private readonly Dictionary<string, string> _scalars = new(Names.Length, StringComparer.Ordinal);
            private HashSet<string> _duplicates;

            public Fields(ITypedElement element)
            {
                if (element.Annotation<ISourceNode>() is not { } source || source.Name != element.Name)
                {
                    foreach (string name in Names)
                    {
                        foreach (var child in element.Children(name))
                        {
                            AddScalar(name, child.Value?.ToString());
                        }
                    }

                    Base = element.Children("base").AsStringValues().ToArray();
                    Target = element.Children("target").AsStringValues().ToArray();
                    HasComponent = true;
                    HasExtension = true;
                    return;
                }

                List<string> bases = null;
                List<string> targets = null;
                foreach (var child in source.Children())
                {
                    switch (child.Name)
                    {
                        case "base" when !string.IsNullOrWhiteSpace(child.Text):
                            (bases ??= []).Add(child.Text);
                            break;
                        case "target" when !string.IsNullOrWhiteSpace(child.Text):
                            (targets ??= []).Add(child.Text);
                            break;
                        case "component":
                            HasComponent = true;
                            break;
                        case "extension":
                            HasExtension = true;
                            break;
                        case "name":
                        case "code":
                        case "description":
                        case "status":
                        case "url":
                        case "type":
                        case "expression":
                            AddScalar(child.Name, child.Text);
                            break;
                    }
                }

                Base = bases?.ToArray() ?? [];
                Target = targets?.ToArray() ?? [];
            }

            public IReadOnlyList<string> Base { get; }

            public IReadOnlyList<string> Target { get; }

            public bool HasComponent { get; }

            public bool HasExtension { get; }

            public string Scalar(string name) => _duplicates?.Contains(name) == true
                ? throw SearchParameterElementReader.MultipleElements(name) : _scalars.GetValueOrDefault(name);

            private void AddScalar(string name, string value)
            {
                if (!_scalars.TryAdd(name, value))
                {
                    (_duplicates ??= new(StringComparer.Ordinal)).Add(name);
                }
            }
        }
    }
}
