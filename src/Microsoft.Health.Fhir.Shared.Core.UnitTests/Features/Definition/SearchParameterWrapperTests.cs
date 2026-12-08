// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Globalization;
using System.Linq;
using Hl7.Fhir.ElementModel;
using Hl7.Fhir.Model;
using Hl7.Fhir.Serialization;
using Hl7.Fhir.Specification;
using Hl7.Fhir.Utility;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Extensions;
using Microsoft.Health.Fhir.Core.Features.Definition.BundleWrappers;
using Microsoft.Health.Fhir.Core.Features.FhirPath;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using Xunit;

namespace Microsoft.Health.Fhir.Core.UnitTests.Features.Definition
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Search)]
    public class SearchParameterWrapperTests
    {
        private const string VectorExtensionUrl = "http://microsoft.com/fhir/StructureDefinition/vector-search-config";

        private static readonly IStructureDefinitionSummaryProvider Provider = ModelInfoProvider.StructureDefinitionSummaryProvider;

        [Fact]
        public void GivenCompleteSearchParameter_WhenWrapped_ThenEveryFieldMatchesFhirPathSelection()
        {
            // Arrange
#if Stu3
            const string definition = "{\"reference\":\"http://example.org/SearchParameter/code\"}";
#else
            const string definition = "\"http://example.org/SearchParameter/code\"";
#endif
            string json = "{\"resourceType\":\"SearchParameter\",\"url\":\"http://example.org/SearchParameter/composite\",\"name\":\"composite\",\"code\":\"code-value\",\"description\":\"A composite\",\"status\":\"active\",\"type\":\"composite\",\"expression\":\"Observation\"," +
                "\"base\":[\"Observation\",\"DiagnosticReport\"],\"target\":[\"Patient\",\"Group\"]," +
                "\"extension\":[{\"url\":\"http://example.org/first\",\"valueString\":\"a\"},{\"url\":\"http://example.org/second\",\"valueString\":\"b\"}]," +
                $"\"component\":[{{\"definition\":{definition},\"expression\":\"code\"}},{{\"definition\":{definition.Replace("/code", "/value", StringComparison.Ordinal)},\"expression\":\"value\"}}]}}";
            ITypedElement searchParameter = FhirJsonNode.Parse(json).ToTypedElement(Provider);

            // Act
            var wrapper = new SearchParameterWrapper(searchParameter);

            // Assert
            Assert.Equal("composite", wrapper.Name);
            Assert.Equal("code-value", wrapper.Code);
            Assert.Equal("A composite", wrapper.Description);
            Assert.Equal("active", wrapper.Status);
            Assert.Equal("http://example.org/SearchParameter/composite", wrapper.Url);
            Assert.Equal("composite", wrapper.Type);
            Assert.Equal("Observation", wrapper.Expression);
            Assert.Equal(new[] { "Observation", "DiagnosticReport" }, wrapper.Base);
            Assert.Equal(new[] { "Patient", "Group" }, wrapper.Target);
            Assert.Equal(
                new[] { ("http://example.org/SearchParameter/code", "code"), ("http://example.org/SearchParameter/value", "value") },
                wrapper.Component.Select(c => (SearchParameterElementReader.GetComponentDefinition(c), SearchParameterElementReader.GetStringChild(c, "expression"))));
            Assert.Null(wrapper.VectorConfig);

            foreach (string scalar in new[] { "name", "code", "description", "status", "url", "type", "expression" })
            {
                Assert.Equal(searchParameter.Scalar(scalar)?.ToString(), SearchParameterElementReader.GetStringChild(searchParameter, scalar));
            }

            Assert.Equal(searchParameter.Select("base").AsStringValues(), wrapper.Base);
            Assert.Equal(searchParameter.Select("target").AsStringValues(), wrapper.Target);
            Assert.Equal(
                searchParameter.Select("component").Select(c => c.Scalar("expression")?.ToString()),
                wrapper.Component.Select(c => SearchParameterElementReader.GetStringChild(c, "expression")));
        }

        [Fact]
        public void GivenSearchParameterWithoutRepeatingElements_WhenWrapped_ThenListsAreEmpty()
        {
            // Arrange
            ElementNode searchParameter = ElementNode.Root(Provider, KnownResourceTypes.SearchParameter);
            searchParameter.Add(Provider, "url", "http://example.org/SearchParameter/minimal");

            // Act
            var wrapper = new SearchParameterWrapper(searchParameter);

            // Assert
            Assert.Empty(wrapper.Base);
            Assert.Empty(wrapper.Target);
            Assert.Empty(wrapper.Component);
            Assert.Null(wrapper.VectorConfig);
            Assert.Null(wrapper.Name);
        }

        [Fact]
        public void GivenBlankOrNonStringBaseValues_WhenWrapped_ThenOnlyNonBlankStringsAreKept()
        {
            // Arrange
            ElementNode searchParameter = ElementNode.Root(Provider, KnownResourceTypes.SearchParameter);
            searchParameter.Add(Provider, "base", "Observation", "code");
            searchParameter.Add(Provider, "base", " ", "code");
            searchParameter.Add(Provider, "base", null, "code");
            searchParameter.Add(Provider, "target", 42, "code");
            searchParameter.Add(Provider, "target", "Patient", "code");

            // Act
            var wrapper = new SearchParameterWrapper(searchParameter);

            // Assert
            Assert.Equal(new[] { "Observation" }, wrapper.Base);
            Assert.Equal(new[] { "Patient" }, wrapper.Target);
            Assert.Equal(searchParameter.Select("base").AsStringValues(), wrapper.Base);
            Assert.Equal(searchParameter.Select("target").AsStringValues(), wrapper.Target);
        }

        [Theory]
        [InlineData("name")]
        [InlineData("code")]
        [InlineData("description")]
        [InlineData("status")]
        [InlineData("url")]
        [InlineData("expression")]
        [InlineData("type")]
        public void GivenDuplicatedScalarElement_WhenOnlyThatPropertyIsRead_ThenItThrowsLikeFhirPathScalar(string duplicated)
        {
            // Arrange
            (string Name, Func<SearchParameterWrapper, string> Read)[] fields =
            {
                ("name", w => w.Name),
                ("code", w => w.Code),
                ("description", w => w.Description),
                ("status", w => w.Status),
                ("url", w => w.Url),
                ("expression", w => w.Expression),
                ("type", w => w.Type),
            };
            ElementNode searchParameter = ElementNode.Root(Provider, KnownResourceTypes.SearchParameter);
            foreach ((string name, _) in fields)
            {
                searchParameter.Add(Provider, name, $"{name}-1", "string");
            }

            searchParameter.Add(Provider, duplicated, $"{duplicated}-2", "string");
            var wrapper = new SearchParameterWrapper(searchParameter);

            // Act & Assert
            Assert.Throws<InvalidOperationException>(() => searchParameter.Scalar(duplicated));
            foreach ((string name, Func<SearchParameterWrapper, string> read) in fields)
            {
                if (name == duplicated)
                {
                    Assert.Throws<InvalidOperationException>(() => read(wrapper));
                }
                else
                {
                    Assert.Equal($"{name}-1", read(wrapper));
                }
            }
        }

        [Theory]
        [InlineData("stu3-reference", "http://example.org/SearchParameter/stu3")]
        [InlineData("r4-canonical", "http://example.org/SearchParameter/r4")]
        [InlineData("reference-without-value", null)]
        [InlineData("missing", null)]
        public void GivenComponentDefinitionShape_WhenRead_ThenDefinitionMatchesFhirPathSelection(string shape, string expected)
        {
            // Arrange
            ElementNode component = CreateComponent(shape);

            // Act
            string definition = SearchParameterElementReader.GetComponentDefinition(component);

            // Assert
            Assert.Equal(expected, definition);
            Assert.Equal(GetComponentDefinitionByFhirPath(component), definition);
        }

        [Theory]
        [InlineData("duplicate-canonical")]
        [InlineData("duplicate-reference")]
        public void GivenComponentWithMultipleDefinitions_WhenRead_ThenItThrowsLikeFhirPathScalar(string shape)
        {
            // Arrange
            ElementNode component = CreateComponent(shape);

            // Act & Assert
            Assert.Throws<InvalidOperationException>(() => GetComponentDefinitionByFhirPath(component));
            Assert.Throws<InvalidOperationException>(() => SearchParameterElementReader.GetComponentDefinition(component));
        }

        [Theory]
        [InlineData("value", "perValueRow", "code", "perValueRow")]
        [InlineData("valueCode", "cosine", "code", "cosine")]
        [InlineData("valueInteger", "400", "integer", "400")]
        [InlineData("valueDecimal", "0.65", "decimal", "0.65")]
        public void GivenNestedExtensionChoiceValue_WhenRead_ThenValueIsFormattedInvariantly(string elementName, string value, string instanceType, string expected)
        {
            // Arrange
            ElementNode nestedExtension = ElementNode.Root(Provider, "Extension");
            nestedExtension.Add(Provider, "url", "setting", "uri");
            object typedValue = instanceType switch
            {
                "integer" => int.Parse(value, CultureInfo.InvariantCulture),
                "decimal" => decimal.Parse(value, CultureInfo.InvariantCulture),
                _ => value,
            };
            nestedExtension.Add(Provider, elementName, typedValue, instanceType);
            CultureInfo originalCulture = CultureInfo.CurrentCulture;

            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");

                // Act
                string actual = SearchParameterElementReader.GetExtensionChoiceValue(nestedExtension);

                // Assert
                Assert.Equal(expected, actual);
            }
            finally
            {
                CultureInfo.CurrentCulture = originalCulture;
            }
        }

        [Fact]
        public void GivenNestedExtensionWithSeveralChoiceElements_WhenRead_ThenFirstInPrecedenceOrderWins()
        {
            // Arrange
            ElementNode nestedExtension = ElementNode.Root(Provider, "Extension");
            nestedExtension.Add(Provider, "valueDecimal", 1.5m, "decimal");
            nestedExtension.Add(Provider, "valueInteger", 7, "integer");
            nestedExtension.Add(Provider, "valueCode", "code", "code");

            // Act
            string actual = SearchParameterElementReader.GetExtensionChoiceValue(nestedExtension);

            // Assert
            Assert.Equal("code", actual);
        }

        [Fact]
        public void GivenNestedExtensionWithoutValue_WhenRead_ThenValueIsEmpty()
        {
            // Arrange
            ElementNode nestedExtension = ElementNode.Root(Provider, "Extension");
            nestedExtension.Add(Provider, "url", "setting", "uri");

            // Act
            string actual = SearchParameterElementReader.GetExtensionChoiceValue(nestedExtension);

            // Assert
            Assert.Equal(string.Empty, actual);
        }

        [Fact]
        public void GivenVectorExtensionAmongOtherExtensions_WhenWrapped_ThenOnlyVectorConfigurationIsParsed()
        {
            // Arrange
            ElementNode searchParameter = ElementNode.Root(Provider, KnownResourceTypes.SearchParameter);
            searchParameter.Add(Provider, "url", "http://example.org/SearchParameter/vector", "uri");
            ElementNode other = searchParameter.Add(Provider, "extension", instanceType: "Extension");
            other.Add(Provider, "url", "http://example.org/other", "uri");
            ElementNode vector = searchParameter.Add(Provider, "extension", instanceType: "Extension");
            vector.Add(Provider, "url", VectorExtensionUrl, "uri");
            AddSetting(vector, "maxInputTokens", "valueInteger", 1200, "integer");
            AddSetting(vector, "minimumScore", "value", 0.5m, "decimal");

            // Act
            var wrapper = new SearchParameterWrapper(searchParameter);

            // Assert
            Assert.Equal(1200, wrapper.VectorConfig.MaxInputTokens);
            Assert.Equal(0.5m, wrapper.VectorConfig.MinimumScore);
        }

        [Fact]
        public void GivenInvalidVectorExtension_WhenOnlyScalarPropertiesAreRead_ThenNoVectorValidationRuns()
        {
            // Arrange
            ElementNode searchParameter = ElementNode.Root(Provider, KnownResourceTypes.SearchParameter);
            searchParameter.Add(Provider, "url", "http://example.org/SearchParameter/vector", "uri");
            ElementNode vector = searchParameter.Add(Provider, "extension", instanceType: "Extension");
            vector.Add(Provider, "url", VectorExtensionUrl, "uri");
            AddSetting(vector, "unsupportedSetting", "valueCode", "x", "code");
            var wrapper = new SearchParameterWrapper(searchParameter);

            // Act
            string url = wrapper.Url;

            // Assert
            Assert.Equal("http://example.org/SearchParameter/vector", url);
            Assert.Throws<Microsoft.Health.Fhir.Core.Exceptions.InvalidDefinitionException>(() => wrapper.VectorConfig);
        }

        [Fact]
        public void GivenJsonSearchParameterWithPrimitiveExtensionUnknownFieldAndDuplicateScalar_WhenWrapped_ThenSourceNodeFastPathMatchesSemantics()
        {
            // Arrange
            const string json = "{\"resourceType\":\"SearchParameter\",\"url\":\"http://example.org/SearchParameter/sn\"," +
                "\"_url\":{\"extension\":[{\"url\":\"http://example.org/ext\",\"valueString\":\"v\"}]}," +
                "\"name\":[\"first\",\"second\"],\"code\":\"my-code\",\"status\":\"active\",\"type\":\"token\"," +
                "\"base\":[\"Patient\",\" \",\"Observation\"],\"xpath\":\"f:Patient/f:id\"}";
            ITypedElement searchParameter = FhirJsonNode.Parse(json).ToTypedElement(Provider);

            // Act
            var wrapper = new SearchParameterWrapper(searchParameter);

            // Assert
            Assert.Equal("http://example.org/SearchParameter/sn", wrapper.Url);
            Assert.Equal("my-code", wrapper.Code);
            Assert.Equal("active", wrapper.Status);
            Assert.Equal("token", wrapper.Type);
            Assert.Equal(new[] { "Patient", "Observation" }, wrapper.Base);
            Assert.Throws<InvalidOperationException>(() => wrapper.Name);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void GivenComponentReadThrows_WhenReadingScalars_ThenComponentFailureIsIsolatedToComponentProperty(bool useSourceNode)
        {
            // Arrange
            const string json = "{\"resourceType\":\"SearchParameter\",\"url\":\"http://example.org/SearchParameter/bad-comp\"," +
                "\"code\":\"bad-comp\",\"status\":\"active\",\"type\":\"composite\",\"component\":[{\"expression\":\"code\"}]}";
            ITypedElement inner = useSourceNode
                ? FhirJsonNode.Parse(json).ToTypedElement(Provider)
                : CreateElementNodeWithComponent("http://example.org/SearchParameter/bad-comp", "bad-comp");
            ITypedElement decorated = new DelegatingTypedElement(inner, throwOnComponent: true);

            // Act
            var wrapper = new SearchParameterWrapper(decorated);

            // Assert
            Assert.Equal("http://example.org/SearchParameter/bad-comp", wrapper.Url);
            Assert.Equal("bad-comp", wrapper.Code);
            Assert.Throws<InvalidOperationException>(() => wrapper.Component);
        }

        [Fact]
        public void GivenPocoBackedVectorSearchParameter_WhenWrapped_ThenVectorConfigIsParsedWithoutSourceNode()
        {
            // Arrange
            const string json = "{\"resourceType\":\"SearchParameter\",\"url\":\"http://example.org/SearchParameter/vector-poco\"," +
                "\"name\":\"vector-poco\",\"status\":\"active\",\"description\":\"Vector search\",\"code\":\"vector-poco\"," +
                "\"base\":[\"Patient\"],\"type\":\"string\",\"expression\":\"Patient.text\"," +
                "\"extension\":[{\"url\":\"" + VectorExtensionUrl + "\",\"extension\":[" +
                "{\"url\":\"maxInputTokens\",\"valueInteger\":1200}," +
                "{\"url\":\"minimumScore\",\"valueDecimal\":0.5}," +
                "{\"url\":\"distanceMetric\",\"valueCode\":\"cosine\"}]}]}";
            ITypedElement searchParameter = new FhirJsonParser().Parse<SearchParameter>(json).ToTypedElement();

            // Act
            var wrapper = new SearchParameterWrapper(searchParameter);

            // Assert
            Assert.Null(searchParameter.Annotation<ISourceNode>());
            Assert.Equal("http://example.org/SearchParameter/vector-poco", wrapper.Url);
            Assert.Equal("vector-poco", wrapper.Code);
            Assert.Equal(1200, wrapper.VectorConfig.MaxInputTokens);
            Assert.Equal(0.5m, wrapper.VectorConfig.MinimumScore);
            Assert.Equal(VectorSearchConfiguration.SupportedDistanceMetric, wrapper.VectorConfig.DistanceMetric);
        }

        [Fact]
        public void GivenTypedElementWithMismatchedSourceNodeAnnotation_WhenWrapped_ThenFallsBackToTypedElement()
        {
            // Arrange
            ElementNode inner = ElementNode.Root(Provider, KnownResourceTypes.SearchParameter);
            inner.Add(Provider, "url", "http://example.org/SearchParameter/from-typed", "uri");
            inner.Add(Provider, "code", "typed-code", "code");
            ISourceNode mismatchedSourceNode = FhirJsonNode.Parse(
                "{\"resourceType\":\"Bundle\",\"entry\":[{\"resource\":{\"resourceType\":\"SearchParameter\",\"url\":\"http://example.org/SearchParameter/wrong\"}}]}");
            ITypedElement decorated = new DelegatingTypedElement(inner, sourceNodeOverride: mismatchedSourceNode);

            // Act
            var wrapper = new SearchParameterWrapper(decorated);

            // Assert
            Assert.Equal("http://example.org/SearchParameter/from-typed", wrapper.Url);
            Assert.Equal("typed-code", wrapper.Code);
        }

        private static void AddSetting(ElementNode vector, string url, string elementName, object value, string instanceType)
        {
            ElementNode setting = vector.Add(Provider, "extension", instanceType: "Extension");
            setting.Add(Provider, "url", url, "uri");
            setting.Add(Provider, elementName, value, instanceType);
        }

        private static ElementNode CreateComponent(string shape)
        {
            ElementNode component = ElementNode.Root(Provider, "BackboneElement", "component");
            component.Add(Provider, "expression", "code", "string");
            switch (shape)
            {
                case "stu3-reference":
                    component.Add(Provider, "definition", instanceType: "Reference").Add(Provider, "reference", "http://example.org/SearchParameter/stu3", "string");
                    break;
                case "r4-canonical":
                    component.Add(Provider, "definition", "http://example.org/SearchParameter/r4", "canonical");
                    break;
                case "reference-without-value":
                    component.Add(Provider, "definition", instanceType: "Reference").Add(Provider, "display", "no reference", "string");
                    break;
                case "duplicate-canonical":
                    component.Add(Provider, "definition", "http://example.org/SearchParameter/a", "canonical");
                    component.Add(Provider, "definition", "http://example.org/SearchParameter/b", "canonical");
                    break;
                case "duplicate-reference":
                    component.Add(Provider, "definition", instanceType: "Reference").Add(Provider, "reference", "http://example.org/SearchParameter/a", "string");
                    component.Add(Provider, "definition", instanceType: "Reference").Add(Provider, "reference", "http://example.org/SearchParameter/b", "string");
                    break;
            }

            return component;
        }

        private static ElementNode CreateElementNodeWithComponent(string url, string code)
        {
            ElementNode searchParameter = ElementNode.Root(Provider, KnownResourceTypes.SearchParameter);
            searchParameter.Add(Provider, "url", url, "uri");
            searchParameter.Add(Provider, "code", code, "code");
            searchParameter.Add(Provider, "component", instanceType: "BackboneElement").Add(Provider, "expression", "code", "string");
            return searchParameter;
        }

        private static string GetComponentDefinitionByFhirPath(ITypedElement component)
            => component.Scalar("definition.reference")?.ToString() ?? component.Scalar("definition")?.ToString();

        private sealed class DelegatingTypedElement : ITypedElement, Hl7.Fhir.Utility.IAnnotated
        {
            private readonly ITypedElement _inner;
            private readonly ISourceNode _sourceNodeOverride;
            private readonly bool _throwOnComponent;

            public DelegatingTypedElement(ITypedElement inner, ISourceNode sourceNodeOverride = null, bool throwOnComponent = false)
            {
                _inner = inner;
                _sourceNodeOverride = sourceNodeOverride;
                _throwOnComponent = throwOnComponent;
            }

            public string Name => _inner.Name;

            public string InstanceType => _inner.InstanceType;

            public object Value => _inner.Value;

            public string Location => _inner.Location;

            public IElementDefinitionSummary Definition => _inner.Definition;

            public System.Collections.Generic.IEnumerable<ITypedElement> Children(string name = null)
            {
                if (_throwOnComponent && string.Equals(name, "component", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("Simulated component failure.");
                }

                return _inner.Children(name);
            }

            public System.Collections.Generic.IEnumerable<object> Annotations(Type type)
            {
                if (_sourceNodeOverride != null && type == typeof(ISourceNode))
                {
                    return new object[] { _sourceNodeOverride };
                }

                return _inner is Hl7.Fhir.Utility.IAnnotated annotated ? annotated.Annotations(type) : Array.Empty<object>();
            }
        }
    }
}
