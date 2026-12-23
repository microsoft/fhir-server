// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Hl7.Fhir.ElementModel;
using Hl7.Fhir.Model;
using Hl7.Fhir.Serialization;
using Hl7.Fhir.Specification;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Health.Fhir.Core.Extensions;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Features.FhirPath;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Resources.Patch;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.SearchValues;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.Core.UnitTests.Features.Search;
using Microsoft.Health.Fhir.Ignixa;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NSubstitute;
using Xunit;
using EvaluationContext = Hl7.FhirPath.EvaluationContext;
using Task = System.Threading.Tasks.Task;

namespace Microsoft.Health.Fhir.Core.UnitTests.Features.FhirPath
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Search)]
    [Collection(FhirPathProviderTestCollection.Name)]
    public class FhirPathProviderTests : IDisposable
    {
        private readonly IFhirPathProvider _originalAmbientProvider = FhirPathProvider.Instance;
        private readonly IModelInfoProvider _originalModelInfoProvider = ModelInfoProvider.Instance;

        public FhirPathProviderTests()
        {
            // Other classes in this assembly can install a mock process-wide ModelInfoProvider and never restore it.
            // Production code exercised here reads that global internally
            // (ReferenceSearchValue, ReferenceSearchValueParser, MoneyToQuantitySearchValueConverter), so a local
            // provider is not enough: install the real one for each test and restore the previous one in Dispose.
            // This collection disables parallelization, so no other test observes the swap.
            ModelExtensions.SetModelInfoProvider();
        }

        [Fact]
        public void GivenProviderFactory_WhenProviderIsReadMultipleTimes_ThenItIsCreatedLazilyOnce()
        {
            var expectedProvider = Substitute.For<IFhirPathProvider>();
            int factoryInvocationCount = 0;

            FhirPathProvider.SetProviderFactory(() =>
            {
                Interlocked.Increment(ref factoryInvocationCount);
                return expectedProvider;
            });

            Assert.Equal(0, Volatile.Read(ref factoryInvocationCount));
            Assert.Same(expectedProvider, FhirPathProvider.Instance);
            Assert.Same(expectedProvider, FhirPathProvider.Instance);
            Assert.Equal(1, Volatile.Read(ref factoryInvocationCount));
        }

        [Fact]
        public void GivenMaterializedProvider_WhenFactoryIsReplaced_ThenNewProviderIsCreatedLazily()
        {
            var originalProvider = Substitute.For<IFhirPathProvider>();
            var replacementProvider = Substitute.For<IFhirPathProvider>();
            int originalFactoryInvocationCount = 0;
            int replacementFactoryInvocationCount = 0;

            FhirPathProvider.SetProviderFactory(() =>
            {
                Interlocked.Increment(ref originalFactoryInvocationCount);
                return originalProvider;
            });
            Assert.Same(originalProvider, FhirPathProvider.Instance);

            FhirPathProvider.SetProviderFactory(() =>
            {
                Interlocked.Increment(ref replacementFactoryInvocationCount);
                return replacementProvider;
            });

            Assert.Equal(1, Volatile.Read(ref originalFactoryInvocationCount));
            Assert.Equal(0, Volatile.Read(ref replacementFactoryInvocationCount));
            Assert.Same(replacementProvider, FhirPathProvider.Instance);
            Assert.Equal(1, Volatile.Read(ref replacementFactoryInvocationCount));
        }

        [Fact]
        public void GivenProviderFactoryReturningNull_WhenProviderIsRead_ThenAnExceptionIsThrown()
        {
            FhirPathProvider.SetProviderFactory(static () => null);

            Assert.Throws<InvalidOperationException>(() => FhirPathProvider.Instance);
        }

        [Fact]
        public async Task GivenConcurrentProviderReads_WhenProviderHasNotBeenCreated_ThenItIsCreatedOnce()
        {
            var expectedProvider = Substitute.For<IFhirPathProvider>();
            int factoryInvocationCount = 0;
            FhirPathProvider.SetProviderFactory(() =>
            {
                Interlocked.Increment(ref factoryInvocationCount);
                return expectedProvider;
            });

            System.Threading.Tasks.Task<IFhirPathProvider>[] reads = Enumerable.Range(0, 32)
                .Select(_ => System.Threading.Tasks.Task.Run(() => FhirPathProvider.Instance))
                .ToArray();

            IFhirPathProvider[] providers = await System.Threading.Tasks.Task.WhenAll(reads);

            Assert.All(providers, provider => Assert.Same(expectedProvider, provider));
            Assert.Equal(1, Volatile.Read(ref factoryInvocationCount));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void GivenWarmCache_WhenCompiledAgain_ThenSameCompiledInstanceIsReturned(bool useIgnixa)
        {
            IFhirPathProvider provider = useIgnixa ? CreateIgnixaProvider() : new FirelyFhirPathProvider();
            ICompiledFhirPath first = provider.Compile("Patient.name.family");

            ICompiledFhirPath second = provider.Compile("Patient.name.family");

            Assert.Same(first, second);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task GivenConcurrentCompileRequests_WhenCacheIsCold_ThenCompiledInstanceIsShared(bool useIgnixa)
        {
            IFhirPathProvider provider = useIgnixa ? CreateIgnixaProvider() : new FirelyFhirPathProvider();
            const int RequestCount = 8;
            using var gate = new Barrier(RequestCount);

            System.Threading.Tasks.Task<ICompiledFhirPath>[] requests = Enumerable.Range(0, RequestCount)
                .Select(_ => System.Threading.Tasks.Task.Factory.StartNew(
                    () =>
                    {
                        if (!gate.SignalAndWait(TimeSpan.FromSeconds(30)))
                        {
                            throw new TimeoutException("Concurrent compile requests did not become ready.");
                        }

                        return provider.Compile("Patient.id");
                    },
                    CancellationToken.None,
                    System.Threading.Tasks.TaskCreationOptions.LongRunning,
                    System.Threading.Tasks.TaskScheduler.Default))
                .ToArray();

            ICompiledFhirPath[] compiledExpressions = await System.Threading.Tasks.Task.WhenAll(requests);

            Assert.All(compiledExpressions, compiled => Assert.Same(compiledExpressions[0], compiled));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void GivenCacheAtCapacity_WhenNewExpressionsAreCompiled_ThenOldestAreEvictedInInsertionOrder(bool useIgnixa)
        {
            IFhirPathProvider provider = useIgnixa ? CreateIgnixaProvider() : new FirelyFhirPathProvider();
            static string ExpressionFor(int index) => $"{index}";

            ICompiledFhirPath[] firstGeneration = Enumerable.Range(0, CompiledFhirPathCache.DefaultCapacity)
                .Select(i => provider.Compile(ExpressionFor(i)))
                .ToArray();

            // Every entry is still cached while the cache is exactly at capacity.
            Assert.Same(firstGeneration[0], provider.Compile(ExpressionFor(0)));
            Assert.Same(firstGeneration[^1], provider.Compile(ExpressionFor(CompiledFhirPathCache.DefaultCapacity - 1)));

            const int Overflow = 3;
            for (int i = CompiledFhirPathCache.DefaultCapacity; i < CompiledFhirPathCache.DefaultCapacity + Overflow; i++)
            {
                provider.Compile(ExpressionFor(i));
            }

            // The oldest entry that was not evicted is still shared.
            Assert.Same(firstGeneration[Overflow], provider.Compile(ExpressionFor(Overflow)));
            Assert.Same(firstGeneration[^1], provider.Compile(ExpressionFor(CompiledFhirPathCache.DefaultCapacity - 1)));

            // The oldest entries were evicted, so compiling them again produces new, working instances.
            for (int i = 0; i < Overflow; i++)
            {
                ICompiledFhirPath recompiled = provider.Compile(ExpressionFor(i));
                Assert.NotSame(firstGeneration[i], recompiled);
                Assert.Same(recompiled, provider.Compile(ExpressionFor(i)));
            }
        }

        [Theory]
        [InlineData(false, null)]
        [InlineData(false, "")]
        [InlineData(false, " \t")]
        [InlineData(true, null)]
        [InlineData(true, "")]
        [InlineData(true, " \t")]
        public void GivenMissingExpression_WhenCompiledByEitherProvider_ThenArgumentExceptionIsThrown(bool useIgnixa, string expression)
        {
            IFhirPathProvider provider = useIgnixa ? CreateIgnixaProvider() : new FirelyFhirPathProvider();

            Assert.ThrowsAny<ArgumentException>(() => provider.Compile(expression));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void GivenNullInput_WhenSelectedByEitherProvider_ThenArgumentNullExceptionIsThrown(bool useIgnixa)
        {
            IFhirPathProvider provider = useIgnixa ? CreateIgnixaProvider() : new FirelyFhirPathProvider();
            ICompiledFhirPath compiled = provider.Compile("Patient.id");

            Assert.Throws<ArgumentNullException>(() => compiled.Select(null).ToList());
        }

        [Fact]
        public void GivenFirelyProvider_WhenHelpersEvaluate_ThenFirely5114BehaviorIsPreserved()
        {
            var patient = new Patient
            {
                Id = "patient-1",
                Active = true,
                Name =
                [
                    new HumanName { Family = "One" },
                    new HumanName { Family = "Two" },
                ],
            }.ToTypedElement();

            FhirPathProvider.SetProviderFactory(static () => new FirelyFhirPathProvider());

            Assert.Equal(2, patient.Select("name").Count());
            Assert.Null(patient.Scalar("{}"));
            Assert.Throws<InvalidOperationException>(() => patient.Scalar("name"));
            Assert.True(patient.Predicate("{}"));
            Assert.False(patient.Predicate("active = false"));
            Assert.True(patient.Predicate("'content'"));
            Assert.False(patient.IsTrue("{}"));
            Assert.True(patient.IsTrue("'content'"));
            Assert.False(patient.IsBoolean("{}", false));
            Assert.True(patient.IsBoolean("active", true));

            EvaluationContext context = ModelInfoProvider.Instance.GetEvaluationContext();
            context.Resource = patient;
            Assert.Equal("patient-1", patient.Scalar("%resource.id", context));
            Assert.Equal("patient-1", patient.Scalar("%rootResource.id", context));
            Assert.NotNull(context.RootResource);
        }

        [Fact]
        public void GivenEitherProvider_WhenContextVariablesAndResolverEvaluate_ThenResultsMatch()
        {
            var patient = new Patient
            {
                Id = "patient-1",
                BirthDate = "1970-01-01",
                ManagingOrganization = new ResourceReference("Organization/org-1"),
            }.ToTypedElement();
            var organization = new Organization { Id = "org-1" }.ToTypedElement();
            EvaluationContext context = ModelInfoProvider.Instance.GetEvaluationContext(
                reference => reference == "Organization/org-1" ? organization : null);
            context.Resource = patient;
            context.RootResource = patient;

            IFhirPathProvider firely = new FirelyFhirPathProvider();
            IFhirPathProvider ignixa = CreateIgnixaProvider();
            string[] expressions =
            [
                "%context.id",
                "%resource.id",
                "%rootResource.id",
                "managingOrganization.resolve().id",
                "birthDate < @2000-01-01",
            ];

            foreach (string expression in expressions)
            {
                object[] firelyValues = firely.Compile(expression).Select(patient, context).Select(x => x.Value).ToArray();
                object[] ignixaValues = ignixa.Compile(expression).Select(patient, context).Select(x => x.Value).ToArray();

                Assert.Equal(firelyValues, ignixaValues);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void GivenDuplicateContainedIds_WhenResolvingAnExternalPatient_ThenSubjectMatches(bool useIgnixa)
        {
            const string json = """
                {
                  "resourceType": "CarePlan",
                  "contained": [
                    { "resourceType": "Practitioner", "id": "PR-123" },
                    { "resourceType": "Practitioner", "id": "PR-123" }
                  ],
                  "subject": { "reference": "Patient/123" }
                }
                """;
            ITypedElement carePlan = ModelInfoProvider.Instance.ToTypedElement(
                new RawResource(json, FhirResourceFormat.Json, isMetaSet: false));
            IFhirPathProvider provider = useIgnixa ? CreateIgnixaProvider() : new FirelyFhirPathProvider();
            var resolver = new CorpusReferenceToElementResolver();
            EvaluationContext context = ModelInfoProvider.Instance.GetEvaluationContext(resolver.Resolve);

            ITypedElement[] results = provider.Compile("CarePlan.subject.where(resolve() is Patient)")
                .Select(carePlan, context).ToArray();

            ITypedElement subject = Assert.Single(results);
            Assert.Equal("subject", subject.Name);
            Assert.Equal("Patient/123", Assert.Single(subject.Children("reference")).Value);
        }

        [Theory]
        [InlineData(false, "Patient", "Practitioner", 1)]
        [InlineData(false, "Practitioner", "Patient", 0)]
        [InlineData(true, "Patient", "Practitioner", 1)]
        [InlineData(true, "Practitioner", "Patient", 0)]
        public void GivenDuplicateContainedIds_WhenResolvingAContainedReference_ThenFirstResourceWins(
            bool useIgnixa,
            string firstResourceType,
            string secondResourceType,
            int expectedPatientCount)
        {
            string json = $$"""
                {
                  "resourceType": "CarePlan",
                  "contained": [
                    { "resourceType": "{{firstResourceType}}", "id": "PR-123" },
                    { "resourceType": "{{secondResourceType}}", "id": "PR-123" }
                  ],
                  "subject": { "reference": "#PR-123" }
                }
                """;
            ITypedElement carePlan = ModelInfoProvider.Instance.ToTypedElement(
                new RawResource(json, FhirResourceFormat.Json, isMetaSet: false));
            IFhirPathProvider provider = useIgnixa ? CreateIgnixaProvider() : new FirelyFhirPathProvider();
            var resolver = new CorpusReferenceToElementResolver();
            EvaluationContext context = ModelInfoProvider.Instance.GetEvaluationContext(resolver.Resolve);

            ITypedElement[] subjects = provider.Compile("CarePlan.subject.where(resolve() is Patient)")
                .Select(carePlan, context).ToArray();
            ITypedElement[] ids = provider.Compile("CarePlan.subject.resolve().id")
                .Select(carePlan, context).ToArray();

            Assert.Equal(expectedPatientCount, subjects.Length);
            Assert.All(subjects, subject =>
            {
                Assert.Equal("subject", subject.Name);
                Assert.Equal("#PR-123", Assert.Single(subject.Children("reference")).Value);
            });
            Assert.Equal("PR-123", Assert.Single(ids).Value);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void GivenDuplicateContainedIds_WhenResolvingBareFragmentFromContainedResource_ThenParentIsReturned(bool useIgnixa)
        {
            const string json = """
                {
                  "resourceType": "Patient",
                  "id": "patient-1",
                  "contained": [
                    {
                      "resourceType": "Observation",
                      "id": "observation-1",
                      "subject": { "reference": "#" }
                    },
                    { "resourceType": "Practitioner", "id": "dup" },
                    { "resourceType": "Practitioner", "id": "dup" }
                  ]
                }
                """;
            ScopedNode patient = ModelInfoProvider.Instance.ToTypedElement(
                new RawResource(json, FhirResourceFormat.Json, isMetaSet: false)).ToScopedNode();
            ITypedElement observation = patient.Children("contained")
                .Single(contained => contained.InstanceType == "Observation");
            IFhirPathProvider provider = useIgnixa ? CreateIgnixaProvider() : new FirelyFhirPathProvider();
            var resolver = new CorpusReferenceToElementResolver();
            EvaluationContext context = ModelInfoProvider.Instance.GetEvaluationContext(resolver.Resolve);

            ITypedElement[] ids = provider.Compile("subject.resolve().id").Select(observation, context).ToArray();

            Assert.Equal("patient-1", Assert.Single(ids).Value);
        }

        [Theory]
        [InlineData(false, "Patient", "Practitioner")]
        [InlineData(false, "Practitioner", "Patient")]
        [InlineData(true, "Patient", "Practitioner")]
        [InlineData(true, "Practitioner", "Patient")]
        public void GivenDuplicateContainedIds_WhenResolvingFromContainedSibling_ThenFirstResourceWins(
            bool useIgnixa,
            string firstResourceType,
            string secondResourceType)
        {
            string json = $$"""
                {
                  "resourceType": "CarePlan",
                  "contained": [
                    { "resourceType": "{{firstResourceType}}", "id": "PR-123" },
                    { "resourceType": "{{secondResourceType}}", "id": "PR-123" },
                    {
                      "resourceType": "Observation",
                      "id": "observation-1",
                      "subject": { "reference": "#PR-123" }
                    }
                  ]
                }
                """;
            ScopedNode carePlan = ModelInfoProvider.Instance.ToTypedElement(
                new RawResource(json, FhirResourceFormat.Json, isMetaSet: false)).ToScopedNode();
            ITypedElement observation = carePlan.Children("contained")
                .Single(contained => contained.InstanceType == "Observation");
            IFhirPathProvider provider = useIgnixa ? CreateIgnixaProvider() : new FirelyFhirPathProvider();

            ITypedElement[] results = provider.Compile("subject.resolve()").Select(observation).ToArray();

            ITypedElement resolved = Assert.Single(results);
            Assert.Equal(firstResourceType, resolved.InstanceType);
            Assert.Equal("PR-123", Assert.Single(resolved.Children("id")).Value);
        }

        [Theory]
        [InlineData(false, "cp1", "p1")]
        [InlineData(false, "cp2", "123")]
        [InlineData(true, "cp1", "p1")]
        [InlineData(true, "cp2", "123")]
        public void GivenDuplicateBundleFullUrls_WhenResolvingReferences_ThenFirstEntryOrExternalResourceIsReturned(
            bool useIgnixa,
            string carePlanId,
            string expectedPatientId)
        {
            const string json = """
                {
                  "resourceType": "Bundle",
                  "type": "collection",
                  "entry": [
                    {
                      "fullUrl": "urn:uuid:dup",
                      "resource": { "resourceType": "Patient", "id": "p1" }
                    },
                    {
                      "fullUrl": "urn:uuid:dup",
                      "resource": { "resourceType": "Practitioner", "id": "p2" }
                    },
                    {
                      "fullUrl": "urn:uuid:cp1",
                      "resource": {
                        "resourceType": "CarePlan",
                        "id": "cp1",
                        "subject": { "reference": "urn:uuid:dup" }
                      }
                    },
                    {
                      "fullUrl": "urn:uuid:cp2",
                      "resource": {
                        "resourceType": "CarePlan",
                        "id": "cp2",
                        "subject": { "reference": "Patient/123" }
                      }
                    }
                  ]
                }
                """;
            ITypedElement bundle = ModelInfoProvider.Instance.ToTypedElement(
                new RawResource(json, FhirResourceFormat.Json, isMetaSet: false));
            IFhirPathProvider provider = useIgnixa ? CreateIgnixaProvider() : new FirelyFhirPathProvider();
            var resolver = new CorpusReferenceToElementResolver();
            EvaluationContext context = ModelInfoProvider.Instance.GetEvaluationContext(resolver.Resolve);
            string expression = $"Bundle.entry.resource.ofType(CarePlan).where(id = '{carePlanId}').subject.resolve().id";

            ITypedElement[] ids = provider.Compile(expression).Select(bundle, context).ToArray();

            Assert.Equal(expectedPatientId, Assert.Single(ids).Value);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void GivenDuplicateBundleFullUrls_WhenFirstEntryHasNoResource_ThenFirstValidResourceWins(bool useIgnixa)
        {
            const string json = """
                {
                  "resourceType": "Bundle",
                  "type": "transaction",
                  "entry": [
                    {
                      "fullUrl": "urn:uuid:dup",
                      "request": { "method": "DELETE", "url": "Patient/p0" }
                    },
                    {
                      "fullUrl": "urn:uuid:dup",
                      "resource": { "resourceType": "Patient", "id": "p1" }
                    },
                    {
                      "fullUrl": "urn:uuid:dup",
                      "resource": { "resourceType": "Practitioner", "id": "p2" }
                    },
                    {
                      "fullUrl": "urn:uuid:cp1",
                      "resource": {
                        "resourceType": "CarePlan",
                        "id": "cp1",
                        "subject": { "reference": "urn:uuid:dup" }
                      }
                    }
                  ]
                }
                """;
            ITypedElement bundle = ModelInfoProvider.Instance.ToTypedElement(
                new RawResource(json, FhirResourceFormat.Json, isMetaSet: false));
            IFhirPathProvider provider = useIgnixa ? CreateIgnixaProvider() : new FirelyFhirPathProvider();

            ITypedElement[] ids = provider.Compile("Bundle.entry.resource.ofType(CarePlan).subject.resolve().id")
                .Select(bundle).ToArray();

            Assert.Equal("p1", Assert.Single(ids).Value);
        }

        [Fact]
        public void GivenManyContainedReferences_WhenFirelyResolvesEach_ThenContainedResourcesAreEnumeratedOnce()
        {
            const int ResourceCount = 20;
            var carePlan = new CountingTypedElement(new CarePlan
            {
                Contained = Enumerable.Range(0, ResourceCount)
                    .Select(index => (Resource)new CareTeam { Id = $"ct-{index}" }).ToList(),
                CareTeam = Enumerable.Range(0, ResourceCount)
                    .Select(index => new ResourceReference($"#ct-{index}")).ToList(),
            }.ToTypedElement());
            var provider = new FirelyFhirPathProvider();

            ITypedElement[] results = provider.Compile("CarePlan.careTeam.where(resolve() is CareTeam)")
                .Select(carePlan).ToArray();

            Assert.Equal(ResourceCount, results.Length);
            Assert.Equal(1, carePlan.ContainedChildrenCalls);
        }

        [Fact]
        public void GivenBundleWithAbsoluteFullUrls_WhenFirelyResolvesRelativeReference_ThenMatchingEntryIsReturned()
        {
            const string json = """
                {
                  "resourceType": "Bundle",
                  "type": "collection",
                  "entry": [
                    {
                      "fullUrl": "http://example.org/fhir/CarePlan/cp1",
                      "resource": {
                        "resourceType": "CarePlan",
                        "id": "cp1",
                        "subject": { "reference": "Patient/p1" }
                      }
                    },
                    {
                      "fullUrl": "http://example.org/fhir/Patient/p1",
                      "resource": { "resourceType": "Patient", "id": "p1" }
                    }
                  ]
                }
                """;
            ITypedElement bundle = ModelInfoProvider.Instance.ToTypedElement(
                new RawResource(json, FhirResourceFormat.Json, isMetaSet: false));
            var provider = new FirelyFhirPathProvider();

            ITypedElement[] ids = provider.Compile("Bundle.entry.resource.ofType(CarePlan).subject.resolve().id")
                .Select(bundle).ToArray();

            Assert.Equal("p1", Assert.Single(ids).Value);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void GivenDuplicateContainedIds_WhenResolvingMultipleReferencesIncludingUnresolved_ThenBothProvidersReturnResolvedMatchesOnly(bool useIgnixa)
        {
            const string json = """
                {
                  "resourceType": "CarePlan",
                  "contained": [
                    { "resourceType": "CareTeam", "id": "ct-dup" },
                    { "resourceType": "Practitioner", "id": "ct-dup" }
                  ],
                  "careTeam": [
                    { "reference": "#ct-dup" },
                    { "reference": "#missing" },
                    { "reference": "CareTeam/ct-ext" }
                  ]
                }
                """;
            ITypedElement carePlan = ModelInfoProvider.Instance.ToTypedElement(
                new RawResource(json, FhirResourceFormat.Json, isMetaSet: false));
            IFhirPathProvider provider = useIgnixa ? CreateIgnixaProvider() : new FirelyFhirPathProvider();
            var resolver = new CorpusReferenceToElementResolver();
            EvaluationContext context = ModelInfoProvider.Instance.GetEvaluationContext(resolver.Resolve);

            string[] ids = provider.Compile("CarePlan.careTeam.resolve().id")
                .Select(carePlan, context)
                .Select(element => (string)element.Value)
                .ToArray();

            Assert.Equal(["ct-dup", "ct-ext"], ids);
        }

        [Fact]
        public void GivenEitherProvider_WhenCallerContextHasNoResource_ThenContextIsPopulated()
        {
            var patient = new Patient { Id = "patient-1" }.ToTypedElement();
            IFhirPathProvider[] providers =
            [
                new FirelyFhirPathProvider(),
                CreateIgnixaProvider(),
            ];

            foreach (IFhirPathProvider provider in providers)
            {
                EvaluationContext context = ModelInfoProvider.Instance.GetEvaluationContext();

                string[] values = Normalize(provider.Compile("%resource.id | %rootResource.id").Select(patient, context));

                Assert.NotNull(context.Resource);
                Assert.NotNull(context.RootResource);
                Assert.Equal("Patient", context.Resource.InstanceType);
                Assert.Equal("Patient", context.RootResource.InstanceType);
                Assert.Equal(["System.String|patient-1"], values);
            }
        }

        [Theory]
        [InlineData("root", "patient-1", "patient-1", "Patient")]
        [InlineData("child", "patient-1", "patient-1", "Patient")]
        [InlineData("contained", "org-contained", "patient-1", "Organization")]
        [InlineData("childOfContained", "org-contained", "patient-1", "Organization")]
        public void GivenScopedInput_WhenCallerContextIsEmpty_ThenEitherProviderDerivesResourceAndRootResource(
            string inputKind,
            string expectedResourceId,
            string expectedRootResourceId,
            string expectedResourceType)
        {
            IFhirPathProvider[] providers =
            [
                new FirelyFhirPathProvider(),
                CreateIgnixaProvider(),
            ];

            foreach (IFhirPathProvider provider in providers)
            {
                ITypedElement input = SelectScopedInput(CreatePatientWithContainedOrganization(), inputKind);
                EvaluationContext context = ModelInfoProvider.Instance.GetEvaluationContext();
                Assert.Null(context.Resource);
                Assert.Null(context.RootResource);

                string[] resourceIds = Normalize(provider.Compile("%resource.id").Select(input, context));
                string[] rootResourceIds = Normalize(provider.Compile("%rootResource.id").Select(input, context));

                string providerName = provider.GetType().Name;
                Assert.True(
                    resourceIds.SequenceEqual([$"System.String|{expectedResourceId}"]),
                    $"{providerName} %resource.id for '{inputKind}' was [{string.Join(", ", resourceIds)}].");
                Assert.True(
                    rootResourceIds.SequenceEqual([$"System.String|{expectedRootResourceId}"]),
                    $"{providerName} %rootResource.id for '{inputKind}' was [{string.Join(", ", rootResourceIds)}].");
                Assert.Equal(expectedResourceType, context.Resource?.InstanceType);
                Assert.Equal(expectedResourceId, context.Resource?.Children("id").Single().Value);
                Assert.Equal("Patient", context.RootResource?.InstanceType);
                Assert.Equal(expectedRootResourceId, context.RootResource?.Children("id").Single().Value);
            }
        }

        [Fact]
        public void GivenCallerSuppliedResourceAndRootResource_WhenEvaluated_ThenEitherProviderKeepsThem()
        {
            ITypedElement callerResource = new Patient { Id = "caller-resource" }.ToTypedElement();
            ITypedElement callerRootResource = new Patient { Id = "caller-root" }.ToTypedElement();
            IFhirPathProvider[] providers =
            [
                new FirelyFhirPathProvider(),
                CreateIgnixaProvider(),
            ];

            foreach (IFhirPathProvider provider in providers)
            {
                ITypedElement input = SelectScopedInput(CreatePatientWithContainedOrganization(), "contained");
                EvaluationContext context = ModelInfoProvider.Instance.GetEvaluationContext();
                context.Resource = callerResource;
                context.RootResource = callerRootResource;

                string[] resourceIds = Normalize(provider.Compile("%resource.id").Select(input, context));
                string[] rootResourceIds = Normalize(provider.Compile("%rootResource.id").Select(input, context));

                string providerName = provider.GetType().Name;
                Assert.True(
                    resourceIds.SequenceEqual(["System.String|caller-resource"]),
                    $"{providerName} %resource.id was [{string.Join(", ", resourceIds)}].");
                Assert.True(
                    rootResourceIds.SequenceEqual(["System.String|caller-root"]),
                    $"{providerName} %rootResource.id was [{string.Join(", ", rootResourceIds)}].");
                Assert.Same(callerResource, context.Resource);
                Assert.Same(callerRootResource, context.RootResource);
            }
        }

        [Fact]
        public void GivenEnvironmentVariables_WhenEvaluated_ThenEitherProviderResolvesThem()
        {
            ITypedElement patient = new Patient { Id = "patient-1" }.ToTypedElement();
            IFhirPathProvider[] providers =
            [
                new FirelyFhirPathProvider(),
                CreateIgnixaProvider(),
            ];

            foreach (IFhirPathProvider provider in providers)
            {
                EvaluationContext context = ModelInfoProvider.Instance.GetEvaluationContext();
                context.Environment["label"] = [ElementNode.ForPrimitive("alpha")];
                context.Environment["limits"] = [ElementNode.ForPrimitive(1), ElementNode.ForPrimitive(2)];

                string[] labels = Normalize(provider.Compile("%label").Select(patient, context));
                string[] limits = Normalize(provider.Compile("%limits").Select(patient, context));

                string providerName = provider.GetType().Name;
                Assert.True(
                    labels.SequenceEqual(["System.String|alpha"]),
                    $"{providerName} %label was [{string.Join(", ", labels)}].");
                Assert.True(
                    limits.SequenceEqual(["System.Int32|1", "System.Int32|2"]),
                    $"{providerName} %limits was [{string.Join(", ", limits)}].");
            }
        }

        [Theory]
        [InlineData("Identifier { system: 'http://hl7.org', value: 'N0001' }.value", "N0001")]
        [InlineData("Identifier { type: CodeableConcept { coding: Coding { code: 'MR' } } }.type.coding.code", "MR")]
        [InlineData("Coding { system: 'http://example.org', code: 'c1' } ~ Coding { system: 'http://example.org', code: 'c1' }", true)]
        public void GivenIgnixaProvider_WhenInstanceSelectorIsEvaluated_ThenFhirInstanceIsCreated(string expression, object expected)
        {
            ITypedElement patient = new Patient { Id = "patient-1" }.ToTypedElement();

            ITypedElement[] result = CreateIgnixaProvider().Compile(expression).Select(patient).ToArray();

            Assert.Equal(expected, Assert.Single(result).Value);
        }

        [Fact]
        public void GivenIgnixaProvider_WhenInstanceSelectorIsEvaluated_ThenCreatedInstanceHasFhirType()
        {
            ITypedElement patient = new Patient { Id = "patient-1" }.ToTypedElement();

            ITypedElement result = Assert.Single(CreateIgnixaProvider()
                .Compile("Identifier { system: 'http://hl7.org', value: 'N0001' }")
                .Select(patient));

            Assert.Equal("Identifier", result.InstanceType);
        }

        [Fact]
        public async Task GivenVersionedResourceCorpus_WhenGeneratedAndResolverExpressionsAreEvaluated_ThenResultsMatch()
        {
            var fixture = new SearchParameterFixtureData();
            SearchParameterDefinitionManager definitions = await fixture.GetSearchDefinitionManagerAsync();
            IFhirPathProvider firely = new FirelyFhirPathProvider();
            IFhirPathProvider ignixa = CreateIgnixaProvider();
            int nonEmptyExpressionCount = 0;
            int evaluatedExpressionCount = 0;
            int resolveExpressionCount = 0;
            int nonEmptyResolveExpressionCount = 0;
            var resolver = new CorpusReferenceToElementResolver();

            foreach (ResourceElement resource in GetResourceCorpus())
            {
                EvaluationContext context = ModelInfoProvider.Instance.GetEvaluationContext(resolver.Resolve);
                context.Resource = resource.Instance;
                context.RootResource = resource.Instance;
                string[] expressions = definitions.GetSearchParameters(resource.InstanceType)
                    .Where(parameter => parameter.IsSupported)
                    .Where(parameter => parameter.Code != SearchParameterNames.ResourceType)
                    .Select(parameter => parameter.Expression)
                    .Where(expression => !string.IsNullOrWhiteSpace(expression))
                    .Concat(
                        resource.InstanceType == KnownResourceTypes.Patient
                            ? new[] { "managingOrganization.resolve().id" }
                            : Array.Empty<string>())
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();

                foreach (string expression in expressions)
                {
                    evaluatedExpressionCount++;
                    string[] firelyValues = Normalize(firely.Compile(expression).Select(resource.Instance, context));
                    string[] ignixaValues = Normalize(ignixa.Compile(expression).Select(resource.Instance, context));

                    Assert.Equal(firelyValues, ignixaValues);

                    if (firelyValues.Length > 0)
                    {
                        nonEmptyExpressionCount++;
                    }

                    if (expression.Contains("resolve()", StringComparison.Ordinal))
                    {
                        resolveExpressionCount++;
                        nonEmptyResolveExpressionCount += firelyValues.Length > 0 ? 1 : 0;
                    }
                }
            }

            Assert.True(evaluatedExpressionCount >= 100, $"Expected at least 100 generated expressions, but evaluated {evaluatedExpressionCount}.");
            Assert.True(nonEmptyExpressionCount >= 10, $"Expected at least 10 non-empty generated-expression results, but observed {nonEmptyExpressionCount}.");
            Assert.True(resolveExpressionCount >= 2, $"Expected at least two resolve() corpus evaluations, but observed {resolveExpressionCount}.");
            Assert.True(nonEmptyResolveExpressionCount >= 1, "The parity corpus must produce a non-empty resolve() result.");
        }

        [Fact]
        public async Task GivenEveryGeneratedSearchParameterExpression_WhenEvaluatedByBothProviders_ThenResultsMatch()
        {
            var fixture = new SearchParameterFixtureData();
            SearchParameterDefinitionManager definitions = await fixture.GetSearchDefinitionManagerAsync();
            IFhirPathProvider firely = new FirelyFhirPathProvider();
            IFhirPathProvider ignixa = CreateIgnixaProvider();
            ITypedElement input = new Patient { Id = "synthetic-patient" }.ToTypedElement();
            string[] parentExpressions = definitions.AllSearchParameters
                .Where(parameter => parameter.Code != SearchParameterNames.ResourceType)
                .Select(parameter => parameter.Expression)
                .Where(expression => !string.IsNullOrWhiteSpace(expression))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(expression => expression, StringComparer.Ordinal)
                .ToArray();
            string[] componentExpressions = definitions.AllSearchParameters
                .Where(parameter => parameter.Code != SearchParameterNames.ResourceType)
                .SelectMany(parameter => parameter.Component ?? Array.Empty<SearchParameterComponentInfo>())
                .Select(component => component.Expression)
                .Where(expression => !string.IsNullOrWhiteSpace(expression))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(expression => expression, StringComparer.Ordinal)
                .ToArray();

            Assert.True(parentExpressions.Length >= 500, $"Expected at least 500 generated parent expressions, but evaluated {parentExpressions.Length}.");
            Assert.NotEmpty(componentExpressions);

            string[] expressions = parentExpressions
                .Concat(componentExpressions)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(expression => expression, StringComparer.Ordinal)
                .ToArray();

            foreach (string expression in expressions)
            {
                EvaluationContext firelyContext = ModelInfoProvider.Instance.GetEvaluationContext();
                EvaluationContext ignixaContext = ModelInfoProvider.Instance.GetEvaluationContext();
                string[] firelyValues = Normalize(firely.Compile(expression).Select(input, firelyContext));
                string[] ignixaValues = Normalize(ignixa.Compile(expression).Select(input, ignixaContext));

                Assert.Equal(firelyValues, ignixaValues);
            }
        }

        [Fact]
        public void GivenRepositoryOwnedLiteralExpressions_WhenEvaluatedByBothProviders_ThenResultsMatch()
        {
            IFhirPathProvider firely = new FirelyFhirPathProvider();
            IFhirPathProvider ignixa = CreateIgnixaProvider();
            ITypedElement narrative = Samples.GetJsonSample("BasicExampleNarrative").Instance;
            ITypedElement bundle = Samples.GetDefaultTransaction().Instance;
            const string capabilityJson =
                """{"resourceType":"CapabilityStatement","rest":[{"resource":[{"type":"Patient","versioning":"versioned-update","updateCreate":true,"readHistory":true,"interaction":[{"code":"read"}]}]}]}""";
            ITypedElement capability = ModelInfoProvider.Instance.ToTypedElement(
                new RawResource(capabilityJson, FhirResourceFormat.Json, isMetaSet: false));
            const string immutableResourceJson =
                """{"resourceType":"Patient","id":"patient-1","meta":{"lastUpdated":"2024-01-02T03:04:05Z","versionId":"1"},"text":{"status":"generated","div":"<div xmlns=\"http://www.w3.org/1999/xhtml\">Narrative</div>"}}""";
            ITypedElement immutableResource = ModelInfoProvider.Instance.ToTypedElement(
                new RawResource(immutableResourceJson, FhirResourceFormat.Json, isMetaSet: false));
            ITypedElement address = new Address
            {
                City = "Seattle",
                Country = "USA",
                District = "King",
                Line = ["1 Main Street"],
                PostalCode = "98101",
                State = "WA",
                Text = "1 Main Street, Seattle",
            }.ToTypedElement();
            (ITypedElement Input, string Expression)[] cases =
            [
                (narrative, KnownFhirPaths.ResourceNarrative),
                (bundle, KnownFhirPaths.BundleEntries),
                (bundle, KnownFhirPaths.BundleType),
                (bundle, KnownFhirPaths.BundleNextLink),
                (bundle, KnownFhirPaths.BundleSelfLink),
                (narrative, KnownFhirPaths.IsSoftDeletedExtension),
                (capability, "CapabilityStatement.rest.resource.where(type = 'Patient').interaction.where(code = 'read').exists()"),
                (capability, "CapabilityStatement.rest.resource.where(type = 'Patient').where(versioning = 'versioned-update').exists()"),
                (capability, "CapabilityStatement.rest.resource.where(type = 'Patient').updateCreate = true"),
                (capability, "CapabilityStatement.rest.resource.where(type = 'Patient').readHistory"),
                (address, "city"),
                (address, "country"),
                (address, "district"),
                (address, "line"),
                (address, "postalCode"),
                (address, "state"),
                (address, "text"),
            ];
            int nonEmptyResultCount = 0;

            foreach ((ITypedElement input, string expression) in cases)
            {
                string[] firelyValues = Normalize(firely.Compile(expression).Select(input));
                string[] ignixaValues = Normalize(ignixa.Compile(expression).Select(input));

                Assert.Equal(firelyValues, ignixaValues);
                if (expression == KnownFhirPaths.ResourceNarrative)
                {
                    Assert.NotEmpty(firelyValues);
                }

                nonEmptyResultCount += firelyValues.Length > 0 ? 1 : 0;
            }

            foreach (string expression in PatchPayload.ImmutableProperties)
            {
                string[] firelyValues = Normalize(firely.Compile(expression).Select(immutableResource));
                string[] ignixaValues = Normalize(ignixa.Compile(expression).Select(immutableResource));

                Assert.Equal(firelyValues, ignixaValues);
                Assert.NotEmpty(firelyValues);
            }

            Assert.True(nonEmptyResultCount >= 10, $"Expected at least 10 non-empty literal-expression results, but observed {nonEmptyResultCount}.");
        }

        [Fact]
        public async Task GivenResourceCorpus_WhenIndexedByBothProviders_ThenSearchIndexEntriesMatch()
        {
            var fixture = new SearchParameterFixtureData();
            SearchParameterDefinitionManager definitions = await fixture.GetSearchDefinitionManagerAsync();
            var supportedDefinitions = new SupportedSearchParameterDefinitionManager(definitions);
            var converters = await SearchParameterFixtureData.GetFhirTypedElementToSearchValueConverterManagerAsync();
            var resolver = new CorpusReferenceToElementResolver();
            IFhirPathProvider firelyProvider = new FirelyFhirPathProvider();
            IFhirPathProvider ignixaProvider = CreateIgnixaProvider();
            var firelyIndexer = new TypedElementSearchIndexer(
                supportedDefinitions,
                converters,
                resolver,
                ModelInfoProvider.Instance,
                firelyProvider,
                NullLogger<TypedElementSearchIndexer>.Instance);
            var ignixaIndexer = new TypedElementSearchIndexer(
                supportedDefinitions,
                converters,
                resolver,
                ModelInfoProvider.Instance,
                ignixaProvider,
                NullLogger<TypedElementSearchIndexer>.Instance);
            var firelyEntriesByResourceType = new Dictionary<string, IReadOnlyCollection<SearchIndexEntry>>(StringComparer.Ordinal);
            int totalFirelyEntryCount = 0;
            try
            {
                foreach (ResourceElement resource in GetResourceCorpus())
                {
                    FhirPathProvider.SetProviderFactory(() => firelyProvider);
                    IReadOnlyCollection<SearchIndexEntry> firelyEntries = firelyIndexer.Extract(resource);

                    FhirPathProvider.SetProviderFactory(() => ignixaProvider);
                    IReadOnlyCollection<SearchIndexEntry> ignixaEntries = ignixaIndexer.Extract(resource);
                    firelyEntriesByResourceType.TryAdd(resource.InstanceType, firelyEntries);
                    totalFirelyEntryCount += firelyEntries.Count;

                    string[] firelyValues = firelyEntries.Select(Normalize).OrderBy(x => x, StringComparer.Ordinal).ToArray();
                    string[] ignixaValues = ignixaEntries.Select(Normalize).OrderBy(x => x, StringComparer.Ordinal).ToArray();

                    Assert.Equal(firelyValues, ignixaValues);
                }
            }
            finally
            {
                FhirPathProvider.SetProviderFactory(() => _originalAmbientProvider);
            }

            Assert.True(
                totalFirelyEntryCount >= 10,
                "The index parity corpus must produce at least 10 search index entries.");
            Assert.Contains(
                firelyEntriesByResourceType[KnownResourceTypes.Patient],
                entry => entry.SearchParameter.Code == "name" &&
                    entry.Value is StringSearchValue value &&
                    value.String == "Chalmers");
            Assert.Contains(
                firelyEntriesByResourceType[KnownResourceTypes.Observation],
                entry => entry.SearchParameter.Code == "code" &&
                    entry.Value is TokenSearchValue value &&
                    value.System == "http://loinc.org" &&
                    value.Code == "29463-7");
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task GivenCompositeSearchParameter_WhenIndexed_ThenOnlyCompleteComponentsAreIncluded(bool useIgnixa)
        {
            var family = new SearchParameterInfo(
                "family",
                "family",
                ValueSets.SearchParamType.String,
                new Uri("http://example.org/SearchParameter/family"),
                expression: "family");
            var given = new SearchParameterInfo(
                "given",
                "given",
                ValueSets.SearchParamType.String,
                new Uri("http://example.org/SearchParameter/given"),
                expression: "given");
            var composite = new SearchParameterInfo(
                "name-pair",
                "name-pair",
                ValueSets.SearchParamType.Composite,
                new Uri("http://example.org/SearchParameter/name-pair"),
                components:
                [
                    new SearchParameterComponentInfo(family.Url, "family") { ResolvedSearchParameter = family },
                    new SearchParameterComponentInfo(given.Url, "given") { ResolvedSearchParameter = given },
                ],
                expression: "Patient.name");
            var definitions = Substitute.For<ISupportedSearchParameterDefinitionManager>();
            definitions.GetSearchParameters("Patient").Returns([composite]);
            var indexer = new TypedElementSearchIndexer(
                definitions,
                await SearchParameterFixtureData.GetFhirTypedElementToSearchValueConverterManagerAsync(),
                new CorpusReferenceToElementResolver(),
                ModelInfoProvider.Instance,
                useIgnixa ? CreateIgnixaProvider() : new FirelyFhirPathProvider(),
                NullLogger<TypedElementSearchIndexer>.Instance);
            ResourceElement patient = new Patient
            {
                Id = "synthetic-patient",
                Name =
                [
                    new HumanName { Family = "Complete", Given = ["Demo"] },
                    new HumanName { Family = "MissingGiven" },
                    new HumanName { Given = ["MissingFamily"] },
                ],
            }.ToResourceElement();

            IReadOnlyCollection<SearchIndexEntry> entries = indexer.Extract(patient);

            CompositeSearchValue value = Assert.IsType<CompositeSearchValue>(Assert.Single(entries).Value);
            Assert.Equal(2, value.Components.Count);
            Assert.Equal("Complete", Assert.IsType<StringSearchValue>(Assert.Single(value.Components[0])).String);
            Assert.Equal("Demo", Assert.IsType<StringSearchValue>(Assert.Single(value.Components[1])).String);
        }

        private static IFhirPathProvider CreateIgnixaProvider()
            => new IgnixaFhirPathProvider(new IgnixaSchemaContext(ModelInfoProvider.Instance));

        private static ScopedNode CreatePatientWithContainedOrganization()
            => new Patient
            {
                Id = "patient-1",
                Name = [new HumanName { Family = "Root" }],
                Contained = [new Organization { Id = "org-contained", Name = "Contained" }],
                ManagingOrganization = new ResourceReference("#org-contained"),
            }.ToTypedElement().ToScopedNode();

        private static ITypedElement SelectScopedInput(ScopedNode patient, string inputKind)
            => inputKind switch
            {
                "root" => patient,
                "child" => patient.Children("name").Single(),
                "contained" => patient.Children("contained").Single(),
                "childOfContained" => patient.Children("contained").Single().Children("name").Single(),
                _ => throw new ArgumentOutOfRangeException(nameof(inputKind), inputKind, null),
            };

        private static ResourceElement[] GetResourceCorpus()
            =>
            [
                Samples.GetDefaultPatient(),
                Samples.GetDefaultOrganization(),
                Samples.GetDefaultObservation(),
                Samples.GetDefaultCoverage(),
                Samples.GetDefaultPractitioner(),
                Samples.GetDefaultMedication(),
                new Patient
                {
                    Id = "patient-with-reference",
                    ManagingOrganization = new ResourceReference("Organization/org-1"),
                }.ToResourceElement(),
            ];

        private static string[] Normalize(IEnumerable<ITypedElement> elements)
            => elements
                .Select(element => $"{element.Value?.GetType().FullName}|{element.Value}")
                .OrderBy(value => value, StringComparer.Ordinal)
                .ToArray();

        private static string Normalize(SearchIndexEntry entry)
            => $"{entry.SearchParameter.Url}|{entry.SearchParameter.Code}|{JsonConvert.SerializeObject(entry.Value)}";

        public void Dispose()
        {
            FhirPathProvider.SetProviderFactory(() => _originalAmbientProvider);
            ModelInfoProvider.SetProvider(_originalModelInfoProvider);
        }

        private sealed class CountingTypedElement : ITypedElement
        {
            private readonly ITypedElement _inner;

            public CountingTypedElement(ITypedElement inner)
            {
                _inner = inner;
            }

            public int ContainedChildrenCalls { get; private set; }

            public string Name => _inner.Name;

            public string InstanceType => _inner.InstanceType;

            public object Value => _inner.Value;

            public string Location => _inner.Location;

            public IElementDefinitionSummary Definition => _inner.Definition;

            public IEnumerable<ITypedElement> Children(string name = null)
            {
                if (name == "contained")
                {
                    ContainedChildrenCalls++;
                }

                return _inner.Children(name);
            }
        }

        private sealed class CorpusReferenceToElementResolver : IReferenceToElementResolver
        {
            public ITypedElement Resolve(string reference)
            {
                if (string.IsNullOrWhiteSpace(reference))
                {
                    return null;
                }

                string[] parts = reference.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2 || !ModelInfoProvider.Instance.IsKnownResource(parts[^2]))
                {
                    return null;
                }

                ISourceNode node = FhirJsonNode.Create(
                    JObject.FromObject(
                        new
                        {
                            resourceType = parts[^2],
                            id = parts[^1],
                        }));

                return node.ToTypedElement(ModelInfoProvider.Instance.StructureDefinitionSummaryProvider);
            }
        }
    }
}
