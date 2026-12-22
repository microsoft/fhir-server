// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using EnsureThat;
using Microsoft.Health.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Caching;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.SqlServer.Features.Schema;
using Microsoft.Health.Fhir.ValueSets;
using Microsoft.Health.SqlServer.Features.Schema;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search
{
    internal class SqlServerSortingValidator : ISortingValidator
    {
        private readonly PartitionCache<SchemaInformation> _schemaInformation;
        private readonly RequestContextAccessor<IFhirRequestContext> _requestContextAccessor;
        private readonly HashSet<Uri> _supportedParameterUrisBeforeTablePartitioning;
        private readonly HashSet<Uri> _supportedParameterUrisAfterTablePartitioning;

        internal static readonly HashSet<SearchParamType> SupportedSortParamTypes = new HashSet<SearchParamType>()
        {
            SearchParamType.Date,
            SearchParamType.String,
        };

        // A singleton, like the search options factory that uses it, so it reads the schema for the request's partition from the partition cache.
        public SqlServerSortingValidator(PartitionCache<SchemaInformation> schemaInformation, RequestContextAccessor<IFhirRequestContext> requestContextAccessor)
        {
            _schemaInformation = EnsureArg.IsNotNull(schemaInformation, nameof(schemaInformation));
            _requestContextAccessor = EnsureArg.IsNotNull(requestContextAccessor, nameof(requestContextAccessor));

            _supportedParameterUrisBeforeTablePartitioning = new HashSet<Uri>()
            {
                SearchParameterNames.LastUpdatedUri,
                new Uri("http://hl7.org/fhir/SearchParameter/individual-birthdate"),
                new Uri("http://hl7.org/fhir/SearchParameter/clinical-date"),
                new Uri("http://hl7.org/fhir/SearchParameter/Condition-abatement-date"),
                new Uri("http://hl7.org/fhir/SearchParameter/Condition-onset-date"),
                new Uri("http://hl7.org/fhir/SearchParameter/DiagnosticReport-issued"),
                new Uri("http://hl7.org/fhir/SearchParameter/Claim-created"),
                new Uri("http://hl7.org/fhir/SearchParameter/ClaimResponse-created"),
                new Uri("http://hl7.org/fhir/SearchParameter/DocumentManifest-created"),
                new Uri("http://hl7.org/fhir/SearchParameter/ExplanationOfBenefit-created"),
                new Uri("http://hl7.org/fhir/SearchParameter/Media-created"),
                new Uri("http://hl7.org/fhir/SearchParameter/PaymentNotice-created"),
                new Uri("http://hl7.org/fhir/SearchParameter/PaymentReconciliation-created"),
                new Uri("http://hl7.org/fhir/SearchParameter/ImagingStudy-started"),
                new Uri("http://hl7.org/fhir/SearchParameter/MedicationRequest-authoredon"),
            };

            _supportedParameterUrisAfterTablePartitioning = new HashSet<Uri>(_supportedParameterUrisBeforeTablePartitioning)
            {
                SearchParameterNames.ResourceTypeUri,
            };
        }

        public bool ValidateSorting(IReadOnlyList<(SearchParameterInfo searchParameter, SortOrder sortOrder)> sorting, out IReadOnlyList<string> errorMessages)
        {
            EnsureArg.IsNotNull(sorting, nameof(sorting));
            int? schemaVersion = _schemaInformation.Get(_requestContextAccessor.RequestContext?.Partition).Current;

            switch (sorting)
            {
                case { Count: 0 }:
                case { Count: 1 } when schemaVersion >= SchemaVersionConstants.AddMinMaxForDateAndStringSearchParamVersion &&
                                        SupportedSortParamTypes.Contains(sorting[0].searchParameter.Type):
                    errorMessages = Array.Empty<string>();
                    return true;
                case { Count: 1 } when schemaVersion < SchemaVersionConstants.AddMinMaxForDateAndStringSearchParamVersion &&
                                        GetSupportedParameterUris(schemaVersion).Contains(sorting[0].searchParameter.Url):
                    errorMessages = Array.Empty<string>();
                    return true;
                case { Count: 1 }:
                    errorMessages = new[] { string.Format(CultureInfo.InvariantCulture, Core.Resources.SearchSortParameterNotSupported, sorting[0].searchParameter.Code) };
                    return false;
                case { Count: 2 } when schemaVersion >= SchemaVersionConstants.PartitionedTables &&
                                       sorting[0].searchParameter.Url.Equals(SearchParameterNames.ResourceTypeUri) &&
                                       sorting[1].searchParameter.Url.Equals(SearchParameterNames.LastUpdatedUri):

                    if (sorting[0].sortOrder != sorting[1].sortOrder)
                    {
                        errorMessages = new[] { Resources.TypeAndLastUpdatedMustHaveSameSortDirection };
                        return false;
                    }

                    errorMessages = Array.Empty<string>();
                    return true;
                default:
                    errorMessages = new[] { Resources.OnlyTypeAndLastUpdatedSupportedForCompoundSort };
                    return false;
            }
        }

        private HashSet<Uri> GetSupportedParameterUris(int? schemaVersion) => schemaVersion < SchemaVersionConstants.PartitionedTables ? _supportedParameterUrisBeforeTablePartitioning : _supportedParameterUrisAfterTablePartitioning;
    }
}
