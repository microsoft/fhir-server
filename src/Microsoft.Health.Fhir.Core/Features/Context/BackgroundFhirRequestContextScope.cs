// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using EnsureThat;
using Microsoft.Extensions.Primitives;
using Microsoft.Health.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Partitions;

namespace Microsoft.Health.Fhir.Core.Features.Context
{
    /// <summary>Establishes a background request context and restores the previous context on disposal.</summary>
    public sealed class BackgroundFhirRequestContextScope : IDisposable
    {
        private readonly RequestContextAccessor<IFhirRequestContext> _accessor;
        private readonly IFhirRequestContext _previous;

        private BackgroundFhirRequestContextScope(RequestContextAccessor<IFhirRequestContext> accessor, IFhirRequestContext context)
        {
            _accessor = EnsureArg.IsNotNull(accessor, nameof(accessor));
            Context = EnsureArg.IsNotNull(context, nameof(context));
            _previous = accessor.RequestContext;
            accessor.RequestContext = context;
        }

        /// <summary>Gets the context active within this scope.</summary>
        public IFhirRequestContext Context { get; }

        /// <summary>Creates a background context with the given operation metadata and partition.</summary>
        public static FhirRequestContext Create(string method, string uri, string baseUri, string correlationId, IPartitionInfo partition)
        {
            return new FhirRequestContext(method, uri, baseUri, correlationId, new Dictionary<string, StringValues>(), new Dictionary<string, StringValues>())
            {
                IsBackgroundTask = true,
                Partition = partition,
            };
        }

        /// <summary>Starts a scope using the current partition.</summary>
        public static BackgroundFhirRequestContextScope Begin(RequestContextAccessor<IFhirRequestContext> accessor, string method, string uri, string baseUri, string correlationId)
        {
            EnsureArg.IsNotNull(accessor, nameof(accessor));
            return Begin(accessor, Create(method, uri, baseUri, correlationId, accessor.RequestContext?.Partition));
        }

        /// <summary>Starts a scope using an existing request context.</summary>
        public static BackgroundFhirRequestContextScope Begin(RequestContextAccessor<IFhirRequestContext> accessor, IFhirRequestContext context)
        {
            return new BackgroundFhirRequestContextScope(accessor, context);
        }

        /// <inheritdoc />
        public void Dispose()
        {
            _accessor.RequestContext = _previous;
        }
    }
}
