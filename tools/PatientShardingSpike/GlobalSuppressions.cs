// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Diagnostics.CodeAnalysis;

// This tool is a developer utility for a spike; console output is not localized and is written to the console synchronously.
[assembly: SuppressMessage("Globalization", "CA1303:Do not pass literals as localized parameters", Justification = "Developer tool console output.", Scope = "module")]
[assembly: SuppressMessage("Performance", "CA1849:Call async methods when in an async method", Justification = "Progress logging to the console.", Scope = "module")]

// Small related types (records, options, manifests) are kept next to the class that uses them.
[assembly: SuppressMessage("StyleCop.CSharp.MaintainabilityRules", "SA1402:File may only contain a single type", Justification = "Spike tool; related types are co-located.", Scope = "module")]
[assembly: SuppressMessage("StyleCop.CSharp.DocumentationRules", "SA1649:File name should match first type name", Justification = "Spike tool; related types are co-located.", Scope = "module")]
[assembly: SuppressMessage("StyleCop.CSharp.OrderingRules", "SA1201:Elements should appear in the correct order", Justification = "Spike tool; related types are co-located.", Scope = "module")]
