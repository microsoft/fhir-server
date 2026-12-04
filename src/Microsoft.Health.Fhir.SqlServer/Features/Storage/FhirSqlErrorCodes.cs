// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

namespace Microsoft.Health.Fhir.SqlServer.Features.Storage
{
    public static class FhirSqlErrorCodes
    {
        /// <summary>
        /// Constraint Violation.
        /// </summary>
        public const int ConstraintViolation = 547;

        /// <summary>
        /// The transaction was chosen as a deadlock victim and rolled back.
        /// </summary>
        public const int DeadlockVictim = 1205;

        /// <summary>
        /// The distributed transaction the command was enlisted in was cancelled, so its work was rolled back.
        /// </summary>
        public const int DistributedTransactionCancelled = 1206;

        /// <summary>
        /// Number of concurrent calls to MergeResources is above optimal.
        /// </summary>
        public const int MergeResourcesConcurrentCallsIsAboveOptimal = 50410;

        /// <summary>
        /// Surrogate ID collision. Not enough resources to perform the operation: limit on surrogate IDs per second reached.
        /// This is a transient error and retrying the operation may succeed.
        /// </summary>
        public const int SurrogateIdCollision = 50424;
    }
}
