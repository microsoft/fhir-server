// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hl7.Fhir.ElementModel;
using Hl7.Fhir.Model;
using Hl7.Fhir.Serialization;
using Ignixa.Abstractions;
using Ignixa.FhirPath.Evaluation;
using Ignixa.FhirPath.Parser;
using Ignixa.Serialization;
using Ignixa.Serialization.SourceNodes;
using Microsoft.Health.Core.Features.Context;
using Microsoft.Health.Fhir.Core;
using Microsoft.Health.Fhir.Core.Features;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Converters;
using Microsoft.Health.Fhir.Core.Features.Search.SearchValues;
using Microsoft.Health.Fhir.Core.Features.Validation.FhirPrimitiveTypes;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.Ignixa;
using Microsoft.Health.Fhir.Ignixa.Features.Search;
using Microsoft.Health.Fhir.Ignixa.Features.Search.Converters;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;
using Task = System.Threading.Tasks.Task;

namespace Microsoft.Health.Fhir.Shared.Core.UnitTests.Features.Search.Converters
{
    /// <summary>
    /// Differential parity tests comparing Firely's <see cref="FhirTypedElementToSearchValueConverterManager"/>
    /// and <see cref="LightweightReferenceToElementResolver"/> against native Ignixa
    /// <see cref="IgnixaElementToSearchValueConverterManager"/> and <see cref="IgnixaLightweightReferenceResolver"/>
    /// across STU3, R4, R4B, and R5.
    /// </summary>
    [Trait(Traits.OwningTeam, OwningTeam.FhirImport)]
    [Trait(Traits.Category, Categories.Search)]
    public sealed class IgnixaElementToSearchValueConverterTests : IAsyncLifetime
    {
        private readonly VersionSpecificModelInfoProvider _modelInfoProvider = new();
        private IgnixaSchemaContext _schemaContext;
        private CodeSystemResolver _codeSystemResolver;
        private ReferenceSearchValueParser _referenceParser;
        private FhirTypedElementToSearchValueConverterManager _firelyManager;
        private IgnixaElementToSearchValueConverterManager _ignixaManager;
        private LightweightReferenceToElementResolver _firelyRefResolver;
        private IgnixaLightweightReferenceResolver _ignixaRefResolver;
        private FhirJsonParser _firelyJsonParser;

        public async ValueTask InitializeAsync()
        {
            _schemaContext = new IgnixaSchemaContext(_modelInfoProvider);
            _codeSystemResolver = new CodeSystemResolver(_modelInfoProvider);
            await _codeSystemResolver.StartAsync(CancellationToken.None);

            var requestContextAccessor = Substitute.For<RequestContextAccessor<IFhirRequestContext>>();
            requestContextAccessor.RequestContext.Uri.Returns(new Uri("https://unittest/"));
            var instanceConfig = Substitute.For<IFhirServerInstanceConfiguration>();
            instanceConfig.BaseUri.Returns(new Uri("https://unittest/"));
            _referenceParser = new ReferenceSearchValueParser(requestContextAccessor, instanceConfig, ResourceIdPolicy.Standard);

#pragma warning disable CS0618
            _firelyJsonParser = new FhirJsonParser(new ParserSettings
            {
                PermissiveParsing = true,
                TruncateDateTimeToDate = true,
            });
#pragma warning restore CS0618

            _firelyManager = CreateFirelyConverterManager(_codeSystemResolver, _referenceParser);
            _ignixaManager = new IgnixaElementToSearchValueConverterManager(_codeSystemResolver, _referenceParser, _modelInfoProvider);
            _firelyRefResolver = new LightweightReferenceToElementResolver(_referenceParser, _modelInfoProvider);
            _ignixaRefResolver = new IgnixaLightweightReferenceResolver(_referenceParser, _schemaContext);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        [Fact]
        public void GivenAllConverterRegistrations_WhenCheckedAcrossFhirVersions_ThenRegistrationTableMatchesFirelyExactly()
        {
            var sharedPairs = new (string FhirType, Type SearchValueType)[]
            {
                // Token (9)
                ("boolean", typeof(TokenSearchValue)),
                ("System.Boolean", typeof(TokenSearchValue)),
                ("code", typeof(TokenSearchValue)),
                ("codeOfT", typeof(TokenSearchValue)),
                ("System.Code", typeof(TokenSearchValue)),
                ("CodeableConcept", typeof(TokenSearchValue)),
                ("CodeableReference", typeof(TokenSearchValue)),
                ("Coding", typeof(TokenSearchValue)),
                ("ContactPoint", typeof(TokenSearchValue)),
                ("id", typeof(TokenSearchValue)),
                ("Identifier", typeof(TokenSearchValue)),
                ("string", typeof(TokenSearchValue)),
                ("System.String", typeof(TokenSearchValue)),

                // String (4 shared)
                ("Address", typeof(StringSearchValue)),
                ("HumanName", typeof(StringSearchValue)),
                ("markdown", typeof(StringSearchValue)),
                ("string", typeof(StringSearchValue)),
                ("System.String", typeof(StringSearchValue)),

                // DateTime (3)
                ("date", typeof(DateTimeSearchValue)),
                ("dateTime", typeof(DateTimeSearchValue)),
                ("System.Date", typeof(DateTimeSearchValue)),
                ("System.DateTime", typeof(DateTimeSearchValue)),
                ("instant", typeof(DateTimeSearchValue)),
                ("Period", typeof(DateTimeSearchValue)),

                // Number and Quantity (6)
                ("decimal", typeof(NumberSearchValue)),
                ("System.Decimal", typeof(NumberSearchValue)),
                ("integer", typeof(NumberSearchValue)),
                ("positiveInt", typeof(NumberSearchValue)),
                ("unsignedInt", typeof(NumberSearchValue)),
                ("System.Integer", typeof(NumberSearchValue)),
                ("Range", typeof(NumberSearchValue)),
                ("Money", typeof(QuantitySearchValue)),
                ("Quantity", typeof(QuantitySearchValue)),
                ("System.Quantity", typeof(QuantitySearchValue)),
                ("Range", typeof(QuantitySearchValue)),

                // Reference and Uri (7 shared)
                ("CodeableReference", typeof(ReferenceSearchValue)),
                ("Reference", typeof(ReferenceSearchValue)),
                ("uri", typeof(ReferenceSearchValue)),
                ("url", typeof(ReferenceSearchValue)),
                ("canonical", typeof(UriSearchValue)),
                ("oid", typeof(UriSearchValue)),
                ("Reference", typeof(UriSearchValue)),
                ("uri", typeof(UriSearchValue)),
                ("url", typeof(UriSearchValue)),

                // Extension for every SearchValueType (7)
                ("Extension", typeof(TokenSearchValue)),
                ("Extension", typeof(StringSearchValue)),
                ("Extension", typeof(DateTimeSearchValue)),
                ("Extension", typeof(NumberSearchValue)),
                ("Extension", typeof(QuantitySearchValue)),
                ("Extension", typeof(ReferenceSearchValue)),
                ("Extension", typeof(UriSearchValue)),
            };

            foreach ((string fhirType, Type searchValueType) in sharedPairs)
            {
                bool firelyFound = _firelyManager.TryGetConverter(fhirType, searchValueType, out _);
                bool ignixaFound = _ignixaManager.TryGetConverter(fhirType, searchValueType, out _);
                Assert.True(firelyFound, $"Expected Firely converter for ({fhirType}, {searchValueType.Name})");
                Assert.True(ignixaFound, $"Expected Ignixa converter for ({fhirType}, {searchValueType.Name})");
            }

            // R5-only converters (excluded in STU3, R4, R4B per SearchModule.cs)
            var r5OnlyPairs = new (string FhirType, Type SearchValueType)[]
            {
                ("Identifier", typeof(StringSearchValue)),
                ("canonical", typeof(ReferenceSearchValue)),
                ("id", typeof(ReferenceSearchValue)),
            };

            bool expectR5 = _modelInfoProvider.Version == FhirSpecification.R5;
            foreach ((string fhirType, Type searchValueType) in r5OnlyPairs)
            {
                bool firelyFound = _firelyManager.TryGetConverter(fhirType, searchValueType, out _);
                bool ignixaFound = _ignixaManager.TryGetConverter(fhirType, searchValueType, out _);
                Assert.Equal(expectR5, firelyFound);
                Assert.Equal(expectR5, ignixaFound);
            }
        }

        [Fact]
        public void GivenTokenElements_WhenConverted_ThenIgnixaMatchesFirelyExactly()
        {
            const string patientJson = """
            {
              "resourceType": "Patient",
              "id": "pat-1",
              "active": true,
              "deceasedBoolean": false,
              "gender": "female",
              "identifier": [
                { "system": "http://example.org/mrn", "value": "MRN-001", "type": { "text": "Medical Record" } },
                { "system": "http://example.org/empty", "value": "   " }
              ],
              "telecom": [
                { "system": "phone", "value": "555-1234", "use": "home" },
                { "system": "email", "value": "  " }
              ],
              "maritalStatus": {
                "text": "Married",
                "coding": [
                  { "system": "http://terminology.hl7.org/CodeSystem/v3-MaritalStatus", "code": "M", "display": "married" },
                  { "system": "", "code": "   ", "display": "  " }
                ]
              },
              "communication": [
                {
                  "language": {
                    "text": "Distinct concept text",
                    "coding": [
                      { "system": "urn:ietf:bcp:47", "code": "en-US", "display": "English " }
                    ]
                  }
                }
              ],
              "name": [
                { "family": "  Smith  " }
              ]
            }
            """;

            AssertParity(patientJson, "id", typeof(TokenSearchValue));
            AssertParity(patientJson, "active", typeof(TokenSearchValue));
            AssertParity(patientJson, "deceased", typeof(TokenSearchValue));
            AssertParity(patientJson, "gender", typeof(TokenSearchValue));
            AssertParity(patientJson, "identifier", typeof(TokenSearchValue));
            AssertParity(patientJson, "telecom", typeof(TokenSearchValue));
            AssertParity(patientJson, "maritalStatus", typeof(TokenSearchValue));
            AssertParity(patientJson, "maritalStatus.coding", typeof(TokenSearchValue));
            AssertParity(patientJson, "communication.language", typeof(TokenSearchValue));
            AssertParity(patientJson, "name.family", typeof(TokenSearchValue));
        }

        [Fact]
        public void GivenStringAndMarkdownElements_WhenConverted_ThenIgnixaMatchesFirelyExactly()
        {
            const string patientJson = """
            {
              "resourceType": "Patient",
              "id": "pat-str",
              "name": [
                {
                  "text": "Dr. Jane Q. Doe Jr. ",
                  "family": "Doe",
                  "given": ["Jane", " ", "Q."],
                  "prefix": ["Dr."],
                  "suffix": ["Jr."]
                }
              ],
              "address": [
                {
                  "text": "123 Main St, Seattle, WA 98101",
                  "line": ["123 Main St", "Suite 400", "   "],
                  "city": "Seattle",
                  "district": "King",
                  "state": "WA",
                  "postalCode": "98101",
                  "country": "USA"
                }
              ]
            }
            """;

            AssertParity(patientJson, "name", typeof(StringSearchValue));
            AssertParity(patientJson, "name.family", typeof(StringSearchValue));
            AssertParity(patientJson, "address", typeof(StringSearchValue));

            const string codeSystemJson = """
            {
              "resourceType": "CodeSystem",
              "id": "cs-md",
              "status": "active",
              "content": "complete",
              "description": "  **Bold** markdown description  "
            }
            """;

            AssertParity(codeSystemJson, "description", typeof(StringSearchValue));
        }

        [Fact]
        public void GivenDateDateTimeInstantAndPeriodElements_WhenConverted_ThenIgnixaMatchesFirelyExactly()
        {
            const string patientJson = """
            {
              "resourceType": "Patient",
              "id": "pat-dt",
              "meta": { "lastUpdated": "2024-03-15T12:34:56.789+02:00" },
              "birthDate": "1990-01-15T10:30:00Z"
            }
            """;

            AssertParity(patientJson, "meta.lastUpdated", typeof(DateTimeSearchValue));
            AssertParity(patientJson, "birthDate", typeof(DateTimeSearchValue));

            const string instantNoTzJson = """
            {
              "resourceType": "Patient",
              "id": "pat-inst-notz",
              "meta": { "lastUpdated": "2000-01-01T00:00:00" },
              "birthDate": "2020-02"
            }
            """;

            AssertParity(instantNoTzJson, "meta.lastUpdated", typeof(DateTimeSearchValue));
            AssertParity(instantNoTzJson, "birthDate", typeof(DateTimeSearchValue));

            const string obsJson = """
            {
              "resourceType": "Observation",
              "id": "obs-dt",
              "status": "final",
              "code": { "coding": [{ "code": "123" }] },
              "effectivePeriod": { "start": "2023-05-01", "end": "2023-05-31" },
              "issued": "2023-06-01T08:00:00Z"
            }
            """;

            AssertParity(obsJson, "effective", typeof(DateTimeSearchValue));
            AssertParity(obsJson, "issued", typeof(DateTimeSearchValue));

            const string openStartPeriodJson = """
            {
              "resourceType": "Observation",
              "id": "obs-open-start",
              "status": "final",
              "code": { "coding": [{ "code": "123" }] },
              "effectivePeriod": { "end": "2023-05-31" }
            }
            """;

            AssertParity(openStartPeriodJson, "effective", typeof(DateTimeSearchValue));

            const string openEndPeriodJson = """
            {
              "resourceType": "Observation",
              "id": "obs-open-end",
              "status": "final",
              "code": { "coding": [{ "code": "123" }] },
              "effectivePeriod": { "start": "2023-05-01" }
            }
            """;

            AssertParity(openEndPeriodJson, "effective", typeof(DateTimeSearchValue));
        }

        [Fact]
        public void GivenNumberQuantityRangeAndMoneyElements_WhenConverted_ThenIgnixaMatchesFirelyExactly()
        {
            const string obsQuantityJson = """
            {
              "resourceType": "Observation",
              "id": "obs-qty",
              "status": "final",
              "code": { "coding": [{ "code": "123" }] },
              "valueQuantity": { "value": 10, "unit": "mg", "system": "http://unitsofmeasure.org", "code": "mg" }
            }
            """;

            AssertParity(obsQuantityJson, "value", typeof(QuantitySearchValue));
            AssertParity(obsQuantityJson, "value.value", typeof(NumberSearchValue));

            const string obsRangeJson = """
            {
              "resourceType": "Observation",
              "id": "obs-rng",
              "status": "final",
              "code": { "coding": [{ "code": "123" }] },
              "valueRange": {
                "low": { "value": 1.5, "system": "http://unitsofmeasure.org", "code": "mg" },
                "high": { "value": 5.5, "system": "http://unitsofmeasure.org", "code": "mg" }
              }
            }
            """;

            AssertParity(obsRangeJson, "value", typeof(NumberSearchValue));
            AssertParity(obsRangeJson, "value", typeof(QuantitySearchValue));

            // Range where low has no numeric value so high must supply system/code
            const string obsRangeHighOnlyJson = """
            {
              "resourceType": "Observation",
              "id": "obs-rng-high",
              "status": "final",
              "code": { "coding": [{ "code": "123" }] },
              "valueRange": {
                "low": { "unit": "ignored" },
                "high": { "value": 9.25, "system": "http://unitsofmeasure.org", "code": "kg" }
              }
            }
            """;

            AssertParity(obsRangeHighOnlyJson, "value", typeof(NumberSearchValue));
            AssertParity(obsRangeHighOnlyJson, "value", typeof(QuantitySearchValue));

            const string bundleJson = """
            {
              "resourceType": "Bundle",
              "id": "b-int",
              "type": "searchset",
              "total": 42
            }
            """;

            AssertParity(bundleJson, "total", typeof(NumberSearchValue));

            // STU3 Money uses value + code + system; R4/R4B/R5 Money uses value + currency
            string moneyJson = _modelInfoProvider.Version == FhirSpecification.Stu3
                ? """
                  {
                    "resourceType": "Claim",
                    "id": "claim-money",
                    "total": { "value": 125.50, "system": "urn:iso:std:iso:4217", "code": "USD" }
                  }
                  """
                : """
                  {
                    "resourceType": "Claim",
                    "id": "claim-money",
                    "status": "active",
                    "type": { "coding": [{ "code": "institutional" }] },
                    "use": "claim",
                    "patient": { "reference": "Patient/1" },
                    "created": "2024-01-01",
                    "provider": { "reference": "Organization/1" },
                    "priority": { "coding": [{ "code": "normal" }] },
                    "insurance": [{ "sequence": 1, "focal": true, "coverage": { "reference": "Coverage/1" } }],
                    "total": { "value": 125.50, "currency": "USD" }
                  }
                  """;

            AssertParity(moneyJson, "total", typeof(QuantitySearchValue));
        }

        [Fact]
        public void GivenReferenceUriOidAndCanonicalElements_WhenConverted_ThenIgnixaMatchesFirelyExactly()
        {
            const string obsRefJson = """
            {
              "resourceType": "Observation",
              "id": "obs-ref",
              "status": "final",
              "code": { "coding": [{ "code": "123" }] },
              "subject": { "reference": "Patient/123" },
              "performer": [
                { "reference": "#contained-1" },
                { "reference": "urn:uuid:11111111-2222-3333-4444-555555555555" },
                { "reference": "https://unittest/Practitioner/456" },
                { "reference": "https://external.org/fhir/Practitioner/789" }
              ]
            }
            """;

            AssertParity(obsRefJson, "subject", typeof(ReferenceSearchValue));
            AssertParity(obsRefJson, "subject", typeof(UriSearchValue));
            AssertParity(obsRefJson, "performer", typeof(ReferenceSearchValue));
            AssertParity(obsRefJson, "performer", typeof(UriSearchValue));

            const string codeSystemJson = """
            {
              "resourceType": "CodeSystem",
              "id": "cs-uri",
              "url": "http://example.org/fhir/CodeSystem/test",
              "status": "active",
              "content": "complete"
            }
            """;

            AssertParity(codeSystemJson, "url", typeof(UriSearchValue));
            AssertParity(codeSystemJson, "url", typeof(ReferenceSearchValue));

            const string patientExtJson = """
            {
              "resourceType": "Patient",
              "id": "pat-ext",
              "extension": [
                { "url": "http://example.org/ext/oid", "valueOid": "urn:oid:1.2.3.4.5" },
                { "url": "http://example.org/ext/str", "valueString": "  hello ext  " },
                { "url": "http://example.org/ext/bool", "valueBoolean": true },
                { "url": "http://example.org/ext/num", "valueDecimal": 42.25 },
                { "url": "http://example.org/ext/qty", "valueQuantity": { "value": 7.5, "system": "http://unitsofmeasure.org", "code": "m" } },
                { "url": "http://example.org/ext/ref", "valueReference": { "reference": "Organization/org-9" } },
                { "url": "http://example.org/ext/dt", "valueDateTime": "2024-06-01T12:00:00Z" }
              ]
            }
            """;

            AssertParity(patientExtJson, "extension", typeof(UriSearchValue));
            AssertParity(patientExtJson, "extension", typeof(StringSearchValue));
            AssertParity(patientExtJson, "extension", typeof(TokenSearchValue));
            AssertParity(patientExtJson, "extension", typeof(NumberSearchValue));
            AssertParity(patientExtJson, "extension", typeof(QuantitySearchValue));
            AssertParity(patientExtJson, "extension", typeof(ReferenceSearchValue));
            AssertParity(patientExtJson, "extension", typeof(DateTimeSearchValue));

#if R4 || R4B || R5
            const string patientCanonicalJson = """
            {
              "resourceType": "Patient",
              "id": "pat-can",
              "meta": { "profile": ["http://hl7.org/fhir/us/core/StructureDefinition/us-core-patient|4.0.0"] }
            }
            """;

            AssertParity(patientCanonicalJson, "meta.profile", typeof(UriSearchValue));
#endif

#if R5
            AssertParity(patientCanonicalJson, "meta.profile", typeof(ReferenceSearchValue));
            AssertParity(obsRefJson, "id", typeof(ReferenceSearchValue));

            const string patientIdentifierR5Json = """
            {
              "resourceType": "Patient",
              "id": "pat-r5-id",
              "identifier": [{ "system": "http://example.org/id", "value": "ID-999" }]
            }
            """;
            AssertParity(patientIdentifierR5Json, "identifier", typeof(StringSearchValue));

            const string activityR5Json = """
            {
              "resourceType": "Observation",
              "id": "obs-r5-cr",
              "status": "final",
              "code": { "coding": [{ "code": "123" }] },
              "triggeredBy": [{ "observation": { "reference": "Observation/prev-1" } }],
              "bodyStructure": { "reference": "BodyStructure/bs-1" }
            }
            """;
            AssertParity(activityR5Json, "bodyStructure", typeof(ReferenceSearchValue));

            const string carePlanR5Json = """
            {
              "resourceType": "CarePlan",
              "id": "cp-r5-cr",
              "status": "active",
              "intent": "plan",
              "subject": { "reference": "Patient/1" },
              "addresses": [
                {
                  "concept": { "coding": [{ "system": "http://snomed.info/sct", "code": "38341003", "display": "Hypertension" }] },
                  "reference": { "reference": "Condition/c-1" }
                }
              ]
            }
            """;

            // Note: Firely's CodeableReferenceToTokenSearchValueConverter / CodeableReferenceToReferenceSearchValueConverter
            // call value.Scalar("concept") as ITypedElement / value.Scalar("reference") as ITypedElement, which always
            // returns null because Scalar() returns the primitive .Value (null for complex elements). Ignixa extracts
            // the child concept/reference elements directly per FHIR R5 CodeableReference semantics.
            IElement carePlanAddresses = NavigateIgnixa(
                JsonSourceNodeFactory.Parse<ResourceJsonNode>(carePlanR5Json).ToElement(_schemaContext.Schema),
                "addresses").Single();
            Assert.True(_ignixaManager.TryGetConverter("CodeableReference", typeof(TokenSearchValue), out IElementToSearchValueConverter crTokenConverter));
            TokenSearchValue crToken = Assert.IsType<TokenSearchValue>(Assert.Single(crTokenConverter.ConvertTo(carePlanAddresses)));
            Assert.Equal("http://snomed.info/sct", crToken.System);
            Assert.Equal("38341003", crToken.Code);
            Assert.Equal("Hypertension", crToken.Text);

            Assert.True(_ignixaManager.TryGetConverter("CodeableReference", typeof(ReferenceSearchValue), out IElementToSearchValueConverter crRefConverter));
            ReferenceSearchValue crRef = Assert.IsType<ReferenceSearchValue>(Assert.Single(crRefConverter.ConvertTo(carePlanAddresses)));
            Assert.Equal("Condition", crRef.ResourceType);
            Assert.Equal("c-1", crRef.ResourceId);
#endif
        }

        [Fact]
        public void GivenFhirPathLiteralElements_WhenConvertedByIgnixaManager_ThenValuesConvertCleanly()
        {
            var node = JsonSourceNodeFactory.Parse<ResourceJsonNode>("""{"resourceType":"Patient","id":"p1"}""");
            IElement root = node.ToElement(_schemaContext.Schema);
            var parser = new FhirPathParser(preserveTrivia: false);
            var evaluator = new FhirPathEvaluator();
            var context = new global::Ignixa.FhirPath.Evaluation.FhirEvaluationContext
            {
                Schema = _schemaContext.Schema,
                Resource = root,
                RootResource = root,
            };

            AssertLiteral("5 'mg'", typeof(QuantitySearchValue), new QuantitySearchValue("http://unitsofmeasure.org", "mg", 5m));
            AssertLiteral("true", typeof(TokenSearchValue), new TokenSearchValue("http://hl7.org/fhir/special-values", "true", null));
            AssertLiteral("42", typeof(NumberSearchValue), new NumberSearchValue(42m));
            AssertLiteral("3.14", typeof(NumberSearchValue), new NumberSearchValue(3.14m));
            AssertLiteral("@2020-01-01", typeof(DateTimeSearchValue), new DateTimeSearchValue(PartialDateTime.Parse("2020-01-01")));
            AssertLiteral("'hello'", typeof(StringSearchValue), new StringSearchValue("hello"));

            void AssertLiteral(string expr, Type targetType, ISearchValue expected)
            {
                IElement evaluated = Assert.Single(evaluator.Evaluate(root, parser.Parse(expr), context));
                Assert.True(_ignixaManager.TryGetConverter(evaluated.InstanceType, targetType, out IElementToSearchValueConverter converter));
                ISearchValue actual = Assert.Single(converter.ConvertTo(evaluated));
                Assert.Equal(expected, actual);
            }
        }

        [Theory]
        [InlineData("Practitioner/123", "Practitioner", "123")]
        [InlineData("https://unittest/Patient/p-42", "Patient", "p-42")]
        [InlineData("https://external.example.org/fhir/Organization/org-1", "Organization", "org-1")]
        [InlineData("Patient/123/_history/1", "Patient", "123")]
        [InlineData("Patient?name=foo", null, null)]
        [InlineData("#contained-1", null, null)]
        [InlineData("urn:uuid:11111111-2222-3333-4444-555555555555", null, null)]
        [InlineData("DomainResource/123", null, null)]
        [InlineData("NotAResource/123", null, null)]
        [InlineData("123", null, null)]
        [InlineData("   ", null, null)]
        [InlineData(null, null, null)]
        public void GivenReferenceString_WhenResolvedByLightweightResolver_ThenIgnixaMatchesFirely(string reference, string expectedType, string expectedId)
        {
            ITypedElement firelyResolved = _firelyRefResolver.Resolve(reference);
            IElement ignixaResolved = _ignixaRefResolver.Resolve(reference);

            if (expectedType == null)
            {
                Assert.Null(firelyResolved);
                Assert.Null(ignixaResolved);
                return;
            }

            Assert.NotNull(firelyResolved);
            Assert.NotNull(ignixaResolved);
            Assert.Equal(expectedType, firelyResolved.InstanceType);
            Assert.Equal(expectedType, ignixaResolved.InstanceType);
            Assert.Equal(expectedType, ignixaResolved.Name);
            Assert.Equal(expectedId, ignixaResolved.Children("id").Single().Value);
            Assert.Empty(ignixaResolved.Children("name"));
        }

        [Fact]
        public void GivenFhirPathResolveExpression_WhenEvaluatedWithIgnixaLightweightReferenceResolver_ThenTypeAndIdChecksSucceed()
        {
            const string json = """
            {
              "resourceType": "Observation",
              "id": "obs-resolve",
              "contained": [
                { "resourceType": "Patient", "id": "contained-pat" }
              ],
              "status": "final",
              "code": { "coding": [{ "code": "123" }] },
              "subject": { "reference": "#contained-pat" },
              "performer": [
                { "reference": "Practitioner/pr-1" },
                { "reference": "Organization/org-2" }
              ]
            }
            """;

            var node = JsonSourceNodeFactory.Parse<ResourceJsonNode>(json);
            IElement root = node.ToElement(_schemaContext.Schema);
            var parser = new FhirPathParser(preserveTrivia: false);
            var evaluator = new FhirPathEvaluator();
            var context = new global::Ignixa.FhirPath.Evaluation.FhirEvaluationContext
            {
                Schema = _schemaContext.Schema,
                Resource = root,
                RootResource = root,
                ElementResolver = _ignixaRefResolver.Resolve,
            };

            List<IElement> practitioners = evaluator.Evaluate(root, parser.Parse("performer.where(resolve() is Practitioner)"), context).ToList();
            Assert.Single(practitioners);
            Assert.Equal("Practitioner/pr-1", practitioners[0].Children("reference").Single().Value);

            List<IElement> ids = evaluator.Evaluate(root, parser.Parse("performer.where(resolve() is Organization).resolve().id"), context).ToList();
            Assert.Single(ids);
            Assert.Equal("org-2", ids[0].Value);

            List<IElement> containedSubjects = evaluator.Evaluate(root, parser.Parse("subject.where(resolve() is Patient)"), context).ToList();
            Assert.Single(containedSubjects);
            Assert.Equal("#contained-pat", containedSubjects[0].Children("reference").Single().Value);
        }

        private void AssertParity(string json, string childPath, Type searchValueType)
        {
            Resource firelyResource = _firelyJsonParser.Parse<Resource>(json);
            ITypedElement firelyRoot = firelyResource.ToTypedElement();

            ResourceJsonNode ignixaNode = JsonSourceNodeFactory.Parse<ResourceJsonNode>(json);
            IElement ignixaRoot = ignixaNode.ToElement(_schemaContext.Schema);

            List<ITypedElement> firelyElements = NavigateFirely(firelyRoot, childPath);
            List<IElement> ignixaElements = NavigateIgnixa(ignixaRoot, childPath);

            Assert.Equal(firelyElements.Count, ignixaElements.Count);
            Assert.NotEmpty(firelyElements);

            var firelyResults = new List<ISearchValue>();
            foreach (ITypedElement fe in firelyElements)
            {
                if (_firelyManager.TryGetConverter(fe.InstanceType, searchValueType, out ITypedElementToSearchValueConverter fc))
                {
                    firelyResults.AddRange(fc.ConvertTo(fe));
                }
            }

            var ignixaResults = new List<ISearchValue>();
            foreach (IElement ie in ignixaElements)
            {
                if (_ignixaManager.TryGetConverter(ie.InstanceType, searchValueType, out IElementToSearchValueConverter ic))
                {
                    ic.AppendSearchValues(ie, ignixaResults);
                }
            }

            Assert.Equal(firelyResults.Count, ignixaResults.Count);
            for (int i = 0; i < firelyResults.Count; i++)
            {
                AssertSearchValueEqual(childPath, searchValueType.Name, i, firelyResults[i], ignixaResults[i]);
            }
        }

        private static void AssertSearchValueEqual(string childPath, string typeName, int index, ISearchValue expected, ISearchValue actual)
        {
            Assert.Equal(expected.GetType(), actual.GetType());
            Assert.True(
                expected.Equals(actual),
                $"Mismatch at '{childPath}' ({typeName}) index {index}: Firely='{expected}' vs Ignixa='{actual}'");

            switch (expected)
            {
                case UriSearchValue eu:
                    var au = (UriSearchValue)actual;
                    Assert.Equal(eu.Uri, au.Uri);
                    Assert.Equal(eu.IsCanonical, au.IsCanonical);
                    break;
                case ReferenceSearchValue er:
                    var ar = (ReferenceSearchValue)actual;
                    Assert.Equal(er.Kind, ar.Kind);
                    Assert.Equal(er.BaseUri, ar.BaseUri);
                    Assert.Equal(er.ResourceType, ar.ResourceType);
                    Assert.Equal(er.ResourceId, ar.ResourceId);
                    Assert.Equal(er.OverlongResourceIdLength, ar.OverlongResourceIdLength);
                    Assert.Equal(er.MaxResourceIdLength, ar.MaxResourceIdLength);
                    break;
                case QuantitySearchValue eq:
                    var aq = (QuantitySearchValue)actual;
                    Assert.Equal(eq.System, aq.System);
                    Assert.Equal(eq.Code, aq.Code);
                    Assert.Equal(eq.Low, aq.Low);
                    Assert.Equal(eq.High, aq.High);
                    break;
                case TokenSearchValue et:
                    var at = (TokenSearchValue)actual;
                    Assert.Equal(et.System, at.System);
                    Assert.Equal(et.Code, at.Code);
                    Assert.Equal(et.Text, at.Text);
                    break;
                case DateTimeSearchValue ed:
                    var ad = (DateTimeSearchValue)actual;
                    Assert.Equal(ed.Start, ad.Start);
                    Assert.Equal(ed.End, ad.End);
                    break;
                case NumberSearchValue en:
                    var an = (NumberSearchValue)actual;
                    Assert.Equal(en.Low, an.Low);
                    Assert.Equal(en.High, an.High);
                    break;
                case StringSearchValue es:
                    var @as = (StringSearchValue)actual;
                    Assert.Equal(es.String, @as.String);
                    break;
            }
        }

        private static List<ITypedElement> NavigateFirely(ITypedElement root, string path)
        {
            IEnumerable<ITypedElement> current = new[] { root };
            foreach (string segment in path.Split('.'))
            {
                current = current.SelectMany(e => e.Children(segment));
            }

            return current.ToList();
        }

        private static List<IElement> NavigateIgnixa(IElement root, string path)
        {
            IEnumerable<IElement> current = new[] { root };
            foreach (string segment in path.Split('.'))
            {
                current = current.SelectMany(e => e.Children(segment));
            }

            return current.ToList();
        }

        private static FhirTypedElementToSearchValueConverterManager CreateFirelyConverterManager(
            ICodeSystemResolver codeSystemResolver,
            IReferenceSearchValueParser referenceParser)
        {
            var converters = new List<ITypedElementToSearchValueConverter>
            {
                new AddressToStringSearchValueConverter(),
                new BooleanToTokenSearchValueConverter(),
                new CanonicalToUriSearchValueConverter(),
                new CodeableConceptToTokenSearchValueConverter(),
                new CodeableReferenceToReferenceSearchValueConverter(referenceParser),
                new CodeableReferenceToTokenSearchValueConverter(),
                new CodeToTokenSearchValueConverter(codeSystemResolver),
                new CodingToTokenSearchValueConverter(),
                new ContactPointToTokenSearchValueConverter(),
                new DateToDateTimeSearchValueConverter(),
                new DecimalToNumberSearchValueConverter(),
                new HumanNameToStringSearchValueConverter(),
                new IdentifierToTokenSearchValueConverter(),
                new IdToTokenSearchValueConverter(),
                new InstantToDateTimeSearchValueConverter(),
                new IntegerToNumberSearchValueConverter(),
                new MarkdownToStringSearchValueConverter(),
                new MoneyToQuantitySearchValueConverter(),
                new OidToUriSearchValueConverter(),
                new PeriodToDateTimeSearchValueConverter(),
                new QuantityToQuantitySearchValueConverter(),
                new RangeToNumberSearchValueConverter(),
                new RangeToQuantitySearchValueConverter(),
                new ReferenceToUriSearchValueConverter(),
                new ResourceReferenceToReferenceSearchValueConverter(referenceParser),
                new StringToStringSearchValueConverter(),
                new StringToTokenSearchValueConverter(),
                new UriToReferenceSearchValueConverter(referenceParser),
                new UriToUriSearchValueConverter(),
            };

#if R5
            converters.Add(new CanonicalToReferenceSearchValueConverter(referenceParser));
            converters.Add(new IdentifierToStringSearchValueConverter());
            converters.Add(new IdToReferenceSearchValueConverter(referenceParser));
#endif

            return new FhirTypedElementToSearchValueConverterManager(converters);
        }
    }
}
