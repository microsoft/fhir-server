// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Hl7.Fhir.FhirPath;
using Hl7.Fhir.Serialization;
using Medino;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Health.Core.Features.Context;
using Microsoft.Health.Core.Features.Security;
using Microsoft.Health.Extensions.DependencyInjection;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Features.Compartment;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Features.FhirPath;
using Microsoft.Health.Fhir.Core.Features.Operations.Import;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Converters;
using Microsoft.Health.Fhir.Core.Features.Search.Parameters;
using Microsoft.Health.Fhir.Core.Features.Search.Registry;
using Microsoft.Health.Fhir.Core.Features.Search.SearchValues;
using Microsoft.Health.Fhir.Core.Features.Validation.FhirPrimitiveTypes;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.FirelySdk.Features.Operations.Import;
using Microsoft.Health.Fhir.Ignixa;
using Microsoft.Health.Fhir.Ignixa.Features.Operations.Import;
using Microsoft.Health.Fhir.Ignixa.Features.Search;
using Microsoft.Health.Fhir.Ignixa.Features.Search.Converters;

namespace IgnixaImportBench
{
    internal static class Program
    {
        private static readonly string[] SampleFiles =
        {
            "Normative/Patient.json",
            "Normative/ObservationWithBloodPressure.json",
            "Normative/ObservationWithTemperature.json",
            "R4/Encounter-For-Patient-f001.json",
            "R4/Condition-For-Patient-f001.json",
            "R4/medicationrequest0302.json",
            "R4/diagnosticreport-example.json",
            "R4/claim-example.json",
            "R4/CarePlan.json",
            "R4/Immunization.json",
        };

        public static async Task<int> Main(string[] args)
        {
            string provider = "firely";
            int count = 10000;
            int warmup = 500;
            bool verifyCounts = false;

            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--provider" when i + 1 < args.Length:
                        provider = args[++i].ToLowerInvariant();
                        break;
                    case "--count" when i + 1 < args.Length:
                        count = int.Parse(args[++i], CultureInfo.InvariantCulture);
                        break;
                    case "--warmup" when i + 1 < args.Length:
                        warmup = int.Parse(args[++i], CultureInfo.InvariantCulture);
                        break;
                    case "--verify-counts":
                        verifyCounts = true;
                        break;
                }
            }

            string repoRoot = FindRepoRoot();
            string[] lines = BuildCorpus(repoRoot, count);

            var pipeline = await BuildPipelineAsync();

            if (verifyCounts)
            {
                BenchResult f = RunPass(pipeline.FirelyParser, lines, warmup);
                BenchResult ig = RunPass(pipeline.IgnixaParser, lines, warmup);
                PrintResult("firely", f);
                PrintResult("ignixa", ig);
                if (f.Errors != 0 || ig.Errors != 0 || f.SearchIndices != ig.SearchIndices || f.Compartments != ig.Compartments)
                {
                    await Console.Error.WriteLineAsync(
                        $"MISMATCH: Firely(idx={f.SearchIndices},comp={f.Compartments},err={f.Errors}) vs " +
                        $"Ignixa(idx={ig.SearchIndices},comp={ig.Compartments},err={ig.Errors})");
                    return 2;
                }

                return 0;
            }

            IImportResourceParser selected = provider switch
            {
                "firely" => pipeline.FirelyParser,
                "ignixa" => pipeline.IgnixaParser,
                _ => throw new ArgumentException($"Unknown provider '{provider}'. Use 'firely' or 'ignixa'."),
            };

            BenchResult result = RunPass(selected, lines, warmup);
            PrintResult(provider, result);
            return result.Errors == 0 ? 0 : 1;
        }

        private static BenchResult RunPass(IImportResourceParser parser, string[] lines, int warmup)
        {
            for (int i = 0; i < Math.Min(warmup, lines.Length); i++)
            {
                parser.Parse(i, 0, lines[i].Length, lines[i], ImportMode.IncrementalLoad);
            }

            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);

            int gen0Before = GC.CollectionCount(0);
            int gen1Before = GC.CollectionCount(1);
            int gen2Before = GC.CollectionCount(2);
            long allocBefore = GC.GetTotalAllocatedBytes(precise: true);
            long start = Stopwatch.GetTimestamp();

            long totalSearchIndices = 0;
            long totalCompartments = 0;
            long totalRawBytes = 0;
            int errors = 0;

            for (int i = 0; i < lines.Length; i++)
            {
                try
                {
                    ImportResource res = parser.Parse(i, 0, lines[i].Length, lines[i], ImportMode.IncrementalLoad);
                    ResourceWrapper w = res.ResourceWrapper;
                    totalSearchIndices += w.SearchIndices?.Count ?? 0;
                    totalCompartments += CountCompartments(w.CompartmentIndices);
                    totalRawBytes += w.RawResource?.Data?.Length ?? 0;
                }
                catch
                {
                    errors++;
                }
            }

            TimeSpan elapsed = Stopwatch.GetElapsedTime(start);
            long allocAfter = GC.GetTotalAllocatedBytes(precise: true);
            int gen0After = GC.CollectionCount(0);
            int gen1After = GC.CollectionCount(1);
            int gen2After = GC.CollectionCount(2);

            return new BenchResult(
                lines.Length,
                totalSearchIndices,
                totalCompartments,
                totalRawBytes,
                errors,
                elapsed.TotalMilliseconds,
                allocAfter - allocBefore,
                gen0After - gen0Before,
                gen1After - gen1Before,
                gen2After - gen2Before);
        }

        private static void PrintResult(string provider, BenchResult r)
        {
            double rps = r.Resources / (r.ElapsedMs / 1000.0);
            double allocMb = r.AllocatedBytes / (1024.0 * 1024.0);
            double bytesPerRes = (double)r.AllocatedBytes / r.Resources;
            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"RESULT provider={provider} resources={r.Resources} indices={r.SearchIndices} compartments={r.Compartments} rawChars={r.RawChars} errors={r.Errors} elapsedMs={r.ElapsedMs:F2} rps={rps:F1} allocMB={allocMb:F2} bytesPerRes={bytesPerRes:F0} gen0={r.Gen0} gen1={r.Gen1} gen2={r.Gen2}"));
        }

        private static long CountCompartments(CompartmentIndices c)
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

        private static string[] BuildCorpus(string repoRoot, int count)
        {
            string testFilesRoot = Path.Combine(repoRoot, "src", "Microsoft.Health.Fhir.Tests.Common", "TestFiles");
            var templates = new List<JsonObject>(SampleFiles.Length);

            foreach (string rel in SampleFiles)
            {
                string full = Path.Combine(testFilesRoot, rel);
                var obj = JsonNode.Parse(File.ReadAllText(full)).AsObject();
                obj["meta"] = new JsonObject
                {
                    ["versionId"] = "1",
                    ["lastUpdated"] = "2024-06-01T12:00:00.000Z",
                };
                templates.Add(obj);
            }

            var lines = new string[count];
            for (int i = 0; i < count; i++)
            {
                JsonObject clone = templates[i % templates.Count].DeepClone().AsObject();
                clone["id"] = $"bench-{i}";
                lines[i] = clone.ToJsonString();
            }

            return lines;
        }

        private static string FindRepoRoot()
        {
            DirectoryInfo dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                if (Directory.Exists(Path.Combine(dir.FullName, "src", "Microsoft.Health.Fhir.Tests.Common", "TestFiles")))
                {
                    return dir.FullName;
                }

                dir = dir.Parent;
            }

            throw new InvalidOperationException("Could not locate repository root containing TestFiles.");
        }

        private static async Task<Pipeline> BuildPipelineAsync()
        {
            ElementNavFhirExtensions.PrepareFhirSymbolTableFunctions();

            var modelInfoProvider = new Microsoft.Health.Fhir.Core.VersionSpecificModelInfoProvider();
            ModelInfoProvider.SetProvider(modelInfoProvider);
            var schemaContext = new IgnixaSchemaContext(modelInfoProvider);

            var requestContextAccessor = new SimpleRequestContextAccessor();
            var instanceConfig = new SimpleInstanceConfiguration(new Uri("https://bench.local/"));
            var referenceParser = new ReferenceSearchValueParser(requestContextAccessor, instanceConfig, ResourceIdPolicy.Standard);

            var codeSystemResolver = new CodeSystemResolver(modelInfoProvider);
            await codeSystemResolver.StartAsync(CancellationToken.None);

            var converterManager = BuildFirelyConverterManager(referenceParser, codeSystemResolver);

            var definitionManager = new SearchParameterDefinitionManager(
                modelInfoProvider,
                new NullMediator(),
                new NullScopeProvider<ISearchService>(),
                new NullSearchParameterComparer(),
                new NullScopeProvider<ISearchParameterStatusDataStore>(),
                new NullScopeProvider<IFhirDataStore>(),
                NullLogger<SearchParameterDefinitionManager>.Instance,
                Options.Create(new CoreFeatureConfiguration()));

            var statusRegistry = new FilebasedSearchParameterStatusDataStore(definitionManager, modelInfoProvider);
            IReadOnlyCollection<ResourceSearchParameterStatus> statuses = await statusRegistry.GetSearchParameterStatuses(CancellationToken.None);
            Dictionary<string, ResourceSearchParameterStatus> statusMap = statuses
                .Where(s => s.Uri != null)
                .ToDictionary(s => s.Uri.OriginalString, StringComparer.Ordinal);
            foreach (SearchParameterInfo p in definitionManager.AllSearchParameters)
            {
                if (p.Url != null && statusMap.TryGetValue(p.Url.OriginalString, out ResourceSearchParameterStatus s))
                {
                    p.IsSearchable = s.Status == SearchParameterStatus.Enabled;
                    p.IsSupported = s.Status == SearchParameterStatus.Enabled || s.Status == SearchParameterStatus.Supported;
                    p.SearchParameterStatus = s.Status;
                    p.SortStatus = s.SortStatus;
                }
            }

            var compartmentDefManager = new CompartmentDefinitionManager(modelInfoProvider);
            await compartmentDefManager.StartAsync(CancellationToken.None);
            var compartmentIndexer = new CompartmentIndexer(compartmentDefManager);

            var supportedDefManager = new SupportedSearchParameterDefinitionManager(definitionManager);
            var refResolver = new LightweightReferenceToElementResolver(referenceParser, modelInfoProvider);
            var firelyIndexer = new TypedElementSearchIndexer(
                supportedDefManager,
                converterManager,
                refResolver,
                modelInfoProvider,
                new FirelyFhirPathProvider(),
                NullLogger<TypedElementSearchIndexer>.Instance);

            var claimsExtractor = new EmptyClaimsExtractor();
            var deserializer = new ResourceDeserializer(Array.Empty<(FhirResourceFormat, Func<string, string, DateTimeOffset, ResourceElement>)>());

            var wrapperFactory = new ResourceWrapperFactory(
                new RawResourceFactory(new FhirJsonSerializer()),
                requestContextAccessor,
                firelyIndexer,
                claimsExtractor,
                compartmentIndexer,
                definitionManager,
                deserializer);

            var firelyParser = new FirelyImportResourceParser(
                new FhirJsonParser(new ParserSettings { PermissiveParsing = true }),
                wrapperFactory,
                ResourceIdPolicy.Standard);

            var ignixaConverterManager = new IgnixaElementToSearchValueConverterManager(
                codeSystemResolver,
                referenceParser,
                modelInfoProvider);
            var ignixaRefResolver = new IgnixaLightweightReferenceResolver(referenceParser, modelInfoProvider, schemaContext);
            var ignixaIndexer = new IgnixaElementSearchIndexer(
                supportedDefManager,
                ignixaConverterManager,
                ignixaRefResolver,
                schemaContext,
                NullLogger<IgnixaElementSearchIndexer>.Instance);

            var ignixaParser = new IgnixaImportResourceParser(
                schemaContext,
                ignixaIndexer,
                compartmentIndexer,
                definitionManager,
                requestContextAccessor,
                claimsExtractor,
                ResourceIdPolicy.Standard);

            return new Pipeline(firelyParser, ignixaParser);
        }

        private static FhirTypedElementToSearchValueConverterManager BuildFirelyConverterManager(
            IReferenceSearchValueParser referenceParser,
            ICodeSystemResolver codeSystemResolver)
        {
            var exclusions = new HashSet<Type>
            {
                typeof(CanonicalToReferenceSearchValueConverter),
                typeof(IdentifierToStringSearchValueConverter),
                typeof(IdToReferenceSearchValueConverter),
            };

            var converters = new List<ITypedElementToSearchValueConverter>();
            foreach (Type type in typeof(ITypedElementToSearchValueConverter).Assembly.GetTypes())
            {
                if (!typeof(ITypedElementToSearchValueConverter).IsAssignableFrom(type) ||
                    type.IsAbstract ||
                    type.IsInterface ||
                    exclusions.Contains(type) ||
                    type.Name == "ExtensionConverter")
                {
                    continue;
                }

                var ctors = type.GetConstructors();
                var ctor = ctors.OrderByDescending(c => c.GetParameters().Length).First();
                object[] args = ctor.GetParameters().Select(p =>
                {
                    if (p.ParameterType == typeof(IReferenceSearchValueParser))
                    {
                        return (object)referenceParser;
                    }

                    if (p.ParameterType == typeof(ICodeSystemResolver))
                    {
                        return codeSystemResolver;
                    }

                    throw new InvalidOperationException($"Unexpected converter parameter {p.ParameterType} on {type.Name}");
                }).ToArray();

                converters.Add((ITypedElementToSearchValueConverter)ctor.Invoke(args));
            }

            return new FhirTypedElementToSearchValueConverterManager(converters);
        }

        private sealed record BenchResult(
            int Resources,
            long SearchIndices,
            long Compartments,
            long RawChars,
            int Errors,
            double ElapsedMs,
            long AllocatedBytes,
            int Gen0,
            int Gen1,
            int Gen2);

        private sealed record Pipeline(IImportResourceParser FirelyParser, IImportResourceParser IgnixaParser);

        private sealed class SimpleInstanceConfiguration : IFhirServerInstanceConfiguration
        {
            public SimpleInstanceConfiguration(Uri baseUri) => BaseUri = baseUri;

            public Uri BaseUri { get; private set; }

            public bool InitializeBaseUri(string baseUriString)
            {
                BaseUri = new Uri(baseUriString);
                return true;
            }
        }

        private sealed class EmptyClaimsExtractor : IClaimsExtractor
        {
            public IReadOnlyCollection<KeyValuePair<string, string>> Extract() => Array.Empty<KeyValuePair<string, string>>();
        }

        private sealed class SimpleRequestContextAccessor : RequestContextAccessor<IFhirRequestContext>
        {
            private IFhirRequestContext _context = new FhirRequestContext(
                method: "PUT",
                uriString: "https://bench.local/",
                baseUriString: "https://bench.local/",
                correlationId: "bench",
                requestHeaders: new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>(),
                responseHeaders: new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>())
            {
                IsBackgroundTask = true,
            };

            public override IFhirRequestContext RequestContext
            {
                get => _context;
                set => _context = value;
            }
        }

        private sealed class NullScopeProvider<T> : Microsoft.Health.Fhir.Core.Features.Operations.IScopeProvider<T>
        {
            public Microsoft.Health.Fhir.Scoping.IScoped<T> Invoke() => new NullScoped<T>();
        }

        private sealed class NullScoped<T> : Microsoft.Health.Fhir.Scoping.IScoped<T>
        {
            public T Value => default;

            public void Dispose()
            {
            }
        }

        private sealed class NullMediator : IMediator
        {
            public Task PublishAsync<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
                where TNotification : INotification => Task.CompletedTask;

            public Task<TResponse> SendAsync<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default) => Task.FromResult(default(TResponse));

            public Task SendAsync<TCommand>(TCommand command, CancellationToken cancellationToken = default)
                where TCommand : ICommand => Task.CompletedTask;
        }

        private sealed class NullSearchParameterComparer : ISearchParameterComparer<SearchParameterInfo>
        {
            public int Compare(SearchParameterInfo x, SearchParameterInfo y) => 0;

            public int CompareBase(IEnumerable<string> x, IEnumerable<string> y) => 0;

            public int CompareComponent(IEnumerable<(string definition, string expression)> x, IEnumerable<(string definition, string expression)> y) => 0;

            public int CompareExpression(string x, string y, bool baseTypeExpression = false) => 0;
        }
    }
}
