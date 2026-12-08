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
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Hl7.Fhir.FhirPath;
using Hl7.Fhir.Serialization;
using Ignixa.Abstractions;
using Ignixa.FhirPath.Evaluation;
using Ignixa.FhirPath.Expressions;
using Ignixa.FhirPath.Parser;
using Ignixa.Serialization;
using Ignixa.Serialization.Models;
using Ignixa.Serialization.SourceNodes;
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
using Microsoft.Health.Fhir.Ignixa.Features.Persistence;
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
            int threads = 1;
            bool verifyCounts = false;
            bool profilePhases = false;
            string ndjsonDir = null;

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
                    case "--threads" when i + 1 < args.Length:
                        threads = Math.Max(1, int.Parse(args[++i], CultureInfo.InvariantCulture));
                        break;
                    case "--verify-counts":
                        verifyCounts = true;
                        break;
                    case "--profile-phases":
                        profilePhases = true;
                        break;
                    case "--ndjson-dir" when i + 1 < args.Length:
                        ndjsonDir = args[++i];
                        break;
                }
            }

            string repoRoot = FindRepoRoot();
            string[] lines = ndjsonDir is not null
                ? LoadNdjsonCorpus(ndjsonDir, count)
                : BuildCorpus(repoRoot, count);

            var pipeline = await BuildPipelineAsync();

            if (profilePhases)
            {
                RunPhaseProfile(pipeline, lines, warmup);
                return 0;
            }

            if (verifyCounts)
            {
                BenchResult f = RunPass(pipeline.FirelyParser, lines, warmup, threads);
                BenchResult ig = RunPass(pipeline.IgnixaParser, lines, warmup, threads);
                PrintResult("firely", threads, f);
                PrintResult("ignixa", threads, ig);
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

            BenchResult result = RunPass(selected, lines, warmup, threads);
            PrintResult(provider, threads, result);
            return result.Errors == 0 ? 0 : 1;
        }

        private static BenchResult RunPass(IImportResourceParser parser, string[] lines, int warmup, int threads)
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
            int succeeded = 0;
            int errors = 0;
            Exception firstError = null;
            int firstErrorIndex = -1;

            if (threads <= 1)
            {
                for (int i = 0; i < lines.Length; i++)
                {
                    try
                    {
                        ImportResource res = parser.Parse(i, 0, lines[i].Length, lines[i], ImportMode.IncrementalLoad);
                        ResourceWrapper w = res.ResourceWrapper;
                        totalSearchIndices += w.SearchIndices?.Count ?? 0;
                        totalCompartments += CountCompartments(w.CompartmentIndices);
                        totalRawBytes += w.RawResource?.Data?.Length ?? 0;
                        succeeded++;
                    }
                    catch (Exception ex)
                    {
                        errors++;
                        if (firstError is null)
                        {
                            firstError = ex;
                            firstErrorIndex = i;
                        }
                    }
                }
            }
            else
            {
                int nextIndex = -1;
                var workers = new Task[threads];
                for (int t = 0; t < threads; t++)
                {
                    workers[t] = Task.Run(() =>
                    {
                        long localSearchIndices = 0;
                        long localCompartments = 0;
                        long localRawBytes = 0;
                        int localSucceeded = 0;
                        int localErrors = 0;

                        while (true)
                        {
                            int i = Interlocked.Increment(ref nextIndex);
                            if (i >= lines.Length)
                            {
                                break;
                            }

                            try
                            {
                                ImportResource res = parser.Parse(i, 0, lines[i].Length, lines[i], ImportMode.IncrementalLoad);
                                ResourceWrapper w = res.ResourceWrapper;
                                localSearchIndices += w.SearchIndices?.Count ?? 0;
                                localCompartments += CountCompartments(w.CompartmentIndices);
                                localRawBytes += w.RawResource?.Data?.Length ?? 0;
                                localSucceeded++;
                            }
                            catch (Exception ex)
                            {
                                localErrors++;
                                if (Interlocked.CompareExchange(ref firstError, ex, null) is null)
                                {
                                    firstErrorIndex = i;
                                }
                            }
                        }

                        Interlocked.Add(ref totalSearchIndices, localSearchIndices);
                        Interlocked.Add(ref totalCompartments, localCompartments);
                        Interlocked.Add(ref totalRawBytes, localRawBytes);
                        Interlocked.Add(ref succeeded, localSucceeded);
                        Interlocked.Add(ref errors, localErrors);
                    });
                }

                Task.WaitAll(workers);
            }

            if (firstError is not null)
            {
                Console.Error.WriteLine($"ERROR first failure at line {firstErrorIndex} ({errors} total): {firstError.GetType().Name}: {firstError.Message}");
            }

            TimeSpan elapsed = Stopwatch.GetElapsedTime(start);
            long allocAfter = GC.GetTotalAllocatedBytes(precise: true);
            int gen0After = GC.CollectionCount(0);
            int gen1After = GC.CollectionCount(1);
            int gen2After = GC.CollectionCount(2);

            return new BenchResult(
                succeeded,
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

        private static void PrintResult(string provider, int threads, BenchResult r)
        {
            double rps = r.Resources > 0 ? r.Resources / (r.ElapsedMs / 1000.0) : 0;
            double allocMb = r.AllocatedBytes / (1024.0 * 1024.0);
            double bytesPerRes = r.Resources > 0 ? (double)r.AllocatedBytes / r.Resources : 0;
            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"RESULT provider={provider} threads={threads} resources={r.Resources} indices={r.SearchIndices} compartments={r.Compartments} rawChars={r.RawChars} errors={r.Errors} elapsedMs={r.ElapsedMs:F2} rps={rps:F1} allocMB={allocMb:F2} bytesPerRes={bytesPerRes:F0} gen0={r.Gen0} gen1={r.Gen1} gen2={r.Gen2}"));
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

        private static string[] LoadNdjsonCorpus(string dir, int maxCount)
        {
            var result = new List<string>(maxCount > 0 ? maxCount : 16384);
            string[] files = Directory.GetFiles(dir, "*.ndjson");
            Array.Sort(files, StringComparer.Ordinal);
            foreach (string file in files)
            {
                foreach (string line in File.ReadLines(file))
                {
                    if (string.IsNullOrWhiteSpace(line))
                    {
                        continue;
                    }

                    result.Add(line);
                    if (maxCount > 0 && result.Count >= maxCount)
                    {
                        return result.ToArray();
                    }
                }
            }

            return result.ToArray();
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
            var ignixaRefResolver = new IgnixaLightweightReferenceResolver(referenceParser, schemaContext);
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

            return new Pipeline(
                firelyParser,
                ignixaParser,
                schemaContext,
                ignixaIndexer,
                compartmentIndexer,
                supportedDefManager);
        }

        private static void RunPhaseProfile(Pipeline pipeline, string[] lines, int warmup)
        {
            for (int i = 0; i < Math.Min(warmup, lines.Length); i++)
            {
                pipeline.IgnixaParser.Parse(i, 0, lines[i].Length, lines[i], ImportMode.IncrementalLoad);
            }

            // Inspect DirectJsonPlan compilation & fallback rate via reflection on _expressionCache.
            var indexerType = typeof(IgnixaElementSearchIndexer);
            var cacheField = indexerType.GetField("_expressionCache", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            var writeType = typeof(IgnixaImportResourceParser).Assembly.GetType(
                "Microsoft.Health.Fhir.Ignixa.Features.Persistence.IgnixaResourceJsonWriter",
                throwOnError: true);
            var writeElemMethod = writeType.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
                .Single(m => m.Name == "Write" && m.GetParameters()[0].ParameterType == typeof(JsonElement));
            var extractElemMethod = indexerType.GetMethod(
                "Extract",
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance,
                binder: null,
                types: new[] { typeof(JsonElement), typeof(string), typeof(DateTimeOffset?), typeof(string), typeof(Func<IElement>) },
                modifiers: null);

            if (cacheField != null)
            {
                var cache = (System.Collections.IDictionary)cacheField.GetValue(pipeline.IgnixaIndexer);
                int totalPlans = 0, directPlans = 0, fallbackPlans = 0, gatedFallbackPlans = 0;
                foreach (System.Collections.DictionaryEntry entry in cache)
                {
                    totalPlans++;
                    object key = entry.Key;
                    object val = entry.Value;
                    object directPlan = val.GetType().GetProperty("DirectPlan")?.GetValue(val);
                    bool canDirect = directPlan != null && directPlan.GetType().GetProperty("Branches")?.GetValue(directPlan) != null;
                    string[] reqKeys = directPlan?.GetType().GetProperty("RequiredRootJsonKeys")?.GetValue(directPlan) as string[];
                    if (canDirect)
                    {
                        directPlans++;
                    }
                    else
                    {
                        fallbackPlans++;
                        if (reqKeys != null)
                        {
                            gatedFallbackPlans++;
                        }

                        var rtProp = key.GetType().GetProperty("ContextType")?.GetValue(key);
                        var exprProp = key.GetType().GetProperty("Expression")?.GetValue(key);
                        Console.WriteLine($"  DIRECT_FALLBACK {rtProp} keys=[{(reqKeys == null ? "*" : string.Join(",", reqKeys))}] expr={exprProp}");
                    }
                }

                Console.WriteLine($"DIRECT_PLAN total={totalPlans} direct={directPlans} fallback={fallbackPlans} (keyGated={gatedFallbackPlans}, alwaysRun={fallbackPlans - gatedFallbackPlans})");
            }

            long parseTicks = 0, writeTicks = 0, reparseTicks = 0, indexTicks = 0, compTicks = 0;
            long parseAlloc = 0, writeAlloc = 0, reparseAlloc = 0, indexAlloc = 0, compAlloc = 0;
            long totalIndices = 0, totalChars = 0;
            long divergedCount = 0, lazyFallbackCount = 0;
            var lazyByType = new Dictionary<string, int>(StringComparer.Ordinal);
            var divergedByType = new Dictionary<string, int>(StringComparer.Ordinal);

            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];

                long a0 = GC.GetTotalAllocatedBytes(precise: false);
                long t0 = Stopwatch.GetTimestamp();
                using JsonDocument doc = JsonDocument.Parse(line);
                JsonElement root = doc.RootElement;
                string rt = root.GetProperty("resourceType").GetString();
                long t1 = Stopwatch.GetTimestamp();
                long a1 = GC.GetTotalAllocatedBytes(precise: false);

                object[] writeArgs = { root, pipeline.SchemaContext.Schema, false, "1", "2024-06-01T12:00:00.000+00:00", false, line.Length + 64, true, false, false };
                string canonical = (string)writeElemMethod.Invoke(null, writeArgs);
                bool diverged = (bool)writeArgs[2];
                long t2 = Stopwatch.GetTimestamp();
                long a2 = GC.GetTotalAllocatedBytes(precise: false);

                JsonDocument canonicalDoc = null;
                JsonElement indexRoot = root;
                if (diverged)
                {
                    divergedCount++;
                    divergedByType[rt] = divergedByType.GetValueOrDefault(rt) + 1;
                    canonicalDoc = JsonDocument.Parse(canonical);
                    indexRoot = canonicalDoc.RootElement;
                }

                long t3 = Stopwatch.GetTimestamp();
                long a3 = GC.GetTotalAllocatedBytes(precise: false);

                Func<IElement> lazyFactory = () =>
                {
                    lazyFallbackCount++;
                    lazyByType[rt] = lazyByType.GetValueOrDefault(rt) + 1;
                    return JsonSourceNodeFactory.Parse<ResourceJsonNode>(canonical).ToElement(pipeline.SchemaContext.Schema);
                };

                IReadOnlyCollection<SearchIndexEntry> idx;
                try
                {
                    idx = (IReadOnlyCollection<SearchIndexEntry>)extractElemMethod.Invoke(
                        pipeline.IgnixaIndexer,
                        new object[] { indexRoot, rt, new DateTimeOffset(2024, 6, 1, 12, 0, 0, TimeSpan.Zero), "1", lazyFactory });
                }
                finally
                {
                    canonicalDoc?.Dispose();
                }

                long t4 = Stopwatch.GetTimestamp();
                long a4 = GC.GetTotalAllocatedBytes(precise: false);

                CompartmentIndices comp = pipeline.CompartmentIndexer.Extract(rt, idx);
                long t5 = Stopwatch.GetTimestamp();
                long a5 = GC.GetTotalAllocatedBytes(precise: false);

                parseTicks += t1 - t0;
                writeTicks += t2 - t1;
                reparseTicks += t3 - t2;
                indexTicks += t4 - t3;
                compTicks += t5 - t4;

                parseAlloc += Math.Max(0, a1 - a0);
                writeAlloc += Math.Max(0, a2 - a1);
                reparseAlloc += Math.Max(0, a3 - a2);
                indexAlloc += Math.Max(0, a4 - a3);
                compAlloc += Math.Max(0, a5 - a4);

                totalIndices += idx.Count;
                totalChars += canonical.Length + (comp?.PatientCompartmentEntry?.Count ?? 0);
            }

            double tickToMs = 1000.0 / Stopwatch.Frequency;
            double totalMs = (parseTicks + writeTicks + reparseTicks + indexTicks + compTicks) * tickToMs;
            double totalMb = (parseAlloc + writeAlloc + reparseAlloc + indexAlloc + compAlloc) / (1024.0 * 1024.0);
            void PrintPhase(string name, long ticks, long alloc)
            {
                double ms = ticks * tickToMs;
                double mb = alloc / (1024.0 * 1024.0);
                Console.WriteLine(
                    $"PHASE {name,-14} ms={ms,7:F1} ({100.0 * ms / totalMs,5:F1}%)  allocMB={mb,7:F1} ({100.0 * mb / totalMb,5:F1}%)  B/res={alloc / lines.Length,7}");
            }

            Console.WriteLine($"PROFILE_SUMMARY resources={lines.Length} indices={totalIndices} sink={totalChars} totalMs={totalMs:F1} totalAllocMB={totalMb:F1}");
            Console.WriteLine($"FALLBACK_STATS diverged={divergedCount}/{lines.Length} ({string.Join(", ", divergedByType.Select(kv => $"{kv.Key}={kv.Value}"))})");
            Console.WriteLine($"LAZY_IELEMENT  calls={lazyFallbackCount}/{lines.Length} ({string.Join(", ", lazyByType.Select(kv => $"{kv.Key}={kv.Value}"))})");
            PrintPhase("JsonDocParse", parseTicks, parseAlloc);
            PrintPhase("JsonWriter", writeTicks, writeAlloc);
            PrintPhase("DivergeReparse", reparseTicks, reparseAlloc);
            PrintPhase("IndexExtract", indexTicks, indexAlloc);
            PrintPhase("Compartment", compTicks, compAlloc);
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

        private sealed record Pipeline(
            IImportResourceParser FirelyParser,
            IImportResourceParser IgnixaParser,
            IgnixaSchemaContext SchemaContext,
            IIgnixaElementSearchIndexer IgnixaIndexer,
            ICompartmentIndexer CompartmentIndexer,
            ISupportedSearchParameterDefinitionManager SearchParamManager);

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
