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
    internal class SearchParameterWrapper
    {
        private readonly Lazy<ParsedFields> _fields;
        private readonly Lazy<IReadOnlyList<ITypedElement>> _component;
        private readonly Lazy<VectorSearchParameterConfig> _vectorConfig;

        public SearchParameterWrapper(ITypedElement searchParameter)
        {
            EnsureArg.IsNotNull(searchParameter, nameof(searchParameter));
            EnsureArg.Is(KnownResourceTypes.SearchParameter, searchParameter.InstanceType, StringComparison.Ordinal, nameof(searchParameter));

            _fields = new Lazy<ParsedFields>(() => ParsedFields.Parse(searchParameter));
            _component = new Lazy<IReadOnlyList<ITypedElement>>(() =>
                _fields.Value.HasComponent
                    ? searchParameter.Children("component").ToArray()
                    : Array.Empty<ITypedElement>());
            _vectorConfig = new Lazy<VectorSearchParameterConfig>(() =>
                _fields.Value.HasExtension
                    ? searchParameter.Children("extension").ParseVectorConfig()
                    : null);
        }

        public string Name => _fields.Value.Name.GetString("name");

        public string Code => _fields.Value.Code.GetString("code");

        public string Description => _fields.Value.Description.GetString("description");

        public string Status => _fields.Value.Status.GetString("status");

#pragma warning disable CA1056 // URI-like properties should not be strings
        public string Url => _fields.Value.Url.GetString("url");
#pragma warning restore CA1056 // URI-like properties should not be strings

        public string Type => _fields.Value.Type.GetString("type");

        public string Expression => _fields.Value.Expression.GetString("expression");

        public IReadOnlyList<string> Base => _fields.Value.Base;

        public IReadOnlyList<string> Target => _fields.Value.Target;

        public IReadOnlyList<ITypedElement> Component => _component.Value;

        public VectorSearchParameterConfig VectorConfig => _vectorConfig.Value;

        // A duplicated scalar throws only when that property is read, as each FhirPath Scalar lookup did.
        private readonly struct ScalarChild
        {
            private readonly string _value;
            private readonly bool _hasElement;
            private readonly bool _isDuplicated;

            private ScalarChild(string value, bool hasElement, bool isDuplicated)
            {
                _value = value;
                _hasElement = hasElement;
                _isDuplicated = isDuplicated;
            }

            public ScalarChild With(string value)
                => new(_hasElement ? _value : value, true, _hasElement);

            public string GetString(string name)
                => _isDuplicated ? throw SearchParameterElementReader.MultipleElements(name) : _value;
        }

        private sealed class ParsedFields
        {
            public ScalarChild Name { get; private set; }

            public ScalarChild Code { get; private set; }

            public ScalarChild Description { get; private set; }

            public ScalarChild Status { get; private set; }

            public ScalarChild Url { get; private set; }

            public ScalarChild Expression { get; private set; }

            public ScalarChild Type { get; private set; }

            public IReadOnlyList<string> Base { get; private set; }

            public IReadOnlyList<string> Target { get; private set; }

            public bool HasComponent { get; private set; }

            public bool HasExtension { get; private set; }

            public static ParsedFields Parse(ITypedElement searchParameter)
            {
                if (searchParameter.Annotation<ISourceNode>() is { } sourceNode &&
                    string.Equals(sourceNode.Name, searchParameter.Name, StringComparison.Ordinal))
                {
                    return ParseFromSourceNode(sourceNode);
                }

                return ParseFromTypedElement(searchParameter);
            }

            private static ParsedFields ParseFromSourceNode(ISourceNode sourceNode)
            {
                var fields = new ParsedFields();
                List<string> baseTypes = null;
                List<string> targets = null;
                bool hasComponent = false;
                bool hasExtension = false;

                // Single pass over the backing ISourceNode avoids per-field ITypedElement schema-resolution
                // scans (except when component/extension are present) while safely ignoring version-removed fields like R5 xpath.
                foreach (ISourceNode child in sourceNode.Children())
                {
                    switch (child.Name)
                    {
                        case "name":
                            fields.Name = fields.Name.With(child.Text);
                            break;
                        case "code":
                            fields.Code = fields.Code.With(child.Text);
                            break;
                        case "description":
                            fields.Description = fields.Description.With(child.Text);
                            break;
                        case "status":
                            fields.Status = fields.Status.With(child.Text);
                            break;
                        case "url":
                            fields.Url = fields.Url.With(child.Text);
                            break;
                        case "expression":
                            fields.Expression = fields.Expression.With(child.Text);
                            break;
                        case "type":
                            fields.Type = fields.Type.With(child.Text);
                            break;
                        case "base":
                            AddStringValue(ref baseTypes, child.Text);
                            break;
                        case "target":
                            AddStringValue(ref targets, child.Text);
                            break;
                        case "component":
                            hasComponent = true;
                            break;
                        case "extension":
                            hasExtension = true;
                            break;
                    }
                }

                fields.Base = baseTypes?.ToArray() ?? Array.Empty<string>();
                fields.Target = targets?.ToArray() ?? Array.Empty<string>();
                fields.HasComponent = hasComponent;
                fields.HasExtension = hasExtension;
                return fields;
            }

            private static ParsedFields ParseFromTypedElement(ITypedElement searchParameter)
            {
                // Children() would type-check every element, and that throws on elements unknown to this
                // FHIR version (e.g. R5 has no SearchParameter.xpath). Children(name) only visits the named ones.
                return new ParsedFields
                {
                    Name = ReadScalar(searchParameter, "name"),
                    Code = ReadScalar(searchParameter, "code"),
                    Description = ReadScalar(searchParameter, "description"),
                    Status = ReadScalar(searchParameter, "status"),
                    Url = ReadScalar(searchParameter, "url"),
                    Expression = ReadScalar(searchParameter, "expression"),
                    Type = ReadScalar(searchParameter, "type"),
                    Base = searchParameter.Children("base").AsStringValues().ToArray(),
                    Target = searchParameter.Children("target").AsStringValues().ToArray(),
                    HasComponent = true,
                    HasExtension = searchParameter.Children("extension").Any(),
                };
            }

            private static ScalarChild ReadScalar(ITypedElement searchParameter, string name)
            {
                var result = default(ScalarChild);
                foreach (ITypedElement child in searchParameter.Children(name))
                {
                    result = result.With(child.Value?.ToString());
                }

                return result;
            }

            // Matches TypedElementExtensions.AsStringValues: blank values are dropped.
            private static void AddStringValue(ref List<string> values, string value)
            {
                if (!string.IsNullOrWhiteSpace(value))
                {
                    (values ??= new List<string>()).Add(value);
                }
            }
        }
    }
}
