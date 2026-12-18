// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Hl7.Fhir.Model;
using Hl7.Fhir.Serialization;
using Ignixa.Abstractions;
using Ignixa.FhirPath.Expressions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Health.Core.Features.Context;
using Microsoft.Health.Core.Features.Security;
using Microsoft.Health.Fhir.Core;
using Microsoft.Health.Fhir.Core.Exceptions;
using Microsoft.Health.Fhir.Core.Features;
using Microsoft.Health.Fhir.Core.Features.Compartment;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Features.FhirPath;
using Microsoft.Health.Fhir.Core.Features.Operations.Import;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.SearchValues;
using Microsoft.Health.Fhir.Core.Features.Validation.FhirPrimitiveTypes;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.Core.UnitTests.Features.Search;
using Microsoft.Health.Fhir.FirelySdk.Features.Operations.Import;
using Microsoft.Health.Fhir.Ignixa;
using Microsoft.Health.Fhir.Ignixa.Features.Operations.Import;
using Microsoft.Health.Fhir.Ignixa.Features.Persistence;
using Microsoft.Health.Fhir.Ignixa.Features.Search;
using Microsoft.Health.Fhir.Ignixa.Features.Search.Converters;
using Microsoft.Health.Fhir.Shared.Core.Features.Operations.Import;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;
using FhirPathExpression = Ignixa.FhirPath.Expressions.Expression;

namespace Microsoft.Health.Fhir.Shared.Core.UnitTests.Features.Operations.Import
{
    /// <summary>
    /// Full-pipeline differential parity tests comparing <see cref="FirelyImportResourceParser"/>
    /// against <see cref="IgnixaImportResourceParser"/> with real search parameter definitions,
    /// real search indexing, real compartment indexing, and real resource serialization across
    /// STU3, R4, R4B, and R5.
    /// </summary>
    [Trait(Traits.OwningTeam, OwningTeam.FhirImport)]
    [Trait(Traits.Category, Categories.Import)]
    public sealed class ImportFullPipelineParityTests : IAsyncLifetime
    {
        private static readonly (OpCode[] SingleByte, OpCode[] MultiByte) IlOpCodeTables = BuildOpCodeTables();

        private readonly ITestOutputHelper _output;

        private SearchParameterDefinitionManager _searchParameterDefinitionManager;
        private CompartmentIndexer _compartmentIndexer;
        private ReferenceSearchValueParser _referenceSearchValueParser;
        private CodeSystemResolver _codeSystemResolver;
        private ResourceWrapperFactory _firelyWrapperFactory;
        private IImportResourceParser _firelyParser;
        private IImportResourceParser _firelyWithIgnixaFhirPathParser;
        private IImportResourceParser _ignixaParser;
        private IgnixaElementSearchIndexer _ignixaIndexer;
        private IgnixaSchemaContext _schemaContext;
        private FhirJsonParser _firelyJsonParser;
        private IModelInfoProvider _modelInfoProvider;

        public ImportFullPipelineParityTests(ITestOutputHelper output)
        {
            _output = output;
        }

        public async ValueTask InitializeAsync()
        {
            _modelInfoProvider = new VersionSpecificModelInfoProvider();
            var modelInfoProvider = _modelInfoProvider;
            _schemaContext = new IgnixaSchemaContext(modelInfoProvider);
#pragma warning disable CS0618 // Match FhirModule's parser settings
            _firelyJsonParser = new FhirJsonParser(new ParserSettings { PermissiveParsing = true, TruncateDateTimeToDate = true });
#pragma warning restore CS0618

            var fixture = new SearchParameterFixtureData();
            _searchParameterDefinitionManager = await fixture.GetSearchDefinitionManagerAsync();

            var converterManager = await SearchParameterFixtureData.GetFhirTypedElementToSearchValueConverterManagerAsync();

            var requestContextAccessor = Substitute.For<RequestContextAccessor<IFhirRequestContext>>();
            requestContextAccessor.RequestContext.Method.Returns("PUT");
            requestContextAccessor.RequestContext.Uri.Returns(new Uri("https://unittest/"));

            var instanceConfig = Substitute.For<IFhirServerInstanceConfiguration>();
            instanceConfig.BaseUri.Returns(new Uri("https://unittest/"));
            _referenceSearchValueParser = new ReferenceSearchValueParser(requestContextAccessor, instanceConfig, ResourceIdPolicy.Standard);

            _codeSystemResolver = new CodeSystemResolver(modelInfoProvider);
            await _codeSystemResolver.StartAsync(CancellationToken.None);

            var compartmentDefManager = new CompartmentDefinitionManager(modelInfoProvider);
            await compartmentDefManager.StartAsync(CancellationToken.None);
            _compartmentIndexer = new CompartmentIndexer(compartmentDefManager);

            var supportedSearchParameterDefinitionManager = new SupportedSearchParameterDefinitionManager(_searchParameterDefinitionManager);
            var refResolver = new LightweightReferenceToElementResolver(_referenceSearchValueParser, modelInfoProvider);
            var firelyIndexer = new TypedElementSearchIndexer(
                supportedSearchParameterDefinitionManager,
                converterManager,
                refResolver,
                modelInfoProvider,
                new FirelyFhirPathProvider(),
                NullLogger<TypedElementSearchIndexer>.Instance);

            var claimsExtractor = Substitute.For<IClaimsExtractor>();
            claimsExtractor.Extract().Returns(Array.Empty<KeyValuePair<string, string>>());

            _firelyWrapperFactory = new ResourceWrapperFactory(
                new RawResourceFactory(new FhirJsonSerializer()),
                requestContextAccessor,
                firelyIndexer,
                claimsExtractor,
                _compartmentIndexer,
                _searchParameterDefinitionManager,
                Deserializers.ResourceDeserializer);

#pragma warning disable CS0618 // Match FhirModule's parser settings
            _firelyParser = new FirelyImportResourceParser(
                new FhirJsonParser(new ParserSettings { PermissiveParsing = true, TruncateDateTimeToDate = true }),
                _firelyWrapperFactory,
                ResourceIdPolicy.Standard);
#pragma warning restore CS0618

            var firelyWithIgnixaFhirPathIndexer = new TypedElementSearchIndexer(
                supportedSearchParameterDefinitionManager,
                converterManager,
                refResolver,
                modelInfoProvider,
                new IgnixaFhirPathProvider(_schemaContext),
                NullLogger<TypedElementSearchIndexer>.Instance);

            var firelyWithIgnixaFhirPathWrapperFactory = new ResourceWrapperFactory(
                new RawResourceFactory(new FhirJsonSerializer()),
                requestContextAccessor,
                firelyWithIgnixaFhirPathIndexer,
                claimsExtractor,
                _compartmentIndexer,
                _searchParameterDefinitionManager,
                Deserializers.ResourceDeserializer);

#pragma warning disable CS0618 // Match FhirModule's parser settings
            _firelyWithIgnixaFhirPathParser = new FirelyImportResourceParser(
                new FhirJsonParser(new ParserSettings { PermissiveParsing = true, TruncateDateTimeToDate = true }),
                firelyWithIgnixaFhirPathWrapperFactory,
                ResourceIdPolicy.Standard);
#pragma warning restore CS0618

            var ignixaConverterManager = new IgnixaElementToSearchValueConverterManager(
                _codeSystemResolver,
                _referenceSearchValueParser,
                modelInfoProvider);
            var ignixaRefResolver = new IgnixaLightweightReferenceResolver(_referenceSearchValueParser, _schemaContext);
            _ignixaIndexer = new IgnixaElementSearchIndexer(
                supportedSearchParameterDefinitionManager,
                ignixaConverterManager,
                ignixaRefResolver,
                _schemaContext,
                NullLogger<IgnixaElementSearchIndexer>.Instance);

            _ignixaParser = new IgnixaImportResourceParser(
                _schemaContext,
                _ignixaIndexer,
                _compartmentIndexer,
                _searchParameterDefinitionManager,
                requestContextAccessor,
                claimsExtractor,
                ResourceIdPolicy.Standard);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        [Theory]
        [InlineData(ImportMode.InitialLoad)]
        [InlineData(ImportMode.IncrementalLoad)]
        public void GivenPatient_WhenImported_ThenLastUpdatedIndexIsAnInstant(ImportMode mode)
        {
            const string json = """{"resourceType":"Patient","id":"patient","meta":{"versionId":"2","lastUpdated":"2024-06-01T12:34:56.120999+05:30"}}""";
            foreach (IImportResourceParser parser in new[] { _firelyParser, _ignixaParser })
            {
                ResourceWrapper wrapper = parser.Parse(0, 0, json.Length, json, mode).ResourceWrapper;
                SearchIndexEntry entry = Assert.Single(wrapper.SearchIndices, e => e.SearchParameter.Code == KnownQueryParameterNames.LastUpdated);
                DateTimeSearchValue value = Assert.IsType<DateTimeSearchValue>(entry.Value);
                Assert.Equal(wrapper.LastModified, value.Start);
                Assert.Equal(value.Start, value.End);
            }
        }

        [Fact]
        public void GivenAllEmbeddedVersionSamples_WhenParsedForImport_ThenFirelyAndIgnixaMatchExactly()
        {
            List<(string Name, string Json)> corpus = LoadEmbeddedValidImportCorpus();
            Assert.NotEmpty(corpus);

            int totalIndicesCompared = 0;
            int totalCompartmentsCompared = 0;
            var failures = new List<string>();

            foreach ((string name, string json) in corpus)
            {
                Exception ex = Record.Exception(() =>
                {
                    ImportResource firely = _firelyParser.Parse(1, 0, json.Length, json, ImportMode.IncrementalLoad);
                    ImportResource ignixa = _ignixaParser.Parse(1, 0, json.Length, json, ImportMode.IncrementalLoad);

                    AssertImportResourceParity(name, firely, ignixa, allowKnownStu3CapitalizedAsFix: true);

                    if (_modelInfoProvider.Version == FhirSpecification.Stu3)
                    {
                        ImportResource firelyIgnixaFp = _firelyWithIgnixaFhirPathParser.Parse(1, 0, json.Length, json, ImportMode.IncrementalLoad);
                        AssertImportResourceParity(name + "[vs-L1-IgnixaFhirPath]", firelyIgnixaFp, ignixa, allowKnownStu3CapitalizedAsFix: false);
                    }

                    totalIndicesCompared += firely.ResourceWrapper.SearchIndices.Count;
                    totalCompartmentsCompared += CountCompartmentIds(firely.ResourceWrapper.CompartmentIndices);
                });

                if (ex is not null)
                {
                    string firstLine = ex.Message.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? ex.GetType().Name;
                    failures.Add($"{name}: {ex.GetType().Name}: {firstLine}");
                }
            }

            _output.WriteLine(
                $"Embedded HL7 corpus ({ModelInfoProvider.Instance.Version}): " +
                $"{corpus.Count - failures.Count}/{corpus.Count} matched ({totalIndicesCompared} search indices, {totalCompartmentsCompared} compartment refs, {failures.Count} diffs).");
            string failureSummary = $"[{ModelInfoProvider.Instance.Version}] {failures.Count}/{corpus.Count} embedded resources failed parity:\n" +
                string.Join("\n", failures.Take(30));
            Assert.True(failures.Count == 0, failureSummary);
            Assert.True(totalIndicesCompared > 50, $"Expected >50 search indices across embedded corpus, got {totalIndicesCompared}.");
        }

        [Fact]
        public void GivenEdgeCaseResourceCorpus_WhenParsedForImport_ThenFirelyAndIgnixaMatchExactly()
        {
            List<(string Name, string Json, ImportMode Mode)> cases = BuildEdgeCaseCorpus();
            Assert.NotEmpty(cases);

            int totalIndicesCompared = 0;
            foreach ((string name, string json, ImportMode mode) in cases)
            {
                ImportResource firely = _firelyParser.Parse(7, 128, json.Length, json, mode);
                ImportResource ignixa = _ignixaParser.Parse(7, 128, json.Length, json, mode);

                AssertImportResourceParity(name, firely, ignixa, allowKnownStu3CapitalizedAsFix: true);

                if (_modelInfoProvider.Version == FhirSpecification.Stu3)
                {
                    ImportResource firelyIgnixaFp = _firelyWithIgnixaFhirPathParser.Parse(7, 128, json.Length, json, mode);
                    AssertImportResourceParity(name + "[vs-L1-IgnixaFhirPath]", firelyIgnixaFp, ignixa, allowKnownStu3CapitalizedAsFix: false);
                }

                totalIndicesCompared += firely.ResourceWrapper.SearchIndices.Count;
            }

            _output.WriteLine(
                $"Verified {cases.Count} edge-case resources ({ModelInfoProvider.Instance.Version}): " +
                $"{totalIndicesCompared} search indices, 0 diffs.");
        }

        [Fact]
        public void GivenIgnixaImportPipelineTypes_WhenInspectingMembersAndMethodBodies_ThenNoFirelyOrNewtonsoftTypesAreReferenced()
        {
            var ignixaAssembly = typeof(IgnixaImportResourceParser).Assembly;
            var seedTypes = new[]
            {
                typeof(IgnixaSchemaContext),
                typeof(IgnixaImportResourceParser),
                typeof(IgnixaImportErrorSerializer),
                typeof(IgnixaResourceJsonWriter),
                typeof(IIgnixaElementSearchIndexer),
                typeof(IgnixaElementSearchIndexer),
                typeof(IgnixaElementToSearchValueConverterManager),
                typeof(IgnixaLightweightReferenceResolver),
            };

            var pipelineTypes = new List<Type>(seedTypes);
            pipelineTypes.AddRange(
                ignixaAssembly.GetTypes().Where(t =>
                    t.Namespace != null &&
                    (t.Namespace.StartsWith("Microsoft.Health.Fhir.Ignixa.Features.Search", StringComparison.Ordinal) ||
                     t.Namespace.StartsWith("Microsoft.Health.Fhir.Ignixa.Features.Operations.Import", StringComparison.Ordinal) ||
                     t.Namespace.StartsWith("Microsoft.Health.Fhir.Ignixa.Features.Persistence", StringComparison.Ordinal))));

            var visited = new HashSet<Type>();
            var violations = new List<string>();
            int ilMethodsInspected = 0;
            const BindingFlags AllFlags =
                BindingFlags.Public |
                BindingFlags.NonPublic |
                BindingFlags.Instance |
                BindingFlags.Static |
                BindingFlags.DeclaredOnly;

            void InspectType(Type type)
            {
                if (type == null || !visited.Add(type))
                {
                    return;
                }

                CheckReferencedType(type.FullName, "baseType", type.BaseType, violations);
                foreach (Type iface in type.GetInterfaces())
                {
                    CheckReferencedType(type.FullName, "interface", iface, violations);
                }

                foreach (FieldInfo field in type.GetFields(AllFlags))
                {
                    CheckReferencedType(type.FullName, $"field {field.Name}", field.FieldType, violations);
                }

                foreach (PropertyInfo prop in type.GetProperties(AllFlags))
                {
                    CheckReferencedType(type.FullName, $"property {prop.Name}", prop.PropertyType, violations);
                }

                foreach (ConstructorInfo ctor in type.GetConstructors(AllFlags))
                {
                    foreach (ParameterInfo p in ctor.GetParameters())
                    {
                        CheckReferencedType(type.FullName, $".ctor({p.Name})", p.ParameterType, violations);
                    }

                    if (InspectMethodBody(type, ctor, violations))
                    {
                        ilMethodsInspected++;
                    }
                }

                foreach (MethodInfo method in type.GetMethods(AllFlags))
                {
                    CheckReferencedType(type.FullName, $"{method.Name} return", method.ReturnType, violations);
                    foreach (ParameterInfo p in method.GetParameters())
                    {
                        CheckReferencedType(type.FullName, $"{method.Name}({p.Name})", p.ParameterType, violations);
                    }

                    if (InspectMethodBody(type, method, violations))
                    {
                        ilMethodsInspected++;
                    }
                }

                foreach (Type nested in type.GetNestedTypes(AllFlags))
                {
                    InspectType(nested);
                }
            }

            foreach (Type type in pipelineTypes)
            {
                InspectType(type);
            }

            foreach (Type seed in seedTypes)
            {
                Assert.Contains(seed, visited);
            }

            Assert.True(ilMethodsInspected > 50, $"Expected >50 IL method bodies inspected, got {ilMethodsInspected}.");
            Assert.True(
                violations.Count == 0,
                $"Zero-Firely $import pipeline structural violation(s) detected:\n{string.Join("\n", violations)}");
        }

        private static (OpCode[] SingleByte, OpCode[] MultiByte) BuildOpCodeTables()
        {
            var single = new OpCode[256];
            var multi = new OpCode[256];
            foreach (FieldInfo fi in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
            {
                if (fi.GetValue(null) is OpCode op)
                {
                    ushort val = (ushort)op.Value;
                    if (val < 0x100)
                    {
                        single[val] = op;
                    }
                    else if ((val & 0xFF00) == 0xFE00)
                    {
                        multi[val & 0xFF] = op;
                    }
                }
            }

            return (single, multi);
        }

        private static bool InspectMethodBody(Type ownerType, MethodBase method, List<string> violations)
        {
            MethodBody body = method.GetMethodBody();
            if (body == null)
            {
                return false;
            }

            string ownerName = ownerType.FullName;
            foreach (LocalVariableInfo local in body.LocalVariables)
            {
                CheckReferencedType(ownerName, $"{method.Name} local[{local.LocalIndex}]", local.LocalType, violations);
            }

            foreach (ExceptionHandlingClause clause in body.ExceptionHandlingClauses)
            {
                if (clause.Flags == ExceptionHandlingClauseOptions.Clause && clause.CatchType != null)
                {
                    CheckReferencedType(ownerName, $"{method.Name} catch", clause.CatchType, violations);
                }
            }

            byte[] il = body.GetILAsByteArray();
            if (il == null || il.Length == 0)
            {
                return true;
            }

            Module module = method.Module;
            Type[] typeGenArgs = ownerType.IsGenericType ? ownerType.GetGenericArguments() : Type.EmptyTypes;
            Type[] methodGenArgs = method is MethodInfo mi && mi.IsGenericMethod ? mi.GetGenericArguments() : Type.EmptyTypes;
            (OpCode[] singleByte, OpCode[] multiByte) = IlOpCodeTables;

            int pos = 0;
            while (pos < il.Length)
            {
                byte code = il[pos++];
                OpCode op = code == 0xFE ? multiByte[il[pos++]] : singleByte[code];

                switch (op.OperandType)
                {
                    case OperandType.InlineNone:
                        break;
                    case OperandType.ShortInlineBrTarget:
                    case OperandType.ShortInlineI:
                    case OperandType.ShortInlineVar:
                        pos += 1;
                        break;
                    case OperandType.InlineVar:
                        pos += 2;
                        break;
                    case OperandType.InlineBrTarget:
                    case OperandType.InlineI:
                    case OperandType.ShortInlineR:
                    case OperandType.InlineString:
                    case OperandType.InlineSig:
                        pos += 4;
                        break;
                    case OperandType.InlineI8:
                    case OperandType.InlineR:
                        pos += 8;
                        break;
                    case OperandType.InlineSwitch:
                        int count = BitConverter.ToInt32(il, pos);
                        pos += 4 + (count * 4);
                        break;
                    case OperandType.InlineType:
                    {
                        int token = BitConverter.ToInt32(il, pos);
                        pos += 4;
                        CheckReferencedType(ownerName, $"{method.Name} IL:{op.Name}", module.ResolveType(token, typeGenArgs, methodGenArgs), violations);
                        break;
                    }

                    case OperandType.InlineField:
                    case OperandType.InlineMethod:
                    case OperandType.InlineTok:
                    {
                        int token = BitConverter.ToInt32(il, pos);
                        pos += 4;
                        MemberInfo member = module.ResolveMember(token, typeGenArgs, methodGenArgs);
                        CheckResolvedMember(ownerName, $"{method.Name} IL:{op.Name}", member, violations);
                        break;
                    }

                    default:
                        throw new InvalidOperationException($"Unsupported IL operand type {op.OperandType} in {ownerName}.{method.Name}.");
                }
            }

            return true;
        }

        private static void CheckResolvedMember(string ownerName, string slot, MemberInfo member, List<string> violations)
        {
            if (member == null)
            {
                return;
            }

            if (member is Type t)
            {
                CheckReferencedType(ownerName, slot, t, violations);
                return;
            }

            CheckReferencedType(ownerName, $"{slot}({member.Name}).DeclaringType", member.DeclaringType, violations);
            switch (member)
            {
                case FieldInfo fi:
                    CheckReferencedType(ownerName, $"{slot}({fi.Name}).FieldType", fi.FieldType, violations);
                    break;
                case MethodInfo mi:
                    CheckReferencedType(ownerName, $"{slot}({mi.Name}).ReturnType", mi.ReturnType, violations);
                    if (mi.IsGenericMethod)
                    {
                        foreach (Type arg in mi.GetGenericArguments())
                        {
                            CheckReferencedType(ownerName, $"{slot}({mi.Name})<>", arg, violations);
                        }
                    }

                    break;
                case ConstructorInfo ci:
                    foreach (ParameterInfo p in ci.GetParameters())
                    {
                        CheckReferencedType(ownerName, $"{slot}(.ctor:{p.Name})", p.ParameterType, violations);
                    }

                    break;
            }
        }

        private static void CheckReferencedType(string ownerType, string slot, Type referencedType, List<string> violations)
        {
            if (referencedType == null)
            {
                return;
            }

            if (referencedType.IsByRef || referencedType.IsPointer || referencedType.IsArray)
            {
                CheckReferencedType(ownerType, slot, referencedType.GetElementType(), violations);
                return;
            }

            string fullName = referencedType.FullName ?? referencedType.Name;
            string assemblyName = referencedType.Assembly.GetName().Name ?? string.Empty;

            if (fullName.StartsWith("Hl7.Fhir.", StringComparison.Ordinal) ||
                fullName.StartsWith("Newtonsoft.Json", StringComparison.Ordinal) ||
                fullName.StartsWith("Ignixa.Extensions.FirelySdk", StringComparison.Ordinal) ||
                assemblyName.StartsWith("Hl7.Fhir.", StringComparison.Ordinal) ||
                assemblyName.StartsWith("Newtonsoft.Json", StringComparison.Ordinal) ||
                assemblyName.StartsWith("Ignixa.Extensions.FirelySdk", StringComparison.Ordinal) ||
                referencedType == typeof(ResourceElement) ||
                referencedType == typeof(IResourceWrapperFactory))
            {
                violations.Add($"{ownerType} -> {slot} references forbidden type '{fullName}' ({assemblyName})");
            }

            if (referencedType.IsGenericType)
            {
                foreach (Type arg in referencedType.GetGenericArguments())
                {
                    CheckReferencedType(ownerType, $"{slot}<>", arg, violations);
                }
            }
        }

        private void AssertImportResourceParity(string caseName, ImportResource firely, ImportResource ignixa, bool allowKnownStu3CapitalizedAsFix = false)
        {
            Assert.Equal(firely.Index, ignixa.Index);
            Assert.Equal(firely.Offset, ignixa.Offset);
            Assert.Equal(firely.Length, ignixa.Length);
            Assert.Equal(firely.KeepLastUpdated, ignixa.KeepLastUpdated);
            Assert.Equal(firely.KeepVersion, ignixa.KeepVersion);
            Assert.Equal(firely.IsDeleted, ignixa.IsDeleted);

            ResourceWrapper fw = firely.ResourceWrapper;
            ResourceWrapper iw = ignixa.ResourceWrapper;

            Assert.Equal(fw.ResourceId, iw.ResourceId);
            Assert.Equal(fw.Version, iw.Version);
            Assert.Equal(fw.ResourceTypeName, iw.ResourceTypeName);
            Assert.Equal(fw.IsDeleted, iw.IsDeleted);
            Assert.Equal(fw.SearchParameterHash, iw.SearchParameterHash);
            Assert.Equal(fw.RawResource.Format, iw.RawResource.Format);
            Assert.Equal(fw.RawResource.IsMetaSet, iw.RawResource.IsMetaSet);

            // Timestamps can differ only when InitialLoad/missing lastUpdated stamps Clock.UtcNow between the two calls.
            if (firely.KeepLastUpdated)
            {
                Assert.Equal(fw.LastModified, iw.LastModified);
            }

            // Raw JSON parity (masking lastUpdated only when freshly stamped by Clock.UtcNow)
            JsonNode fJson = JsonNode.Parse(fw.RawResource.Data);
            JsonNode iJson = JsonNode.Parse(iw.RawResource.Data);
            if (!firely.KeepLastUpdated)
            {
                MaskLastUpdated(fJson);
                MaskLastUpdated(iJson);
            }

            Assert.True(
                JsonNode.DeepEquals(fJson, iJson),
                $"[{caseName}] RawResource.Data JSON mismatch.\nFirely: {fw.RawResource.Data}\nIgnixa: {iw.RawResource.Data}");

            // Prove Ignixa's persisted JSON is readable back by Firely FhirJsonParser without error.
            Resource roundTrip = _firelyJsonParser.Parse<Resource>(iw.RawResource.Data);
            Assert.Equal(fw.ResourceTypeName, roundTrip.TypeName);
            Assert.Equal(fw.ResourceId, roundTrip.Id);

            // Search indices deep parity (including IsMin, IsMax, OverlongResourceIdLength, MaxResourceIdLength).
            List<string> firelyKeys = FormatSearchIndices(fw.SearchIndices, !firely.KeepLastUpdated);
            List<string> ignixaKeys = FormatSearchIndices(iw.SearchIndices, !ignixa.KeepLastUpdated);

            if (!firelyKeys.SequenceEqual(ignixaKeys))
            {
                List<string> onlyFirely = SubtractMultiset(firelyKeys, ignixaKeys);
                List<string> onlyIgnixa = SubtractMultiset(ignixaKeys, firelyKeys);

                // In STU3, HL7's search-parameters.json contains capitalized primitive casts such as
                // Patient.deceased.as(DateTime) and Observation.value.as(String) (fixed to lowercase in R4+).
                // Firely 5.x Hl7.FhirPath evaluates those case-sensitively and returns empty, whereas
                // Ignixa.FhirPath (both L1 FhirSdkProvider:FhirPath=Ignixa and our native indexer) matches
                // the FHIR primitive type as intended. Verify: (1) zero missing Firely entries, (2) every
                // extra Ignixa entry belongs to such an STU3 capitalized .as(...) SearchParameter, and
                // (3) exact 0-diff parity against FirelyImportResourceParser + L1 IgnixaFhirPathProvider.
                bool allowedStu3FhirPathFix =
                    allowKnownStu3CapitalizedAsFix &&
                    _modelInfoProvider.Version == FhirSpecification.Stu3 &&
                    onlyFirely.Count == 0 &&
                    onlyIgnixa.Count > 0 &&
                    onlyIgnixa.All(IsKnownStu3CapitalizedAsExpressionEntry);

                if (!allowedStu3FhirPathFix)
                {
                    Assert.Fail(
                        $"[{caseName}] SearchIndices mismatch (Firely={firelyKeys.Count}, Ignixa={ignixaKeys.Count}).\n" +
                        $"Only in Firely ({onlyFirely.Count}):\n  {string.Join("\n  ", onlyFirely.Take(20))}\n" +
                        $"Only in Ignixa ({onlyIgnixa.Count}):\n  {string.Join("\n  ", onlyIgnixa.Take(20))}");
                }
            }

            // Compartment indices parity.
            AssertCompartmentParity(caseName, fw.CompartmentIndices, iw.CompartmentIndices);
        }

        private bool IsKnownStu3CapitalizedAsExpressionEntry(string formattedKey)
        {
            int pipeIndex = formattedKey.IndexOf('|', StringComparison.Ordinal);
            if (pipeIndex <= 0)
            {
                return false;
            }

            string url = formattedKey[..pipeIndex];
            if (!_searchParameterDefinitionManager.TryGetSearchParameter(url, out SearchParameterInfo sp) ||
                string.IsNullOrEmpty(sp.Expression))
            {
                return false;
            }

            return sp.Expression.Contains(".as(String)", StringComparison.Ordinal) ||
                sp.Expression.Contains(".as(DateTime)", StringComparison.Ordinal) ||
                sp.Expression.Contains(".as(Date)", StringComparison.Ordinal) ||
                sp.Expression.Contains(".as(Uri)", StringComparison.Ordinal);
        }

        [Theory]
        [InlineData("TrailingCommaAndComments", """{ /* comment */ "resourceType": "Patient", "id": "p-tc", "gender": "male", }""")]
        [InlineData("EmptyMetaArray", """{"resourceType": "Patient", "id": "p-meta-empty", "meta": []}""")]
        [InlineData("NullLastUpdated", """{"resourceType": "Patient", "id": "p-lu-null", "meta": {"lastUpdated": null}}""")]
        [InlineData("PermissiveZeroPositiveInt", """{"resourceType": "Patient", "id": "p-rank-zero", "telecom": [{"system": "phone", "value": "555-1234", "rank": 0}]}""")]
        [InlineData("EmptySingletonComplexArray", """{"resourceType": "Patient", "id": "p-org-empty", "managingOrganization": []}""")]
        public void GivenPermissiveImportEdgeCases_WhenImported_ThenFirelyAndIgnixaMatch(string caseName, string rawJson)
        {
            ImportResource firely = _firelyParser.Parse(1, 0, rawJson.Length, rawJson, ImportMode.IncrementalLoad);
            ImportResource ignixa = _ignixaParser.Parse(1, 0, rawJson.Length, rawJson, ImportMode.IncrementalLoad);

            Assert.Equal(firely.KeepLastUpdated, ignixa.KeepLastUpdated);
            Assert.Equal(firely.KeepVersion, ignixa.KeepVersion);
            Assert.Equal(firely.IsDeleted, ignixa.IsDeleted);
            Assert.Equal(firely.ResourceWrapper.ResourceId, ignixa.ResourceWrapper.ResourceId);
            Assert.Equal(firely.ResourceWrapper.Version, ignixa.ResourceWrapper.Version);

            JsonNode fNode = JsonNode.Parse(firely.ResourceWrapper.RawResource.Data);
            JsonNode iNode = JsonNode.Parse(ignixa.ResourceWrapper.RawResource.Data);
            MaskLastUpdated(fNode);
            MaskLastUpdated(iNode);
            Assert.True(JsonNode.DeepEquals(fNode, iNode), $"[{caseName}] JSON mismatch.\nFirely: {fNode}\nIgnixa: {iNode}");

            List<string> fIdx = FormatSearchIndices(firely.ResourceWrapper.SearchIndices, maskLastUpdated: true);
            List<string> iIdx = FormatSearchIndices(ignixa.ResourceWrapper.SearchIndices, maskLastUpdated: true);
            Assert.Equal(fIdx, iIdx);
            AssertCompartmentParity(caseName, firely.ResourceWrapper.CompartmentIndices, ignixa.ResourceWrapper.CompartmentIndices);
        }

        [Fact]
        public void GivenLongArraysAndShadowExtensions_WhenImported_ThenFirelyAndIgnixaMatch()
        {
            var members = new StringBuilder();
            for (int i = 0; i < 150; i++)
            {
                if (i > 0)
                {
                    members.Append(',');
                }

                members.Append(CultureInfo.InvariantCulture, $$$"""{"entity":{"reference":"Patient/p-{{{i}}}"}}""");
            }

            string groupJson = $$"""{"resourceType":"Group","id":"g-long","type":"person","member":[{{members}}]}""";
            AssertFullImportParity("LongGroupMembers", groupJson);

            string shadowArrayJson = """{"resourceType":"Patient","id":"p-shadow","name":[{"family":"Ada","given":["First",null,"Third"],"_given":[null,{"extension":[{"url":"http://example.org/ext","valueString":"ext-only"}]},{"id":"g3"}]}]}""";
            AssertFullImportParity("PrimitiveShadowArray", shadowArrayJson);
        }

        [Fact]
        public void GivenLargeEscapedNarrativeAndUnicodeStrings_WhenImported_ThenFirelyAndIgnixaMatch()
        {
            var div = new StringBuilder("<div xmlns=\"http://www.w3.org/1999/xhtml\">");
            for (int i = 0; i < 64; i++)
            {
                div.Append("<p class=\"note\">Line ").Append(i).Append(": path C:\\dir\\file\t\"quoted\" caf\u00e9 \u65e5\u672c\u8a9e \U0001F600 \u0007\u001f\u0085\u2028\u2029</p>\r\n");
            }

            div.Append("</div>");
            string escapedDiv = JsonEncodedText.Encode(div.ToString()).ToString();
            string cleanJson = $$"""{"resourceType":"Patient","id":"p-text-clean","text":{"status":"generated","div":"{{escapedDiv}}"},"name":[{"family":"Smith"}]}""";
            string divergedJson = $$"""{"resourceType":"Patient","id":"p-text-div","text":{"status":"generated","div":"{{escapedDiv}}"},"name":[{"family":"Smith "}]}""";

            AssertFullImportParity("LargeEscapedNarrativeClean", cleanJson);
            AssertFullImportParity("LargeEscapedNarrativeDiverged", divergedJson);
        }

        [Theory]
        [InlineData("CleanMultiChunkNoPad", 3075, false, false)]
        [InlineData("CleanMultiChunkOnePad", 3074, false, false)]
        [InlineData("CleanMultiChunkTwoPad", 3073, false, false)]
        [InlineData("MimeMultiChunkNoPad", 3075, true, false)]
        [InlineData("MimeMultiChunkExactBoundaryPad", 3071, true, true)]
        [InlineData("MimeMultiChunkTwoPad", 3073, true, true)]
        public void GivenLargeBase64Payloads_WhenImported_ThenFirelyAndIgnixaMatch(
            string caseName,
            int decodedByteLength,
            bool insertMimeWhitespace,
            bool trailingWhitespace)
        {
            byte[] payload = new byte[decodedByteLength];
            for (int i = 0; i < payload.Length; i++)
            {
                payload[i] = (byte)(((i * 31) + 7) & 0xFF);
            }

            string b64 = Convert.ToBase64String(payload);
            if (insertMimeWhitespace)
            {
                var sb = new StringBuilder(b64.Length + (b64.Length / 76 * 2) + 4);
                for (int i = 0; i < b64.Length; i += 76)
                {
                    if (i > 0)
                    {
                        sb.Append("\r\n");
                    }

                    sb.Append(b64, i, Math.Min(76, b64.Length - i));
                }

                if (trailingWhitespace)
                {
                    sb.Append(" \t\r\n");
                }

                b64 = sb.ToString();
            }

            string encoded = JsonEncodedText.Encode(b64).ToString();
            string rawJson = $$$"""{"resourceType":"DocumentReference","id":"doc-b64","status":"current","content":[{"attachment":{"contentType":"application/octet-stream","data":"{{{encoded}}}"}}]}""";

            AssertFullImportParity(caseName, rawJson);
        }

        [Theory]
        [InlineData("NonZeroPaddingBits", "AB==")]
        [InlineData("NonZeroPaddingBitsWithWhitespace", "A B=\r\n=")]
        [InlineData("InvalidLength", "AAA")]
        [InlineData("MidStreamPaddingClean", "AA==AAAA")]
        [InlineData("MidStreamPaddingAcrossChunkBoundary", "CHUNK_BOUNDARY_PAD_MORE")]
        [InlineData("InvalidCharacterAfterChunkBoundary", "CHUNK_BOUNDARY_BAD_CHAR")]
        public void GivenInvalidBase64Payloads_WhenImported_ThenIgnixaRejectsLikeFirely(string caseName, string rawValue)
        {
            string value = rawValue switch
            {
                "CHUNK_BOUNDARY_PAD_MORE" => new string('A', 4094) + "==" + "\r\nAAAA",
                "CHUNK_BOUNDARY_BAD_CHAR" => new string('A', 4096) + "\r\nAAA!",
                _ => rawValue,
            };

            string encoded = JsonEncodedText.Encode(value).ToString();
            string rawJson = $$$"""{"resourceType":"DocumentReference","id":"doc-bad-b64","status":"current","content":[{"attachment":{"contentType":"application/octet-stream","data":"{{{encoded}}}"}}]}""";

            Assert.ThrowsAny<Exception>(() => _ignixaParser.Parse(1, 0, rawJson.Length, rawJson, ImportMode.IncrementalLoad));
            Assert.True(caseName.Length > 0);
        }

        [Fact]
        public void GivenMultiComponentObservation_WhenImported_ThenFirelyAndIgnixaMatch()
        {
            var components = new StringBuilder();
            for (int i = 0; i < 20; i++)
            {
                if (i > 0)
                {
                    components.Append(',');
                }

                // Include duplicate components, Quantity, CodeableConcept, and SampledData values to exercise all union/composite branches.
                int codeNum = i < 2 ? 0 : i;
                string valueProp = (i % 3) switch
                {
                    0 => $$""" "valueQuantity":{"value":{{10 + codeNum}},"unit":"mg/dL","system":"http://unitsofmeasure.org","code":"mg/dL"} """,
                    1 => $$""" "valueCodeableConcept":{"coding":[{"system":"http://example.org/val","code":"v{{codeNum}}"}]} """,
                    _ =>
#if R5
                        """ "valueSampledData":{"origin":{"value":0,"unit":"uV","system":"http://unitsofmeasure.org","code":"uV"},"interval":10,"intervalUnit":"ms","dimensions":1,"data":"1 2 3"} """,
#else
                        """ "valueSampledData":{"origin":{"value":0,"unit":"uV","system":"http://unitsofmeasure.org","code":"uV"},"period":10,"dimensions":1,"data":"1 2 3"} """,
#endif
                };

                components.Append(CultureInfo.InvariantCulture, $$"""{"code":{"coding":[{"system":"http://loinc.org","code":"c{{codeNum}}"}]},{{valueProp}}}""");
            }

            string obsJson = $$"""{"resourceType":"Observation","id":"obs-multi","status":"final","code":{"coding":[{"system":"http://loinc.org","code":"85354-9"}]},"valueQuantity":{"value":120,"unit":"mmHg","system":"http://unitsofmeasure.org","code":"mm[Hg]"},"component":[{{components}}]}""";
            AssertFullImportParity("MultiComponentObservation", obsJson);
        }

        [Fact]
        public void GivenProductionEdgeShapes_WhenImported_ThenFirelyAndIgnixaMatch()
        {
            // 1. Large extension array (>12 properties) with choice elements (M1 large choice object path).
            var extBuilder = new StringBuilder();
            for (int i = 0; i < 200; i++)
            {
                if (i > 0)
                {
                    extBuilder.Append(',');
                }

                extBuilder.Append(CultureInfo.InvariantCulture, $$"""{"url":"http://example.org/ext/{{i}}","valueString":"v{{i}}"}""");
            }

            string largeExtPatient = $$"""{"resourceType":"Patient","id":"p-ext-200","extension":[{{extBuilder}}],"active":true,"deceasedBoolean":true,"multipleBirthInteger":2,"name":[{"family":"Smith"}]}""";
            AssertFullImportParity("LargeExtensionPatientWithChoices", largeExtPatient);

            // 2. Duplicate identical vs distinct-id Observation components (M2 multi-branch composite root dedup).
            const string dupComponentsObs = """{"resourceType":"Observation","id":"obs-m2-dup","status":"final","code":{"coding":[{"system":"http://loinc.org","code":"root"}]},"component":[{"code":{"coding":[{"system":"http://loinc.org","code":"c1"}]},"valueQuantity":{"value":10,"unit":"mg"}},{"code":{"coding":[{"system":"http://loinc.org","code":"c1"}]},"valueQuantity":{"value":10,"unit":"mg"}}]}""";
            const string distinctIdComponentsObs = """{"resourceType":"Observation","id":"obs-m2-id","status":"final","code":{"coding":[{"system":"http://loinc.org","code":"root"}]},"component":[{"id":"a","code":{"coding":[{"system":"http://loinc.org","code":"c1"}]},"valueQuantity":{"value":10,"unit":"mg"}},{"id":"b","code":{"coding":[{"system":"http://loinc.org","code":"c1"}]},"valueQuantity":{"value":10,"unit":"mg"}}]}""";
            AssertFullImportParity("DuplicateIdenticalComponents", dupComponentsObs);
            AssertFullImportParity("DistinctIdIdenticalComponents", distinctIdComponentsObs);

            // 3. Lone UTF-16 surrogates in strings match Firely U+FFFD replacement; lone surrogate in id rejects with BadRequestException.
            const string loneSurrogatePatient = """{"resourceType":"Patient","id":"p-m3","name":[{"family":"bad\uD83Dhigh\uDE00low\uDE00\uD83Dswap"}],"text":{"status":"generated","div":"<div xmlns=\"http://www.w3.org/1999/xhtml\">note \uD800 end</div>"}}""";
            AssertFullImportParity("LoneSurrogateStrings", loneSurrogatePatient);

            const string loneSurrogateId = """{"resourceType":"Patient","id":"bad\uD83Did"}""";
            Assert.Throws<BadRequestException>(() => _ignixaParser.Parse(1, 0, loneSurrogateId.Length, loneSurrogateId, ImportMode.IncrementalLoad));
            Assert.ThrowsAny<Exception>(() => _firelyParser.Parse(1, 0, loneSurrogateId.Length, loneSurrogateId, ImportMode.IncrementalLoad));

            // 4. Scientific decimal underflow / negative zero (L8) and normalized instants (H1).
            const string underflowAndInstantObs = """{"resourceType":"Observation","id":"obs-l8-h1","status":"final","issued":"2024-06-15T10:30:00.1234567+02:00","code":{"coding":[{"system":"http://loinc.org","code":"29463-7"}]},"valueQuantity":{"value":1e-29,"unit":"kg"}}""";
            AssertFullImportParity("UnderflowDecimalAndInstant", underflowAndInstantObs);
        }

        [Fact]
        public void GivenAllVersionSearchParametersAndSchemaTypes_WhenAuditedStatically_ThenAllCompilationAndPruningInvariantsHold()
        {
            var violations = new List<string>();
            int checkedPairs = 0;
            int checkedConcreteResources = 0;

            Assert.False(_schemaContext.IsSchemaConcreteResourceType("Resource"));
            Assert.False(_schemaContext.IsSchemaConcreteResourceType("DomainResource"));
            Assert.False(_schemaContext.IsSchemaConcreteResourceType("CodeableConcept"));

            foreach (string resourceType in _modelInfoProvider.GetResourceTypeNames())
            {
                if (resourceType is "Resource" or "DomainResource")
                {
                    continue;
                }

                if (!_schemaContext.IsSchemaConcreteResourceType(resourceType))
                {
                    violations.Add($"Supported resource type '{resourceType}' is not recognized as a concrete schema resource.");
                }
            }

            foreach (string resourceType in _schemaContext.Schema.ResourceTypeNames)
            {
                if (!_schemaContext.IsSchemaConcreteResourceType(resourceType))
                {
                    continue;
                }

                checkedConcreteResources++;

                // Some schema-defined concrete resources (e.g. R5 Citation) are excluded from
                // ModelInfoProvider.GetResourceTypeNames() and have no SearchParameterDefinitionManager entry.
                if (!_schemaContext.IsConcreteResourceType(resourceType))
                {
                    continue;
                }

                IType schemaType = _schemaContext.Schema.GetTypeDefinition(resourceType);
                HashSet<string> childNames = schemaType.Children.Select(c => c.Info.Name).ToHashSet(StringComparer.Ordinal);

                foreach (SearchParameterInfo sp in _searchParameterDefinitionManager.GetSearchParameters(resourceType))
                {
                    if (string.IsNullOrEmpty(sp.Expression))
                    {
                        continue;
                    }

                    checkedPairs++;
                    IReadOnlyList<FhirPathExpression> branches = _ignixaIndexer.GetSurvivingBranches(resourceType, sp.Expression, out bool failedToParse);
                    if (failedToParse)
                    {
                        violations.Add($"[{resourceType}/{sp.Code}] Failed to parse expression: {sp.Expression}");
                        continue;
                    }

                    foreach (FhirPathExpression branch in branches)
                    {
                        string leadingId = GetStrictLeadingRootIdentifier(branch);
                        if (!string.IsNullOrEmpty(leadingId)
                            && !string.Equals(leadingId, resourceType, StringComparison.Ordinal)
                            && leadingId is not ("Resource" or "DomainResource")
                            && _schemaContext.IsSchemaConcreteResourceType(leadingId)
                            && !childNames.Contains(leadingId))
                        {
                            violations.Add($"[{resourceType}/{sp.Code}] Unpruned foreign concrete-resource union branch '{leadingId}' in '{sp.Expression}'.");
                        }

                        string unboundedFunc = FindUnboundedRecursionFunction(branch);
                        if (unboundedFunc is not null)
                        {
                            violations.Add($"[{resourceType}/{sp.Code}] Unexpected unbounded FHIRPath function '{unboundedFunc}()' in '{sp.Expression}'.");
                        }
                    }

                    if (sp.Type == ValueSets.SearchParamType.Composite && sp.Component is not null)
                    {
                        foreach (SearchParameterComponentInfo component in sp.Component)
                        {
                            if (string.IsNullOrEmpty(component.Expression))
                            {
                                continue;
                            }

                            _ = _ignixaIndexer.GetSurvivingBranches(string.Empty, component.Expression, out bool compFailed);
                            if (compFailed)
                            {
                                violations.Add($"[{resourceType}/{sp.Code}] Failed to parse composite component expression: {component.Expression}");
                            }
                        }
                    }
                }

                string minimalJson = $$"""{"resourceType":"{{resourceType}}","id":"static-audit-1"}""";
                using JsonDocument doc = JsonDocument.Parse(minimalJson);
                _ = _ignixaIndexer.Extract(doc.RootElement, resourceType);
            }

            _output.WriteLine(
                $"Static Schema x SearchParameter audit ({_modelInfoProvider.Version}): " +
                $"{checkedConcreteResources} concrete resource types, {checkedPairs} (resourceType, SP) pairs audited, {violations.Count} violations.");
            Assert.True(checkedConcreteResources > 100, $"Expected >100 concrete resource types, audited {checkedConcreteResources}.");
            Assert.True(checkedPairs > 1000, $"Expected >1000 (resourceType, SP) pairs, audited {checkedPairs}.");
            Assert.True(violations.Count == 0, $"Static audit violations ({violations.Count}):\n" + string.Join("\n", violations.Take(30)));
        }

        private static string GetStrictLeadingRootIdentifier(FhirPathExpression expression)
        {
            FhirPathExpression current = expression;
            while (current is not null)
            {
                switch (current)
                {
                    case ParenthesizedExpression paren:
                        current = paren.InnerExpression;
                        break;
                    case BinaryExpression binary when string.Equals(binary.Operator, "as", StringComparison.Ordinal):
                        current = binary.Left;
                        break;
                    case IndexerExpression indexer:
                        current = indexer.Collection;
                        break;
                    case ChildExpression child:
                        current = child.Focus;
                        break;
                    case FunctionCallExpression func when func.Focus is not null && func.FunctionName is "where" or "select" or "ofType" or "as" or "first" or "last" or "tail" or "skip" or "take" or "single" or "distinct" or "resolve" or "extension":
                        current = func.Focus;
                        break;
                    case PropertyAccessExpression prop when prop.Focus is null:
                        return prop.PropertyName;
                    case PropertyAccessExpression prop:
                        current = prop.Focus;
                        break;
                    default:
                        return null;
                }
            }

            return null;
        }

        private static string FindUnboundedRecursionFunction(FhirPathExpression expression)
        {
            if (expression is null)
            {
                return null;
            }

            switch (expression)
            {
                case BinaryExpression binary:
                    return FindUnboundedRecursionFunction(binary.Left) ?? FindUnboundedRecursionFunction(binary.Right);
                case UnaryExpression unary:
                    return FindUnboundedRecursionFunction(unary.Operand);
                case ChildExpression child:
                    return FindUnboundedRecursionFunction(child.Focus);
                case IndexerExpression indexer:
                    return FindUnboundedRecursionFunction(indexer.Collection) ?? FindUnboundedRecursionFunction(indexer.Index);
                case FunctionCallExpression func:
                    if (func.FunctionName is "descendants" or "repeat")
                    {
                        return func.FunctionName;
                    }

                    string focusHit = FindUnboundedRecursionFunction(func.Focus);
                    if (focusHit is not null)
                    {
                        return focusHit;
                    }

                    foreach (FhirPathExpression arg in func.Arguments)
                    {
                        string argHit = FindUnboundedRecursionFunction(arg);
                        if (argHit is not null)
                        {
                            return argHit;
                        }
                    }

                    return null;
                case ParenthesizedExpression paren:
                    return FindUnboundedRecursionFunction(paren.InnerExpression);
                case PropertyAccessExpression prop:
                    return FindUnboundedRecursionFunction(prop.Focus);
                default:
                    return null;
            }
        }

        private void AssertFullImportParity(string caseName, string rawJson)
        {
            ImportResource firely = _firelyParser.Parse(1, 0, rawJson.Length, rawJson, ImportMode.IncrementalLoad);
            ImportResource ignixa = _ignixaParser.Parse(1, 0, rawJson.Length, rawJson, ImportMode.IncrementalLoad);

            Assert.Equal(firely.KeepLastUpdated, ignixa.KeepLastUpdated);
            Assert.Equal(firely.KeepVersion, ignixa.KeepVersion);
            Assert.Equal(firely.IsDeleted, ignixa.IsDeleted);
            Assert.Equal(firely.ResourceWrapper.ResourceId, ignixa.ResourceWrapper.ResourceId);
            Assert.Equal(firely.ResourceWrapper.Version, ignixa.ResourceWrapper.Version);

            JsonNode fNode = JsonNode.Parse(firely.ResourceWrapper.RawResource.Data);
            JsonNode iNode = JsonNode.Parse(ignixa.ResourceWrapper.RawResource.Data);
            MaskLastUpdated(fNode);
            MaskLastUpdated(iNode);
            Assert.True(JsonNode.DeepEquals(fNode, iNode), $"[{caseName}] JSON mismatch.\nFirely: {fNode}\nIgnixa: {iNode}");

            List<string> fIdx = FormatSearchIndices(firely.ResourceWrapper.SearchIndices, maskLastUpdated: true);
            List<string> iIdx = FormatSearchIndices(ignixa.ResourceWrapper.SearchIndices, maskLastUpdated: true);
            Assert.Equal(fIdx, iIdx);
            AssertCompartmentParity(caseName, firely.ResourceWrapper.CompartmentIndices, ignixa.ResourceWrapper.CompartmentIndices);
        }

        private static void AssertCompartmentParity(string caseName, CompartmentIndices firely, CompartmentIndices ignixa)
        {
            AssertSetEqual(caseName, "Device", firely?.DeviceCompartmentEntry, ignixa?.DeviceCompartmentEntry);
            AssertSetEqual(caseName, "Encounter", firely?.EncounterCompartmentEntry, ignixa?.EncounterCompartmentEntry);
            AssertSetEqual(caseName, "Patient", firely?.PatientCompartmentEntry, ignixa?.PatientCompartmentEntry);
            AssertSetEqual(caseName, "Practitioner", firely?.PractitionerCompartmentEntry, ignixa?.PractitionerCompartmentEntry);
            AssertSetEqual(caseName, "RelatedPerson", firely?.RelatedPersonCompartmentEntry, ignixa?.RelatedPersonCompartmentEntry);
        }

        private static void AssertSetEqual(
            string caseName,
            string compartmentName,
            IReadOnlyCollection<string> firely,
            IReadOnlyCollection<string> ignixa)
        {
            string[] f = (firely ?? Array.Empty<string>()).OrderBy(x => x, StringComparer.Ordinal).ToArray();
            string[] i = (ignixa ?? Array.Empty<string>()).OrderBy(x => x, StringComparer.Ordinal).ToArray();
            Assert.True(
                f.SequenceEqual(i, StringComparer.Ordinal),
                $"[{caseName}] Compartment '{compartmentName}' mismatch. Firely=[{string.Join(",", f)}], Ignixa=[{string.Join(",", i)}]");
        }

        private static List<string> FormatSearchIndices(IReadOnlyCollection<SearchIndexEntry> entries, bool maskLastUpdated)
        {
            var result = new List<string>(entries.Count);
            foreach (SearchIndexEntry entry in entries)
            {
                string valStr = maskLastUpdated && entry.SearchParameter.Code == KnownQueryParameterNames.LastUpdated
                    ? "<lastUpdated>"
                    : FormatSearchValue(entry.Value);

                string sortFlags = entry.Value is ISupportSortSearchValue sortable
                    ? $"[min={sortable.IsMin},max={sortable.IsMax}]"
                    : string.Empty;

                result.Add($"{entry.SearchParameter.Url}|{entry.SearchParameter.Code}|{valStr}{sortFlags}");
            }

            result.Sort(StringComparer.Ordinal);
            return result;
        }

        private static string FormatSearchValue(ISearchValue value)
        {
            return value switch
            {
                CompositeSearchValue c => $"Composite({string.Join(" $ ", c.Components.Select(comp => "[" + string.Join(",", comp.Select(FormatSearchValue).OrderBy(s => s, StringComparer.Ordinal)) + "]"))})",
                ReferenceSearchValue r => $"Ref({r.Kind}|{r.BaseUri}|{r.ResourceType}|{r.ResourceId}|overlong={r.OverlongResourceIdLength}|max={r.MaxResourceIdLength})",
                TokenSearchValue t => $"Token({t.System}|{t.Code}|{t.Text})",
                QuantitySearchValue q => string.Create(CultureInfo.InvariantCulture, $"Qty({q.System}|{q.Code}|{q.Low}|{q.High})"),
                NumberSearchValue n => string.Create(CultureInfo.InvariantCulture, $"Num({n.Low}|{n.High})"),
                DateTimeSearchValue d => $"Date({d.Start:O}..{d.End:O})",
                StringSearchValue s => $"Str({s.String})",
                UriSearchValue u => $"Uri({u.Uri}|canonical={u.IsCanonical})",
                _ => $"{value.GetType().Name}({value})",
            };
        }

        private static List<string> SubtractMultiset(List<string> source, List<string> subtract)
        {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (string s in subtract)
            {
                counts[s] = counts.TryGetValue(s, out int c) ? c + 1 : 1;
            }

            var diff = new List<string>();
            foreach (string s in source)
            {
                if (counts.TryGetValue(s, out int c) && c > 0)
                {
                    counts[s] = c - 1;
                }
                else
                {
                    diff.Add(s);
                }
            }

            return diff;
        }

        private static void MaskLastUpdated(JsonNode node)
        {
            if (node is JsonObject obj && obj["meta"] is JsonObject meta && meta.ContainsKey("lastUpdated"))
            {
                meta["lastUpdated"] = "<masked>";
            }
        }

        private static int CountCompartmentIds(CompartmentIndices c)
        {
            if (c == null)
            {
                return 0;
            }

            return (c.DeviceCompartmentEntry?.Count ?? 0)
                + (c.EncounterCompartmentEntry?.Count ?? 0)
                + (c.PatientCompartmentEntry?.Count ?? 0)
                + (c.PractitionerCompartmentEntry?.Count ?? 0)
                + (c.RelatedPersonCompartmentEntry?.Count ?? 0);
        }

        private List<(string Name, string Json)> LoadEmbeddedValidImportCorpus()
        {
            Assembly testCommonAssembly = typeof(EmbeddedResourceManager).Assembly;
            string versionFolder = ModelInfoProvider.Instance.Version switch
            {
                FhirSpecification.Stu3 => ".TestFiles.Stu3.",
                FhirSpecification.R4 => ".TestFiles.R4.",
                FhirSpecification.R4B => ".TestFiles.R4B.",
                FhirSpecification.R5 => ".TestFiles.R5.",
                _ => ".TestFiles.Normative.",
            };

            string[] names = testCommonAssembly.GetManifestResourceNames()
                .Where(n => n.EndsWith(".json", StringComparison.OrdinalIgnoreCase) &&
                            (n.Contains(versionFolder, StringComparison.Ordinal) ||
                             (ModelInfoProvider.Instance.Version != FhirSpecification.Stu3 && n.Contains(".TestFiles.Normative.", StringComparison.Ordinal))))
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToArray();

            var seenShortNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var corpus = new List<(string Name, string Json)>();

            // Version-specific files take precedence over Normative files with the same file name.
            IEnumerable<string> ordered = names
                .OrderByDescending(n => n.Contains(versionFolder, StringComparison.Ordinal))
                .ThenBy(n => n, StringComparer.Ordinal);

            foreach (string manifestName in ordered)
            {
                if (manifestName.Contains(".indexes.json", StringComparison.OrdinalIgnoreCase) ||
                    manifestName.Contains("Bundle-", StringComparison.OrdinalIgnoreCase) ||
                    manifestName.Contains("Invalid", StringComparison.OrdinalIgnoreCase) ||
                    manifestName.Contains("Missing", StringComparison.OrdinalIgnoreCase) ||
                    manifestName.Contains("Wrong", StringComparison.OrdinalIgnoreCase) ||
                    manifestName.Contains("BadSyntax", StringComparison.OrdinalIgnoreCase) ||
                    manifestName.Contains("LegacyRawReindexJobRecord", StringComparison.OrdinalIgnoreCase) ||
                    manifestName.Contains("ResourceWrapperNoVersion", StringComparison.OrdinalIgnoreCase) ||
                    manifestName.Contains("UnknownElements", StringComparison.OrdinalIgnoreCase) ||
                    manifestName.Contains("Expand-ValueSets", StringComparison.OrdinalIgnoreCase) ||
                    manifestName.Contains("Includes-TestResources", StringComparison.OrdinalIgnoreCase) ||
                    manifestName.Contains("SearchDataBatch", StringComparison.OrdinalIgnoreCase) ||
                    manifestName.Contains("Smart", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string shortName = manifestName[(manifestName.LastIndexOf('.', manifestName.Length - 6) + 1)..];
                if (!seenShortNames.Add(shortName))
                {
                    continue;
                }

                using Stream stream = testCommonAssembly.GetManifestResourceStream(manifestName);
                using var reader = new StreamReader(stream);
                string raw = reader.ReadToEnd();

                JsonObject obj;
                try
                {
                    obj = JsonNode.Parse(raw) as JsonObject;
                }
                catch (System.Text.Json.JsonException)
                {
                    continue;
                }

                if (obj is null)
                {
                    continue;
                }

                string rt = obj["resourceType"]?.GetValue<string>();
                if (string.IsNullOrEmpty(rt) || rt == "Bundle" || rt == "Parameters" || !ModelInfoProvider.Instance.IsKnownResource(rt))
                {
                    continue;
                }

                // Ensure valid id and deterministic past lastUpdated so $import accepts the resource.
                if (string.IsNullOrWhiteSpace(obj["id"]?.GetValue<string>()))
                {
                    obj["id"] = $"sample-{corpus.Count + 1}";
                }

                if (obj["meta"] is JsonObject meta && meta["lastUpdated"] is not null)
                {
                    // Avoid future timestamps in static examples.
                    meta["lastUpdated"] = "2024-01-15T12:00:00.000Z";
                }

                string normalized = obj.ToJsonString();

                // Skip any example that Firely itself cannot import for this FHIR version.
                if (Record.Exception(() => _firelyParser.Parse(1, 0, normalized.Length, normalized, ImportMode.IncrementalLoad)) != null)
                {
                    continue;
                }

                corpus.Add((shortName, normalized));
            }

            return corpus;
        }

        private List<(string Name, string Json, ImportMode Mode)> BuildEdgeCaseCorpus()
        {
            var cases = new List<(string Name, string Json, ImportMode Mode)>
            {
                (
                    "Patient-FullConverters-Incremental",
                    """
                    {
                      "resourceType": "Patient",
                      "id": "pat-edge-1",
                      "meta": {
                        "versionId": "3",
                        "lastUpdated": "2024-05-01T10:20:30.456Z",
                        "profile": ["http://hl7.org/fhir/us/core/StructureDefinition/us-core-patient|6.1.0"],
                        "security": [{"system": "http://terminology.hl7.org/CodeSystem/v3-Confidentiality", "code": "R", "display": "restricted"}],
                        "tag": [{"system": "http://example.org/tag", "code": "vip", "display": "VIP"}]
                      },
                      "identifier": [
                        {"system": "http://hospital.example.org/mrn", "value": "MRN-12345", "type": {"text": "Medical Record Number"}},
                        {"value": "NO-SYS-99"}
                      ],
                      "active": true,
                      "name": [
                        {"use": "official", "text": "Dr. Jane M. Doe Jr.", "family": "Doe", "given": ["Jane", "Marie"], "prefix": ["Dr."], "suffix": ["Jr."]}
                      ],
                      "telecom": [
                        {"system": "phone", "value": "555-0100", "use": "home"},
                        {"system": "email", "value": "jane.doe@example.org", "use": "work"}
                      ],
                      "gender": "female",
                      "birthDate": "1985-07",
                      "deceasedDateTime": "2024-04-01T08:15:00+02:00",
                      "address": [
                        {"line": ["123 Main St", "Apt 4B"], "city": "Seattle", "district": "King", "state": "WA", "postalCode": "98101", "country": "USA", "text": "123 Main St Seattle WA"}
                      ],
                      "communication": [
                        {"language": {"coding": [{"system": "urn:ietf:bcp:47", "code": "en-US", "display": "English"}], "text": "English"}},
                        {"language": {"coding": [{"system": "urn:ietf:bcp:47", "code": "es", "display": "Spanish"}], "text": "Espanol"}}
                      ],
                      "generalPractitioner": [
                        {"reference": "Practitioner/prac-1"},
                        {"reference": "Organization/org-1"}
                      ],
                      "managingOrganization": {"reference": "Organization/org-main"}
                    }
                    """,
                    ImportMode.IncrementalLoad),
                (
                    "Observation-Composites-Quantity-Period-Range-Contained",
                    """
                    {
                      "resourceType": "Observation",
                      "id": "obs-edge-1",
                      "meta": {"versionId": "2", "lastUpdated": "2024-05-02T11:00:00Z"},
                      "contained": [
                        {"resourceType": "Patient", "id": "p-contained", "active": true}
                      ],
                      "status": "final",
                      "category": [{"coding": [{"system": "http://terminology.hl7.org/CodeSystem/observation-category", "code": "vital-signs"}]}],
                      "code": {"coding": [{"system": "http://loinc.org", "code": "85354-9", "display": "Blood pressure panel"}], "text": "BP"},
                      "subject": {"reference": "Patient/pat-edge-1"},
                      "effectivePeriod": {"start": "2024-05-01T09:00:00Z", "end": "2024-05-01T10:00:00Z"},
                      "issued": "2024-05-01T10:05:00.123Z",
                      "performer": [{"reference": "#p-contained"}, {"reference": "urn:uuid:11111111-1111-1111-1111-111111111111"}, {"reference": "Practitioner/prac-1"}],
                      "component": [
                        {
                          "code": {"coding": [{"system": "http://loinc.org", "code": "8480-6"}]},
                          "valueQuantity": {"value": 120.5, "unit": "mmHg", "system": "http://unitsofmeasure.org", "code": "mm[Hg]"}
                        },
                        {
                          "code": {"coding": [{"system": "http://loinc.org", "code": "8462-4"}]},
                          "valueRange": {
                            "low": {"value": 70, "system": "http://unitsofmeasure.org", "code": "mm[Hg]"},
                            "high": {"value": 85, "system": "http://unitsofmeasure.org", "code": "mm[Hg]"}
                          }
                        },
                        {
                          "code": {"coding": [{"system": "http://loinc.org", "code": "8462-4-str"}]},
                          "valueString": "normal"
                        }
                      ]
                    }
                    """,
                    ImportMode.IncrementalLoad),
                (
                    "Observation-InitialLoad-NoMeta",
                    """
                    {
                      "resourceType": "Observation",
                      "id": "obs-init-1",
                      "status": "preliminary",
                      "code": {"coding": [{"system": "http://loinc.org", "code": "29463-7"}]},
                      "subject": {"reference": "Patient/pat-edge-1"},
                      "effectiveDateTime": "2024-05-02",
                      "valueQuantity": {"value": 68.4, "unit": "kg", "system": "http://unitsofmeasure.org", "code": "kg"}
                    }
                    """,
                    ImportMode.InitialLoad),
                (
                    "Patient-SoftDeleted",
                    $$"""
                    {
                      "resourceType": "Patient",
                      "id": "pat-soft-del-1",
                      "meta": {
                        "versionId": "5",
                        "lastUpdated": "2024-05-03T12:00:00Z",
                        "extension": [{
                          "url": "{{KnownFhirPaths.AzureSoftDeletedExtensionUrl}}",
                          "valueCode": "soft-deleted"
                        }]
                      },
                      "name": [{"family": "DeletedFamily"}],
                      "generalPractitioner": [{"reference": "Practitioner/prac-99"}]
                    }
                    """,
                    ImportMode.IncrementalLoad),
                (
                    "Observation-OverlongReferenceId",
                    """
                    {
                      "resourceType": "Observation",
                      "id": "obs-overlong-1",
                      "meta": {"versionId": "1", "lastUpdated": "2024-05-04T12:00:00Z"},
                      "status": "final",
                      "code": {"coding": [{"system": "http://loinc.org", "code": "29463-7"}]},
                      "subject": {"reference": "Patient/abcdefghijklmnopqrstuvwxyz0123456789abcdefghijklmnopqrstuvwxyz0123456789EXTRA"}
                    }
                    """,
                    ImportMode.IncrementalLoad),
                (
                    "Condition-OnsetAge-ClinicalStatus",
                    """
                    {
                      "resourceType": "Condition",
                      "id": "cond-edge-1",
                      "meta": {"versionId": "1", "lastUpdated": "2024-05-06T12:00:00Z"},
                      "code": {"coding": [{"system": "http://snomed.info/sct", "code": "38341003", "display": "Hypertension"}]},
                      "subject": {"reference": "Patient/pat-edge-1"},
                      "onsetAge": {"value": 42, "unit": "yr", "system": "http://unitsofmeasure.org", "code": "a"}
                    }
                    """,
                    ImportMode.IncrementalLoad),
            };

            bool isR5 = ModelInfoProvider.Instance.Version == FhirSpecification.R5;
            string encounterJson = isR5
                ? """
                    {
                      "resourceType": "Encounter",
                      "id": "enc-edge-1",
                      "meta": {"versionId": "1", "lastUpdated": "2024-05-05T12:00:00Z"},
                      "status": "completed",
                      "subject": {"reference": "Patient/pat-edge-1"},
                      "participant": [{"actor": {"reference": "Practitioner/prac-1"}}],
                      "actualPeriod": {"start": "2024-05-05T08:00:00Z"}
                    }
                    """
                : """
                    {
                      "resourceType": "Encounter",
                      "id": "enc-edge-1",
                      "meta": {"versionId": "1", "lastUpdated": "2024-05-05T12:00:00Z"},
                      "status": "finished",
                      "subject": {"reference": "Patient/pat-edge-1"},
                      "participant": [{"individual": {"reference": "Practitioner/prac-1"}}],
                      "period": {"start": "2024-05-05T08:00:00Z"}
                    }
                    """;

            cases.Add(("Encounter-ResolvePractitioner-PeriodOpenEnd", encounterJson, ImportMode.IncrementalLoad));

            if (isR5)
            {
                cases.Add((
                    "R5-MedicationRequest-CodeableReference",
                    """
                    {
                      "resourceType": "MedicationRequest",
                      "id": "medreq-r5-1",
                      "meta": {"versionId": "1", "lastUpdated": "2024-05-07T12:00:00Z"},
                      "status": "active",
                      "intent": "order",
                      "medication": {
                        "concept": {"coding": [{"system": "http://www.nlm.nih.gov/research/umls/rxnorm", "code": "1049502"}], "text": "Oxycodone"},
                        "reference": {"reference": "Medication/med-1"}
                      },
                      "subject": {"reference": "Patient/pat-edge-1"}
                    }
                    """,
                    ImportMode.IncrementalLoad));
            }

            return cases;
        }
    }
}
