// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Linq;
using EnsureThat;
using Hl7.Fhir.ElementModel;

namespace Microsoft.Health.Fhir.Core.Features.Definition.BundleWrappers
{
    internal class BundleEntryWrapper
    {
        private readonly Lazy<ITypedElement> _entry;

        internal BundleEntryWrapper(ITypedElement entry)
        {
            EnsureArg.IsNotNull(entry, nameof(entry));

            _entry = new Lazy<ITypedElement>(() => entry.Children("resource").FirstOrDefault());
        }

        public ITypedElement Resource
        {
            get => _entry.Value;
        }
    }
}
