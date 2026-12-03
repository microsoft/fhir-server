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
        private readonly Lazy<VectorSearchParameterConfig> _vectorConfig;

        public SearchParameterWrapper(ITypedElement searchParameter)
        {
            EnsureArg.IsNotNull(searchParameter, nameof(searchParameter));
            EnsureArg.Is(KnownResourceTypes.SearchParameter, searchParameter.InstanceType, StringComparison.Ordinal, nameof(searchParameter));

            _fields = new Lazy<ParsedFields>(() => ParsedFields.Parse(searchParameter));
            _vectorConfig = new Lazy<VectorSearchParameterConfig>(() =>
                _fields.Value.HasExtension
                    ? searchParameter.Children("extension").ParseVectorConfig()
                    : null);
        }

        public string Name => _fields.Value.Name.GetString();

        public string Code => _fields.Value.Code.GetString();

        public string Description => _fields.Value.Description.GetString();

        public string Status => _fields.Value.Status.GetString();

#pragma warning disable CA1056 // URI-like properties should not be strings
        public string Url => _fields.Value.Url.GetString();
#pragma warning restore CA1056 // URI-like properties should not be strings

        public string Type => _fields.Value.Type.GetString();

        public string Expression => _fields.Value.Expression.GetString();

        public IReadOnlyList<string> Base => _fields.Value.Base;

        public IReadOnlyList<string> Target => _fields.Value.Target;

        public IReadOnlyList<ITypedElement> Component => _fields.Value.Component;

        public VectorSearchParameterConfig VectorConfig => _vectorConfig.Value;

        // A duplicated scalar throws only when that property is read, as each FhirPath Scalar lookup did.
        private readonly struct ScalarChild
        {
            private readonly string _name;
            private readonly string _value;
            private readonly bool _hasElement;
            private readonly bool _isDuplicated;

            private ScalarChild(string name, string value, bool hasElement, bool isDuplicated)
            {
                _name = name;
                _value = value;
                _hasElement = hasElement;
                _isDuplicated = isDuplicated;
            }

            public ScalarChild With(string name, string value)
                => new(name, _hasElement ? _value : value, true, _hasElement);

            public string GetString()
                => _isDuplicated ? throw SearchParameterElementReader.MultipleElements(_name) : _value;
        }

        private sealed class ParsedFields
        {
            private static readonly string[] FieldNames = { "name", "code", "description", "status", "url", "expression", "type", "base", "target", "component", "extension" };

            public ScalarChild Name { get; private set; }

            public ScalarChild Code { get; private set; }

            public ScalarChild Description { get; private set; }

            public ScalarChild Status { get; private set; }

            public ScalarChild Url { get; private set; }

            public ScalarChild Expression { get; private set; }

            public ScalarChild Type { get; private set; }

            public IReadOnlyList<string> Base { get; private set; }

            public IReadOnlyList<string> Target { get; private set; }

            public IReadOnlyList<ITypedElement> Component { get; private set; }

            public bool HasExtension { get; private set; }

            public static ParsedFields Parse(ITypedElement searchParameter)
            {
                if (searchParameter.Annotation<ISourceNode>() is { } sourceNode)
                {
                    return ParseFromSourceNode(searchParameter, sourceNode);
                }

                return ParseFromTypedElement(searchParameter);
            }

            private static ParsedFields ParseFromSourceNode(ITypedElement searchParameter, ISourceNode sourceNode)
            {
                var fields = new ParsedFields();
                List<string> baseTypes = null;
                List<string> targets = null;
                bool hasComponent = false;
                bool hasExtension = false;

                // Single pass over the backing ISourceNode avoids 11x TypedElementOnSourceNode
                // schema-resolution scans while safely ignoring version-removed fields like R5 xpath.
                foreach (ISourceNode child in sourceNode.Children())
                {
                    switch (child.Name)
                    {
                        case "name":
                            fields.Name = fields.Name.With("name", child.Text);
                            break;
                        case "code":
                            fields.Code = fields.Code.With("code", child.Text);
                            break;
                        case "description":
                            fields.Description = fields.Description.With("description", child.Text);
                            break;
                        case "status":
                            fields.Status = fields.Status.With("status", child.Text);
                            break;
                        case "url":
                            fields.Url = fields.Url.With("url", child.Text);
                            break;
                        case "expression":
                            fields.Expression = fields.Expression.With("expression", child.Text);
                            break;
                        case "type":
                            fields.Type = fields.Type.With("type", child.Text);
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
                fields.Component = hasComponent ? searchParameter.Children("component").ToArray() : Array.Empty<ITypedElement>();
                fields.HasExtension = hasExtension;
                return fields;
            }

            private static ParsedFields ParseFromTypedElement(ITypedElement searchParameter)
            {
                var fields = new ParsedFields();
                List<string> baseTypes = null;
                List<string> targets = null;
                List<ITypedElement> components = null;
                bool hasExtension = false;

                // Children() would type-check every element, and that throws on elements unknown to this
                // FHIR version (e.g. R5 has no SearchParameter.xpath). Children(name) only visits the named ones.
                foreach (ITypedElement child in FieldNames.SelectMany(searchParameter.Children))
                {
                    switch (child.Name)
                    {
                        case "name":
                            fields.Name = fields.Name.With(child.Name, child.Value?.ToString());
                            break;
                        case "code":
                            fields.Code = fields.Code.With(child.Name, child.Value?.ToString());
                            break;
                        case "description":
                            fields.Description = fields.Description.With(child.Name, child.Value?.ToString());
                            break;
                        case "status":
                            fields.Status = fields.Status.With(child.Name, child.Value?.ToString());
                            break;
                        case "url":
                            fields.Url = fields.Url.With(child.Name, child.Value?.ToString());
                            break;
                        case "expression":
                            fields.Expression = fields.Expression.With(child.Name, child.Value?.ToString());
                            break;
                        case "type":
                            fields.Type = fields.Type.With(child.Name, child.Value?.ToString());
                            break;
                        case "base":
                            AddStringValue(ref baseTypes, child.Value);
                            break;
                        case "target":
                            AddStringValue(ref targets, child.Value);
                            break;
                        case "component":
                            (components ??= new List<ITypedElement>()).Add(child);
                            break;
                        case "extension":
                            hasExtension = true;
                            break;
                    }
                }

                fields.Base = baseTypes?.ToArray() ?? Array.Empty<string>();
                fields.Target = targets?.ToArray() ?? Array.Empty<string>();
                fields.Component = components?.ToArray() ?? Array.Empty<ITypedElement>();
                fields.HasExtension = hasExtension;
                return fields;
            }

            // Matches TypedElementExtensions.AsStringValues: non-string and blank values are dropped.
            private static void AddStringValue(ref List<string> values, object rawValue)
            {
                if (rawValue is string value && !string.IsNullOrWhiteSpace(value))
                {
                    (values ??= new List<string>()).Add(value);
                }
            }
        }
    }
}
