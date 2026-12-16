// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using Microsoft.Health.Fhir.Core.Exceptions;
using Microsoft.Health.Fhir.Core.Models;

namespace Microsoft.Health.Fhir.Core.Features.Operations
{
    public class FailedToAnonymizeResourceException : FhirException
    {
        public FailedToAnonymizeResourceException()
        {
        }

        public FailedToAnonymizeResourceException(string message)
            : base(message)
        {
            Issues.Add(new Models.OperationOutcomeIssue(
                OperationOutcomeConstants.IssueSeverity.Error,
                OperationOutcomeConstants.IssueType.Exception,
                message));
        }

        public FailedToAnonymizeResourceException(string message, Exception exception)
            : this(message, exception, isCustomerCaused: false)
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="FailedToAnonymizeResourceException"/> class.
        /// </summary>
        /// <param name="message">The failure message.</param>
        /// <param name="exception">The underlying anonymizer exception.</param>
        /// <param name="isCustomerCaused">Whether the customer's anonymization configuration caused the failure.</param>
        public FailedToAnonymizeResourceException(string message, Exception exception, bool isCustomerCaused)
            : base(message, exception)
        {
            Issues.Add(new Models.OperationOutcomeIssue(
                OperationOutcomeConstants.IssueSeverity.Error,
                OperationOutcomeConstants.IssueType.Exception,
                message));
            IsCustomerCaused = isCustomerCaused;
        }

        /// <summary>
        /// Gets whether the customer's anonymization configuration caused the failure.
        /// Failures from the stored resource or the anonymizer itself are not customer caused.
        /// </summary>
        public bool IsCustomerCaused { get; }
    }
}
