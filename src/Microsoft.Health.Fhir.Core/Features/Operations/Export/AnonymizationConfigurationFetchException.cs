// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using Microsoft.Health.Fhir.Core.Exceptions;
using Microsoft.Health.Fhir.Core.Models;

namespace Microsoft.Health.Fhir.Core.Features.Operations
{
    public class AnonymizationConfigurationFetchException : FhirException
    {
        public AnonymizationConfigurationFetchException()
        {
        }

        public AnonymizationConfigurationFetchException(string message)
            : base(message)
        {
            Issues.Add(new Models.OperationOutcomeIssue(
                OperationOutcomeConstants.IssueSeverity.Error,
                OperationOutcomeConstants.IssueType.Exception,
                message));
        }

        public AnonymizationConfigurationFetchException(string message, Exception exception)
            : base(message, exception)
        {
            Issues.Add(new Models.OperationOutcomeIssue(
                OperationOutcomeConstants.IssueSeverity.Error,
                OperationOutcomeConstants.IssueType.Exception,
                message));
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="AnonymizationConfigurationFetchException"/> class.
        /// </summary>
        /// <param name="message">The failure message.</param>
        /// <param name="exception">The underlying exception.</param>
        /// <param name="isCustomerCaused">Whether the customer caused the failure.</param>
        public AnonymizationConfigurationFetchException(string message, Exception exception, bool isCustomerCaused)
            : this(message, exception)
        {
            IsCustomerCaused = isCustomerCaused;
        }

        /// <summary>
        /// Gets whether the customer caused the failure.
        /// </summary>
        public bool IsCustomerCaused { get; }
    }
}
