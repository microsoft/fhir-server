// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Reflection;
using EnsureThat;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Health.Api.Features.Audit;
using Microsoft.Health.Core.Features.Context;
using Microsoft.Health.Extensions.DependencyInjection;
using Microsoft.Health.Fhir.Api.Configs;
using Microsoft.Health.Fhir.Api.Features.ApiNotifications;
using Microsoft.Health.Fhir.Api.Features.BackgroundJobService;
using Microsoft.Health.Fhir.Api.Features.Context;
using Microsoft.Health.Fhir.Api.Features.ExceptionNotifications;
using Microsoft.Health.Fhir.Api.Features.Exceptions;
using Microsoft.Health.Fhir.Api.Features.Logging;
using Microsoft.Health.Fhir.Api.Features.Metrics;
using Microsoft.Health.Fhir.Api.Features.Operations.Import;
using Microsoft.Health.Fhir.Api.Features.Routing;
using Microsoft.Health.Fhir.Api.Features.Security;
using Microsoft.Health.Fhir.Api.Features.Throttling;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Cors;
using Microsoft.Health.Fhir.Core.Features.Persistence.Orchestration;
using Microsoft.Health.Fhir.Core.Features.Routing;
using Microsoft.Health.Fhir.Core.Features.Search.Registry;
using Microsoft.Health.Fhir.Core.Features.Validation.FhirPrimitiveTypes;
using Microsoft.Health.Fhir.Core.Logging.Metrics;
using Microsoft.Health.Fhir.Core.Logging.Metrics.Handlers;
using Microsoft.Health.Fhir.Core.Registration;
using Polly;

namespace Microsoft.Extensions.DependencyInjection
{
    public static class FhirServerServiceCollectionExtensions
    {
        private const string FhirServerConfigurationSectionName = "FhirServer";

        /// <summary>
        /// Adds services for enabling a FHIR server.
        /// </summary>
        /// <param name="services">The services collection.</param>
        /// <param name="configurationRoot">An optional configuration root object. This method uses "FhirServer" section.</param>
        /// <param name="configureAction">An optional delegate to set <see cref="FhirServerConfiguration"/> properties after values have been loaded from configuration</param>
        /// <param name="mvcBuilderAction">Mvc builder actions</param>
        /// <returns>A <see cref="IFhirServerBuilder"/> object.</returns>
        public static IFhirServerBuilder AddFhirServer(
            this IServiceCollection services,
            IConfiguration configurationRoot = null,
            Action<FhirServerConfiguration> configureAction = null,
            Action<IMvcBuilder> mvcBuilderAction = null)
        {
            EnsureArg.IsNotNull(services, nameof(services));

            services.AddOptions();

            var builder = services
                .AddControllers(options =>
                {
                    options.EnableEndpointRouting = true;
                    options.RespectBrowserAcceptHeader = true;
                })
                .AddNewtonsoftJson(options =>
                {
                    options.SerializerSettings.DateParseHandling = Newtonsoft.Json.DateParseHandling.DateTimeOffset;
                });

            mvcBuilderAction?.Invoke(builder);

            var fhirServerConfiguration = new FhirServerConfiguration();

            string dataStore = configurationRoot == null ? string.Empty : configurationRoot["DataStore"];
            if (configurationRoot != null)
            {
                FhirSdkProviderConfiguration.Validate(
                    configurationRoot.GetSection($"{FhirServerConfigurationSectionName}:CoreFeatures:FhirSdkProvider"));
            }

            configurationRoot?.GetSection(FhirServerConfigurationSectionName).Bind(fhirServerConfiguration);
            configureAction?.Invoke(fhirServerConfiguration);

            fhirServerConfiguration.CoreFeatures.VectorSearch.Validate();
            fhirServerConfiguration.Bundle.Validate();
            fhirServerConfiguration.CircuitBreaker.Validate();

            services.AddSingleton(ResourceIdPolicy.From(fhirServerConfiguration.CoreFeatures.UseLongResourceIds));

            services.AddSingleton(Options.Options.Create(fhirServerConfiguration));
            services.AddSingleton(Options.Options.Create(fhirServerConfiguration.Security));
            services.AddSingleton(Options.Options.Create(fhirServerConfiguration.Features));
            services.AddSingleton(Options.Options.Create(fhirServerConfiguration.CoreFeatures));
            services.AddSingleton(Options.Options.Create(fhirServerConfiguration.CoreFeatures.VectorSearch));
            services.AddSingleton(Options.Options.Create(fhirServerConfiguration.Cors));
            services.AddSingleton(Options.Options.Create(fhirServerConfiguration.Operations));
            services.AddSingleton(Options.Options.Create(fhirServerConfiguration.Operations.Export));
            services.AddSingleton(Options.Options.Create(fhirServerConfiguration.Operations.Validate));
            services.AddSingleton(Options.Options.Create(fhirServerConfiguration.Operations.Reindex));
            services.AddSingleton(Options.Options.Create(fhirServerConfiguration.Operations.ConvertData));
            services.AddSingleton(Options.Options.Create(fhirServerConfiguration.Operations.IntegrationDataStore));
            services.AddSingleton(Options.Options.Create(fhirServerConfiguration.Operations.Import));
            services.AddSingleton(Options.Options.Create(fhirServerConfiguration.Operations.Terminology));
            services.AddSingleton(Options.Options.Create(fhirServerConfiguration.Audit));
            services.AddSingleton(Options.Options.Create(fhirServerConfiguration.Bundle));
            services.AddSingleton(Options.Options.Create(fhirServerConfiguration.CircuitBreaker));
            services.AddSingleton(Options.Options.Create(fhirServerConfiguration.SmartIdentityProvider));
            services.AddSingleton(Options.Options.Create(fhirServerConfiguration.Watchdog));
            services.AddSingleton<ISearchParameterStatusManager, SearchParameterStatusManager>();
            services.AddSingleton(provider =>
            {
                var throttlingOptions = Options.Options.Create(fhirServerConfiguration.Throttling);
                throttlingOptions.Value.DataStore = dataStore;
                return throttlingOptions;
            });

            if (string.Equals(configurationRoot?["ASPNETCORE_FORWARDEDHEADERS_ENABLED"], "true", StringComparison.OrdinalIgnoreCase))
            {
                // Parsed eagerly so that invalid entries fail at startup.
                var knownProxies = fhirServerConfiguration.ForwardedHeaders.KnownProxies.Select(ParseProxy).ToList();
                var knownNetworks = fhirServerConfiguration.ForwardedHeaders.KnownNetworks.Select(ParseNetwork).ToList();
                var allowedHosts = fhirServerConfiguration.ForwardedHeaders.AllowedHosts.Select(ParseAllowedHost).ToList();

                services.Configure<ForwardedHeadersOptions>(options =>
                {
                    // Default value for options.ForwardedHeaders is ForwardedHeaders.None.
                    options.ForwardedHeaders |= ForwardedHeaders.XForwardedHost | ForwardedHeaders.XForwardedPrefix;

                    // Only loopback proxies are allowed by default. Replace that default with the
                    // configured trusted forwarders. If neither list is configured, both stay empty
                    // and any caller is trusted (legacy behavior; clients can forge X-Forwarded-* headers).
                    options.KnownProxies.Clear();
                    foreach (IPAddress proxy in knownProxies)
                    {
                        options.KnownProxies.Add(proxy);
                    }

                    options.KnownIPNetworks.Clear();
                    foreach (System.Net.IPNetwork network in knownNetworks)
                    {
                        options.KnownIPNetworks.Add(network);
                    }

                    // An empty list accepts any forwarded host from a trusted caller (legacy behavior).
                    options.AllowedHosts.Clear();
                    foreach (string host in allowedHosts)
                    {
                        options.AllowedHosts.Add(host);
                    }
                });
            }

            services.AddSingleton(Options.Options.Create(fhirServerConfiguration.ArtifactStore));
            services.AddSingleton(Options.Options.Create(fhirServerConfiguration.ImplementationGuides));
            services.AddSingleton(Options.Options.Create(fhirServerConfiguration.ImplementationGuides.USCore));

            // Extended HTTP Inbound Request logging for FHIR server.
            services.AddSingleton<IHttpInboundRequestLogger, HttpInboundRequestLogger>();

            // IStartupFilter registering.
            services.AddTransient<IStartupFilter, FhirServerStartupFilter>((x) => new FhirServerStartupFilter(fhirServerConfiguration));

            // Register global instance configuration for storing base URI and instance ID
            // This is available to all services including background tasks that don't have access to HttpContext
            services.AddSingleton<IFhirServerInstanceConfiguration, FhirServerInstanceConfiguration>();

            services.RegisterAssemblyModules(Assembly.GetExecutingAssembly(), fhirServerConfiguration);

            services.AddFhirServerBase(fhirServerConfiguration);

            services.AddHttpClient(Options.Options.DefaultName)
                .AddTransientHttpErrorPolicy(builder =>
                    builder.OrResult(m => m.StatusCode == HttpStatusCode.TooManyRequests)
                        .WaitAndRetryAsync(5, retryAttempt => TimeSpan.FromSeconds(Math.Pow(2, retryAttempt))));

            var multipleRegisteredServices = services
                .GroupBy(x => (x.ServiceType, x.ImplementationType, x.ImplementationInstance, x.ImplementationFactory))
                .Where(x => x.Count() > 1)
                .ToArray();

            if (multipleRegisteredServices.Any())
            {
                foreach (var service in multipleRegisteredServices)
                {
                    Debug.WriteLine($"** IoC Config Warning: Service implementation '{service.Key.ImplementationType ?? service.Key.ImplementationInstance ?? service.Key.ImplementationFactory}' was registered multiple times.");
                }
            }

            AddMetricEmitter(services);

            // Register FHIR request context accessor so it is available early in the startup process
            services.Add<FhirRequestContextAccessor>()
                .Singleton()
                .AsSelf()
                .AsService<RequestContextAccessor<IFhirRequestContext>>();

            return new FhirServerBuilder(services);
        }

        public static IFhirServerBuilder AddBundleOrchestrator(
            this IFhirServerBuilder fhirServerBuilder,
            IConfiguration configuration)
        {
            EnsureArg.IsNotNull(fhirServerBuilder, nameof(fhirServerBuilder));
            EnsureArg.IsNotNull(configuration, nameof(configuration));

            fhirServerBuilder.Services.AddSingleton<IBundleOrchestrator, BundleOrchestrator>();

            return fhirServerBuilder;
        }

        private static IPAddress ParseProxy(string value)
        {
            if (!IPAddress.TryParse(value, out IPAddress address))
            {
                throw new InvalidOperationException($"Invalid FhirServer:ForwardedHeaders:KnownProxies entry '{value}'. Expected an IP address.");
            }

            return address;
        }

        private static string ParseAllowedHost(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new InvalidOperationException("Invalid FhirServer:ForwardedHeaders:AllowedHosts entry. Entries must not be blank.");
            }

            string trimmed = value.Trim();
            HostString parsedHost;
            string hostName;
            try
            {
                parsedHost = new HostString(trimmed);
                hostName = parsedHost.Host;
            }
            catch (ArgumentException ex)
            {
                throw new InvalidOperationException(
                    $"Invalid FhirServer:ForwardedHeaders:AllowedHosts entry '{value}'. Expected a valid host name.",
                    ex);
            }

            if (string.IsNullOrWhiteSpace(hostName))
            {
                throw new InvalidOperationException($"Invalid FhirServer:ForwardedHeaders:AllowedHosts entry '{value}'. Expected a host name.");
            }

            if (HasPortDelimiter(parsedHost, trimmed))
            {
                throw new InvalidOperationException(
                    $"Invalid FhirServer:ForwardedHeaders:AllowedHosts entry '{value}'. Entries must not include a port. Specify only the host name.");
            }

            // ForwardedHeadersOptions.AllowedHosts expects entries without ports.
            return hostName;
        }

        // HostString.Port is null for non-numeric or empty ports, so detect the delimiter as well.
        private static bool HasPortDelimiter(HostString host, string value)
        {
            if (host.Port.HasValue)
            {
                return true;
            }

            int closingBracket = value.IndexOf(']', StringComparison.Ordinal);
            if (closingBracket >= 0)
            {
                return closingBracket < value.Length - 1;
            }

            // Two or more colons without brackets is a bare IPv6 address, not a port.
            return value.Count(c => c == ':') == 1;
        }

        private static System.Net.IPNetwork ParseNetwork(string value)
        {
            if (!System.Net.IPNetwork.TryParse(value, out System.Net.IPNetwork network))
            {
                throw new InvalidOperationException($"Invalid FhirServer:ForwardedHeaders:KnownNetworks entry '{value}'. Expected CIDR notation, e.g. 10.0.0.0/8.");
            }

            return network;
        }

        /// <summary>
        /// Registers the default metric emitter.
        /// </summary>
        private static void AddMetricEmitter(IServiceCollection services)
        {
            // Generic metric handlers.
            services.TryAddSingleton<ICrudMetricHandler, DefaultCrudMetricHandler>();
            services.TryAddSingleton<IFailureMetricHandler, DefaultFailureMetricHandler>();
            services.AddSingleton<IExceptionMetricEmissionFilter, AuthenticationFailureExceptionMetricEmissionFilter>();
            services.AddSingleton<IExceptionMetricEmissionFilter, SecurityAbuseExceptionMetricEmissionFilter>();
            services.TryAddSingleton<ISearchMetricHandler, DefaultSearchMetricHandler>();

            // Feature specific metric handlers.
            services.TryAddSingleton<IBundleMetricHandler, DefaultBundleMetricHandler>();
            services.TryAddSingleton<ISearchParameterCacheRefresherMetricHandler, DefaultSearchParameterCacheRefresherMetricHandler>();
            services.TryAddSingleton<IServiceMetricHandler, DefaultServiceMetricHandler>();

            // Job metric handlers.
            services.TryAddSingleton<IBulkDeleteMetricHandler, DefaultBulkDeleteMetricHandler>();
            services.TryAddSingleton<IBulkUpdateMetricHandler, DefaultBulkUpdateMetricHandler>();
            services.TryAddSingleton<IExportMetricHandler, DefaultExportMetricHandler>();
            services.TryAddSingleton<IImportMetricHandler, DefaultImportMetricHandler>();
            services.TryAddSingleton<IReindexMetricHandler, DefaultReindexMetricHandler>();
            services.TryAddSingleton<IJobMonitorMetricHandler, DefaultJobMonitorMetricHandler>();

            // Factory metric handlers.
            services.TryAddSingleton<Health.JobManagement.IJobMetricFactory, JobMetricFactory>();
        }

        private class FhirServerBuilder : IFhirServerBuilder
        {
            public FhirServerBuilder(IServiceCollection services)
            {
                EnsureArg.IsNotNull(services, nameof(services));
                Services = services;
            }

            public IServiceCollection Services { get; }
        }

        /// <summary>
        /// An <see cref="IStartupFilter"/> that configures middleware components before any components are added in Startup.Configure
        /// </summary>
        private class FhirServerStartupFilter : IStartupFilter
        {
            private readonly FhirServerConfiguration _fhirServerConfiguration;

            public FhirServerStartupFilter(FhirServerConfiguration fhirServerConfiguration)
            {
                EnsureArg.IsNotNull(fhirServerConfiguration, nameof(fhirServerConfiguration));

                _fhirServerConfiguration = fhirServerConfiguration;
            }

            public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
            {
                return app =>
                {
                    IWebHostEnvironment env = app.ApplicationServices.GetRequiredService<IWebHostEnvironment>();
                    IConfiguration config = app.ApplicationServices.GetRequiredService<IConfiguration>();

                    app.UseCors(Constants.DefaultCorsPolicy);

                    if (string.Equals(config["ASPNETCORE_FORWARDEDHEADERS_ENABLED"], "true", StringComparison.OrdinalIgnoreCase))
                    {
                        app.UseForwardedHeaders();
                    }

                    // This middleware rejects requests that contain access tokens (JWTs) in the URL path or query string.
                    // It must run before FhirRequestContext to prevent the token from being logged.
                    app.UseAccessTokenUrlValidation();

                    // This middleware should be registered at the beginning since it generates correlation id among other things,
                    // which will be used in other middlewares.
                    app.UseFhirRequestContext();

                    // Adding the notification here makes sure that we are publishing all the unknown/unhandled errors e.g 500 errors should be logged in RequestMetric
                    app.UseApiNotifications();

                    if (env.IsDevelopment())
                    {
                        app.UseDeveloperExceptionPage();
                    }
                    else
                    {
                        // This middleware will capture issues within other middleware that prevent the ExceptionHandler from completing.
                        // This should be the first middleware added because they execute in order.
                        app.UseBaseException();

                        // This middleware will capture any unhandled exceptions and attempt to return an operation outcome using the customError page
                        app.UseExceptionHandler(KnownRoutes.CustomError);

                        // This middleware will capture any handled error with the status code between 400 and 599 that hasn't had a body or content-type set. (i.e. 404 on unknown routes)
                        app.UseStatusCodePagesWithReExecute(KnownRoutes.CustomError, "?statusCode={0}");

                        // This middleware creates notifications for each exception that is encountered with the context of the current request.
                        app.UseExceptionNotificationMiddleware();
                    }

                    // The audit module needs to come after the exception handler because we need to catch the response before it gets converted to custom error.
                    app.UseAudit();

                    // Platform network validation and application authentication.
                    app.UseFhirRequestContextAuthentication();

                    // Add FHIR runtime middleware, that runs validations on top of the state of the FHIR service.
                    app.UseFhirRuntimeState(_fhirServerConfiguration);

                    app.UseMiddleware<SearchPostReroutingMiddleware>();

                    app.UseInitialImportLock();

                    // Throttling needs to come after Audit and ApiNotifications so we can audit it and track it for API metrics.
                    // It should also be after authentication
                    app.UseThrottling();

                    next(app);
                };
            }
        }
    }
}
