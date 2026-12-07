// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using DotLiquid;
using EnsureThat;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Features.Operations.ConvertData.Models;
using Microsoft.Health.Fhir.Core.Messages.ConvertData;
using Microsoft.Health.Fhir.TemplateManagement;
using Microsoft.Health.Fhir.TemplateManagement.ArtifactProviders;
using Microsoft.Health.Fhir.TemplateManagement.Exceptions;

namespace Microsoft.Health.Fhir.Core.Features.Operations.ConvertData
{
    public class ContainerRegistryTemplateProvider : IConvertDataTemplateProvider, IDisposable
    {
        private bool _disposed = false;
        private readonly ContainerRegistryTokenCache _containerRegistryTokens;
        private readonly TemplateCollectionProviderFactory _templateCollectionProviderFactory;
        private readonly MemoryCache _cache;
        private readonly MemoryCache _templateProviderCache;
        private readonly SemaphoreSlim _templateProviderFactorySemaphore;
        private readonly ILogger<ContainerRegistryTemplateProvider> _logger;

        public ContainerRegistryTemplateProvider(
            ContainerRegistryTokenCache containerRegistryTokens,
            IOptions<ConvertDataConfiguration> convertDataConfig,
            ILogger<ContainerRegistryTemplateProvider> logger)
        {
            EnsureArg.IsNotNull(containerRegistryTokens, nameof(containerRegistryTokens));
            EnsureArg.IsNotNull(convertDataConfig?.Value, nameof(convertDataConfig));
            EnsureArg.IsNotNull(logger, nameof(logger));

            _containerRegistryTokens = containerRegistryTokens;
            _logger = logger;

            // The template library caches image layers in this MemoryCache, and template providers are cached by the template
            // reference in each request, so neither fits the shared cache classes (ADR 2611, catalogue #3). Tokens are in
            // ContainerRegistryTokenCache.
            _cache = new MemoryCache(new MemoryCacheOptions
            {
                SizeLimit = convertDataConfig.Value.CacheSizeLimit,
            });
            _templateCollectionProviderFactory = new TemplateCollectionProviderFactory(_cache, Options.Create(convertDataConfig.Value.TemplateCollectionOptions));

            _templateProviderCache = new MemoryCache(new MemoryCacheOptions());
            _templateProviderFactorySemaphore = new SemaphoreSlim(1, 1);
        }

        /// <summary>
        /// Fetch template collection from container registry following a custom template convert request.
        /// </summary>
        /// <param name="request">The convert data request which contains template reference.</param>
        /// <param name="cancellationToken">Cancellation token to cancel the fetch operation.</param>
        /// <returns>Template collection.</returns>
        public Task<List<Dictionary<string, Template>>> GetTemplateCollectionAsync(ConvertDataRequest request, CancellationToken cancellationToken)
        {
            EnsureArg.IsNotNull(request, nameof(request));
            _logger.LogInformation("Using a custom template collection for data conversion.");

            return _containerRegistryTokens.ExecuteWithTokenAsync(
                request.RegistryServer,
                accessToken => GetTemplateCollectionAsync(request, accessToken, cancellationToken),
                cancellationToken);
        }

        private async Task<List<Dictionary<string, Template>>> GetTemplateCollectionAsync(ConvertDataRequest request, string accessToken, CancellationToken cancellationToken)
        {
            try
            {
                /*
                   First try to get the template provider from the cache.
                   If template provider is not in cache, then limit the number of threads that can create new providers to 1, and then create a new provider.
                   This is to limit the amount of providers created in a multi-threaded scenario, so that we do not have multiple providers pulling the same image from the ACR.
                */
                ITemplateCollectionProvider provider = _templateProviderCache.Get(request.TemplateCollectionReference) as ITemplateCollectionProvider;

                if (provider == null)
                {
                    await _templateProviderFactorySemaphore.WaitAsync(cancellationToken);
                    try
                    {
                        provider = _templateProviderCache.Get(request.TemplateCollectionReference) as ITemplateCollectionProvider;
                        if (provider == null)
                        {
                            provider = _templateCollectionProviderFactory.CreateTemplateCollectionProvider(request.TemplateCollectionReference, accessToken);
                            _templateProviderCache.Set(request.TemplateCollectionReference, provider, TimeSpan.FromMinutes(5));
                        }
                    }
                    finally
                    {
                        _templateProviderFactorySemaphore.Release();
                    }
                }

                return await provider.GetTemplateCollectionAsync(cancellationToken);
            }
            catch (ContainerRegistryAuthenticationException authEx)
            {
                // The cached provider holds the rejected token, so a retry must create a new one.
                _templateProviderCache.Remove(request.TemplateCollectionReference);

                _logger.LogWarning(authEx, "Failed to access container registry");
                throw new ContainerRegistryNotAuthorizedException(string.Format(Core.Resources.ContainerRegistryNotAuthorized, request.RegistryServer), authEx);
            }
            catch (ImageFetchException fetchEx)
            {
                _logger.LogWarning(fetchEx, "Failed to fetch template image");
                throw new FetchTemplateCollectionFailedException(string.Format(Core.Resources.FetchTemplateCollectionFailed, fetchEx.Message), fetchEx);
            }
            catch (TemplateManagementException templateEx)
            {
                _logger.LogWarning(templateEx, "Template collection is invalid");
                throw new TemplateCollectionErrorException(string.Format(Core.Resources.FetchTemplateCollectionFailed, templateEx.Message), templateEx);
            }
            catch (Exception unhandledEx)
            {
                _logger.LogError(unhandledEx, "Unhandled exception: failed to get template collection");
                throw new FetchTemplateCollectionFailedException(string.Format(Core.Resources.FetchTemplateCollectionFailed, unhandledEx.Message), unhandledEx);
            }
        }

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (_disposed)
            {
                return;
            }

            if (disposing)
            {
                _cache?.Dispose();
                _templateProviderCache?.Dispose();
                _templateProviderFactorySemaphore?.Dispose();
            }

            _disposed = true;
        }
    }
}
